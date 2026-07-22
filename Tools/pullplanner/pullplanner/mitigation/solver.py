"""CP-SAT cooldown assignment: cover every dangerous hit to a survivability threshold."""

from __future__ import annotations

import math
from dataclasses import dataclass

from ortools.sat.python import cp_model

from pullplanner.mitigation.profile import MechanicEvent
from pullplanner.mitigation.tables import MitAction, MitTables

_SLACK_CAP_BP = 1500
_USE_COST = 50
_SHIELD_FLOOR = 0.05

_ROLE_GROUPS: dict[str, tuple[str, ...]] = {
    "ALL_TANKS": ("PLD", "WAR", "DRK", "GNB"),
    "ALL_MELEE": ("MNK", "DRG", "NIN", "SAM", "RPR", "VPR"),
    "ALL_CASTERS": ("BLM", "SMN", "RDM", "PCT"),
    "ALL_RANGED": ("BRD", "MCH", "DNC"),
}


@dataclass(frozen=True)
class ToolInstance:
    owner_slot: int
    owner_name: str
    owner_job: str
    action: MitAction


@dataclass(frozen=True)
class Assignment:
    event: MechanicEvent
    tools: tuple[ToolInstance, ...]
    projected_fraction: float


@dataclass(frozen=True)
class Deficit:
    event: MechanicEvent
    missing_fraction: float


@dataclass(frozen=True)
class SolveResult:
    assignments: tuple[Assignment, ...]
    deficits: tuple[Deficit, ...]
    feasible: bool


def expand_comp(comp: list[dict], tables: MitTables) -> list[ToolInstance]:
    """One ToolInstance per (party member, matching table action)."""
    result: list[ToolInstance] = []
    for member in comp:
        for a in tables.actions:
            group = _ROLE_GROUPS.get(a.job)
            matches = (
                a.job == member["class"]
                or a.job == "ALL"
                or (group is not None and member["class"] in group)
            )
            if matches:
                result.append(
                    ToolInstance(
                        owner_slot=member["slot"],
                        owner_name=member["name"],
                        owner_job=member["class"],
                        action=a,
                    )
                )
    return result


def _bp(fraction: float) -> int:
    return round(-10000.0 * math.log(1.0 - fraction))


def _pair_bp(tool: ToolInstance, event: MechanicEvent, shield_hp_per_potency: float) -> int:
    mit = tool.action.mit_for(event.dmg_type)
    total = _bp(mit) if mit > 0.0 else 0
    if tool.action.shield_potency > 0 and event.unmit_per_target > 0:
        absorb = tool.action.shield_potency * shield_hp_per_potency
        covered = min(1.0 - _SHIELD_FLOOR, absorb / event.unmit_per_target)
        total += _bp(covered)
    return total


def _allowed(tool: ToolInstance, event: MechanicEvent, tank_slots: set[int]) -> bool:
    if event.kind == "raidwide":
        return tool.action.scope == "party"
    if event.kind == "tankbuster":
        return tool.action.scope == "party" or tool.owner_slot in tank_slots
    return False


def _req_bp(event: MechanicEvent, threshold: float) -> int:
    limit = threshold * event.max_hp
    if event.unmit_per_target <= limit or limit <= 0:
        return 0
    return round(10000.0 * math.log(event.unmit_per_target / limit))


def _log_ratio(event: MechanicEvent, threshold: float) -> float:
    """Raw (unrounded) ln(unmit / (threshold*maxHp)); used for projected_fraction, not the
    integer CP-SAT constraints, so survivable events (req_bp clamped to 0) still project
    their true damage-vs-threshold ratio instead of a misleading 0.0."""
    limit = threshold * event.max_hp
    if limit <= 0 or event.unmit_per_target <= 0:
        return float("-inf")
    return math.log(event.unmit_per_target / limit)


