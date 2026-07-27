import json

from pullplanner.emit.mitplan import render_json, render_markdown
from pullplanner.mitigation.profile import MechanicEvent
from pullplanner.mitigation.solver import Assignment, Deficit, SolveResult, ToolInstance
from pullplanner.mitigation.tables import MitAction


def make_result(feasible: bool = True, state_enter: float | None = 10.0) -> SolveResult:
    ev = MechanicEvent(
        state_id=32,
        aid=40001,
        occurrence=0,
        name="VampStomp",
        kind="raidwide",
        dmg_type="mag",
        t=125.4,
        unmit_per_target=160000.0,
        max_hp=168000.0,
        pulls_seen=12,
        high_variance=True,
        state_enter=state_enter,
    )
    reprisal = MitAction(
        aid=7535,
        name="Reprisal",
        job="ALL_TANKS",
        scope="party",
        mit_phys=0.10,
        mit_mag=0.10,
        shield_max_hp_pct=0.0,
        duration=15,
        cooldown=60,
        status_id=1193,
    )
    tool = ToolInstance(owner_slot=0, owner_name="Tank One", owner_job="WAR", action=reprisal)
    a = Assignment(event=ev, tools=(tool,), projected_fraction=0.94)
    deficits = () if feasible else (Deficit(event=ev, missing_fraction=0.15),)
    return SolveResult(assignments=(a,), deficits=deficits, feasible=feasible)


def test_markdown_contains_event_row_and_owner():
    md = render_markdown(make_result(), "DMU", 0.8, pulls_used=12)
    assert "# Mitigation plan" in md
    assert "DMU" in md and "12 pulls" in md
    assert "2:05" in md  # 125.4s formatted m:ss
    assert "VampStomp" in md
    assert "Reprisal (Tank One)" in md
    assert "high variance" in md.lower()
    assert "Prior:" not in md  # prior_kills defaults to 0 -> no line


def test_markdown_prior_line_shown_only_when_kills_present():
    md = render_markdown(make_result(), "DMU", 0.8, pulls_used=12, prior_kills=3)
    assert "**Prior:** 3 top kills" in md


def test_markdown_infeasible_lists_options():
    md = render_markdown(make_result(feasible=False), "DMU", 0.8, pulls_used=12)
    assert "UNSATISFIABLE" in md
    assert "15%" in md  # missing_fraction rendered as percentage
    assert "options" in md.lower()  # pot earlier / accept a death / re-time guidance


def test_json_round_trips_and_carries_identity():
    payload = json.loads(render_json(make_result(), "DMU", 0.8, pulls_used=12))
    assert payload["schemaVersion"] == "mitplan-1"
    assert payload["module"] == "DMU"
    ev = payload["events"][0]
    assert (ev["stateId"], ev["aid"], ev["occurrence"]) == (32, 40001, 0)
    assert ev["dmgType"] == "mag"
    assert ev["tools"][0]["name"] == "Reprisal"
    assert payload["deficits"] == []


def test_json_includes_state_enter_when_present():
    payload = json.loads(render_json(make_result(state_enter=10.0), "DMU", 0.8, pulls_used=12))
    assert payload["events"][0]["stateEnter"] == 10.0


def test_json_omits_state_enter_when_none():
    payload = json.loads(render_json(make_result(state_enter=None), "DMU", 0.8, pulls_used=12))
    assert "stateEnter" not in payload["events"][0]
