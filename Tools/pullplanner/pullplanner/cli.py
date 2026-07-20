"""pullplanner CLI: ingest BMR replays, report per-state damage across pulls."""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

from pullplanner.emit.report import damage_report
from pullplanner.ingest import bmr
from pullplanner.schema import load_pull
from pullplanner.store.pulls import PullStore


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

        modules = store.modules_matching(args.module)
        if not modules:
            print(f"no pulls for module '{args.module}' in {args.data_dir}", file=sys.stderr)
            return 1
        if len(modules) > 1:
            msg = f"module '{args.module}' is ambiguous, matches: {', '.join(modules)}"
            print(msg, file=sys.stderr)
            return 1

        print(damage_report([load_pull(p) for p in store.pulls_for_module(modules[0])]))
        return 0


if __name__ == "__main__":
    sys.exit(main())
