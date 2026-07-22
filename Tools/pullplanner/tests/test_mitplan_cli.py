import json
from pathlib import Path

from pullplanner.cli import main
from pullplanner.ingest.bmr import ExtractRun
from pullplanner.store.pulls import PullStore, pull_key

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def ingest_fixture_pull(tmp_path, monkeypatch, mutate=None) -> Path:
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        pull = json.loads(FIXTURE.read_text())
        pull["meta"]["replayPath"] = str(log)
        if mutate is not None:
            pull = mutate(pull)
        dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(json.dumps(pull))
        return ExtractRun(outputs=[dst], failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)
    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    return data


def big_raidwide(pull: dict) -> dict:
    # 8 targets, needs ~16% mit at threshold 0.8 (160k vs 134.4k) -> Reprisal+Feint class tools
    comp = [
        {"id": 200 + i, "name": f"P{i}", "class": c, "role": r, "level": 100, "slot": i}
        for i, (c, r) in enumerate(
            [
                ("WAR", "Tank"),
                ("PLD", "Tank"),
                ("SCH", "Healer"),
                ("SGE", "Healer"),
                ("MNK", "Melee"),
                ("VPR", "Melee"),
                ("MCH", "Ranged"),
                ("RDM", "Caster"),
            ]
        )
    ]
    targets = [
        {
            "id": 200 + i,
            "pos": [100.0, 0.0, 96.0],
            "heading": 0.0,
            "taken": 160000,
            "absorbed": 0,
            "curHp": 168000,
            "maxHp": 168000,
            "shield": 0,
            "statuses": [],
        }
        for i in range(8)
    ]
    ev = {
        "t": 20.0,
        "stateId": 32,
        "aid": 40001,
        "sourceId": 1,
        "sourcePos": [100.0, 0.0, 100.0],
        "sourceHeading": 0.0,
        "dmgType": "mag",
        "targets": targets,
    }
    return {**pull, "meta": {**pull["meta"], "comp": comp}, "damageEvents": [ev]}


def test_mitplan_solves_and_writes_markdown(tmp_path, capsys, monkeypatch):
    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=big_raidwide)
    out = tmp_path / "plan.md"
    code = main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--out", str(out)])
    assert code == 0
    md = out.read_text()
    assert "# Mitigation plan" in md
    assert "aid 40001" in md


def test_mitplan_json_out(tmp_path, capsys, monkeypatch):
    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=big_raidwide)
    jout = tmp_path / "plan.json"
    assert (
        main(
            [
                "mitplan",
                "--data-dir",
                str(data),
                "--module",
                "M09S",
                "--out",
                str(tmp_path / "p.md"),
                "--json-out",
                str(jout),
            ]
        )
        == 0
    )
    payload = json.loads(jout.read_text())
    assert payload["schemaVersion"] == "mitplan-1"
    assert payload["feasible"] is True


def test_mitplan_unsatisfiable_exits_2(tmp_path, capsys, monkeypatch):
    def impossible(pull: dict) -> dict:
        pull = big_raidwide(pull)
        for t in pull["damageEvents"][0]["targets"]:
            t["taken"] = 1000000  # ~87% mitigation required: toolkit cannot reach it
        return pull

    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=impossible)
    code = main(
        ["mitplan", "--data-dir", str(data), "--module", "M09S", "--out", str(tmp_path / "p.md")]
    )
    assert code == 2
    assert "UNSATISFIABLE" in (tmp_path / "p.md").read_text()


def _cast(aid: int, t: float) -> dict:
    return {
        "aid": aid,
        "sourceId": 200,
        "player": True,
        "start": t,
        "resolve": t,
        "stateId": 32,
        "sourcePosStart": [0, 0, 0],
        "headingStart": 0.0,
        "sourcePosResolve": [0, 0, 0],
        "headingResolve": 0.0,
        "targetId": None,
        "targetLoc": None,
    }


def test_mitplan_rejects_invalid_threshold(tmp_path, capsys, monkeypatch):
    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=big_raidwide)
    code = main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--threshold", "0"])
    assert code == 1
    assert "threshold" in capsys.readouterr().err


def test_mitplan_audit_lists_untabled_casts(tmp_path, capsys, monkeypatch):
    def with_unknown_cast(pull: dict) -> dict:
        pull = big_raidwide(pull)
        casts = [
            _cast(99123, 10.0),
            _cast(7535, 12.0),
            *[_cast(88888, 13.0 + i) for i in range(60)],  # GCD spam: 60 casts in 1 pull
        ]
        return {**pull, "casts": casts}

    data = ingest_fixture_pull(tmp_path, monkeypatch, mutate=with_unknown_cast)

    # an fflogs-source pull with its own unknown cast — the log party's casts are not
    # candidates for growing actions.yaml for the user's own comp.
    fflogs_pull = with_unknown_cast(json.loads(FIXTURE.read_text()))
    fflogs_pull["meta"]["source"] = "fflogs"
    fflogs_pull["meta"]["replayPath"] = "fflogs://ZZZ/1"
    fflogs_pull["casts"] = [_cast(77777, 10.0 + i) for i in range(3)]
    dst = data / "pulls" / "fflogs_ZZZ_1.json"
    dst.write_text(json.dumps(fflogs_pull))
    with PullStore(data / "pulls.duckdb") as store:
        store.record_ok(
            pull_key(fflogs_pull["meta"]["replayPath"], fflogs_pull["meta"]["moduleType"], 0),
            dst,
            fflogs_pull["meta"],
        )

    assert main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--audit"]) == 0
    out = capsys.readouterr().out
    assert "99123" in out  # unknown cast listed
    assert "7535" not in out  # Reprisal is already in the table
    assert "88888" not in out  # GCD-frequency spam excluded by the per-pull cap
    assert "77777" not in out  # fflogs-source pull's casts are never table-growth candidates
