"""pullplanner CLI: ingest BMR replays, report per-state damage across pulls."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

from pullplanner.emit.mitplan import render_json, render_markdown
from pullplanner.emit.report import damage_report
from pullplanner.ingest import bmr
from pullplanner.mitigation.profile import build_profile
from pullplanner.mitigation.solver import expand_comp, solve
from pullplanner.mitigation.tables import MitTables, load_tables
from pullplanner.schema import load_pull
from pullplanner.store.pulls import PullStore


def _resolve_module(store: PullStore, substring: str, data_dir: Path) -> str | None:
    modules = store.modules_matching(substring)
    if not modules:
        print(f"no pulls for module '{substring}' in {data_dir}", file=sys.stderr)
        return None
    if len(modules) > 1:
        print(f"module '{substring}' is ambiguous, matches: {', '.join(modules)}", file=sys.stderr)
        return None
    return modules[0]


_AUDIT_MAX_PER_PULL = 5  # cooldowns fire ~1-10x/pull; GCDs fire dozens-hundreds x/pull


def _run_audit(pulls: list[dict], tables: MitTables) -> int:
    threshold_count = max(1, len(pulls) // 2)
    counts: dict[int, int] = {}
    jobs: dict[int, set[str]] = {}
    for pull in pulls:
        comp_jobs = {c["id"]: c["class"] for c in pull["meta"]["comp"]}
        for c in pull["casts"]:
            if c["player"] and tables.action_for_aid(c["aid"]) is None:
                counts[c["aid"]] = counts.get(c["aid"], 0) + 1
                jobs.setdefault(c["aid"], set()).add(comp_jobs.get(c["sourceId"], "?"))
    print("observed player casts missing from actions.yaml (candidates to add):")
    for aid, n in sorted(counts.items(), key=lambda kv: -kv[1]):
        if n >= threshold_count and n / len(pulls) <= _AUDIT_MAX_PER_PULL:
            print(f"  aid {aid}: {n} casts by {', '.join(sorted(jobs[aid]))}")
    return 0


def _run_mitplan(args: argparse.Namespace, store: PullStore) -> int:
    if not 0.0 < args.threshold <= 1.0:
        print(
            f"--threshold must be in (0, 1], got {args.threshold}",
            file=sys.stderr,
        )
        return 1
    module = _resolve_module(store, args.module, args.data_dir)
    if module is None:
        return 1
    pulls = [load_pull(p) for p in store.pulls_for_module(module)]
    tables = load_tables()

    if args.audit:
        return _run_audit(pulls, tables)

    events = build_profile(pulls, tables)
    comp = pulls[-1]["meta"]["comp"]
    result = solve(events, expand_comp(comp, tables), threshold=args.threshold)
    md = render_markdown(result, module, args.threshold, pulls_used=len(pulls))
    if args.out is not None:
        args.out.write_text(md)
    else:
        print(md)
    if args.json_out is not None:
        args.json_out.write_text(render_json(result, module, args.threshold, len(pulls)))
    return 0 if result.feasible else 2


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="pullplanner")
    sub = parser.add_subparsers(dest="command", required=True)

    ingest = sub.add_parser("ingest", help="extract + index new replays")
    ingest.add_argument("--replay-dir", type=Path, required=True)
    ingest.add_argument("--data-dir", type=Path, required=True)

    report = sub.add_parser("report", help="per-state damage report for a module")
    report.add_argument("--data-dir", type=Path, required=True)
    report.add_argument(
        "--module",
        required=True,
        help="module type name substring, e.g. M09SVampFatale",
    )

    mitplan = sub.add_parser("mitplan", help="solve cooldown assignments for a module's hits")
    mitplan.add_argument("--data-dir", type=Path, required=True)
    mitplan.add_argument("--module", required=True)
    mitplan.add_argument("--threshold", type=float, default=0.8)
    mitplan.add_argument("--out", type=Path, default=None, help="markdown output (default stdout)")
    mitplan.add_argument("--json-out", type=Path, default=None)
    mitplan.add_argument(
        "--audit",
        action="store_true",
        help="list observed player casts missing from actions.yaml, then exit",
    )

    args = parser.parse_args(argv)
    args.data_dir.mkdir(parents=True, exist_ok=True)

    with PullStore(args.data_dir / "pulls.duckdb") as store:
        if args.command == "ingest":
            pulls_dir = args.data_dir / "pulls"
            pulls_dir.mkdir(exist_ok=True)
            result = bmr.ingest_replay_dir(
                args.replay_dir,
                pulls_dir,
                store,
                run_extractor=bmr.run_replaydump,
            )
            print(
                f"{result.logs_processed} logs processed ({result.skipped_logs} unchanged), "
                f"{result.pulls_ok} ok, {result.pulls_failed} failed"
            )
            return 0 if result.pulls_failed == 0 else 1

        if args.command == "mitplan":
            return _run_mitplan(args, store)

        module = _resolve_module(store, args.module, args.data_dir)
        if module is None:
            return 1

        print(damage_report([load_pull(p) for p in store.pulls_for_module(module)]))
        return 0


if __name__ == "__main__":
    sys.exit(main())
