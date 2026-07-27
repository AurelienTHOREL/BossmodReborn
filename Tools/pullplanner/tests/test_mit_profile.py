import json
from pathlib import Path

from pullplanner.mitigation.profile import build_profile
from pullplanner.mitigation.tables import load_tables

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def load_fixture() -> dict:
    return json.loads(FIXTURE.read_text())


def target(tid: int, taken: int, statuses: list[dict], role_hp: int = 168000) -> dict:
    return {
        "id": tid,
        "pos": [100.0, 0.0, 96.0],
        "heading": 0.0,
        "taken": taken,
        "absorbed": 0,
        "curHp": role_hp,
        "maxHp": role_hp,
        "shield": 0,
        "statuses": statuses,
    }


def event(t: float, state: int, aid: int, targets: list[dict], dmg_type: str = "mag") -> dict:
    return {
        "t": t,
        "stateId": state,
        "aid": aid,
        "sourceId": 1,
        "sourcePos": [100.0, 0.0, 100.0],
        "sourceHeading": 0.0,
        "dmgType": dmg_type,
        "targets": targets,
    }


def synthetic_pull(events: list[dict]) -> dict:
    pull = load_fixture()
    return {**pull, "damageEvents": events}


def eight_targets(taken: int) -> list[dict]:
    return [target(100 + i, taken, []) for i in range(8)]


def comp_with_eight(pull: dict) -> dict:
    comp = [
        {
            "id": 100 + i,
            "name": f"P{i}",
            "class": "WAR" if i < 2 else "SCH",
            "role": "Tank" if i < 2 else "Healer",
            "level": 100,
            "slot": i,
        }
        for i in range(8)
    ]
    return {**pull, "meta": {**pull["meta"], "comp": comp}}


def test_raidwide_classified_and_unmit_reversed():
    reprisal = [{"id": 1193, "sourceId": 100, "extra": 0}]
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(20.0, 32, 40001, [target(100 + i, 90000, reprisal) for i in range(8)]),
            ]
        )
    )
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40001)
    assert ev.kind == "raidwide"
    assert ev.occurrence == 0
    assert ev.dmg_type == "mag"
    # 90000 observed under 10% reprisal -> 100000 unmitigated
    assert abs(ev.unmit_per_target - 100000.0) < 1.0


def test_unmit_reversal_uses_event_damage_type():
    """MagickBarrier (0% phys / 10% mag) must only reverse-correct magical hits."""
    barrier = [{"id": 2707, "sourceId": 100, "extra": 0}]
    hit = [target(100 + i, 90000, barrier) for i in range(8)]
    for dmg_type, expected in (("mag", 100000.0), ("phys", 90000.0), ("special", 90000.0)):
        pull = comp_with_eight(synthetic_pull([event(20.0, 32, 40011, hit, dmg_type=dmg_type)]))
        events = build_profile([pull], load_tables())
        ev = next(e for e in events if e.aid == 40011)
        assert abs(ev.unmit_per_target - expected) < 1.0, dmg_type


def test_conflicting_damage_types_merge_to_special():
    """Same mechanic observed phys in one pull, mag in another -> 'special' (conservative)."""
    reprisal = [{"id": 1193, "sourceId": 100, "extra": 0}]
    hit = [target(100 + i, 90000, reprisal) for i in range(8)]
    pull_a = comp_with_eight(synthetic_pull([event(20.0, 32, 40012, hit, dmg_type="phys")]))
    pull_b = comp_with_eight(synthetic_pull([event(20.0, 32, 40012, hit, dmg_type="mag")]))
    events = build_profile([pull_a, pull_b], load_tables())
    ev = next(e for e in events if e.aid == 40012)
    assert ev.dmg_type == "special"
    # Reprisal is uniform 10/10, so min() still corrects: 90000 -> 100000
    assert abs(ev.unmit_per_target - 100000.0) < 1.0


def test_tankbuster_classified_by_role():
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(30.0, 32, 40002, [target(100, 250000, [])]),
            ]
        )
    )
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40002)
    assert ev.kind == "tankbuster"


