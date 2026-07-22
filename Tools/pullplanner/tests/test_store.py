import json
from pathlib import Path

from pullplanner.store.pulls import PullStore, pull_key

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def make_store(tmp_path: Path) -> PullStore:
    return PullStore(tmp_path / "pulls.duckdb")


def meta() -> dict:
    return json.loads(FIXTURE.read_text())["meta"]


def test_pull_key_is_encounter_unique():
    assert pull_key("/r/a.log", "Foo.Bar", 0) == "/r/a.log|Foo.Bar|e0"
    assert pull_key("/r/a.log", None, 3) == "/r/a.log|<none>|e3"
    # two pulls of the SAME fight in the same log must not collide
    assert pull_key("/r/a.log", "Foo.Bar", 0) != pull_key("/r/a.log", "Foo.Bar", 1)


def test_record_ok_and_query_by_exact_module(tmp_path):
    with make_store(tmp_path) as store:
        module = meta()["moduleType"]
        store.record_ok(pull_key("/r/a.log", module, 0), FIXTURE, meta())
        assert store.modules_matching("M09S") == [module]
        assert store.pulls_for_module(module) == [FIXTURE]
        assert store.pulls_for_module("M09SVampFatale") == []  # exact match only, not substring
        assert store.counts() == {"ok": 1, "failed": 0}


def test_same_fight_multiple_encounters_both_kept(tmp_path):
    with make_store(tmp_path) as store:
        module = meta()["moduleType"]
        store.record_ok(pull_key("/r/a.log", module, 0), FIXTURE, meta())
        store.record_ok(pull_key("/r/a.log", module, 1), FIXTURE, meta())
        assert store.counts() == {"ok": 2, "failed": 0}


def test_record_ok_is_idempotent(tmp_path):
    with make_store(tmp_path) as store:
        key = pull_key("/r/a.log", meta()["moduleType"], 0)
        store.record_ok(key, FIXTURE, meta())
        store.record_ok(key, FIXTURE, meta())
        assert store.counts() == {"ok": 1, "failed": 0}


def test_record_failed_then_ok_upgrades(tmp_path):
    with make_store(tmp_path) as store:
        key = pull_key("/r/a.log", None, 0)
        store.record_failed(key, "/r/a.log", "parse exploded")
        assert store.counts() == {"ok": 0, "failed": 1}
        store.record_ok(key, FIXTURE, meta())
        assert store.counts() == {"ok": 1, "failed": 0}


def test_clear_failures_for_log_removes_only_that_logs_failed_rows(tmp_path):
    with make_store(tmp_path) as store:
        module = meta()["moduleType"]
        store.record_ok(pull_key("/r/a.log", module, 0), FIXTURE, meta())
        store.record_failed(pull_key("/r/a.log", "<encounter-failures>", -1), "/r/a.log", "boom")
        store.record_failed(pull_key("/r/b.log", "<encounter-failures>", -1), "/r/b.log", "boom")
        store.clear_failures_for_log("/r/a.log")
        assert store.counts() == {"ok": 1, "failed": 1}


def test_log_processing_tracks_mtime(tmp_path):
    log = tmp_path / "a.log"
    log.write_text("x")
    with make_store(tmp_path) as store:
        assert store.log_needs_processing(log)
        store.mark_log_processed(log)
        assert not store.log_needs_processing(log)
        log.write_text("xy")  # mtime/content changed
        import os

        os.utime(log, (log.stat().st_atime, log.stat().st_mtime + 5))
        assert store.log_needs_processing(log)
