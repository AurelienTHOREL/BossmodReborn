"""Candidate reference frames for a group of positioning samples, and their world-frame offsets."""

from __future__ import annotations

from pullplanner.movement.segments import Sample

Frame = tuple[str, int]

WAYMARK_LETTERS: tuple[str, ...] = ("A", "B", "C", "D", "N1", "N2", "N3", "N4")


def candidate_frames(samples: list[Sample]) -> list[Frame]:
    """Absolute is always a candidate; every other anchor requires every sample to have it."""
    frames: list[Frame] = [("Absolute", 0)]
    if all(s.arena_center is not None for s in samples):
        frames.append(("ArenaCenter", 0))
    if all(s.boss_pos is not None for s in samples):
        frames.append(("BossFixed", 0))
    for index, letter in enumerate(WAYMARK_LETTERS):
        if all(letter in s.waymarks for s in samples):
            frames.append(("Waymark", index))
    return frames


def _anchor(sample: Sample, frame: Frame) -> tuple[float, float] | None:
    kind, index = frame
    if kind == "Absolute":
        return (0.0, 0.0)
    if kind == "ArenaCenter":
        return sample.arena_center
    if kind == "BossFixed":
        return sample.boss_pos
    if kind == "Waymark":
        return sample.waymarks.get(WAYMARK_LETTERS[index])
    raise ValueError(f"unknown frame kind: {kind!r}")


def offsets(samples: list[Sample], frame: Frame) -> list[tuple[float, float]] | None:
    """World-frame offset (sample.pos - anchor) per sample; None if any sample lacks the anchor."""
    result: list[tuple[float, float]] = []
    for s in samples:
        anchor = _anchor(s, frame)
        if anchor is None:
            return None
        result.append((s.pos[0] - anchor[0], s.pos[1] - anchor[1]))
    return result
