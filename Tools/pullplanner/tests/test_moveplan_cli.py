import json
from pathlib import Path

import pytest

from pullplanner.cli import main
from pullplanner.ingest.bmr import ExtractRun
from pullplanner.store.pulls import PullStore, pull_key

MODULE_TYPE = "BossMod.Modules.Dawntrail.Savage.M09SVampFatale.M09SVampFatale"


def _comp_member(actor_id: int, name: str, klass: str, role: str, slot: int) -> dict:
    return {"id": actor_id, "name": name, "class": klass, "role": role, "level": 100, "slot": slot}


# Standard 8-man comp; MT keeps the original actor id so every existing sample/track fixture
# below (which only defines a track for that one actor) still resolves to role label "MT".
_COMP = [
    _comp_member(268435457, "Tank One", "WAR", "Tank", 0),
    _comp_member(2, "Tank Two", "PLD", "Tank", 1),
    _comp_member(3, "Healer One", "WHM", "Healer", 2),
    _comp_member(4, "Healer Two", "SCH", "Healer", 3),
    _comp_member(5, "Melee One", "MNK", "Melee", 4),
    _comp_member(6, "Melee Two", "DRG", "Melee", 5),
    _comp_member(7, "Ranged One", "BRD", "Ranged", 6),
    _comp_member(8, "Caster One", "BLM", "Caster", 7),
]

# Per-pull (state_id, name, enter, duration) for the tight cluster: medians are enter=10.0,
# duration=30.0 -- deliberately asymmetric (mean != median) so the test proves render_json takes
# the median across timelines rather than the mean or e.g. the first/last pull's value.
_STATE32_ENTERS = [9.0, 10.0, 10.0, 10.0, 20.0]
_STATE32_DURATIONS = [28.0, 30.0, 30.0, 30.0, 50.0]
_STATE32_DELTAS = [0.0, 0.3, -0.3, 0.2, -0.2]  # world-frame x jitter around 100.0, all inside eps

# state 48: pulls {0,1,4} cluster at (200,200) [size 3], pulls {2,3} cluster at (300,300)
# [size 2] -- two comparably-sized clusters, so build_waypoints marks this multimodal.
_STATE48_GROUP_A = {0, 1, 4}

# state 64: pulls {0,1} cluster tightly at (400,400) [size 2]; pulls {2,3,4} sit far apart
# from the cluster and from each other, so each is DBSCAN noise -- dominant confidence 0.4,
# below the default --min-confidence 0.5.
_STATE64_ISOLATED = {2: (450.0, 450.0), 3: (500.0, 500.0), 4: (550.0, 550.0)}


def _meta(replay_path: str) -> dict:
    return {
        "schemaVersion": "3",
        "source": "bmr",
        "replayPath": replay_path,
        "encounterIndex": 0,
        "oid": 17984,
        "moduleType": MODULE_TYPE,
        "zoneId": 1234,
        "gameVersion": "2026.07.01.0000.0000",
        "extractorSha": "abc1234",
        "duration": 100.0,
        "outcome": "wipe",
        "wipeStateId": None,
        "countdownOnPull": 15.9,
        "comp": _COMP,
        "arena": None,
        "waymarks": {},
    }


def _timeline_entry(state_id: int, name: str, enter: float, duration: float) -> dict:
    return {
        "id": state_id,
        "name": name,
        "comment": "",
        "enter": enter,
        "exit": enter + duration,
        "phase": 0,
    }


def _sample(t: float, state_id: int, x: float, z: float) -> dict:
    return {"t": t, "stateId": state_id, "pos": [x, 0.0, z], "heading": 0.0}


def _pull_with_all_states(index: int) -> dict:
    """One synthetic pull: state 32 (tight, emitted), 48 (multimodal), 64 (low confidence)."""
    x32 = 100.0 + _STATE32_DELTAS[index]
    x48, z48 = (200.0, 200.0) if index in _STATE48_GROUP_A else (300.0, 300.0)
    x64, z64 = _STATE64_ISOLATED.get(index, (400.0, 400.0))

    timeline = [
        _timeline_entry(32, "Move", _STATE32_ENTERS[index], _STATE32_DURATIONS[index]),
        _timeline_entry(48, "Spread", 40.0, 20.0),
        _timeline_entry(64, "Stack", 70.0, 15.0),
    ]
    samples = [
        _sample(20.0, 32, x32, 96.0),
        _sample(50.0, 48, x48, z48),
        _sample(80.0, 64, x64, z64),
    ]
    return {
        "meta": _meta(f"/replays/pull{index}.log"),
        "timeline": timeline,
        "tracks": [{"id": 268435457, "oid": 0, "player": True, "samples": samples}],
        "casts": [],
        "damageEvents": [],
        "deaths": [],
        "icons": [],
    }


