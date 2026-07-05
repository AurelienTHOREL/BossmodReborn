#!/usr/bin/env python3
"""Fetch top FFLogs kills for an encounter (default M9S) and compute average player
positions at every mechanic, for use as coordination-plan waypoints in BossModReborn.

Usage (needs a free FFLogs v2 API client - https://www.fflogs.com/api/clients):
    export FFLOGS_CLIENT_ID=... FFLOGS_CLIENT_SECRET=...
    python3 fetch_positions.py --list-encounters          # find the encounter id
    python3 fetch_positions.py --encounter-id <ID> --top 100

Outputs out/m9s_positions.json + .csv; render with `python3 visualize.py`.
All coordinates are FFXIV world coordinates: X east+, Z south+ (BossMod WPos frame).
"""

import argparse
import bisect
import csv
import json
import os
import sys
from pathlib import Path

import encounter_m9s as enc
from aggregate import aggregate
from fflogs_client import FFLogsClient, FFLogsError

ROLE_SLOTS = ["MT", "OT", "H1", "H2", "M1", "M2", "R1", "R2"]

TANKS = {"paladin", "warrior", "darkknight", "gunbreaker"}
HEALERS = {"whitemage", "scholar", "astrologian", "sage"}
MELEE = {"monk", "dragoon", "ninja", "samurai", "reaper", "viper"}
PRANGED = {"bard", "machinist", "dancer"}
CASTER = {"blackmage", "summoner", "redmage", "pictomancer", "bluemage"}


# ---------------- API queries ----------------

def list_encounters(client, name_filter=""):
    data = client.graphql("{ worldData { zones { id name frozen expansion { name } encounters { id name } } } }")
    rows = []
    for zone in data["worldData"]["zones"] or []:
        for e in zone.get("encounters") or []:
            if name_filter and name_filter.lower() not in e["name"].lower():
                continue
            rows.append((e["id"], e["name"], zone["name"], zone["expansion"]["name"]))
    return rows


def find_encounter_id(client, hint):
    rows = list_encounters(client, hint)
    if not rows:
        raise FFLogsError(f"no encounter matching '{hint}' found; run with --list-encounters to browse")
    # newest content has the highest encounter id
    rows.sort(key=lambda r: r[0], reverse=True)
    eid, name, zone, exp = rows[0]
    print(f"encounter auto-selected: [{eid}] {name} ({zone}, {exp})")
    if len(rows) > 1:
        print(f"  ({len(rows) - 1} other matches - pass --encounter-id explicitly if this is wrong)")
    return eid


def get_top_rankings(client, encounter_id, metric, top, region=None, partition=None):
    """Top ranked kills => list of {code, fight, duration}."""
    rankings = []
    page = 1
    while len(rankings) < top and page <= 25:
        args = [f"page: {page}", f"metric: {metric}"]
        if region:
            args.append(f'serverRegion: "{region}"')
        if partition is not None:
            args.append(f"partition: {partition}")
        q = f"{{ worldData {{ encounter(id: {encounter_id}) {{ fightRankings({', '.join(args)}) }} }} }}"
        blob = client.graphql(q)["worldData"]["encounter"]["fightRankings"]
        if isinstance(blob, str):
            blob = json.loads(blob)
        for r in blob.get("rankings", []):
            rankings.append({
                "code": r["report"]["code"],
                "fight": r["report"]["fightID"],
                "duration": r.get("duration"),
            })
        if not blob.get("hasMorePages"):
            break
        page += 1
    # a report can appear multiple times (same static re-ranked); keep unique (code, fight)
    seen, unique = set(), []
    for r in rankings:
        k = (r["code"], r["fight"])
        if k not in seen:
            seen.add(k)
            unique.append(r)
    return unique[:top]


EVENT_PAGE_QUERY = """
query($code: String!, $fid: Int!, $start: Float!, $end: Float!, $dataType: EventDataType!, $hostility: HostilityType) {
  reportData { report(code: $code) {
    events(fightIDs: [$fid], startTime: $start, endTime: $end, dataType: $dataType,
           hostilityType: $hostility, includeResources: true, limit: 10000) {
      data nextPageTimestamp
    }
  } }
}
"""


