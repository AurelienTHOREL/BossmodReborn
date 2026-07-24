import json
from pathlib import Path

import pytest

from pullplanner.cli import main
from pullplanner.ingest.bmr import ExtractRun
from pullplanner.store.pulls import PullStore, pull_key

MODULE_TYPE = "BossMod.Modules.Dawntrail.Savage.M09SVampFatale.M09SVampFatale"
_COMP = [
    {"id": 268435457, "name": "Tank One", "class": "WAR", "role": "Tank", "level": 100, "slot": 0}
]

# Per-pull (state_id, name, enter, duration) for the tight cluster: medians are enter=10.0,
# duration=30.0 -- deliberately non-constant so the test proves render_json takes the median
# across timelines rather than e.g. the first or last pull's value.
_STATE32_ENTERS = [9.0, 10.0, 11.0, 10.0, 10.0]
_STATE32_DURATIONS = [28.0, 30.0, 32.0, 31.0, 29.0]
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
        "schemaVersion": "2",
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
    }


def _pull_all_dropped(index: int) -> dict:
    """Same as above but without the tight state-32 cluster, so nothing survives filtering."""
    pull = _pull_with_all_states(index)
    pull["timeline"] = [t for t in pull["timeline"] if t["id"] != 32]
    pull["tracks"][0]["samples"] = [s for s in pull["tracks"][0]["samples"] if s["stateId"] != 32]
    return pull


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
    assert entry["stateEnter"] == pytest.approx(10.0)  # median of [9,10,11,10,10]
    assert entry["stateDuration"] == pytest.approx(30.0)  # median of [28,30,32,31,29]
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


def test_moveplan_rejects_invalid_min_confidence(tmp_path, capsys, monkeypatch):
    pulls = [_pull_with_all_states(i) for i in range(5)]
    data = _ingest_pulls(tmp_path, monkeypatch, pulls)

    code = main(["moveplan", "--data-dir", str(data), "--module", "M09S", "--min-confidence", "0"])
    assert code == 1
    assert "min-confidence" in capsys.readouterr().err
