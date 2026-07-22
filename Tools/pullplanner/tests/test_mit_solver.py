from pullplanner.mitigation.profile import MechanicEvent
from pullplanner.mitigation.solver import Deficit, ToolInstance, expand_comp, solve
from pullplanner.mitigation.tables import MitAction, load_tables


def action(
    name: str,
    mit: float,
    cooldown: float,
    scope: str = "party",
    job: str = "ALL",
    mit_mag: float | None = None,
) -> MitAction:
    return MitAction(
        aid=hash(name) % 100000,
        name=name,
        job=job,
        scope=scope,
        mit_phys=mit,
        mit_mag=mit if mit_mag is None else mit_mag,
        shield_potency=0,
        duration=15,
        cooldown=cooldown,
        status_id=hash(name) % 90000,
    )


def tool(
    name: str, mit: float, cooldown: float, slot: int = 0, scope: str = "party"
) -> ToolInstance:
    return ToolInstance(
        owner_slot=slot,
        owner_name=f"P{slot}",
        owner_job="WAR",
        action=action(name, mit, cooldown, scope),
    )


def raidwide(t: float, unmit: float, occurrence: int = 0, dmg_type: str = "mag") -> MechanicEvent:
    return MechanicEvent(
        state_id=32,
        aid=40001,
        occurrence=occurrence,
        name="RW",
        kind="raidwide",
        dmg_type=dmg_type,
        t=t,
        unmit_per_target=unmit,
        max_hp=168000.0,
        pulls_seen=5,
        high_variance=False,
    )


def test_single_raidwide_gets_covered():
    # unmit 160k vs threshold 0.8*168k=134.4k -> needs ~16% mitigation
    events = [raidwide(20.0, 160000.0)]
    tools = [tool("Big", 0.20, 120.0)]
    result = solve(events, tools)
    assert result.feasible
    (a,) = result.assignments
    assert [t.action.name for t in a.tools] == ["Big"]
    assert a.projected_fraction <= 1.0


def test_cooldown_forces_second_tool():
    # two heavy hits 30s apart; Big has 120s cd -> second hit needs the pair of smalls
    events = [raidwide(20.0, 160000.0), raidwide(50.0, 160000.0, occurrence=1)]
    tools = [
        tool("Big", 0.20, 120.0),
        tool("SmallA", 0.10, 60.0, slot=1),
        tool("SmallB", 0.10, 60.0, slot=2),
    ]
    result = solve(events, tools)
    assert result.feasible
    by_t = {a.event.t: {t.action.name for t in a.tools} for a in result.assignments}
    assert len(by_t[20.0] & by_t[50.0]) == 0 or all(
        t not in by_t[50.0] for t in by_t[20.0] if t == "Big"
    )
    # every tool respects its own cooldown
    assert not ({"Big"} <= by_t[20.0] and {"Big"} <= by_t[50.0])


def test_survivable_event_needs_no_tools():
    events = [raidwide(20.0, 100000.0)]  # under 134.4k threshold
    result = solve(events, [tool("Big", 0.20, 120.0)])
    assert result.feasible
    assert result.assignments[0].tools == ()


def test_infeasible_reports_deficit():
    events = [raidwide(20.0, 400000.0)]  # needs ~66% mitigation
    tools = [tool("Small", 0.10, 60.0)]
    result = solve(events, tools)
    assert not result.feasible
    (d,) = result.deficits
    assert isinstance(d, Deficit)
    assert 0.4 < d.missing_fraction < 0.7


def test_enrage_scale_hit_reports_deficit_not_crash():
    # req_bp for this hit vastly exceeds the old flat 30000 relief bound; must still solve.
    events = [raidwide(20.0, 9_999_999.0)]
    tools = [tool("Small", 0.10, 60.0)]
    result = solve(events, tools)
    assert result.feasible is False
    (d,) = result.deficits
    assert 0.9 < d.missing_fraction < 1.0


def test_tankbuster_accepts_tank_personal():
    # needs ~35% mitigation: Rampart alone (20%) is not enough, forces the party tool too
    tb = MechanicEvent(
        state_id=5,
        aid=40002,
        occurrence=0,
        name="TB",
        kind="tankbuster",
        dmg_type="phys",
        t=15.0,
        unmit_per_target=230000.0,
        max_hp=220000.0,
        pulls_seen=5,
        high_variance=False,
    )
    personal = ToolInstance(
        owner_slot=0,
        owner_name="MT",
        owner_job="WAR",
        action=action("Rampart", 0.20, 90.0, scope="self", job="ALL_TANKS"),
    )
    party = tool("Reprisal", 0.10, 60.0, slot=1)
    result = solve([tb], [personal, party])
    assert result.feasible
    names = {t.action.name for t in result.assignments[0].tools}
    assert "Rampart" in names


def test_split_mit_credited_by_event_damage_type():
    """A phys-heavy tool (Feint-like 10/5) covers a phys hit alone but not the same mag hit."""
    # unmit 145k vs limit 134.4k needs ~7.3% mitigation: 10% phys side passes, 5% mag side fails
    tools = [
        ToolInstance(
            owner_slot=0,
            owner_name="M1",
            owner_job="NIN",
            action=action("Feint", 0.10, 90.0, mit_mag=0.05),
        )
    ]
    assert solve([raidwide(20.0, 145000.0, dmg_type="phys")], tools).feasible
    assert not solve([raidwide(20.0, 145000.0, dmg_type="mag")], tools).feasible
    # "special" (unknown/mixed) uses the conservative minimum -> also infeasible
    assert not solve([raidwide(20.0, 145000.0, dmg_type="special")], tools).feasible


def test_expand_comp_matches_jobs_and_roles():
    comp = [
        {"id": 1, "name": "MT", "class": "WAR", "role": "Tank", "level": 100, "slot": 0},
        {"id": 2, "name": "H1", "class": "SGE", "role": "Healer", "level": 100, "slot": 1},
        {"id": 3, "name": "R1", "class": "MCH", "role": "Ranged", "level": 100, "slot": 2},
    ]
    tools = expand_comp(comp, load_tables())
    names = {(t.owner_job, t.action.name) for t in tools}
    assert ("WAR", "Reprisal") in names  # ALL_TANKS
    assert ("WAR", "ShakeItOff") in names  # exact job
    assert ("SGE", "Kerachole") in names
    assert ("MCH", "Tactician") in names
    assert ("MCH", "Reprisal") not in names  # role fencing