def fetch_events(client, code, fid, start, end, data_type, hostility=None):
    events = []
    cursor = start
    while cursor is not None and cursor < end:
        data = client.graphql(EVENT_PAGE_QUERY, {
            "code": code, "fid": fid, "start": cursor, "end": end,
            "dataType": data_type, "hostility": hostility,
        })
        page = data["reportData"]["report"]["events"]
        events.extend(page["data"] or [])
        cursor = page["nextPageTimestamp"]
    return events


def fetch_fight(client, code, fid):
    """Everything needed from one report fight; shaped for the JSON disk cache."""
    meta = client.graphql("""
        query($code: String!, $fid: Int!) {
          reportData { report(code: $code) {
            fights(fightIDs: [$fid]) { id startTime endTime kill friendlyPlayers }
            masterData { actors(type: "Player") { id name server subType icon } }
          } }
        }""", {"code": code, "fid": fid})["reportData"]["report"]
    fight = meta["fights"][0]
    start, end = fight["startTime"], fight["endTime"]
    return {
        "code": code,
        "fight": fid,
        "start": start,
        "end": end,
        "kill": fight["kill"],
        "friendly_players": fight.get("friendlyPlayers") or [],
        "actors": meta["masterData"]["actors"],
        # enemy casts: mechanic timeline + boss position (sourceResources)
        "casts": fetch_events(client, code, fid, start, end, "Casts", "Enemies"),
        # player positions: source resources on outgoing damage/heals, target resources on incoming damage
        "damage_done": fetch_events(client, code, fid, start, end, "DamageDone"),
        "healing": fetch_events(client, code, fid, start, end, "Healing"),
        "damage_taken": fetch_events(client, code, fid, start, end, "DamageTaken"),
    }


# ---------------- per-fight processing ----------------

def _norm_job(actor):
    job = (actor.get("subType") or actor.get("icon") or "")
    return "".join(c for c in job if c.isalpha()).lower()


def _resource_pos(res):
    """FFLogs resources carry x/y as game coords * 100; y maps to world Z."""
    if not res:
        return None
    x, y = res.get("x"), res.get("y")
    if x is None or y is None or (x == 0 and y == 0):
        return None
    return (x / 100.0, y / 100.0)


def build_player_samples(fight):
    """player actor id -> time-sorted [(t_ms, x, z)] from every event carrying resources."""
    players = {a["id"] for a in fight["actors"]}
    if fight["friendly_players"]:
        players &= set(fight["friendly_players"])
    samples = {p: [] for p in players}
    for ev in fight["damage_done"] + fight["healing"]:
        pid = ev.get("sourceID")
        if pid in samples:
            pos = _resource_pos(ev.get("sourceResources"))
            if pos:
                samples[pid].append((ev["timestamp"], pos[0], pos[1]))
    for ev in fight["damage_taken"]:
        pid = ev.get("targetID")
        if pid in samples:
            pos = _resource_pos(ev.get("targetResources"))
            if pos:
                samples[pid].append((ev["timestamp"], pos[0], pos[1]))
    for s in samples.values():
        s.sort()
    return samples


def sample_position(samples, t, tolerance_ms):
    """Position of one player at time t: interpolate between bracketing samples when
    both are close, else nearest sample within tolerance, else None (e.g. dead)."""
    if not samples:
        return None
    times = [s[0] for s in samples]
    i = bisect.bisect_left(times, t)
    before = samples[i - 1] if i > 0 else None
    after = samples[i] if i < len(samples) else None
    if before and after and after[0] - before[0] <= 2 * tolerance_ms and after[0] > before[0]:
        f = (t - before[0]) / (after[0] - before[0])
        return (before[1] + f * (after[1] - before[1]), before[2] + f * (after[2] - before[2]))
    nearest = min((s for s in (before, after) if s), key=lambda s: abs(s[0] - t), default=None)
    if nearest and abs(nearest[0] - t) <= tolerance_ms:
        return (nearest[1], nearest[2])
    return None