def solve(
    events: list[MechanicEvent],
    tools: list[ToolInstance],
    threshold: float = 0.8,
    shield_hp_per_potency: float = 60.0,
    time_budget_s: float = 10.0,
    prior: dict[tuple[int, int, int, int], float] | None = None,
) -> SolveResult:
    """Assign cooldowns to dangerous events; on infeasibility, report per-event deficits.

    `prior` optionally biases the objective toward (state_id, aid, occurrence, action_aid)
    combinations that top-kill pulls actually used near that event (see `mitigation.prior`).
    """
    prior = prior or {}
    dangerous = [e for e in events if e.kind in ("raidwide", "tankbuster")]
    required = {id(e): _req_bp(e, threshold) for e in dangerous}
    log_ratios = {id(e): _log_ratio(e, threshold) for e in dangerous}
    # Hazard: this infers "is a tank slot" from self/target-scope rows in actions.yaml, since
    # today every such row is a tank personal cooldown. Adding a non-tank self/target-scope
    # row (e.g. a healer personal) would silently misclassify that owner's slot as a tank;
    # there is no real role field on ToolInstance/MitAction to check instead.
    tank_slots = {
        t.owner_slot
        for t in tools
        if t.action.job == "ALL_TANKS" or t.action.scope in ("self", "target")
    }

    def build(with_relief: bool) -> tuple[cp_model.CpModel, dict, dict]:
        model = cp_model.CpModel()
        x: dict[tuple[int, int], cp_model.IntVar] = {}
        relief: dict[int, cp_model.IntVar] = {}
        for j, e in enumerate(dangerous):
            if required[id(e)] == 0:
                continue
            terms = []
            for i, t in enumerate(tools):
                if not _allowed(t, e, tank_slots):
                    continue
                bp = _pair_bp(t, e, shield_hp_per_potency)
                if bp <= 0:
                    continue
                x[(i, j)] = model.new_bool_var(f"x_{i}_{j}")
                terms.append(x[(i, j)] * bp)
            cover = sum(terms) if terms else 0
            if with_relief:
                relief[j] = model.new_int_var(0, required[id(e)], f"d_{j}")
                model.add(cover + relief[j] >= required[id(e)])
            else:
                model.add(cover >= required[id(e)])

        bonus_terms = []
        for (i, j), var in x.items():
            e = dangerous[j]
            key = (e.state_id, e.aid, e.occurrence, tools[i].action.aid)
            coeff = round(200 * prior.get(key, 0.0))
            if coeff > 0:
                bonus_terms.append(coeff * var)

        for i, t in enumerate(tools):
            uses = [(j, e) for j, e in enumerate(dangerous) if (i, j) in x]
            for a in range(len(uses)):
                for b in range(a + 1, len(uses)):
                    j1, e1 = uses[a]
                    j2, e2 = uses[b]
                    if abs(e2.t - e1.t) < t.action.cooldown:
                        model.add(x[(i, j1)] + x[(i, j2)] <= 1)

        slack_terms = []
        for j, e in enumerate(dangerous):
            if required[id(e)] == 0:
                continue
            s = model.new_int_var(0, _SLACK_CAP_BP, f"s_{j}")
            cover = sum(
                x[(i, j)] * _pair_bp(tools[i], e, shield_hp_per_potency)
                for i in range(len(tools))
                if (i, j) in x
            )
            base = relief.get(j, 0)
            model.add(s <= cover + base - required[id(e)])
            slack_terms.append(s)

        use_cost = _USE_COST * sum(x.values()) if x else 0
        bonus = sum(bonus_terms) if bonus_terms else 0
        if with_relief and relief:
            model.minimize(1000 * sum(relief.values()) + use_cost - sum(slack_terms) - bonus)
        else:
            model.maximize(sum(slack_terms) - use_cost + bonus)
        return model, x, relief

    def run(with_relief: bool):
        model, x, relief = build(with_relief)
        solver = cp_model.CpSolver()
        solver.parameters.max_time_in_seconds = time_budget_s
        status = solver.solve(model)
        return status, solver, x, relief

    status, solver, x, relief = run(with_relief=False)
    feasible = status in (cp_model.OPTIMAL, cp_model.FEASIBLE)
    if not feasible:
        status, solver, x, relief = run(with_relief=True)
        if status not in (cp_model.OPTIMAL, cp_model.FEASIBLE):
            raise RuntimeError(f"CP-SAT could not solve even the relaxed model: status {status}")

    assignments: list[Assignment] = []
    deficits: list[Deficit] = []
    for j, e in enumerate(dangerous):
        chosen = tuple(
            tools[i] for i in range(len(tools)) if (i, j) in x and solver.value(x[(i, j)]) == 1
        )
        got_bp = sum(_pair_bp(t, e, shield_hp_per_potency) for t in chosen)
        projected = math.exp(log_ratios[id(e)] - got_bp / 10000.0)
        assignments.append(Assignment(event=e, tools=chosen, projected_fraction=projected))
        if j in relief:
            d = solver.value(relief[j])
            if d > 0:
                deficits.append(Deficit(event=e, missing_fraction=1.0 - math.exp(-d / 10000.0)))

    return SolveResult(
        assignments=tuple(assignments), deficits=tuple(deficits), feasible=not deficits
    )
