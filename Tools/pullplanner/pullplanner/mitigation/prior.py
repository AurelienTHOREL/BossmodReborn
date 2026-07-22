"""Seed the solver with what top kills actually assigned near each mechanic."""

from __future__ import annotations

from pullplanner.mitigation.profile import MechanicEvent, _occurrences
from pullplanner.mitigation.tables import MitTables

_BEFORE = 20.0
_AFTER = 5.0


def build_prior(
    kill_pulls: list[dict],
    events: list[MechanicEvent],
    tables: MitTables,
    window: float = _BEFORE,
) -> dict[tuple[int, int, int, int], float]:
    """Fraction of kill pulls using each table action near each mechanic event."""
    counts: dict[tuple[int, int, int, int], int] = {}
    for pull in kill_pulls:
        own_occurrences = _occurrences(pull)
        # per-pull event time per (stateId, aid, occurrence)
        times = {key: min(e["t"] for e in evs) for key, evs in own_occurrences.items()}
        used: set[tuple[int, int, int, int]] = set()
        for cast in pull["casts"]:
            if not cast["player"] or tables.action_for_aid(cast["aid"]) is None:
                continue
            for (state_id, aid, occurrence), t in times.items():
                if t - window <= cast["start"] <= t + _AFTER:
                    used.add((state_id, aid, occurrence, cast["aid"]))
        for key in used:
            counts[key] = counts.get(key, 0) + 1

    n = len(kill_pulls)
    if n == 0:
        return {}
    event_keys = {(e.state_id, e.aid, e.occurrence) for e in events}
    return {
        key: count / n for key, count in counts.items() if (key[0], key[1], key[2]) in event_keys
    }
