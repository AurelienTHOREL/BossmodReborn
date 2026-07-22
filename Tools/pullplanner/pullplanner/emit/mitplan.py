"""Render a solved mitigation plan as markdown (human review) and JSON (machine consumers)."""

from __future__ import annotations

import json

from pullplanner.mitigation.solver import SolveResult


def _mmss(t: float) -> str:
    m, s = divmod(round(t), 60)
    return f"{m}:{s:02d}"


def render_markdown(
    result: SolveResult,
    module: str,
    threshold: float,
    pulls_used: int,
    prior_kills: int = 0,
) -> str:
    lines = [
        "# Mitigation plan",
        "",
        f"**Module:** {module}  ",
        f"**Source:** {pulls_used} pulls, survivability threshold {threshold:.0%} of max HP",
    ]
    if prior_kills > 0:
        lines.append(f"**Prior:** {prior_kills} top kills  ")
    lines.append("")
    if not result.feasible:
        lines += [
            "> **UNSATISFIABLE** — the comp's toolkit cannot cover every hit below.",
            "> Options: use a potion/HP food earlier, accept a planned death, re-time nearby",
            "> cooldowns by hand, or verify the table values for missing tools (`--audit`).",
            "",
        ]
        for d in result.deficits:
            lines.append(
                f"> - `{_mmss(d.event.t)}` {d.event.name} (aid {d.event.aid}): needs "
                f"{d.missing_fraction:.0%} more mitigation"
            )
        lines.append("")

    lines += [
        "| time | mechanic | kind | unmit/target | assigned | projected |",
        "|---|---|---|---|---|---|",
    ]
    for a in result.assignments:
        e = a.event
        tools = ", ".join(f"{t.action.name} ({t.owner_name})" for t in a.tools) or "—"
        variance = " ⚠ high variance" if e.high_variance else ""
        projected = f"{a.projected_fraction:.2f}× limit" if a.tools else "safe unmitigated"
        lines.append(
            f"| {_mmss(e.t)} | {e.name} (aid {e.aid}#{e.occurrence}){variance} "
            f"| {e.kind} ({e.dmg_type}) "
            f"| {e.unmit_per_target:,.0f} | {tools} | {projected} |"
        )
    lines.append("")
    return "\n".join(lines)


def render_json(result: SolveResult, module: str, threshold: float, pulls_used: int) -> str:
    payload = {
        "schemaVersion": "mitplan-1",
        "module": module,
        "threshold": threshold,
        "pullsUsed": pulls_used,
        "feasible": result.feasible,
        "events": [
            {
                "stateId": a.event.state_id,
                "aid": a.event.aid,
                "occurrence": a.event.occurrence,
                "name": a.event.name,
                "t": a.event.t,
                "kind": a.event.kind,
                "dmgType": a.event.dmg_type,
                "unmitPerTarget": a.event.unmit_per_target,
                "maxHp": a.event.max_hp,
                "highVariance": a.event.high_variance,
                "tools": [
                    {
                        "slot": t.owner_slot,
                        "owner": t.owner_name,
                        "job": t.owner_job,
                        "aid": t.action.aid,
                        "name": t.action.name,
                    }
                    for t in a.tools
                ],
                "projectedFraction": a.projected_fraction,
                **({"stateEnter": a.event.state_enter} if a.event.state_enter is not None else {}),
            }
            for a in result.assignments
        ],
        "deficits": [
            {
                "stateId": d.event.state_id,
                "aid": d.event.aid,
                "occurrence": d.event.occurrence,
                "t": d.event.t,
                "missingFraction": d.missing_fraction,
            }
            for d in result.deficits
        ],
    }
    return json.dumps(payload, indent=2)