def assign_roles(fight, player_samples, pair_order="id"):
    """Map the 8 combatants onto MT/OT/H1/H2/M1/M2/R1/R2 slots.

    Within tank/healer/melee pairs the ordering is heuristic: "id" = FFLogs actor id
    (stable per report, arbitrary across reports), "angle" = mean angle around the
    arena center over the whole fight (tends to pick the same side consistently
    within one strat). Cross-log slot identity is inherently fuzzy - see README.
    """
    import math
    actors = {a["id"]: a for a in fight["actors"]}
    ids = [p for p in player_samples if p in actors and player_samples[p]]

    def sort_key(pid):
        if pair_order == "angle":
            pts = player_samples[pid]
            mx = sum(p[1] for p in pts) / len(pts) - enc.ARENA_CENTER[0]
            mz = sum(p[2] for p in pts) / len(pts) - enc.ARENA_CENTER[1]
            return math.atan2(mx, -mz)  # clockwise from north
        return pid

    tanks = sorted((p for p in ids if _norm_job(actors[p]) in TANKS), key=sort_key)
    healers = sorted((p for p in ids if _norm_job(actors[p]) in HEALERS), key=sort_key)
    melee = sorted((p for p in ids if _norm_job(actors[p]) in MELEE), key=sort_key)
    pranged = sorted((p for p in ids if _norm_job(actors[p]) in PRANGED), key=sort_key)
    caster = sorted((p for p in ids if _norm_job(actors[p]) in CASTER), key=sort_key)

    roles = {}
    for slot, pid in zip(("MT", "OT"), tanks):
        roles[slot] = pid
    for slot, pid in zip(("H1", "H2"), healers):
        roles[slot] = pid
    dps = melee + pranged + caster  # standard comp fills M1 M2 R1 R2; odd comps fill in order
    for slot, pid in zip(("M1", "M2", "R1", "R2"), dps):
        roles[slot] = pid
    return roles


def compute_anchor_times(fight):
    """[(anchor_key, occurrence, t_ms)] for every anchor occurrence in this fight."""
    by_type = {"cast": [], "begincast": [], "damage": []}
    for ev in fight["casts"]:
        if ev.get("type") in ("cast", "begincast"):
            by_type[ev["type"]].append(ev)
    for ev in fight["damage_taken"]:
        if ev.get("type") in ("damage", "calculateddamage"):
            by_type["damage"].append(ev)

    out = []
    for anchor in enc.ANCHORS:
        ids = set(anchor.ids)
        times = sorted(ev["timestamp"] for ev in by_type[anchor.at] if ev.get("abilityGameID") in ids)
        occurrence = 0
        group_start = None
        for t in times:
            if group_start is None or t - group_start > anchor.group_ms:
                occurrence += 1
                group_start = t
                out.append((anchor.key, occurrence, t))
    return out


def boss_position_at(fight, t, tolerance_ms=8000):
    """Boss position near time t, from sourceResources on enemy cast events."""
    best = None
    for ev in fight["casts"]:
        pos = _resource_pos(ev.get("sourceResources"))
        if pos and abs(ev["timestamp"] - t) <= tolerance_ms:
            if best is None or abs(ev["timestamp"] - t) < abs(best[0] - t):
                best = (ev["timestamp"], pos)
    return best[1] if best else None


def snapshot_fight(fight, tolerance_ms, pair_order):
    """One log => list of per-mechanic-occurrence snapshots of all 8 role positions."""
    player_samples = build_player_samples(fight)
    roles = assign_roles(fight, player_samples, pair_order)
    if len(roles) < 8:
        print(f"  warning: {fight['code']}#{fight['fight']}: only mapped {len(roles)}/8 role slots, skipping")
        return []
    snapshots = []
    for key, occurrence, t in compute_anchor_times(fight):
        snapshots.append({
            "mechanic": key,
            "occurrence": occurrence,
            "t": (t - fight["start"]) / 1000.0,
            "roles": {slot: sample_position(player_samples[pid], t, tolerance_ms)
                      for slot, pid in roles.items()},
            "boss": boss_position_at(fight, t),
        })
    return snapshots


# ---------------- output ----------------