def test_occurrence_split_on_time_gap():
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(20.0, 32, 40001, eight_targets(50000)),
                event(20.5, 32, 40001, eight_targets(50000)),  # same occurrence (0.5s gap)
                event(45.0, 32, 40001, eight_targets(80000)),  # new occurrence (24.5s gap)
            ]
        )
    )
    events = build_profile([pull], load_tables())
    occ = sorted(e.occurrence for e in events if e.aid == 40001)
    assert occ == [0, 1]


def test_median_across_pulls_and_variance_flag():
    def pull_with(taken: int) -> dict:
        return comp_with_eight(synthetic_pull([event(20.0, 32, 40001, eight_targets(taken))]))

    events = build_profile([pull_with(100000), pull_with(100000), pull_with(300000)], load_tables())
    ev = next(e for e in events if e.aid == 40001)
    assert ev.pulls_seen == 3
    assert abs(ev.unmit_per_target - 100000.0) < 1.0  # median, not mean
    assert ev.high_variance  # 300000 / 100000 > 2.0


def test_profile_sorted_and_pure():
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(50.0, 32, 40009, eight_targets(10000)),
                event(20.0, 32, 40001, eight_targets(10000)),
            ]
        )
    )
    snapshot = json.dumps(pull, sort_keys=True)
    events = build_profile([pull], load_tables())
    assert [e.aid for e in events if e.aid in (40001, 40009)] == [40001, 40009]
    assert json.dumps(pull, sort_keys=True) == snapshot


def test_tankbuster_by_distinct_targets_not_hits():
    """Tank hit twice + healer hit once: 1 tank of 2 distinct = 50% (not >50%) -> 'other'."""
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(
                    20.0,
                    32,
                    40003,
                    [target(100, 80000, []), target(100, 80000, []), target(102, 50000, [])],
                ),
            ]
        )
    )
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40003)
    assert ev.kind == "other"  # 1 tank out of 2 distinct = 50%, not > 50%


def test_tankbuster_true_single_tank():
    """Single tank hit twice: 1 tank of 1 distinct = 100% -> 'tankbuster'."""
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(20.0, 32, 40004, [target(100, 80000, []), target(100, 80000, [])]),
            ]
        )
    )
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40004)
    assert ev.kind == "tankbuster"  # 1 tank out of 1 distinct = 100% > 50%


def test_per_pull_comp_resolution():
    """Same target id is Tank in pull A, Healer in pull B. Verify per-pull comp."""
    pull_a = {
        **comp_with_eight(
            synthetic_pull(
                [
                    event(20.0, 32, 40005, [target(100, 100000, [])]),
                ]
            )
        ),
    }
    pull_b_comp = [
        {
            "id": 100,
            "name": "P0",
            "class": "SCH",
            "role": "Healer",
            "level": 100,
            "slot": 0,
        }
    ] + [
        {
            "id": 100 + i,
            "name": f"P{i}",
            "class": "WAR" if i < 2 else "SCH",
            "role": "Tank" if i < 2 else "Healer",
            "level": 100,
            "slot": i,
        }
        for i in range(1, 8)
    ]
    pull_b = {
        **synthetic_pull(
            [
                event(20.0, 32, 40005, [target(100, 100000, [])]),
            ]
        ),
        "meta": {"comp": pull_b_comp},
    }
    events = build_profile([pull_a, pull_b], load_tables())
    ev = next(e for e in events if e.aid == 40005)
    # In pull_a, target 100 is tank (1 tank of 1 distinct = 100%)
    # In pull_b, target 100 is healer (0 tanks of 1 distinct = 0%)
    # Median distinct targets = 1, but tank count calculation is per-pull
    # So this should classify as "other" since we're not consistently tankbuster
    assert ev.pulls_seen == 2
    assert ev.kind == "other"


