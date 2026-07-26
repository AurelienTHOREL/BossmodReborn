"""Extract per-state positioning samples for successful (non-death) states, keyed by role."""

from __future__ import annotations

import math
import statistics
from dataclasses import dataclass

_ROLE_GROUP: dict[str, str] = {
    "Tank": "Tank",
    "Healer": "Healer",
    "Melee": "Melee",
    "Ranged": "Ranged",
    "Caster": "Ranged",
}
_TWO_LABELS: dict[str, tuple[str, str]] = {
    "Tank": ("MT", "OT"),
    "Healer": ("H1", "H2"),
    "Melee": ("M1", "M2"),
    "Ranged": ("R1", "R2"),
}
_OVERFLOW_PREFIX: dict[str, str] = {"Tank": "T", "Healer": "H", "Melee": "M", "Ranged": "R"}
# A group's overflow spills into unfilled lanes of its own pool before falling back to a
# prefix label: BMR's PartyRolesConfig has no R3, so a 3rd caster in a 1-melee comp takes M2.
_POOLS: dict[str, tuple[str, ...]] = {
    "Tank": ("MT", "OT", "H1", "H2"),
    "Healer": ("MT", "OT", "H1", "H2"),
    "Melee": ("M1", "M2", "R1", "R2"),
    "Ranged": ("M1", "M2", "R1", "R2"),
}

CANONICAL_LABELS = frozenset(label for labels in _TWO_LABELS.values() for label in labels)


def _group_for(role: str) -> str:
    group = _ROLE_GROUP.get(role)
    if group is None:
        raise ValueError(f"unrecognized comp role: {role!r}")
    return group


def slot_ranks(pulls: list[dict]) -> dict[str, float]:
    """Median comp slot per player name across the corpus.

    BMR party slot order shuffles between pulls of the same static, so a per-pull slot is not
    a stable ordering key — the same tank lands in MT in some pulls and OT in others, which
    smears every clustered waypoint for both lanes. The median across the corpus gives one
    answer per player, and a substitute occupying the replaced player's usual slot inherits
    their lane.
    """
    slots: dict[str, list[int]] = {}
    for pull in pulls:
        for member in pull["meta"]["comp"]:
            slots.setdefault(member["name"], []).append(member["slot"])
    return {name: statistics.median(values) for name, values in slots.items()}


def role_labels(comp: list[dict], ranks: dict[str, float] | None = None) -> dict[int, str]:
    """Map each comp actor id to a role label.

    Tank -> MT/OT, Healer -> H1/H2, Melee -> M1/M2, Ranged and Caster combined -> R1/R2,
    ordered within each group by the player's corpus rank from slot_ranks (falling back to the
    pull's own slot when the player is absent from ranks, or when ranks is None). A group's
    third+ member spills into an unfilled lane of its pool — supports into MT/OT/H1/H2, DPS
    into M1/M2/R1/R2 — and only gets T3/H3/M3/R3, T4, ... when that pool is full too.
    """
    ranks = ranks or {}
    groups: dict[str, list[dict]] = {}
    for member in comp:
        groups.setdefault(_group_for(member["role"]), []).append(member)

    def order(member: dict) -> tuple[float, str]:
        return (ranks.get(member["name"], member["slot"]), member["name"])

    ordered = {group: sorted(members, key=order) for group, members in groups.items()}

    labels: dict[int, str] = {}
    used: set[str] = set()
    for group, members in ordered.items():
        for index, member in enumerate(members[: len(_TWO_LABELS[group])]):
            label = _TWO_LABELS[group][index]
            labels[member["id"]] = label
            used.add(label)

    for group, members in ordered.items():
        prefix = _OVERFLOW_PREFIX[group]
        for index, member in enumerate(members[len(_TWO_LABELS[group]) :], len(_TWO_LABELS[group])):
            free = next((lane for lane in _POOLS[group] if lane not in used), None)
            labels[member["id"]] = free if free is not None else f"{prefix}{index + 1}"
            if free is not None:
                used.add(free)
    return labels


@dataclass(frozen=True)
class Sample:
    pull_index: int
    pos: tuple[float, float]
    t: float
    boss_pos: tuple[float, float] | None
    waymarks: dict[str, tuple[float, float]]
    arena_center: tuple[float, float] | None


