import json
from pathlib import Path

from pullplanner.mitigation.anchor import anchor_fight, build_reference

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def own_pull(casts: list[tuple[int, float, int]]) -> dict:
    """casts: (aid, start, stateId) enemy cast-bar entries."""
    pull = json.loads(FIXTURE.read_text())
    pull["casts"] = [
        {
            "aid": aid,
            "sourceId": 1,
            "player": False,
            "start": t,
            "resolve": t + 3.0,
            "stateId": sid,
            "sourcePosStart": [0, 0, 0],
            "headingStart": 0.0,
            "sourcePosResolve": [0, 0, 0],
            "headingResolve": 0.0,
            "targetId": None,
            "targetLoc": None,
        }
        for aid, t, sid in casts
    ]
    return pull


def test_reference_orders_occurrences_and_majority_votes():
    a = own_pull([(40001, 10.0, 16), (40001, 50.0, 32), (40002, 60.0, 32)])
    b = own_pull([(40001, 11.0, 16), (40001, 52.0, 48), (40002, 61.0, 32)])
    c = own_pull([(40001, 12.0, 16), (40001, 51.0, 48)])
    ref = build_reference([a, b, c])
    assert ref.by_key[(40001, 0)] == 16
    assert ref.by_key[(40001, 1)] == 48  # majority 2/3
    assert ref.by_key[(40002, 0)] == 32


def test_reference_ignores_unanchored_casts():
    ref = build_reference([own_pull([(40001, 10.0, 0), (40002, 20.0, 16)])])
    assert (40001, 0) not in ref.by_key
    assert ref.by_key[(40002, 0)] == 16


def test_anchor_fight_maps_and_scores():
    ref = build_reference([own_pull([(40001, 10.0, 16), (40001, 50.0, 48), (40002, 60.0, 32)])])
    fight_casts = [
        {"timestamp": 11000, "abilityGameID": 40001},
        {"timestamp": 49000, "abilityGameID": 40001},
        {"timestamp": 58000, "abilityGameID": 40002},
        {"timestamp": 70000, "abilityGameID": 99999},  # unknown to reference
    ]
    result = anchor_fight(fight_casts, ref)
    assert result.state_for[(40001, 0)] == 16
    assert result.state_for[(40001, 1)] == 48
    assert result.state_for[(40002, 0)] == 32
    assert result.matched == 3 and result.total == 4
    assert 0.74 < result.confidence < 0.76


def test_reference_arena_from_own_pull():
    no_arena = own_pull([(40001, 10.0, 16)])
    no_arena["meta"].pop("arena", None)
    with_arena = own_pull([(40002, 20.0, 32)])

    ref = build_reference([no_arena, with_arena])
    assert ref.arena == with_arena["meta"]["arena"]

    ref_none = build_reference([no_arena])
    assert ref_none.arena is None
