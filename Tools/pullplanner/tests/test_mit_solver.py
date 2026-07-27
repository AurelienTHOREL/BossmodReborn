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
    shield: float = 0.0,
    potency: int = 0,
    hp_buff: float = 0.0,
    group: str | None = None,
) -> MitAction:
    return MitAction(
        aid=hash(name) % 100000,
        name=name,
        job=job,
        scope=scope,
        mit_phys=mit,
        mit_mag=mit if mit_mag is None else mit_mag,
        shield_max_hp_pct=shield,
        shield_potency=potency,
        max_hp_buff_pct=hp_buff,
        duration=15,
        cooldown=cooldown,
        status_id=hash(name) % 90000,
        non_stacking_group=group,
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


def raidwide(
    t: float,
    unmit: float,
    occurrence: int = 0,
    dmg_type: str = "mag",
    max_hp: float = 168000.0,
) -> MechanicEvent:
    return MechanicEvent(
        state_id=32,
        aid=40001,
        occurrence=occurrence,
        name="RW",
        kind="raidwide",
        dmg_type=dmg_type,
        t=t,
        unmit_per_target=unmit,
        max_hp=max_hp,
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
    tb = _tankbuster(230000.0)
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


def _tankbuster(
    unmit: float, max_hp: float = 220000.0, jobs: tuple[str, ...] = ("WAR",)
) -> MechanicEvent:
    return MechanicEvent(
        state_id=5,
        aid=40002,
        occurrence=0,
        name="TB",
        kind="tankbuster",
        dmg_type="phys",
        t=15.0,
        unmit_per_target=unmit,
        max_hp=max_hp,
        pulls_seen=5,
        high_variance=False,
        target_jobs=frozenset(jobs),
    )


def _owned(job: str, slot: int, act: MitAction) -> ToolInstance:
    return ToolInstance(owner_slot=slot, owner_name=f"{job}{slot}", owner_job=job, action=act)


def test_non_stacking_group_forbids_two_copies_on_one_hit():
    """Two tanks both hold Reprisal, but the game only ever applies one."""
    # unmit 158k vs limit 134.4k needs ~16%: one 10% tool is short, two would stack to 19%
    event = raidwide(20.0, 158000.0)
    stacking = [
        _owned("WAR", 0, action("Reprisal", 0.10, 60.0)),
        _owned("PLD", 1, action("Reprisal2", 0.10, 60.0)),
    ]
    assert solve([event], stacking).feasible

    grouped = [
        _owned("WAR", 0, action("Reprisal", 0.10, 60.0, group="reprisal")),
        _owned("PLD", 1, action("Reprisal2", 0.10, 60.0, group="reprisal")),
    ]
    result = solve([event], grouped)
    assert not result.feasible
    assert len(result.assignments[0].tools) == 1


def test_tankbuster_rejects_a_dps_self_mit():
    """Riddle of Earth protects the monk, not the tank eating the buster."""
    # unmit 200k vs limit 0.8*220k=176k needs ~12.8%, well inside a single 20% tool
    event = _tankbuster(200000.0)
    monk = _owned("MNK", 3, action("RiddleOfEarth", 0.20, 120.0, scope="self", job="MNK"))
    assert not solve([event], [monk]).feasible

    # the identical tool on a tank is fine — the tank is the one being hit
    warrior = _owned("WAR", 0, action("Damnation", 0.20, 120.0, scope="self", job="WAR"))
    assert solve([event], [warrior]).feasible


def test_tankbuster_ignores_the_other_tanks_self_mit():
    """A buster that lands on the DRK is not mitigated by the PLD's Holy Sheltron."""
    event = _tankbuster(200000.0, jobs=("DRK",))
    mt = _owned("DRK", 0, action("ShadowedVigil", 0.20, 120.0, scope="self", job="DRK"))
    ot = _owned("PLD", 1, action("HolySheltron", 0.20, 5.0, scope="self", job="PLD"))

    # the off-tank alone cannot cover it, however cheap their cooldown is
    assert not solve([event], [ot]).feasible
    # the tank actually being hit can
    assert solve([event], [mt]).feasible
    # and with both on the roster the plan only ever credits the one that is hit
    both = solve([event], [mt, ot])
    assert [t.action.name for t in both.assignments[0].tools] == ["ShadowedVigil"]


def test_two_tanks_self_mits_do_not_pool_on_one_hit():
    """Even when a buster lands on both tanks, each tank only ever gets their own personals —
    unmit is per target, so summing both would cover a victim that does not exist."""
    event = _tankbuster(260000.0, jobs=("DRK", "PLD"))
    mt = _owned("DRK", 0, action("ShadowedVigil", 0.20, 120.0, scope="self", job="DRK"))
    ot = _owned("PLD", 1, action("Guardian", 0.20, 120.0, scope="self", job="PLD"))
    tools = {t.owner_job for t in solve([event], [mt, ot]).assignments[0].tools}
    assert len(tools) == 1


def test_one_tanks_own_self_mits_still_stack():
    """The restriction is across players, not within one. With the off-tank also holding a
    personal (so the across-player rule is live), the DRK must still get to use both of theirs
    — 20% alone leaves this hit short, 20%+20% clears it."""
    event = _tankbuster(250000.0, jobs=("DRK", "PLD"))
    tools = [
        _owned("DRK", 0, action("Rampart", 0.20, 90.0, scope="self", job="DRK")),
        _owned("DRK", 0, action("DarkMind", 0.20, 60.0, scope="self", job="DRK")),
        _owned("PLD", 1, action("Guardian", 0.20, 120.0, scope="self", job="PLD")),
    ]
    result = solve([event], tools)
    assert result.feasible
    assert {t.action.name for t in result.assignments[0].tools} == {"Rampart", "DarkMind"}


def test_tankbuster_accepts_a_healer_target_mit():
    """Aquaveil is cast on the tank, so a healer owning it still covers the buster."""
    event = _tankbuster(200000.0)
    healer = _owned("WHM", 4, action("Aquaveil", 0.15, 60.0, scope="target", job="WHM"))
    result = solve([event], [healer])
    assert result.feasible
    assert [t.action.name for t in result.assignments[0].tools] == ["Aquaveil"]


def test_max_hp_shield_absorbs_more_on_a_higher_hp_target():
    """The barrier is a fraction of max HP, so it absorbs more of the same hit on a beefier
    target. Thresholds are picked so both solves face an identical 100k survivability limit,
    leaving max_hp as the only thing that differs."""
    barrier = [_owned("WAR", 0, action("ShakeItOff", 0.0, 90.0, shield=0.30))]
    # 30% of 100k absorbs 30k of the 150k hit — not enough to reach the 100k limit
    frail = solve([raidwide(20.0, 150000.0, max_hp=100000.0)], barrier, threshold=1.0)
    assert not frail.feasible
    # 30% of 300k absorbs 90k of the same hit, against the same 100k limit
    beefy = solve([raidwide(20.0, 150000.0, max_hp=300000.0)], barrier, threshold=1.0 / 3.0)
    assert beefy.feasible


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


def test_potency_barrier_absorbs_a_flat_amount():
    """Unlike a max-HP barrier, a potency shield absorbs the same HP regardless of the target."""
    benison = [_owned("WHM", 4, action("DivineBenison", 0.0, 30.0, potency=500))]
    # 500 potency * 60 HP = 30k absorbed. Against a 150k hit at a 100k limit that is not enough...
    assert not solve([raidwide(20.0, 150000.0, max_hp=100000.0)], benison, threshold=1.0).feasible
    # ...but the same 30k clears a 125k hit against the same limit.
    assert solve([raidwide(20.0, 125000.0, max_hp=100000.0)], benison, threshold=1.0).feasible


def test_max_hp_buff_counts_as_equivalent_mitigation():
    """+20% max HP raises the survivability limit, worth exactly 1 - 1/1.2 = 16.7% mitigation."""
    thrill = [_owned("WAR", 0, action("ThrillOfBattle", 0.0, 90.0, scope="self", hp_buff=0.20))]
    # 97.7k against an 80k limit needs 20.0%, which sits deliberately between the correct 16.7%
    # and the naive "+20% HP == 20% mitigation" reading. Only the wrong one covers this.
    assert not solve([_tankbuster(97700.0, max_hp=100000.0)], thrill).feasible
    # 16.7% does clear a hit needing ~11.8%
    assert solve([_tankbuster(90000.0, max_hp=100000.0)], thrill).feasible


def test_max_hp_buff_and_mitigation_combine():
    """Great Nebula is 40% mit AND +20% max HP; both count."""
    mit_only = _owned("GNB", 0, action("Nebula", 0.40, 120.0, scope="self", job="GNB"))
    both = _owned(
        "GNB", 0, action("GreatNebula", 0.40, 120.0, scope="self", job="GNB", hp_buff=0.20)
    )
    event = _tankbuster(150000.0, max_hp=100000.0, jobs=("GNB",))  # limit 80k, needs ~62.9%
    assert not solve([event], [mit_only]).feasible  # 40% alone falls short
    assert solve([event], [both]).feasible  # 40% + 16.7% clears it