def write_outputs(mechanics, out_dir: Path, meta: dict):
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "m9s_positions.json").write_text(json.dumps({"meta": meta, "mechanics": mechanics}, indent=1))

    with open(out_dir / "m9s_positions.csv", "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(["mechanic", "occurrence", "t_median_s", "role", "logs", "mean_x", "mean_z",
                    "median_x", "median_z", "offset_x", "offset_z", "std", "multimodal",
                    "c1_x", "c1_z", "c1_n", "c2_x", "c2_z", "c2_n"])
        cx, cz = enc.ARENA_CENTER
        for m in mechanics:
            for role in ROLE_SLOTS:
                st = m["roles"].get(role)
                if not st:
                    continue
                row = [m["mechanic"], m["occurrence"], m["t_median"], role, st["n"],
                       st["mean"][0], st["mean"][1], st["median"][0], st["median"][1],
                       round(st["median"][0] - cx, 2), round(st["median"][1] - cz, 2),
                       st["std"], int(st["multimodal"])]
                if st["clusters"]:
                    for c in st["clusters"]:
                        row += [c["center"][0], c["center"][1], c["n"]]
                else:
                    row += ["", "", "", "", "", ""]
                w.writerow(row)
    print(f"wrote {out_dir / 'm9s_positions.json'} and .csv")


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--client-id", default=os.environ.get("FFLOGS_CLIENT_ID", ""))
    ap.add_argument("--client-secret", default=os.environ.get("FFLOGS_CLIENT_SECRET", ""))
    ap.add_argument("--list-encounters", action="store_true", help="list encounters (with --search filter) and exit")
    ap.add_argument("--search", default=enc.ENCOUNTER_NAME_HINT, help="encounter name substring for discovery")
    ap.add_argument("--encounter-id", type=int, help="FFLogs encounter id (skips name discovery)")
    ap.add_argument("--top", type=int, default=100, help="number of top ranked kills to pull (default 100)")
    ap.add_argument("--metric", default="speed", choices=["speed", "execution", "score"], help="ranking metric")
    ap.add_argument("--region", help="restrict rankings to a server region (NA/EU/JP/OC/CN/KR)")
    ap.add_argument("--partition", type=int, help="FFLogs partition id (defaults to current)")
    ap.add_argument("--tolerance", type=float, default=2.0, help="max seconds between a mechanic and a position sample")
    ap.add_argument("--pair-order", default="id", choices=["id", "angle"],
                    help="how to order tank/healer/melee pairs into slots (see README)")
    ap.add_argument("--cache-dir", default="cache")
    ap.add_argument("--out-dir", default="out")
    ap.add_argument("-v", "--verbose", action="store_true")
    args = ap.parse_args()

    client = FFLogsClient(args.client_id, args.client_secret, Path(args.cache_dir), args.verbose)

    if args.list_encounters:
        for eid, name, zone, exp in list_encounters(client, args.search):
            print(f"[{eid:5d}] {name}  ({zone} - {exp})")
        return 0

    encounter_id = args.encounter_id or find_encounter_id(client, args.search)

    print(f"fetching top {args.top} rankings (metric={args.metric})...")
    rankings = get_top_rankings(client, encounter_id, args.metric, args.top, args.region, args.partition)
    print(f"got {len(rankings)} ranked kills")

    per_log_snapshots = []
    for i, r in enumerate(rankings, 1):
        key = f"fight_{r['code']}_{r['fight']}"
        print(f"[{i}/{len(rankings)}] {r['code']} fight {r['fight']}")
        try:
            client.wait_for_points()
            fight = client.cached(key, lambda: fetch_fight(client, r["code"], r["fight"]))
            snapshots = snapshot_fight(fight, args.tolerance * 1000.0, args.pair_order)
            if snapshots:
                per_log_snapshots.append(snapshots)
        except FFLogsError as e:
            print(f"  skipping: {e}")

    if not per_log_snapshots:
        print("no usable logs processed", file=sys.stderr)
        return 1

    print(f"aggregating {len(per_log_snapshots)} logs...")
    mechanics = aggregate(per_log_snapshots, ROLE_SLOTS)
    write_outputs(mechanics, Path(args.out_dir), {
        "encounter_id": encounter_id,
        "metric": args.metric,
        "logs_used": len(per_log_snapshots),
        "pair_order": args.pair_order,
        "arena_center": list(enc.ARENA_CENTER),
        "coordinate_frame": "FFXIV world coordinates (x east+, z south+); offset_x/z in CSV are relative to arena center",
    })

    flagged = sum(1 for m in mechanics for st in m["roles"].values() if st["multimodal"])
    print(f"done: {len(mechanics)} mechanic occurrences; {flagged} role/mechanic cells flagged multimodal "
          f"(mirrored strats - check clusters before using the mean)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
