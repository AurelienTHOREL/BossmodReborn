"""pullplanner CLI: ingest BMR replays, report per-state damage across pulls."""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

from pullplanner.emit import moveplan as moveplan_emit
from pullplanner.emit.mitplan import render_json, render_markdown
from pullplanner.emit.report import damage_report
from pullplanner.ingest import bmr, fflogs
from pullplanner.ingest.fflogs_client import FFLogsClient, FFLogsError
from pullplanner.ingest.fflogs_norm import normalize_fight
from pullplanner.mitigation.anchor import build_reference
from pullplanner.mitigation.prior import build_prior
from pullplanner.mitigation.profile import build_profile
from pullplanner.mitigation.solver import expand_comp, solve
from pullplanner.mitigation.tables import MitTables, load_tables
from pullplanner.movement.cluster import Waypoint, build_waypoints
from pullplanner.movement.segments import CANONICAL_LABELS, successful_samples
from pullplanner.schema import PullValidationError, load_pull
from pullplanner.store.pulls import PullStore, pull_key


def _make_client(data_dir: Path) -> FFLogsClient:
    cid, secret = fflogs.load_credentials()
    return FFLogsClient(cid, secret, data_dir / "fflogs-cache")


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
    # fflogs pulls carry the log party's own casts, not the user's comp — never candidates
    # for growing actions.yaml.
    own_pulls = [p for p in pulls if p["meta"]["source"] != "fflogs"]
    threshold_count = max(1, len(own_pulls) // 2)
    counts: dict[int, int] = {}
    jobs: dict[int, set[str]] = {}
    for pull in own_pulls:
        comp_jobs = {c["id"]: c["class"] for c in pull["meta"]["comp"]}
        for c in pull["casts"]:
            if c["player"] and tables.action_for_aid(c["aid"]) is None:
                counts[c["aid"]] = counts.get(c["aid"], 0) + 1
                jobs.setdefault(c["aid"], set()).add(comp_jobs.get(c["sourceId"], "?"))
    print("observed player casts missing from actions.yaml (candidates to add):")
    for aid, n in sorted(counts.items(), key=lambda kv: -kv[1]):
        if n >= threshold_count and n / len(own_pulls) <= _AUDIT_MAX_PER_PULL:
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
    own_pulls = [p for p in pulls if p["meta"]["source"] != "fflogs"]
    comp = (own_pulls or pulls)[-1]["meta"]["comp"]

    fflogs_kills = [
        p for p in pulls if p["meta"]["source"] == "fflogs" and p["meta"]["outcome"] == "kill"
    ]
    prior = None
    prior_kills = 0
    if args.prior and fflogs_kills:
        prior = build_prior(fflogs_kills, events, tables)
        prior_kills = len(fflogs_kills)

    result = solve(events, expand_comp(comp, tables), threshold=args.threshold, prior=prior)
    md = render_markdown(
        result, module, args.threshold, pulls_used=len(pulls), prior_kills=prior_kills
    )
    if args.out is not None:
        args.out.write_text(md)
    else:
        print(md)
    if args.json_out is not None:
        args.json_out.write_text(render_json(result, module, args.threshold, len(pulls)))
    return 0 if result.feasible else 2


def _run_moveplan(args: argparse.Namespace, store: PullStore) -> int:
    if not 0.0 < args.min_confidence <= 1.0:
        print(
            f"--min-confidence must be in (0, 1], got {args.min_confidence}",
            file=sys.stderr,
        )
        return 1
    module = _resolve_module(store, args.module, args.data_dir)
    if module is None:
        return 1
    pulls = [load_pull(p) for p in store.pulls_for_module(module)]

    if args.exclude_replay:
        kept = [
            p
            for p in pulls
            if not any(pattern in p["meta"]["replayPath"] for pattern in args.exclude_replay)
        ]
        if len(kept) != len(pulls):
            print(f"excluded {len(pulls) - len(kept)} pulls by --exclude-replay", file=sys.stderr)
        pulls = kept

    if args.fflogs_group is not None:
        source_pulls = [
            p
            for p in pulls
            if p["meta"]["source"] == "fflogs"
            and p["meta"].get("group") == args.fflogs_group
            and p["tracks"]
        ]
        staleness: float | None = 4.0
        if not source_pulls:
            print(
                f"no fflogs pulls with tracks for group '{args.fflogs_group}' "
                f"in '{module}' (re-ingest with --report after the tracks upgrade?)",
                file=sys.stderr,
            )
            return 1
    else:
        source_pulls = [p for p in pulls if p["meta"]["source"] != "fflogs"]
        staleness = None
        if not source_pulls:
            print(f"no own-source pulls to build a movement plan for '{module}'", file=sys.stderr)
            return 1

    if args.fflogs_group is not None:
        source_desc = f"fflogs pulls (group '{args.fflogs_group}')"
    else:
        source_desc = "own-source pulls"

    standard_pulls = [p for p in source_pulls if len(p["meta"]["comp"]) == 8]
    skipped_comp = len(source_pulls) - len(standard_pulls)
    if skipped_comp:
        print(f"skipped {skipped_comp} {source_desc} with non-standard comp", file=sys.stderr)
    if not standard_pulls:
        print(f"no {source_desc} with a standard 8-man comp for '{module}'", file=sys.stderr)
        return 1

    waypoints = build_waypoints(successful_samples(standard_pulls, max_staleness=staleness))
    emitted: list[Waypoint] = []
    dropped: list[tuple[Waypoint, str]] = []
    excluded_states = set(args.exclude_state or ())
    for wp in waypoints:
        if wp.state_id in excluded_states:
            dropped.append((wp, "excluded by --exclude-state"))
        elif wp.role not in CANONICAL_LABELS:
            dropped.append((wp, f"overflow role {wp.role} — no plan lane"))
        elif wp.confidence < args.min_confidence:
            dropped.append((wp, f"low confidence {wp.confidence:.2f}"))
        elif wp.multimodal:
            dropped.append((wp, "multimodal — author by hand"))
        else:
            emitted.append(wp)

    if not emitted:
        print(
            f"nothing confident enough to emit for '{module}' "
            f"({len(dropped)} waypoint(s) dropped, none met the bar)",
            file=sys.stderr,
        )
        return 2

    timelines = [p["timeline"] for p in standard_pulls]
    md = moveplan_emit.render_markdown(emitted, module, len(standard_pulls), dropped)
    if args.out is not None:
        args.out.write_text(md)
    else:
        print(md)
    if args.json_out is not None:
        args.json_out.write_text(
            moveplan_emit.render_json(emitted, module, len(standard_pulls), timelines)
        )
    return 0


def _run_fflogs(args: argparse.Namespace, store: PullStore) -> int:
    if not 0.0 < args.min_confidence <= 1.0:
        print(
            f"--min-confidence must be in (0, 1], got {args.min_confidence}",
            file=sys.stderr,
        )
        return 1
    module = _resolve_module(store, args.module, args.data_dir)
    if module is None:
        return 1
    pulls = [load_pull(p) for p in store.pulls_for_module(module)]
    bmr_pulls = [p for p in pulls if p["meta"]["source"] != "fflogs"]
    if not bmr_pulls:
        print(f"no pulls to build a reference for '{module}'", file=sys.stderr)
        return 1
    reference = build_reference(bmr_pulls)
    cache_dir = args.data_dir / "fflogs-cache"
    try:
        client = _make_client(args.data_dir)
        if args.report:
            fights = [
                fight
                for code in args.report
                for fight in fflogs.fetch_report_fights(client, code, args.encounter_id, cache_dir)
            ]
        else:
            fights = fflogs.fetch_top_fights(client, args.encounter_id, args.top, cache_dir)
    except FFLogsError as e:
        print(str(e), file=sys.stderr)
        return 1

    pulls_dir = args.data_dir / "pulls"
    pulls_dir.mkdir(exist_ok=True)
    ingested = skipped = 0
    for fight in fights:
        group = args.group or fight["code"]
        result = normalize_fight(fight, reference, args.min_confidence, group=group)
        if result.pull is None:
            print(
                f"skip fflogs://{fight['code']}/{fight['fight']}: {result.skipped_reason}",
                file=sys.stderr,
            )
            skipped += 1
            continue
        dst = pulls_dir / f"fflogs_{fight['code']}_{fight['fight']}.json"
        tmp = dst.with_suffix(".json.tmp")
        tmp.write_text(json.dumps(result.pull))
        try:
            pull = load_pull(tmp)
        except PullValidationError as e:
            print(f"skip fflogs://{fight['code']}/{fight['fight']}: {e}", file=sys.stderr)
            skipped += 1
            tmp.unlink()
            continue
        tmp.replace(dst)
        store.record_ok(pull_key(pull["meta"]["replayPath"], module, 0), dst, pull["meta"])
        ingested += 1
    print(f"ingested {ingested} kills, skipped {skipped}")
    return 0 if ingested else 1


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="pullplanner")
    sub = parser.add_subparsers(dest="command", required=True)

    ingest = sub.add_parser("ingest", help="extract + index new replays")
    ingest.add_argument("--replay-dir", type=Path, required=True)
    ingest.add_argument("--data-dir", type=Path, required=True)
    ingest.add_argument(
        "--force",
        action="store_true",
        help="re-extract logs the store already considers current (use after an extractor change)",
    )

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
    mitplan.add_argument(
        "--prior",
        action=argparse.BooleanOptionalAction,
        default=True,
        help="bias assignments toward what top fflogs kills actually used (default: on)",
    )

    moveplan = sub.add_parser("moveplan", help="cluster movement waypoints for a module")
    moveplan.add_argument("--data-dir", type=Path, required=True)
    moveplan.add_argument("--module", required=True)
    moveplan.add_argument("--min-confidence", type=float, default=0.5)
    moveplan.add_argument("--out", type=Path, default=None, help="markdown output (default stdout)")
    moveplan.add_argument("--json-out", type=Path, default=None)
    moveplan.add_argument(
        "--fflogs-group",
        default=None,
        help="learn from this fflogs group's tracked pulls instead of own-source pulls",
    )
    moveplan.add_argument(
        "--exclude-replay",
        action="append",
        default=None,
        metavar="SUBSTR",
        help="drop pulls whose replay path contains this substring (repeatable)",
    )
    moveplan.add_argument(
        "--exclude-state",
        action="append",
        type=int,
        default=None,
        metavar="ID",
        help="drop waypoints for this state id, e.g. a mechanic a module strategy owns "
        "(repeatable)",
    )

    ff = sub.add_parser("fflogs", help="ingest top-ranked fflogs kills for a module")
    ff.add_argument("--data-dir", type=Path, required=True)
    ff.add_argument("--module", required=True)
    ff.add_argument("--encounter-id", type=int, required=True)
    ff.add_argument("--top", type=int, default=20)
    ff.add_argument("--min-confidence", type=float, default=0.5)
    ff.add_argument(
        "--report",
        action="append",
        default=None,
        help="ingest every kill fight of this report code instead of top rankings (repeatable)",
    )
    ff.add_argument(
        "--group",
        default=None,
        help="tag ingested pulls with this group label (default: each fight's report code)",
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
                force=args.force,
            )
            print(
                f"{result.logs_processed} logs processed ({result.skipped_logs} unchanged), "
                f"{result.pulls_ok} ok, {result.pulls_failed} failed"
            )
            return 0 if result.pulls_failed == 0 else 1

        if args.command == "mitplan":
            return _run_mitplan(args, store)

        if args.command == "fflogs":
            return _run_fflogs(args, store)

        if args.command == "moveplan":
            return _run_moveplan(args, store)

        module = _resolve_module(store, args.module, args.data_dir)
        if module is None:
            return 1

        print(damage_report([load_pull(p) for p in store.pulls_for_module(module)]))
        return 0


if __name__ == "__main__":
    sys.exit(main())