def _pull_all_dropped(index: int) -> dict:
    """Same as above but without the tight state-32 cluster, so nothing survives filtering."""
    pull = _pull_with_all_states(index)
    pull["timeline"] = [t for t in pull["timeline"] if t["id"] != 32]
    pull["tracks"][0]["samples"] = [s for s in pull["tracks"][0]["samples"] if s["stateId"] != 32]
    return pull


def _pull_with_nonstandard_comp(index: int) -> dict:
    """Degenerate 1-member-comp pull with an outlier state-32 position, standing in for the kind
    of malformed extraction (duo content, spectators) that must never reach clustering: if it
    weren't excluded outright, its outlier would dilute the tight cluster's confidence/median."""
    meta = _meta(f"/replays/pull{index}.log")
    meta["comp"] = [_comp_member(268435457, "Tank One", "WAR", "Tank", 0)]
    return {
        "meta": meta,
        "timeline": [_timeline_entry(32, "Move", _STATE32_ENTERS[0], _STATE32_DURATIONS[0])],
        "tracks": [
            {
                "id": 268435457,
                "oid": 0,
                "player": True,
                "samples": [_sample(20.0, 32, 9999.0, 9999.0)],
            }
        ],
        "casts": [],
        "damageEvents": [],
        "deaths": [],
        "icons": [],
    }


# 8-total comp with 3 Ranged-group members (Ranged + 2x Caster) and only 1 Tank (no OT): a
# realistic degenerate-but-standard-sized roster (e.g. a 1-tank prog comp), so it passes the
# comp-size filter but still needs the overflow-role-label filter -- actor 9 gets label "R3".
_OVERFLOW_COMP = [
    _comp_member(268435457, "Tank One", "WAR", "Tank", 0),
    _comp_member(3, "Healer One", "WHM", "Healer", 1),
    _comp_member(4, "Healer Two", "SCH", "Healer", 2),
    _comp_member(5, "Melee One", "MNK", "Melee", 3),
    _comp_member(6, "Melee Two", "DRG", "Melee", 4),
    _comp_member(7, "Ranged One", "BRD", "Ranged", 5),
    _comp_member(8, "Caster One", "BLM", "Caster", 6),
    _comp_member(9, "Caster Two", "SMN", "Caster", 7),
]


def _pull_with_overflow_role(index: int) -> dict:
    """Same tight state-32 cluster as `_pull_with_all_states`, plus a second, equally tight
    state-32 cluster for actor 9 (label "R3" under `_OVERFLOW_COMP`) -- if the overflow filter
    didn't drop it, it would otherwise emit just like the MT waypoint does."""
    pull = _pull_with_all_states(index)
    pull["meta"] = {**pull["meta"], "comp": _OVERFLOW_COMP}
    x32 = 100.0 + _STATE32_DELTAS[index]
    pull["tracks"].append(
        {"id": 9, "oid": 0, "player": True, "samples": [_sample(20.0, 32, x32, 96.0)]}
    )
    return pull


def _fflogs_pull(group: str, index: int, x: float, z: float, sample_t: float = 38.0) -> dict:
    """One fflogs-source pull: single state-32 sample, at `sample_t` (default 2s before the
    state's 40.0 exit, well inside the 4.0 staleness guard)."""
    meta = {**_meta(f"fflogs://{group}/{index}"), "source": "fflogs", "group": group}
    return {
        "meta": meta,
        "timeline": [_timeline_entry(32, "Move", 10.0, 30.0)],
        "tracks": [
            {"id": 268435457, "oid": 0, "player": True, "samples": [_sample(sample_t, 32, x, z)]}
        ],
        "casts": [],
        "damageEvents": [],
        "deaths": [],
        "icons": [],
    }


