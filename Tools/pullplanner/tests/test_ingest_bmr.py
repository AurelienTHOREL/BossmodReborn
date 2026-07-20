import json
from pathlib import Path

from pullplanner.ingest.bmr import ExtractRun, IngestResult, ingest_replay_dir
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
