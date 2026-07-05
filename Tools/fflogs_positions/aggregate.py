"""Cross-log aggregation of per-mechanic player positions. Pure functions, stdlib only.

Input: one snapshot list per log, entries shaped
    {"mechanic": str, "occurrence": int, "t": float(seconds into fight),
     "roles": {"MT": [x, z], ...}, "boss": [x, z] | None}
Output: per (mechanic, occurrence, role) statistics including a 2-means split so
mirrored strats (e.g. groups that resolve a mechanic east vs west) are reported as
two clusters instead of a meaningless midpoint.
"""

import math
import statistics


def _mean_point(points):
    n = len(points)
    return (sum(p[0] for p in points) / n, sum(p[1] for p in points) / n)


def _median_point(points):
    return (statistics.median(p[0] for p in points), statistics.median(p[1] for p in points))


def _radial_std(points, center):
    n = len(points)
    if n < 2:
        return 0.0
    var = sum((p[0] - center[0]) ** 2 + (p[1] - center[1]) ** 2 for p in points) / (n - 1)
    return math.sqrt(var)


def kmeans2(points, iters: int = 50):
    """Deterministic 2-means: seeded with the two mutually farthest points."""
    if len(points) < 2:
        return None
    best = (points[0], points[1], -1.0)
    for i, a in enumerate(points):
        for b in points[i + 1:]:
            d = (a[0] - b[0]) ** 2 + (a[1] - b[1]) ** 2
            if d > best[2]:
                best = (a, b, d)
    c1, c2 = best[0], best[1]
    assign = None
    for _ in range(iters):
        new_assign = [0 if (p[0] - c1[0]) ** 2 + (p[1] - c1[1]) ** 2 <= (p[0] - c2[0]) ** 2 + (p[1] - c2[1]) ** 2 else 1
                      for p in points]
        if new_assign == assign:
            break
        assign = new_assign
        g1 = [p for p, a in zip(points, assign) if a == 0]
        g2 = [p for p, a in zip(points, assign) if a == 1]
        if not g1 or not g2:
            return None
        c1, c2 = _mean_point(g1), _mean_point(g2)
    g1 = [p for p, a in zip(points, assign) if a == 0]
    g2 = [p for p, a in zip(points, assign) if a == 1]
    return (c1, g1), (c2, g2)


def point_stats(points, multimodal_min_sep: float = 6.0, multimodal_min_frac: float = 0.2):
    """Stats for one (mechanic, role) sample set.

    Flags `multimodal` when a 2-means split finds two well-separated clusters that
    both hold a meaningful share of the samples - in that case `clusters` carries
    the per-strat positions and the caller should NOT use the naive mean.
    """
    mean = _mean_point(points)
    med = _median_point(points)
    std = _radial_std(points, mean)
    result = {
        "n": len(points),
        "mean": [round(mean[0], 2), round(mean[1], 2)],
        "median": [round(med[0], 2), round(med[1], 2)],
        "std": round(std, 2),
        "multimodal": False,
        "clusters": None,
    }
    if len(points) >= 6:
        split = kmeans2(points)
        if split:
            (c1, g1), (c2, g2) = split
            sep = math.dist(c1, c2)
            intra = (_radial_std(g1, c1) * len(g1) + _radial_std(g2, c2) * len(g2)) / len(points)
            frac = min(len(g1), len(g2)) / len(points)
            if sep >= multimodal_min_sep and sep > 2.0 * max(intra, 0.5) and frac >= multimodal_min_frac:
                result["multimodal"] = True
                result["clusters"] = [
                    {"center": [round(c1[0], 2), round(c1[1], 2)], "n": len(g1)},
                    {"center": [round(c2[0], 2), round(c2[1], 2)], "n": len(g2)},
                ]
    return result


def aggregate(per_log_snapshots, role_slots):
    """Merge snapshot lists from many logs into per-mechanic averaged positions."""
    buckets = {}  # (mechanic, occurrence) -> {"t": [...], "roles": {slot: [points]}, "boss": [points]}
    for snapshots in per_log_snapshots:
        for s in snapshots:
            b = buckets.setdefault((s["mechanic"], s["occurrence"]),
                                   {"t": [], "roles": {r: [] for r in role_slots}, "boss": []})
            b["t"].append(s["t"])
            for role, pos in s["roles"].items():
                if pos is not None and role in b["roles"]:
                    b["roles"][role].append(tuple(pos))
            if s.get("boss"):
                b["boss"].append(tuple(s["boss"]))

    out = []
    for (mech, occ), b in sorted(buckets.items(), key=lambda kv: statistics.median(kv[1]["t"])):
        entry = {
            "mechanic": mech,
            "occurrence": occ,
            "key": f"{mech}#{occ}",
            "t_median": round(statistics.median(b["t"]), 1),
            "logs": len(b["t"]),
            "boss": None,
            "roles": {},
        }
        if b["boss"]:
            bm = _median_point(b["boss"])
            entry["boss"] = [round(bm[0], 2), round(bm[1], 2)]
        for role, pts in b["roles"].items():
            if pts:
                entry["roles"][role] = point_stats(pts)
        out.append(entry)
    return out