def test_unmit_reversal_includes_absorbed():
    """Absorbed damage must be added back before reversing the mitigation factor."""
    reprisal = [{"id": 1193, "sourceId": 100, "extra": 0}]
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(
                    20.0,
                    32,
                    40010,
                    [
                        {
                            "id": 100 + i,
                            "pos": [100.0, 0.0, 96.0],
                            "heading": 0.0,
                            "taken": 90000,
                            "absorbed": 10000,
                            "curHp": 168000,
                            "maxHp": 168000,
                            "shield": 0,
                            "statuses": reprisal,
                        }
                        for i in range(8)
                    ],
                ),
            ]
        )
    )
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40010)
    # (90000 + 10000) observed under 10% reprisal -> ~111111 unmitigated
    assert abs(ev.unmit_per_target - 111111.0) < 1.0


def test_zero_damage_no_variance():
    """All targets taken=0: unmit_per_target=0, high_variance=False (no division by zero)."""
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(20.0, 32, 40006, eight_targets(0)),
            ]
        )
    )
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40006)
    assert ev.unmit_per_target == 0.0
    assert ev.high_variance is False


def test_state_enter_from_timeline():
    """State 32 in the fixture timeline enters at 10.0 -> events in that state carry it."""
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(20.0, 32, 40007, eight_targets(10000)),
            ]
        )
    )
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40007)
    assert ev.state_enter == 10.0


def test_state_enter_none_when_absent_from_timeline():
    """stateId 0 is not present in any pull's timeline -> state_enter is None."""
    pull = comp_with_eight(
        synthetic_pull(
            [
                event(20.0, 0, 40008, eight_targets(10000)),
            ]
        )
    )
    events = build_profile([pull], load_tables())
    ev = next(e for e in events if e.aid == 40008)
    assert ev.state_enter is None


def test_target_jobs_records_who_the_mechanic_lands_on():
    """A buster hitting only slot 0 must not advertise slot 1's job to the solver."""
    pull = comp_with_eight(synthetic_pull([event(30.0, 33, 40021, [target(100, 150000, [])])]))
    ev = next(e for e in build_profile([pull], load_tables()) if e.aid == 40021)
    assert ev.kind == "tankbuster"
    assert ev.target_jobs == frozenset({"WAR"})


def test_target_jobs_needs_a_majority_of_pulls():
    """Jobs seen in a minority of pulls are dropped; a consistent one survives."""
    # slot 0 (WAR) eats it in all three pulls; slot 2 (SCH) is clipped in only one
    both = [target(100, 150000, []), target(102, 150000, [])]
    only_tank = [target(100, 150000, [])]
    pulls = [
        comp_with_eight(synthetic_pull([event(30.0, 33, 40022, targets)]))
        for targets in (only_tank, only_tank, both)
    ]
    ev = next(e for e in build_profile(pulls, load_tables()) if e.aid == 40022)
    assert ev.target_jobs == frozenset({"WAR"})

    # when the same job is hit in half the pulls or more it is kept
    pulls = [
        comp_with_eight(synthetic_pull([event(30.0, 33, 40023, targets)]))
        for targets in (only_tank, both)
    ]
    ev = next(e for e in build_profile(pulls, load_tables()) if e.aid == 40023)
    assert ev.target_jobs == frozenset({"WAR", "SCH"})


def test_max_hp_buff_divided_out_of_observed_max_hp():
    """Thrill of Battle (+20%) inflates the maxHp the replay records. The solver credits it as
    mitigation when it plans it, so the profile's baseline must be the unbuffed value."""
    thrill = [{"id": 87, "sourceId": 100, "extra": 0}]
    plain = comp_with_eight(synthetic_pull([event(30.0, 33, 40031, [target(100, 90000, [])])]))
    buffed = comp_with_eight(
        synthetic_pull([event(30.0, 33, 40032, [target(100, 90000, thrill, role_hp=201600)])])
    )
    base = next(e for e in build_profile([plain], load_tables()) if e.aid == 40031)
    under_thrill = next(e for e in build_profile([buffed], load_tables()) if e.aid == 40032)
    # 168000 * 1.2 = 201600 observed, normalised back to the same 168000 baseline
    assert base.max_hp == 168000
    assert abs(under_thrill.max_hp - 168000) < 1.0
