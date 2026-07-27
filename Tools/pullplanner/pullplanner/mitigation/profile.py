"""Aggregate damage events across pulls into per-mechanic damage estimates."""

from __future__ import annotations

from collections import Counter
from dataclasses import dataclass, field
from statistics import median

from pullplanner.mitigation.tables import MitTables

_OCCURRENCE_GAP = 1.0
_VARIANCE_RATIO = 2.0


@dataclass(frozen=True)
class MechanicEvent:
    state_id: int
    aid: int
    occurrence: int
    name: str
    kind: str
    dmg_type: str  # "phys" | "mag" | "special" (mixed/unaspected, or pulls disagree)
    t: float
    unmit_per_target: float
    max_hp: float
    pulls_seen: int
    high_variance: bool
    state_enter: float | None = None
    # Jobs this mechanic actually lands on, in at least half the pulls that saw it. Self-scope
    # cooldowns only protect their own caster, so the solver credits them only to these jobs —
    # otherwise a tankbuster on the MT would count the OT's Rampart, which never touches it.
    # Job rather than party slot because slots are not stable across pulls or fflogs sources.
    target_jobs: frozenset[str] = field(default_factory=frozenset)


def _unmit(target: dict, tables: MitTables, dmg_type: str) -> float:
    factor = 1.0
    for s in target["statuses"]:
        action = tables.action_for_status(s["id"])
        if action is None:
            continue
        mit = action.mit_for(dmg_type)
        if mit > 0.0:
            factor *= 1.0 - mit
    return (target["taken"] + target["absorbed"]) / factor


def _base_max_hp(target: dict, tables: MitTables) -> float:
    """Observed max HP with any HP-buff cooldowns divided back out. Thrill of Battle and
    Protraction inflate the recorded maxHp while active; the solver credits them as mitigation
    when it plans them, so the baseline has to be the unbuffed value or they count twice."""
    factor = 1.0
    for s in target["statuses"]:
        action = tables.action_for_status(s["id"])
        if action is not None and action.max_hp_buff_pct > 0.0:
            factor *= 1.0 + action.max_hp_buff_pct
    return target["maxHp"] / factor


def _occurrences(pull: dict) -> dict[tuple[int, int, int], list[dict]]:
    """Split one pull's damage events into (stateId, aid, occurrence) -> events."""
    groups: dict[tuple[int, int], list[dict]] = {}
    for ev in sorted(pull["damageEvents"], key=lambda e: e["t"]):
        groups.setdefault((ev["stateId"], ev["aid"]), []).append(ev)

    result: dict[tuple[int, int, int], list[dict]] = {}
    for (state_id, aid), events in groups.items():
        occurrence = 0
        prev_t = None
        for ev in events:
            if prev_t is not None and ev["t"] - prev_t > _OCCURRENCE_GAP:
                occurrence += 1
            prev_t = ev["t"]
            result.setdefault((state_id, aid, occurrence), []).append(ev)
    return result


def _state_names(pulls: list[dict]) -> dict[int, str]:
    names: dict[int, str] = {}
    for pull in pulls:
        for s in pull["timeline"]:
            if s["id"] not in names and (s["name"] or s["comment"]):
                names[s["id"]] = s["name"] or s["comment"]
    return names


def _merged_dmg_type(observed: set[str]) -> str:
    """One damage type per mechanic: unanimous across pulls/hits, else conservative 'special'."""
    return next(iter(observed)) if len(observed) == 1 else "special"


def _majority_jobs(samples: list[frozenset[str]]) -> frozenset[str]:
    """Jobs hit in at least half the occurrences. A buster that consistently lands on one tank
    yields just that job; a shared/both-tanks hit yields both; an alternating one yields
    whichever tank ate it more often (or both, when the split is even)."""
    if not samples:
        return frozenset()
    counts = Counter(job for s in samples for job in s)
    need = len(samples) / 2.0
    return frozenset(job for job, n in counts.items() if n >= need)


def _classify(kind_samples: list[tuple[int, int]]) -> str:
    """kind_samples: per-pull (distinct_targets, distinct_tank_targets)."""
    med_targets = median(s[0] for s in kind_samples)
    if med_targets >= 6:
        return "raidwide"
    tank_distinct = sum(s[1] for s in kind_samples)
    all_distinct = sum(s[0] for s in kind_samples)
    if med_targets <= 2 and all_distinct > 0 and tank_distinct / all_distinct > 0.5:
        return "tankbuster"
    return "other"


def build_profile(pulls: list[dict], tables: MitTables) -> list[MechanicEvent]:
    """Median-aggregate damage across pulls into mechanic events, sorted by time."""
    names = _state_names(pulls)
    merged: dict[tuple[int, int, int], dict] = {}

    for pull in pulls:
        tank_ids = {c["id"] for c in pull["meta"]["comp"] if c["role"] == "Tank"}
        job_by_id = {c["id"]: c["class"] for c in pull["meta"]["comp"]}
        state_enters = {s["id"]: s["enter"] for s in pull["timeline"]}
        for key, events in _occurrences(pull).items():
            slot = merged.setdefault(
                key,
                {
                    "times": [],
                    "targets": [],
                    "kinds": [],
                    "dmg_types": set(),
                    "enters": [],
                    "target_jobs": [],
                },
            )
            slot["times"].append(min(e["t"] for e in events))
            slot["dmg_types"].update(e["dmgType"] for e in events)
            targets = [t for e in events for t in e["targets"]]
            slot["targets"].extend(targets)
            distinct = {t["id"] for t in targets}
            distinct_tanks = distinct & tank_ids
            slot["kinds"].append((len(distinct), len(distinct_tanks)))
            slot["target_jobs"].append(frozenset(job_by_id[i] for i in distinct if i in job_by_id))
            state_id = key[0]
            if state_id in state_enters:
                slot["enters"].append(state_enters[state_id])

    result: list[MechanicEvent] = []
    for (state_id, aid, occurrence), slot in merged.items():
        dmg_type = _merged_dmg_type(slot["dmg_types"])
        unmits = [_unmit(t, tables, dmg_type) for t in slot["targets"]]
        unmit_med = median(unmits)
        result.append(
            MechanicEvent(
                state_id=state_id,
                aid=aid,
                occurrence=occurrence,
                name=names.get(state_id, f"state {state_id:X}"),
                kind=_classify(slot["kinds"]),
                dmg_type=dmg_type,
                t=median(slot["times"]),
                unmit_per_target=unmit_med,
                max_hp=median(_base_max_hp(t, tables) for t in slot["targets"]),
                pulls_seen=len(slot["times"]),
                high_variance=unmit_med > 0 and max(unmits) / unmit_med > _VARIANCE_RATIO,
                state_enter=median(slot["enters"]) if slot["enters"] else None,
                target_jobs=_majority_jobs(slot["target_jobs"]),
            )
        )
    result.sort(key=lambda e: (e.t, e.state_id, e.aid))
    return result
