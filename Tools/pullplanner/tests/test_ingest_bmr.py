import json
from pathlib import Path
from types import SimpleNamespace

import pytest

from pullplanner.ingest import bmr
from pullplanner.ingest.bmr import ExtractRun, IngestResult, ingest_replay_dir, run_replaydump
from pullplanner.store.pulls import PullStore

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"
MODULE = json.loads(FIXTURE.read_text())["meta"]["moduleType"]


def fake_extractor_ok(log: Path, out_dir: Path) -> ExtractRun:
    dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
    pull = json.loads(FIXTURE.read_text())
    pull["meta"]["replayPath"] = str(log)
    dst.write_text(json.dumps(pull))
    return ExtractRun(outputs=[dst], failures=0)


def fake_extractor_invalid(log: Path, out_dir: Path) -> ExtractRun:
    dst = out_dir / f"{log.stem}-00000000.e0.M09SVampFatale.json"
    dst.write_text("{}")
    return ExtractRun(outputs=[dst], failures=0)


def setup_dirs(tmp_path: Path, n_logs: int) -> tuple[Path, Path, PullStore]:
    replays = tmp_path / "replays"
    replays.mkdir()
    for i in range(n_logs):
        (replays / f"pull{i}.log").write_text(f"log{i}")
    out = tmp_path / "out"
    out.mkdir()
    return replays, out, PullStore(tmp_path / "pulls.duckdb")


def test_ingest_records_ok_pulls(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 2)
    with store:
        result = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_ok)
        assert result == IngestResult(logs_processed=2, pulls_ok=2, pulls_failed=0, skipped_logs=0)
        assert len(store.pulls_for_module(MODULE)) == 2


def test_ingest_skips_unchanged_clean_logs_on_rerun(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 2)
    with store:
        ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_ok)
        again = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_ok)
        assert again == IngestResult(logs_processed=0, pulls_ok=0, pulls_failed=0, skipped_logs=2)


def test_force_reprocesses_unchanged_logs(tmp_path):
    """An extractor change doesn't touch log mtimes, so --force is the only way to re-extract
    without deleting the db (which would orphan fflogs pulls indexed from cached API data)."""
    replays, out, store = setup_dirs(tmp_path, 2)
    with store:
        ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_ok)
        again = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_ok, force=True)
        assert again == IngestResult(logs_processed=2, pulls_ok=2, pulls_failed=0, skipped_logs=0)
        assert len(store.pulls_for_module(MODULE)) == 2


def test_failed_log_is_retried_on_rerun(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 1)
    with store:
        attempts = []

        def flaky(log: Path, out_dir: Path) -> ExtractRun:
            attempts.append(log.name)
            if len(attempts) == 1:
                raise RuntimeError("dotnet exploded")
            return fake_extractor_ok(log, out_dir)

        first = ingest_replay_dir(replays, out, store, run_extractor=flaky)
        assert first.pulls_failed == 1
        # crash did NOT mark the log processed — the rerun retries and succeeds
        second = ingest_replay_dir(replays, out, store, run_extractor=flaky)
        assert attempts == ["pull0.log", "pull0.log"]
        assert second == IngestResult(logs_processed=1, pulls_ok=1, pulls_failed=0, skipped_logs=0)
        # the crash's stale failed row is reconciled away by the clean rerun
        assert store.counts() == {"ok": 1, "failed": 0}


def test_ingest_records_invalid_pull_as_failed_and_retries(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 1)
    with store:
        result = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_invalid)
        assert result.pulls_failed == 1
        assert store.counts() == {"ok": 0, "failed": 1}
        # invalid output leaves the log unmarked → retried, not skipped
        again = ingest_replay_dir(replays, out, store, run_extractor=fake_extractor_invalid)
        assert again.skipped_logs == 0
        assert again.logs_processed == 1


