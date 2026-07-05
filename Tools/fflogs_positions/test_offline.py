#!/usr/bin/env python3
"""Offline self-test: exercises the fight-processing and aggregation pipeline on
synthetic FFLogs-shaped data, no API access needed. Run: python3 test_offline.py"""

import json
import random
from pathlib import Path

import encounter_m9s as enc
import fetch_positions as fp
from aggregate import aggregate, point_stats


def make_fake_fight(seed, mirror=False):
    """A synthetic fight: 8 players, one KillerVoice cast and one VampStomp helper cast,
    players emit damage samples around known spots."""
    rng = random.Random(seed)
    jobs = ["Warrior", "DarkKnight", "Scholar", "Sage", "Ninja", "Viper", "Bard", "Pictomancer"]
    actors = [{"id": i + 1, "name": f"P{i + 1}", "server": "Test", "subType": j, "icon": j}
              for i, j in enumerate(jobs)]
    start, end = 10_000, 100_000

    # KillerVoice: begincast t=20s, cast (resolve) t=25s; VampStomp helper cast resolves t=40s
    casts = [
        {"timestamp": 20_000, "type": "begincast", "sourceID": 100, "abilityGameID": 45956,
         "sourceResources": {"x": 10_000, "y": 10_000}},
        {"timestamp": 25_000, "type": "cast", "sourceID": 100, "abilityGameID": 45956,
         "sourceResources": {"x": 10_000, "y": 10_000}},
        {"timestamp": 40_000, "type": "cast", "sourceID": 101, "abilityGameID": 45940,
         "sourceResources": {"x": 10_000, "y": 9_000}},
    ]

    # per-player intended spot at each mechanic: clock spots around center
    spots_kv = {i + 1: (100 + 5 * (i - 3.5), 95 + (i % 2) * 10) for i in range(8)}
    sx = -1.0 if mirror else 1.0
    spots_vs = {i + 1: (100 + sx * (8 + i), 100 + (i - 3.5) * 2) for i in range(8)}

    damage_done = []
    for pid in range(1, 9):
        for t, spots in ((25_000, spots_kv), (40_000, spots_vs)):
            x, z = spots[pid]
            for dt in (-800, -100, 300, 900):
                damage_done.append({
                    "timestamp": t + dt, "type": "damage", "sourceID": pid, "targetID": 100,
                    "sourceResources": {"x": int((x + rng.uniform(-0.3, 0.3)) * 100),
                                        "y": int((z + rng.uniform(-0.3, 0.3)) * 100)},
                })
    return {
        "code": f"FAKE{seed}", "fight": 1, "start": start, "end": end, "kill": True,
        "friendly_players": list(range(1, 9)), "actors": actors,
        "casts": casts, "damage_done": damage_done, "healing": [], "damage_taken": [],
    }


def approx(a, b, tol=0.6):
    return abs(a - b) <= tol


def main():
    failures = []

    def check(cond, msg):
        (print(f"  ok: {msg}") if cond else failures.append(msg) or print(f"  FAIL: {msg}"))

    print("anchor extraction:")
    fight = make_fake_fight(1)
    anchors = fp.compute_anchor_times(fight)
    check(("KillerVoice", 1, 25_000) in anchors, "KillerVoice anchored at cast end")
    check(("VampStomp", 1, 40_000) in anchors, "VampStomp helper cast anchored")
    check(len(anchors) == 2, f"exactly 2 anchors found (got {len(anchors)})")

    print("role assignment:")
    samples = fp.build_player_samples(fight)
    roles = fp.assign_roles(fight, samples, "id")
    check(roles["MT"] == 1 and roles["OT"] == 2, "tanks -> MT/OT")
    check(roles["H1"] == 3 and roles["H2"] == 4, "healers -> H1/H2")
    check(roles["M1"] == 5 and roles["M2"] == 6 and roles["R1"] == 7 and roles["R2"] == 8, "dps slots")

    print("position sampling:")
    pos = fp.sample_position(samples[1], 25_000, 2000)
    check(pos is not None and approx(pos[0], 82.5) and approx(pos[1], 95.0), f"MT at KillerVoice ~ (82.5, 95) got {pos}")
    check(fp.sample_position(samples[1], 70_000, 2000) is None, "no sample far from any event -> None")
    boss = fp.boss_position_at(fight, 25_000)
    check(boss == (100.0, 100.0), f"boss position from cast resources (got {boss})")

    print("snapshot + aggregation over 40 fake logs (half mirrored on VampStomp):")
    per_log = [fp.snapshot_fight(make_fake_fight(s, mirror=s % 2 == 0), 2000, "id") for s in range(40)]
    mechs = {m["key"]: m for m in aggregate(per_log, fp.ROLE_SLOTS)}
    kv = mechs["KillerVoice#1"]
    check(kv["logs"] == 40, "all logs contribute to KillerVoice#1")
    mt = kv["roles"]["MT"]
    check(approx(mt["median"][0], 82.5) and approx(mt["median"][1], 95.0), f"MT median ~ (82.5, 95) got {mt['median']}")
    check(not mt["multimodal"] and mt["std"] < 1.0, "consistent spot -> unimodal, tight std")
    vs_mt = mechs["VampStomp#1"]["roles"]["MT"]
    check(vs_mt["multimodal"], "mirrored strat detected as multimodal")
    centers = sorted(c["center"][0] for c in vs_mt["clusters"])
    check(approx(centers[0], 92.0) and approx(centers[1], 108.0), f"cluster centers ~ 92/108 got {centers}")

    print("point_stats basics:")
    st = point_stats([(100.0, 100.0)] * 10)
    check(st["std"] == 0 and not st["multimodal"], "degenerate identical points")

    print("output writers:")
    out_dir = Path("out_test")
    fp.write_outputs(list(mechs.values()), out_dir, {"logs_used": 40, "encounter_id": 0, "metric": "test",
                                                     "pair_order": "id", "arena_center": list(enc.ARENA_CENTER),
                                                     "coordinate_frame": "test"})
    data = json.loads((out_dir / "m9s_positions.json").read_text())
    check(len(data["mechanics"]) == 2, "json round-trips")
    csv_lines = (out_dir / "m9s_positions.csv").read_text().strip().splitlines()
    check(len(csv_lines) == 1 + 16, f"csv has 16 data rows (got {len(csv_lines) - 1})")

    import visualize
    import sys
    sys.argv = ["visualize.py", str(out_dir / "m9s_positions.json")]
    visualize.main()
    check((out_dir / "m9s_positions.html").exists(), "html visualization written")

    print()
    if failures:
        print(f"{len(failures)} FAILURES")
        return 1
    print("all checks passed")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