def _write_pull(data: Path, pull: dict, filename: str) -> None:
    """Register a pull directly with the store, bypassing the ingest/fflogs CLI pipelines --
    the shape fflogs pulls with real tracks already have once normalized and ingested."""
    pulls_dir = data / "pulls"
    pulls_dir.mkdir(parents=True, exist_ok=True)
    dst = pulls_dir / filename
    dst.write_text(json.dumps(pull))
    with PullStore(data / "pulls.duckdb") as store:
        store.record_ok(
            pull_key(pull["meta"]["replayPath"], pull["meta"]["moduleType"], 0), dst, pull["meta"]
        )


def _ingest_pulls(tmp_path: Path, monkeypatch, pulls: list[dict]) -> Path:
    replays = tmp_path / "replays"
    replays.mkdir()
    data = tmp_path / "data"
    for i in range(len(pulls)):
        (replays / f"log{i:02d}.log").write_text("x")

    def fake_extract(log: Path, out_dir: Path) -> ExtractRun:
        index = int(log.stem.removeprefix("log"))
        pull = {**pulls[index], "meta": {**pulls[index]["meta"], "replayPath": str(log)}}
        dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(json.dumps(pull))
        return ExtractRun(outputs=[dst], failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)
    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    return data


def _pull_with_two_tight_states(index: int) -> dict:
    """`_pull_with_all_states` plus a second tight, emittable cluster at state 80."""
    pull = _pull_with_all_states(index)
    pull["timeline"].append(_timeline_entry(80, "Tethers", 90.0, 10.0))
    pull["tracks"][0]["samples"].append(_sample(95.0, 80, 700.0 + _STATE32_DELTAS[index], 700.0))
    return pull


def test_moveplan_exclude_replay_drops_matching_pulls(tmp_path, monkeypatch, capsys):
    pulls = [_pull_with_all_states(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)
    jout = tmp_path / "plan.json"

    code = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--out",
            str(tmp_path / "plan.md"),
            "--json-out",
            str(jout),
            "--exclude-replay",
            "log03",
            "--exclude-replay",
            "log04",
        ]
    )
    assert code == 0

    payload = json.loads(jout.read_text())
    assert payload["pullsUsed"] == 3
    (entry,) = [e for e in payload["roles"]["MT"] if e["stateId"] == 32]
    assert entry["samples"] == 3
    assert "excluded 2 pulls by --exclude-replay" in capsys.readouterr().err


def test_moveplan_exclude_replay_matching_nothing_keeps_every_pull(tmp_path, monkeypatch):
    pulls = [_pull_with_all_states(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)
    jout = tmp_path / "plan.json"

    code = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--out",
            str(tmp_path / "plan.md"),
            "--json-out",
            str(jout),
            "--exclude-replay",
            "no-such-log",
        ]
    )
    assert code == 0
    assert json.loads(jout.read_text())["pullsUsed"] == 5


def test_moveplan_exclude_replay_matching_everything_fails(tmp_path, monkeypatch, capsys):
    pulls = [_pull_with_all_states(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)

    code = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--exclude-replay",
            "log",
        ]
    )
    assert code == 1
    assert "no own-source pulls" in capsys.readouterr().err


def test_moveplan_exclude_state_drops_only_that_state(tmp_path, monkeypatch):
    pulls = [_pull_with_two_tight_states(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)
    jout = tmp_path / "plan.json"
    mout = tmp_path / "plan.md"

    baseline = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--out",
            str(mout),
            "--json-out",
            str(jout),
        ]
    )
    assert baseline == 0
    assert {e["stateId"] for e in json.loads(jout.read_text())["roles"]["MT"]} == {32, 80}

    code = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--out",
            str(mout),
            "--json-out",
            str(jout),
            "--exclude-state",
            "32",
        ]
    )
    assert code == 0
    assert {e["stateId"] for e in json.loads(jout.read_text())["roles"]["MT"]} == {80}
    assert "excluded by --exclude-state" in mout.read_text()


