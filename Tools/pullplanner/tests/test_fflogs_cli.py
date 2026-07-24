import json
from pathlib import Path

from pullplanner.cli import main
from pullplanner.ingest.bmr import ExtractRun

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def ingest_bmr_reference(tmp_path, monkeypatch) -> Path:
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        pull = json.loads(FIXTURE.read_text())
        pull["meta"]["replayPath"] = str(log)
        pull["casts"] = [
            {
                "aid": 40001,
                "sourceId": 1,
                "player": False,
                "start": 15.0,
                "resolve": 20.0,
                "stateId": 32,
                "sourcePosStart": [0, 0, 0],
                "headingStart": 0.0,
                "sourcePosResolve": [0, 0, 0],
                "headingResolve": 0.0,
                "targetId": None,
                "targetLoc": None,
            },
        ]
        dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(json.dumps(pull))
        return ExtractRun(outputs=[dst], failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)
    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    return data


def fflogs_fight(code: str = "AAA", fight: int = 7) -> dict:
    return {
        "code": code,
        "fight": fight,
        "start": 1000,
        "end": 301000,
        "kill": True,
        "duration": 300000,
        "actors": [
            {"id": 1, "name": "T", "server": "X", "subType": "Warrior"},
            {"id": 2, "name": "H", "server": "X", "subType": "Sage"},
            {"id": 3, "name": "M", "server": "X", "subType": "Monk"},
            {"id": 4, "name": "R", "server": "X", "subType": "Machinist"},
        ],
        "enemy_casts": [{"timestamp": 15000, "abilityGameID": 40001}],
        "player_casts": [{"timestamp": 18000, "abilityGameID": 7535, "sourceID": 1}],
        "damage_taken": [
            {
                "timestamp": 21000,
                "abilityGameID": 40001,
                "targetID": 1,
                "amount": 90000,
                "absorbed": 0,
                "unmitigatedAmount": 100000,
                "maxHitPoints": 168000,
            }
        ],
    }


def wire_fflogs(monkeypatch, fights):
    monkeypatch.setattr("pullplanner.cli._make_client", lambda data_dir: object())
    monkeypatch.setattr(
        "pullplanner.ingest.fflogs.fetch_top_fights",
        lambda client, encounter_id, top, cache_dir, metric="speed": fights,
    )


def wire_fflogs_report(monkeypatch, fights):
    monkeypatch.setattr("pullplanner.cli._make_client", lambda data_dir: object())
    monkeypatch.setattr(
        "pullplanner.ingest.fflogs.fetch_report_fights",
        lambda client, code, encounter_id, cache_dir: fights,
    )


def test_fflogs_report_mode_ingests_and_tags_group(tmp_path, capsys, monkeypatch):
    data = ingest_bmr_reference(tmp_path, monkeypatch)
    fights = [fflogs_fight(code="AAA", fight=7), fflogs_fight(code="AAA", fight=8)]
    wire_fflogs_report(monkeypatch, fights)
    code = main(
        [
            "fflogs",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--encounter-id",
            "99",
            "--report",
            "AAA",
            "--group",
            "statics-a",
        ]
    )
    assert code == 0
    assert "ingested 2" in capsys.readouterr().out
    for fight_id in (7, 8):
        pull = json.loads((data / "pulls" / f"fflogs_AAA_{fight_id}.json").read_text())
        assert pull["meta"]["group"] == "statics-a"


def test_fflogs_rankings_mode_defaults_group_to_report_code(tmp_path, capsys, monkeypatch):
    data = ingest_bmr_reference(tmp_path, monkeypatch)
    wire_fflogs(monkeypatch, [fflogs_fight(code="AAA", fight=7)])
    code = main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"])
    assert code == 0
    pull = json.loads((data / "pulls" / "fflogs_AAA_7.json").read_text())
    assert pull["meta"]["group"] == "AAA"


def test_fflogs_ingest_records_kills(tmp_path, capsys, monkeypatch):
    data = ingest_bmr_reference(tmp_path, monkeypatch)
    wire_fflogs(monkeypatch, [fflogs_fight()])
    code = main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"])
    assert code == 0
    out = capsys.readouterr().out
    assert "ingested 1" in out
    assert (data / "pulls" / "fflogs_AAA_7.json").exists()


def test_fflogs_requires_reference_pulls(tmp_path, capsys, monkeypatch):
    data = tmp_path / "empty"
    wire_fflogs(monkeypatch, [fflogs_fight()])
    assert (
        main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"]) == 1
    )
    assert "no pulls" in capsys.readouterr().err


def test_mitplan_reports_prior(tmp_path, capsys, monkeypatch):
    data = ingest_bmr_reference(tmp_path, monkeypatch)
    wire_fflogs(monkeypatch, [fflogs_fight()])
    assert (
        main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"]) == 0
    )
    out_md = tmp_path / "plan.md"
    main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--out", str(out_md)])
    assert "**Prior:** 1 top kills" in out_md.read_text()
    # --no-prior suppresses it
    main(
        ["mitplan", "--data-dir", str(data), "--module", "M09S", "--out", str(out_md), "--no-prior"]
    )
    assert "Prior:" not in out_md.read_text()


