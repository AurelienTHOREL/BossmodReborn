import json
from pathlib import Path

from pullplanner.cli import main
from pullplanner.ingest.bmr import ExtractRun

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def test_ingest_then_report_roundtrip(tmp_path, capsys, monkeypatch):
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(FIXTURE.read_text())
        return ExtractRun(outputs=[dst], failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)

    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    out = capsys.readouterr().out
    assert "1 ok" in out

    assert main(["report", "--data-dir", str(data), "--module", "M09S"]) == 0
    out = capsys.readouterr().out
    assert "# Damage report" in out
    assert "VampStomp" in out


def test_ingest_returns_nonzero_when_pulls_failed(tmp_path, capsys, monkeypatch):
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
        dst.write_text(FIXTURE.read_text())
        return ExtractRun(outputs=[dst], failures=1)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)

    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 1
    out = capsys.readouterr().out
    assert "1 ok" in out
    assert "1 failed" in out


def test_report_ambiguous_module_fails_cleanly(tmp_path, capsys, monkeypatch):
    replays = tmp_path / "replays"
    replays.mkdir()
    (replays / "a.log").write_text("x")
    data = tmp_path / "data"

    def fake_extract(log, out_dir):
        outputs = []
        for i, suffix in enumerate(["M09SVampFatale", "M09SVampFataleP2"]):
            pull = json.loads(FIXTURE.read_text())
            pull["meta"]["moduleType"] = f"BossMod.Modules.{suffix}"
            pull["meta"]["encounterIndex"] = i
            dst = out_dir / f"{log.stem}-00000000.e{i}.{suffix}.json"
            dst.write_text(json.dumps(pull))
            outputs.append(dst)
        return ExtractRun(outputs=outputs, failures=0)

    monkeypatch.setattr("pullplanner.ingest.bmr.run_replaydump", fake_extract)
    assert main(["ingest", "--replay-dir", str(replays), "--data-dir", str(data)]) == 0
    capsys.readouterr()

    # substring matching two distinct modules must refuse, not silently merge fights
    assert main(["report", "--data-dir", str(data), "--module", "M09S"]) == 1
    assert "ambiguous" in capsys.readouterr().err

    assert main(["report", "--data-dir", str(data), "--module", "M09SVampFataleP2"]) == 0


def test_report_unknown_module_fails_cleanly(tmp_path, capsys):
    data = tmp_path / "data"
    assert main(["report", "--data-dir", str(data), "--module", "Nope"]) == 1
    assert "no pulls" in capsys.readouterr().err