def test_partial_encounter_failure_keeps_ok_pulls_and_retries(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 1)
    with store:

        def partial(log: Path, out_dir: Path) -> ExtractRun:
            run = fake_extractor_ok(log, out_dir)
            # one encounter extracted, one failed
            return ExtractRun(outputs=run.outputs, failures=1)

        result = ingest_replay_dir(replays, out, store, run_extractor=partial)
        expected = IngestResult(logs_processed=1, pulls_ok=1, pulls_failed=1, skipped_logs=0)
        assert result == expected
        # the encounter failure must be durably persisted, not just counted in-memory
        assert store.counts()["failed"] >= 1
        again = ingest_replay_dir(replays, out, store, run_extractor=partial)
        assert again.skipped_logs == 0  # partial failure → retried


def _fake_run(returncode: int, stdout: str, stderr: str = ""):
    calls: list[list[str]] = []

    def fake(cmd, **kwargs):
        calls.append(cmd)
        return SimpleNamespace(returncode=returncode, stdout=stdout, stderr=stderr)

    return fake, calls


def test_run_replaydump_all_ok(tmp_path, monkeypatch):
    log = tmp_path / "pull.log"
    out_dir = tmp_path / "out"
    stdout = (
        "OK pull-00000000.e0.M09SVampFatale.json (...)\n"
        "OK pull-00000000.e1.M09SVampFatale.json (...)\n"
        "extracted 2 pulls, 0 failures\n"
    )
    fake, calls = _fake_run(0, stdout)
    monkeypatch.setattr(bmr.subprocess, "run", fake)

    result = run_replaydump(log, out_dir)

    assert result.outputs == [
        out_dir / "pull-00000000.e0.M09SVampFatale.json",
        out_dir / "pull-00000000.e1.M09SVampFatale.json",
    ]
    assert result.failures == 0


def test_run_replaydump_partial_failure(tmp_path, monkeypatch):
    log = tmp_path / "pull.log"
    out_dir = tmp_path / "out"
    stdout = "OK pull-00000000.e0.M09SVampFatale.json (...)\nextracted 1 pulls, 1 failures\n"
    fake, calls = _fake_run(1, stdout)
    monkeypatch.setattr(bmr.subprocess, "run", fake)

    result = run_replaydump(log, out_dir)

    assert result.outputs == [out_dir / "pull-00000000.e0.M09SVampFatale.json"]
    assert result.failures == 1


def test_run_replaydump_crash_raises(tmp_path, monkeypatch):
    log = tmp_path / "pull.log"
    out_dir = tmp_path / "out"
    fake, calls = _fake_run(2, "", stderr="segfault")
    monkeypatch.setattr(bmr.subprocess, "run", fake)

    with pytest.raises(RuntimeError, match="crashed"):
        run_replaydump(log, out_dir)


def test_run_replaydump_unparseable_output_raises(tmp_path, monkeypatch):
    log = tmp_path / "pull.log"
    out_dir = tmp_path / "out"
    fake, calls = _fake_run(1, "", stderr="")
    monkeypatch.setattr(bmr.subprocess, "run", fake)

    with pytest.raises(RuntimeError):
        run_replaydump(log, out_dir)


def test_run_replaydump_honors_replaydump_cmd_env(tmp_path, monkeypatch):
    log = tmp_path / "pull.log"
    out_dir = tmp_path / "out"
    fake, calls = _fake_run(0, "extracted 0 pulls, 0 failures\n")
    monkeypatch.setattr(bmr.subprocess, "run", fake)
    monkeypatch.setenv("REPLAYDUMP_CMD", "echo x")

    run_replaydump(log, out_dir)

    assert calls[0][:2] == ["echo", "x"]


def test_ingest_extractor_crash_is_isolated(tmp_path):
    replays, out, store = setup_dirs(tmp_path, 2)
    with store:
        calls = []

        def flaky(log: Path, out_dir: Path) -> ExtractRun:
            calls.append(log.name)
            if log.name == "pull0.log":
                raise RuntimeError("dotnet exploded")
            return fake_extractor_ok(log, out_dir)

        result = ingest_replay_dir(replays, out, store, run_extractor=flaky)
        assert calls == ["pull0.log", "pull1.log"]  # second log still processed
        assert result.pulls_ok == 1
        assert result.pulls_failed == 1