def test_moveplan_emits_json_with_medians_and_drops_the_rest(tmp_path, monkeypatch):
    pulls = [_pull_with_all_states(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)
    jout = tmp_path / "plan.json"
    mout = tmp_path / "plan.md"

    code = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--out",
            str(mout),
            "--json-out",
            str(jout),
        ]
    )
    assert code == 0

    payload = json.loads(jout.read_text())
    assert payload["schemaVersion"] == "moveplan-1"
    assert payload["module"] == MODULE_TYPE
    assert payload["pullsUsed"] == 5
    assert list(payload["roles"].keys()) == ["MT"]

    (entry,) = payload["roles"]["MT"]
    assert entry["stateId"] == 32
    assert entry["name"] == "Move"
    assert entry["stateEnter"] == pytest.approx(10.0)  # median of [9,10,10,10,20], mean is 11.8
    assert entry["stateDuration"] == pytest.approx(30.0)  # median of [28,30,30,30,50], mean is 33.6
    assert entry["ref"] == "Absolute"
    assert entry["refParam"] == 0
    assert entry["offset1"] == pytest.approx(100.0)
    assert entry["offset2"] == pytest.approx(96.0)
    assert entry["radius"] == pytest.approx(0.5)
    assert entry["confidence"] == pytest.approx(1.0)
    assert entry["multimodal"] is False
    assert entry["samples"] == 5

    md = mout.read_text()
    assert "# Movement plan" in md
    assert "## MT" in md
    assert "state 20" in md  # 32 in hex
    assert "## Dropped" in md
    assert "multimodal — author by hand" in md
    assert "low confidence 0.40" in md


def test_moveplan_no_pulls_for_module_exits_1(tmp_path):
    data = tmp_path / "data"
    data.mkdir()
    code = main(["moveplan", "--data-dir", str(data), "--module", "DMU"])
    assert code == 1


def test_moveplan_only_fflogs_pulls_exits_1(tmp_path):
    data = tmp_path / "data"
    data.mkdir()
    pulls_dir = data / "pulls"
    pulls_dir.mkdir()
    pull = _pull_with_all_states(0)
    pull["meta"]["source"] = "fflogs"
    pull["meta"]["replayPath"] = "fflogs://ZZZ/1"
    dst = pulls_dir / "fflogs_ZZZ_1.json"
    dst.write_text(json.dumps(pull))
    with PullStore(data / "pulls.duckdb") as store:
        store.record_ok(
            pull_key(pull["meta"]["replayPath"], pull["meta"]["moduleType"], 0),
            dst,
            pull["meta"],
        )

    code = main(["moveplan", "--data-dir", str(data), "--module", "M09S"])
    assert code == 1


def test_moveplan_everything_dropped_exits_2(tmp_path, capsys, monkeypatch):
    pulls = [_pull_all_dropped(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)

    code = main(["moveplan", "--data-dir", str(data), "--module", "M09S"])
    assert code == 2
    assert "nothing confident enough" in capsys.readouterr().err


def test_moveplan_excludes_non_standard_comp_pulls(tmp_path, capsys, monkeypatch):
    pulls = [_pull_with_all_states(i) for i in range(5)] + [_pull_with_nonstandard_comp(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)
    jout = tmp_path / "plan.json"

    code = main(["moveplan", "--data-dir", str(data), "--module", "M09S", "--json-out", str(jout)])
    assert code == 0
    assert "skipped 1 own-source pulls with non-standard comp" in capsys.readouterr().err

    payload = json.loads(jout.read_text())
    assert payload["pullsUsed"] == 5  # the 1-member-comp pull is excluded, not merely discounted

    (entry,) = payload["roles"]["MT"]
    assert entry["confidence"] == pytest.approx(1.0)  # unpolluted by the excluded pull's outlier
    assert entry["samples"] == 5
    assert entry["offset1"] == pytest.approx(100.0)  # median position unaffected by the outlier


def test_moveplan_drops_overflow_role_waypoints(tmp_path, monkeypatch):
    pulls = [_pull_with_overflow_role(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)
    jout = tmp_path / "plan.json"
    mout = tmp_path / "plan.md"

    code = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--out",
            str(mout),
            "--json-out",
            str(jout),
        ]
    )
    assert code == 0

    payload = json.loads(jout.read_text())
    assert "R3" not in payload["roles"]
    assert list(payload["roles"].keys()) == ["MT"]

    md = mout.read_text()
    assert "overflow role R3 — no plan lane" in md


def test_moveplan_rejects_invalid_min_confidence(tmp_path, capsys, monkeypatch):
    pulls = [_pull_with_all_states(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)

    code = main(["moveplan", "--data-dir", str(data), "--module", "M09S", "--min-confidence", "0"])
    assert code == 1
    assert "min-confidence" in capsys.readouterr().err


def test_moveplan_fflogs_group_selects_only_that_group(tmp_path, monkeypatch):
    own_pulls = [_pull_with_all_states(i) for i in range(2)]
    data = _ingest_pulls(tmp_path, monkeypatch, own_pulls)
    for i in range(3):
        _write_pull(data, _fflogs_pull("A", i, 1000.0, 1000.0), f"fflogs_A_{i}.json")
    for i in range(2):
        _write_pull(data, _fflogs_pull("B", i, 2000.0, 2000.0), f"fflogs_B_{i}.json")

    jout = tmp_path / "plan.json"
    code = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--fflogs-group",
            "A",
            "--json-out",
            str(jout),
        ]
    )
    assert code == 0

    payload = json.loads(jout.read_text())
    assert payload["pullsUsed"] == 3  # count(A), not own pulls nor group B
    assert list(payload["roles"].keys()) == ["MT"]
    (entry,) = payload["roles"]["MT"]
    assert entry["offset1"] == pytest.approx(1000.0)  # A's offsets
    assert entry["offset2"] == pytest.approx(1000.0)
    assert entry["offset1"] != pytest.approx(2000.0)  # not B's


