"""Render clustered movement waypoints as markdown (human review) and JSON (machine consumers)."""

from __future__ import annotations

import json
from statistics import median

from pullplanner.movement.cluster import Waypoint
from pullplanner.movement.frames import WAYMARK_LETTERS


def _state_name(state_id: int, timelines: list[list[dict]]) -> str:
    for timeline in timelines:
        for s in timeline:
            if s["id"] == state_id and (s["name"] or s["comment"]):
                return s["name"] or s["comment"]
    return f"state {state_id:X}"


def _state_timing(state_id: int, timelines: list[list[dict]]) -> tuple[float | None, float | None]:
    """Median enter/duration for state_id across timelines that have it; None pair if none do."""
    enters = []
    durations = []
    for timeline in timelines:
        for s in timeline:
            if s["id"] == state_id:
                enters.append(s["enter"])
                durations.append(s["exit"] - s["enter"])
    if not enters:
        return None, None
    return median(enters), median(durations)


def _ref_display(waypoint: Waypoint) -> str:
    if waypoint.ref == "Waymark":
        return f"Waymark {WAYMARK_LETTERS[waypoint.ref_param]}"
    return waypoint.ref


def render_json(
    waypoints: list[Waypoint],
    module: str,
    pulls_used: int,
    timelines: list[list[dict]],
) -> str:
    roles: dict[str, list[dict]] = {}
    for wp in waypoints:
        state_enter, state_duration = _state_timing(wp.state_id, timelines)
        entry = {
            "stateId": wp.state_id,
            "name": _state_name(wp.state_id, timelines),
            **({"stateEnter": state_enter} if state_enter is not None else {}),
            **({"stateDuration": state_duration} if state_duration is not None else {}),
            "ref": wp.ref,
            "refParam": wp.ref_param,
            "offset1": wp.offset[0],
            "offset2": wp.offset[1],
            "radius": wp.radius,
            "confidence": wp.confidence,
            "multimodal": wp.multimodal,
            "samples": wp.samples,
        }
        roles.setdefault(wp.role, []).append(entry)

    payload = {
        "schemaVersion": "moveplan-1",
        "module": module,
        "pullsUsed": pulls_used,
        "roles": roles,
    }
    return json.dumps(payload, indent=2)


def render_markdown(
    waypoints: list[Waypoint],
    module: str,
    pulls_used: int,
    dropped: list[tuple[Waypoint, str]],
) -> str:
    lines = [
        "# Movement plan",
        "",
        f"**Module:** {module}  ",
        f"**Source:** {pulls_used} pulls",
        "",
    ]

    by_role: dict[str, list[Waypoint]] = {}
    for wp in waypoints:
        by_role.setdefault(wp.role, []).append(wp)

    for role in sorted(by_role):
        lines += [
            f"## {role}",
            "",
            "| state | ref | offset | radius | confidence | samples |",
            "|---|---|---|---|---|---|",
        ]
        for wp in sorted(by_role[role], key=lambda w: w.state_id):
            offset = f"({wp.offset[0]:.1f}, {wp.offset[1]:.1f})"
            lines.append(
                f"| state {wp.state_id:X} | {_ref_display(wp)} | {offset} | {wp.radius:.1f} "
                f"| {wp.confidence:.0%} | {wp.samples} |"
            )
        lines.append("")

    lines += ["## Dropped", ""]
    if not dropped:
        lines.append("_none_")
    else:
        lines += ["| role | state | reason |", "|---|---|---|"]
        for wp, reason in dropped:
            lines.append(f"| {wp.role} | state {wp.state_id:X} | {reason} |")
    lines.append("")
    return "\n".join(lines)
