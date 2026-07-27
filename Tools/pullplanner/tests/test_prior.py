import json
from pathlib import Path

from pullplanner.mitigation.prior import build_prior
from pullplanner.mitigation.profile import MechanicEvent
from pullplanner.mitigation.solver import ToolInstance, solve
from pullplanner.mitigation.tables import MitAction, load_tables

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def raidwide(t: float = 20.0, unmit: float = 160000.0) -> MechanicEvent:
    return MechanicEvent(
        state_id=32,
        aid=40001,
        occurrence=0,
        name="RW",
        kind="raidwide",
        dmg_type="mag",
        t=t,
        unmit_per_target=unmit,
        max_hp=168000.0,
        pulls_seen=5,
        high_variance=False,
    )


def action(aid: int, name: str) -> MitAction:
    return MitAction(
        aid=aid,
        name=name,
        job="ALL",
        scope="party",
        mit_phys=0.20,
        mit_mag=0.20,
        shield_max_hp_pct=0.0,
        duration=15,
        cooldown=60,
        status_id=aid + 1,
    )


def tool(aid: int, name: str, slot: int) -> ToolInstance:
    return ToolInstance(
        owner_slot=slot, owner_name=f"P{slot}", owner_job="WAR", action=action(aid, name)
    )


def kill_pull(cast_aid: int, cast_t: float) -> dict:
    pull = json.loads(FIXTURE.read_text())
    ev = {
        "t": 20.0,
        "stateId": 32,
        "aid": 40001,
        "sourceId": 0,
        "sourcePos": [0, 0, 0],
        "sourceHeading": 0.0,
        "targets": [
            {
                "id": 1,
                "pos": [0, 0, 0],
                "heading": 0.0,
                "taken": 150000,
                "absorbed": 0,
                "curHp": 168000,
                "maxHp": 168000,
                "shield": 0,
                "statuses": [],
            }
        ],
    }
    cast = {
        "aid": cast_aid,
        "sourceId": 1,
        "player": True,
        "start": cast_t,
        "resolve": cast_t,
        "stateId": 32,
        "sourcePosStart": [0, 0, 0],
        "headingStart": 0.0,
        "sourcePosResolve": [0, 0, 0],
        "headingResolve": 0.0,
        "targetId": None,
        "targetLoc": None,
    }
    return {
        **pull,
        "damageEvents": [ev],
        "casts": [cast],
        "meta": {**pull["meta"], "outcome": "kill"},
    }


def test_build_prior_counts_fraction_of_kills():
    tables = load_tables()
    pulls = [kill_pull(7535, 18.0), kill_pull(7535, 15.0), kill_pull(7549, 18.0)]
    prior = build_prior(pulls, [raidwide()], tables)
    assert abs(prior[(32, 40001, 0, 7535)] - 2 / 3) < 1e-6
    assert abs(prior[(32, 40001, 0, 7549)] - 1 / 3) < 1e-6


def test_prior_ignores_untabled_and_far_casts():
    tables = load_tables()
    pulls = [kill_pull(99999, 18.0), kill_pull(7535, 100.0)]
    prior = build_prior(pulls, [raidwide()], tables)
    assert (32, 40001, 0, 99999) not in prior
    assert (32, 40001, 0, 7535) not in prior


def test_prior_steers_tie_between_equal_tools():
    # Either 20%-mit tool alone already covers the ~7.6% requirement with slack close to
    # solver._SLACK_CAP_BP, so adding the second tool only adds its _USE_COST penalty with
    # negligible extra slack reward -> the solver picks exactly one tool absent a tiebreaker,
    # and the prior bonus decides which one.
    ev = raidwide(unmit=145000.0)  # needs ~7.6% at 0.8*168k
    a, b = tool(1001, "A", 0), tool(1002, "B", 1)
    with_prior = solve([ev], [a, b], prior={(32, 40001, 0, 1002): 1.0})
    assert [t.action.name for t in with_prior.assignments[0].tools] == ["B"]