def test_fflogs_reference_uses_meta_source_not_filename(tmp_path, capsys, monkeypatch):
    """A BMR-source pull whose filename happens to start with 'fflogs_' must still be usable
    as reference material — the filter is meta.source, never the on-disk filename."""
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        pull = json.loads(FIXTURE.read_text())
        pull["meta"]["replayPath"] = str(log)
        pull["casts"] = [
            {
                "aid": 40001,
                "sourceId": 1,
                "player": False,
                "start": 15.0,
                "resolve": 20.0,
                "stateId": 32,
                "sourcePosStart": [0, 0, 0],
                "headingStart": 0.0,
                "sourcePosResolve": [0, 0, 0],
                "headingResolve": 0.0,
                "targetId": None,
                "targetLoc": None,
            },
        ]
        # filename deliberately looks like an fflogs-sourced pull despite meta.source == "bmr"
        dst = out_dir / f"fflogs_{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(json.dumps(pull))
        return ExtractRun(outputs=[dst], failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)
    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0

    wire_fflogs(monkeypatch, [fflogs_fight()])
    code = main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"])
    assert code == 0
    assert "ingested 1" in capsys.readouterr().out


def test_fflogs_skips_invalid_cached_fight_and_continues(tmp_path, capsys, monkeypatch):
    data = ingest_bmr_reference(tmp_path, monkeypatch)
    fights = [fflogs_fight(code="AAA", fight=7), fflogs_fight(code="BBB", fight=8)]
    wire_fflogs(monkeypatch, fights)

    from pullplanner.schema import PullValidationError
    from pullplanner.schema import load_pull as real_load_pull

    def flaky_load_pull(path):
        if path.name == "fflogs_AAA_7.json.tmp":
            raise PullValidationError(f"{path.name}: corrupt cached fight")
        return real_load_pull(path)

    monkeypatch.setattr("pullplanner.cli.load_pull", flaky_load_pull)

    code = main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"])
    assert code == 0
    out = capsys.readouterr().out
    assert "ingested 1 kills, skipped 1" in out


def test_fflogs_invalid_reingest_does_not_clobber_valid_pull(tmp_path, capsys, monkeypatch):
    """A bad re-fetch of a fight already ingested must never overwrite the good file on disk,
    nor its 'ok' store row, with an invalid payload."""
    from pullplanner.schema import PullValidationError
    from pullplanner.schema import load_pull as real_load_pull
    from pullplanner.store.pulls import PullStore

    data = ingest_bmr_reference(tmp_path, monkeypatch)
    wire_fflogs(monkeypatch, [fflogs_fight()])
    assert (
        main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"]) == 0
    )
    dst = data / "pulls" / "fflogs_AAA_7.json"
    good_content = dst.read_text()

    def flaky_load_pull(path):
        if path.name == "fflogs_AAA_7.json.tmp":
            raise PullValidationError(f"{path.name}: corrupt refresh")
        return real_load_pull(path)

    monkeypatch.setattr("pullplanner.cli.load_pull", flaky_load_pull)

    code = main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"])
    assert code == 1  # nothing new ingested on this run
    assert "skip fflogs://AAA/7" in capsys.readouterr().err
    assert dst.read_text() == good_content
    assert not (data / "pulls" / "fflogs_AAA_7.json.tmp").exists()

    with PullStore(data / "pulls.duckdb") as store:
        assert store.counts()["ok"] == 2  # bmr reference pull + the still-good fflogs pull


def test_mitplan_uses_own_comp_not_fflogs_roster(tmp_path, capsys, monkeypatch):
    """expand_comp must draw from the user's own pulls, never the fflogs kill's roster —
    those actors are someone else's raid, not the toolkit mitplan is solving for."""
    data = ingest_bmr_reference(tmp_path, monkeypatch)
    fight = fflogs_fight()
    fight["damage_taken"][0]["amount"] = 200000
    fight["damage_taken"][0]["unmitigatedAmount"] = 250000
    wire_fflogs(monkeypatch, [fight])
    assert (
        main(["fflogs", "--data-dir", str(data), "--module", "M09S", "--encounter-id", "99"]) == 0
    )
    out_md = tmp_path / "plan.md"
    main(["mitplan", "--data-dir", str(data), "--module", "M09S", "--out", str(out_md)])
    content = out_md.read_text()
    assert "Tank One" in content  # BMR comp's owner name
    assert "(T)" not in content  # fflogs actor's short name must never appear as a tool owner
    assert "(H)" not in content


def test_fflogs_rejects_invalid_min_confidence(tmp_path, capsys, monkeypatch):
    data = tmp_path / "data"
    wire_fflogs(monkeypatch, [fflogs_fight()])
    code = main(
        [
            "fflogs",
            "--data-dir",
            str(data),
            "--module",
            "M09S",
            "--encounter-id",
            "99",
            "--min-confidence",
            "1.5",
        ]
    )
    assert code == 1
    assert "--min-confidence" in capsys.readouterr().err