def test_moveplan_fflogs_group_comp_filter_message_is_source_aware(tmp_path, capsys):
    data = tmp_path / "data"
    data.mkdir()
    for i in range(3):
        pull = _fflogs_pull("A", i, 1000.0, 1000.0)
        pull["meta"]["comp"] = _COMP[:7]  # non-standard: 7 members, not 8
        _write_pull(data, pull, f"fflogs_A_{i}.json")

    code = main(["moveplan", "--data-dir", str(data), "--module", "M09S", "--fflogs-group", "A"])
    assert code == 1
    err = capsys.readouterr().err
    assert "fflogs pulls (group 'A')" in err
    assert "own-source" not in err


def test_moveplan_fflogs_group_missing_is_exit_1(tmp_path, capsys, monkeypatch):
    data = _ingest_pulls(tmp_path, monkeypatch, [_pull_with_all_states(0)])
    _write_pull(data, _fflogs_pull("A", 0, 1000.0, 1000.0), "fflogs_A_0.json")

    code = main(
        ["moveplan", "--data-dir", str(data), "--module", "M09S", "--fflogs-group", "nosuch"]
    )
    assert code == 1
    assert "nosuch" in capsys.readouterr().err


def test_moveplan_default_still_own_pulls_only(tmp_path, monkeypatch):
    own_pulls = [_pull_with_all_states(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, own_pulls)
    for i in range(3):
        _write_pull(data, _fflogs_pull("A", i, 9999.0, 9999.0), f"fflogs_A_{i}.json")

    jout = tmp_path / "plan.json"
    code = main(["moveplan", "--data-dir", str(data), "--module", "M09S", "--json-out", str(jout)])
    assert code == 0

    payload = json.loads(jout.read_text())
    assert payload["pullsUsed"] == 5  # fflogs pulls ignored, exactly as without the flag
    (entry,) = payload["roles"]["MT"]
    assert entry["offset1"] == pytest.approx(100.0)  # own pulls' cluster, not fflogs' 9999.0


def test_moveplan_fflogs_applies_staleness(tmp_path, monkeypatch):
    """State 32's only sample is 20s before the state's timeline exit -- stale under the fflogs
    path's 4.0s guard, so (32, "MT") produces no waypoint even though state 100 does."""
    data = _ingest_pulls(tmp_path, monkeypatch, [_pull_with_all_states(0)])
    for i in range(2):
        pull = _fflogs_pull("STALE", i, 1000.0, 1000.0, sample_t=20.0)
        pull["timeline"].append(_timeline_entry(100, "Later", 50.0, 10.0))
        pull["tracks"][0]["samples"].append(_sample(58.0, 100, 500.0, 500.0))
        _write_pull(data, pull, f"fflogs_STALE_{i}.json")

    jout = tmp_path / "plan.json"
    code = main(
        [
            "moveplan",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--fflogs-group",
            "STALE",
            "--json-out",
            str(jout),
        ]
    )
    assert code == 0

    payload = json.loads(jout.read_text())
    state_ids = {entry["stateId"] for entries in payload["roles"].values() for entry in entries}
    assert 32 not in state_ids  # stale sample dropped, no waypoint
    assert 100 in state_ids  # clean sample still produces one
