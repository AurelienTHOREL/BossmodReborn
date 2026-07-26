"""Walk a BMR replay directory, run ReplayDump extract, and index the results."""

from __future__ import annotations

import os
import subprocess
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path

from pullplanner.schema import PullValidationError, load_pull
from pullplanner.store.pulls import PullStore, pull_key

_REPO_ROOT = Path(__file__).parents[4]


@dataclass(frozen=True)
class ExtractRun:
    outputs: list[Path]
    failures: int


@dataclass(frozen=True)
class IngestResult:
    logs_processed: int = 0
    pulls_ok: int = 0
    pulls_failed: int = 0
    skipped_logs: int = 0


def run_replaydump(log: Path, out_dir: Path) -> ExtractRun:
    """Default extractor runner; override the command with REPLAYDUMP_CMD.

    Outputs are parsed from stdout 'OK <filename>' lines — never globbed, which would
    pick up stale files from previous runs or same-stem logs.
    """
    replaydump_path = _REPO_ROOT / "Tools" / "ReplayDump"
    cmd_prefix = os.environ.get("REPLAYDUMP_CMD", "").split() or [
        "dotnet",
        "run",
        "--project",
        str(replaydump_path),
        "-c",
        "Release",
        "--",
    ]
    proc = subprocess.run(
        [*cmd_prefix, "extract", str(log), "-o", str(out_dir)],
        capture_output=True,
        text=True,
        timeout=600,
        check=False,
    )
    if proc.returncode not in (0, 1):
        err_detail = proc.stderr.strip()[-500:]
        raise RuntimeError(
            f"ReplayDump crashed for {log.name} (exit {proc.returncode}): {err_detail}"
        )

    outputs = [
        out_dir / line.split()[1] for line in proc.stdout.splitlines() if line.startswith("OK ")
    ]
    failures = 0
    for line in proc.stdout.splitlines():
        if line.startswith("extracted "):
            failures = int(line.split()[-2])
    if proc.returncode == 1 and not outputs and failures == 0:
        err_detail = proc.stderr.strip()[-500:]
        raise RuntimeError(
            f"ReplayDump failed for {log.name} with unparseable output: {err_detail}"
        )
    return ExtractRun(outputs=outputs, failures=failures)


def ingest_replay_dir(
    replay_dir: Path,
    out_dir: Path,
    store: PullStore,
    run_extractor: Callable[[Path, Path], ExtractRun] | None = None,
    force: bool = False,
) -> IngestResult:
    """Extract and index every new/changed .log under replay_dir; one bad log never stops the batch.

    A log is marked processed only when its run was fully clean — crashes, failed encounters,
    and invalid outputs leave it unmarked so the next run retries it (spec: retry failures).

    force re-extracts logs the store already considers current. Changing the extractor doesn't
    touch log mtimes, so without it the only way to pick up a new schema is deleting the db —
    which also drops fflogs pulls, whose json files ingest never re-indexes.
    """
    extract = run_extractor or run_replaydump
    logs_processed = pulls_ok = pulls_failed = skipped = 0

    for log in sorted(replay_dir.rglob("*.log")):
        if not force and not store.log_needs_processing(log):
            skipped += 1
            continue

        logs_processed += 1
        try:
            run = extract(log, out_dir)
        except (RuntimeError, subprocess.TimeoutExpired) as e:
            store.record_failed(pull_key(str(log), None, -1), str(log), str(e))
            pulls_failed += 1
            continue  # not marked processed → retried next run

        clean = run.failures == 0
        for json_path in run.outputs:
            try:
                pull = load_pull(json_path)
            except PullValidationError as e:
                invalid_key = f"<invalid:{json_path.name}>"
                store.record_failed(pull_key(str(log), invalid_key, -1), str(log), str(e))
                pulls_failed += 1
                clean = False
                continue

            m = pull["meta"]
            pk = pull_key(m["replayPath"], m.get("moduleType"), m["encounterIndex"])
            store.record_ok(pk, json_path, m)
            pulls_ok += 1

        if run.failures > 0:
            store.record_failed(
                pull_key(str(log), "<encounter-failures>", -1),
                str(log),
                f"{run.failures} encounter(s) failed extraction; see ReplayDump stderr",
            )
        pulls_failed += run.failures
        if clean:
            store.clear_failures_for_log(str(log))
            store.mark_log_processed(log)

    return IngestResult(logs_processed, pulls_ok, pulls_failed, skipped)
