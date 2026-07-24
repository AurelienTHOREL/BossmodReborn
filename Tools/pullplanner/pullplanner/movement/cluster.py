"""DBSCAN clustering and reference-frame election, turning positioning samples into waypoints."""

from __future__ import annotations

import math
from dataclasses import dataclass

from pullplanner.movement.frames import Frame, candidate_frames, offsets
from pullplanner.movement.segments import Sample

_FRAME_KIND_PRIORITY: dict[str, int] = {
    "Waymark": 0,
    "ArenaCenter": 1,
    "BossFixed": 2,
    "Absolute": 3,
}


def dbscan(points: list[tuple[float, float]], eps: float = 2.5, min_pts: int = 2) -> list[int]:
    """Cluster 2D points; label per point, `-1` for noise. Deterministic (input order)."""
    n = len(points)
    labels: list[int | None] = [None] * n

    def neighbors(i: int) -> list[int]:
        xi, zi = points[i]
        return [
            j for j in range(n) if (points[j][0] - xi) ** 2 + (points[j][1] - zi) ** 2 <= eps * eps
        ]

    cluster = -1
    for i in range(n):
        if labels[i] is not None:
            continue
        nb = neighbors(i)
        if len(nb) < min_pts:
            labels[i] = -1
            continue
        cluster += 1
        labels[i] = cluster
        queue = [j for j in nb if j != i]
        while queue:
            j = queue.pop()
            if labels[j] == -1:
                labels[j] = cluster
            if labels[j] is not None:
                continue
            labels[j] = cluster
            nb_j = neighbors(j)
            if len(nb_j) >= min_pts:
                queue.extend(nb_j)
    return [-1 if label is None else label for label in labels]


@dataclass(frozen=True)
class Waypoint:
    state_id: int
    role: str
    ref: str
    ref_param: int
    offset: tuple[float, float]
    radius: float
    confidence: float
    multimodal: bool
    samples: int


def _cluster_sizes(labels: list[int]) -> dict[int, int]:
    sizes: dict[int, int] = {}
    for label in labels:
        if label != -1:
            sizes[label] = sizes.get(label, 0) + 1
    return sizes


def _dominant_cluster(sizes: dict[int, int]) -> int:
    """Largest cluster; ties broken by lowest cluster id (earliest formed)."""
    return max(sizes, key=lambda cluster_id: (sizes[cluster_id], -cluster_id))


def _mean(points: list[tuple[float, float]]) -> tuple[float, float]:
    n = len(points)
    return (sum(p[0] for p in points) / n, sum(p[1] for p in points) / n)


def _dist(a: tuple[float, float], b: tuple[float, float]) -> float:
    return math.hypot(a[0] - b[0], a[1] - b[1])


def _percentile(sorted_values: list[float], p: float) -> float:
    """Linear-interpolation percentile (matches numpy's default 'linear' method)."""
    if len(sorted_values) == 1:
        return sorted_values[0]
    idx = p * (len(sorted_values) - 1)
    lo, hi = math.floor(idx), math.ceil(idx)
    if lo == hi:
        return sorted_values[lo]
    frac = idx - lo
    return sorted_values[lo] * (1 - frac) + sorted_values[hi] * frac


def _frame_priority(frame: Frame) -> tuple[int, int]:
    kind, ref_param = frame
    return (_FRAME_KIND_PRIORITY[kind], ref_param)


@dataclass(frozen=True)
class _FrameStats:
    frame: Frame
    dominant_points: list[tuple[float, float]]
    dominant_id: int
    sizes: dict[int, int]
    rms: float


def _frame_stats(samples: list[Sample], frame: Frame) -> _FrameStats | None:
    """Dominant-cluster stats for one candidate frame; None if the frame yields no cluster."""
    offs = offsets(samples, frame)
    assert offs is not None, "candidate_frames guarantees every sample has this frame's anchor"
    min_pts = max(2, math.ceil(0.3 * len(offs)))
    labels = dbscan(offs, min_pts=min_pts)
    sizes = _cluster_sizes(labels)
    if not sizes:
        return None
    dominant_id = _dominant_cluster(sizes)
    dominant_points = [
        point for point, label in zip(offs, labels, strict=True) if label == dominant_id
    ]
    center = _mean(dominant_points)
    rms = math.sqrt(
        sum(_dist(point, center) ** 2 for point in dominant_points) / len(dominant_points)
    )
    return _FrameStats(frame, dominant_points, dominant_id, sizes, rms)


def _elect(stats: list[_FrameStats]) -> _FrameStats:
    """Frame with minimal RMS spread; ties: Waymark < ArenaCenter < BossFixed < Absolute."""
    return min(stats, key=lambda s: (s.rms, _frame_priority(s.frame)))


def build_waypoints(samples_by_key: dict[tuple[int, str], list[Sample]]) -> list[Waypoint]:
    """Per (state_id, role): elect the tightest reference frame and cluster its dominant offsets.

    Keys with fewer than 2 samples, or where every candidate frame yields only noise, produce
    nothing.
    """
    waypoints: list[Waypoint] = []
    for (state_id, role), samples in samples_by_key.items():
        n = len(samples)
        if n < 2:
            continue
        electable = [
            stats
            for frame in candidate_frames(samples)
            if (stats := _frame_stats(samples, frame)) is not None
        ]
        if not electable:
            continue
        elected = _elect(electable)

        center = _mean(elected.dominant_points)
        distances = sorted(_dist(point, center) for point in elected.dominant_points)
        radius = max(0.5, _percentile(distances, 0.9))
        dominant_size = elected.sizes[elected.dominant_id]
        confidence = dominant_size / n
        other_sizes = sorted(
            (
                size
                for cluster_id, size in elected.sizes.items()
                if cluster_id != elected.dominant_id
            ),
            reverse=True,
        )
        multimodal = bool(other_sizes) and other_sizes[0] >= 0.4 * dominant_size

        kind, ref_param = elected.frame
        waypoints.append(
            Waypoint(
                state_id=state_id,
                role=role,
                ref=kind,
                ref_param=ref_param,
                offset=center,
                radius=radius,
                confidence=confidence,
                multimodal=multimodal,
                samples=n,
            )
        )
    return waypoints