def _xz(pos: list[float]) -> tuple[float, float]:
    return (pos[0], pos[2])


def _waymarks(meta: dict) -> dict[str, tuple[float, float]]:
    return {name: _xz(pos) for name, pos in meta["waymarks"].items()}


def _arena_center(meta: dict) -> tuple[float, float] | None:
    arena = meta.get("arena")
    if arena is None:
        return None
    x, z = arena["center"]
    return (x, z)


def _last_sample_in_state(track: dict, state_id: int, cutoff: float) -> dict | None:
    """Last sample (by t) tagged state_id, excluding samples past the timeline's cutoff.

    The extractor tags positioning recorded after the last timeline state's exit (an
    unanchored tail with no real state to attribute it to) with stateId 0. Without this cutoff,
    those tail samples out-t and shadow a genuine state-0 sample from within the timeline.
    """
    matches = [s for s in track["samples"] if s["stateId"] == state_id and s["t"] <= cutoff]
    return max(matches, key=lambda s: s["t"]) if matches else None


def _nearest_boss_sample(pull: dict, t: float) -> dict | None:
    """Nearest-in-time sample across every non-player track; None if no such track exists."""
    boss_samples = [s for track in pull["tracks"] if not track["player"] for s in track["samples"]]
    return min(boss_samples, key=lambda s: abs(s["t"] - t)) if boss_samples else None


def _is_stale(
    sample: dict, state_id: int, state_exits: dict[int, float], max_staleness: float | None
) -> bool:
    """Whether sample should be dropped as too far before its state's timeline exit.

    Exempt (never stale) when the guard is disabled (max_staleness is None) or the state has
    no timeline entry to judge against.
    """
    if max_staleness is None:
        return False
    exit_t = state_exits.get(state_id)
    if exit_t is None:
        return False
    return exit_t - sample["t"] > max_staleness


def successful_samples(
    pulls: list[dict], max_staleness: float | None = None
) -> dict[tuple[int, str], list[Sample]]:
    """Per (stateId, role label): one sample per pull, from states with no death.

    Role labels are resolved against corpus-wide slot ranks (see slot_ranks), so a player keeps
    the same lane across every pull in the batch. A pull's whole state is skipped when any
    actor died in it. The sample is the last track
    sample (by t) for the role's actor within that state; boss_pos is the non-player track
    sample nearest in time to it (None if the pull has no non-player track); waymarks and
    arena_center come from the pull's own meta.

    When max_staleness is not None, a candidate sample is dropped if its state has a timeline
    entry and that entry's exit is more than max_staleness after the sample's own time — a
    guard against sparse (event-only) position tracks whose last sample in a state can be
    seconds before the state actually ends. States absent from the timeline are exempt.
    """
    result: dict[tuple[int, str], list[Sample]] = {}
    ranks = slot_ranks(pulls)

    for pull_index, pull in enumerate(pulls):
        dead_states = {d["stateId"] for d in pull["deaths"]}
        roles = role_labels(pull["meta"]["comp"], ranks)
        player_tracks = {t["id"]: t for t in pull["tracks"] if t["player"]}
        waymarks = _waymarks(pull["meta"])
        arena_center = _arena_center(pull["meta"])
        state_ids = {s["stateId"] for t in pull["tracks"] for s in t["samples"]} - dead_states
        timeline_cutoff = max((entry["exit"] for entry in pull["timeline"]), default=math.inf)
        state_exits = {
            state_id: max(entry["exit"] for entry in pull["timeline"] if entry["id"] == state_id)
            for state_id in {entry["id"] for entry in pull["timeline"]}
        }

        for actor_id, label in roles.items():
            track = player_tracks.get(actor_id)
            if track is None:
                continue
            for state_id in state_ids:
                sample = _last_sample_in_state(track, state_id, timeline_cutoff)
                if sample is None:
                    continue
                if _is_stale(sample, state_id, state_exits, max_staleness):
                    continue
                boss_sample = _nearest_boss_sample(pull, sample["t"])
                result.setdefault((state_id, label), []).append(
                    Sample(
                        pull_index=pull_index,
                        pos=_xz(sample["pos"]),
                        t=sample["t"],
                        boss_pos=_xz(boss_sample["pos"]) if boss_sample else None,
                        waymarks=waymarks,
                        arena_center=arena_center,
                    )
                )

    return result
