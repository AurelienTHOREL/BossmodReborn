import json
from pathlib import Path

import pytest

from pullplanner.movement.segments import Sample, role_labels, slot_ranks, successful_samples

FIXTURE = Path(__file__).parent / "fixtures" / "pull_small.json"


def load_fixture() -> dict:
    return json.loads(FIXTURE.read_text())


def comp_member(actor_id: int, role: str, slot: int, name: str | None = None) -> dict:
    return {
        "id": actor_id,
        "name": name if name is not None else f"P{slot}",
        "class": "WAR",
        "role": role,
        "level": 100,
        "slot": slot,
    }


STANDARD_COMP = [
    comp_member(1, "Tank", 0),
    comp_member(2, "Tank", 1),
    comp_member(3, "Healer", 2),
    comp_member(4, "Healer", 3),
    comp_member(5, "Melee", 4),
    comp_member(6, "Melee", 5),
    comp_member(7, "Ranged", 6),
    comp_member(8, "Caster", 7),
]


def test_role_labels_standard_eight_man():
    assert role_labels(STANDARD_COMP) == {
        1: "MT",
        2: "OT",
        3: "H1",
        4: "H2",
        5: "M1",
        6: "M2",
        7: "R1",
        8: "R2",
    }


def test_role_labels_stable_under_shuffled_slot_order():
    shuffled = [STANDARD_COMP[i] for i in (7, 3, 0, 6, 1, 5, 2, 4)]
    assert role_labels(shuffled) == role_labels(STANDARD_COMP)


def test_role_labels_overflow_beyond_two_per_group():
    comp = [*STANDARD_COMP, comp_member(9, "Tank", 8), comp_member(10, "Tank", 9)]
    labels = role_labels(comp)
    assert labels[9] == "T3"
    assert labels[10] == "T4"


def test_role_labels_unrecognized_role_raises():
    with pytest.raises(ValueError):
        role_labels([comp_member(1, "Support", 0)])


def named_comp(slots: dict[str, int]) -> list[dict]:
    """Comp from name -> slot, with roles fixed per name (1 melee, 3 ranged/caster)."""
    roles = {
        "Ginko": "Tank",
        "Arthur": "Tank",
        "Mies": "Healer",
        "Rune": "Healer",
        "Descin": "Melee",
        "Ayaka": "Ranged",
        "Jimmi": "Caster",
        "Miyu": "Caster",
    }
    return [
        comp_member(actor_id, roles[name], slot, name=name)
        for actor_id, (name, slot) in enumerate(sorted(slots.items(), key=lambda kv: kv[1]), 1)
    ]


BASE_SLOTS = {
    "Ginko": 0,
    "Arthur": 1,
    "Mies": 2,
    "Rune": 3,
    "Descin": 4,
    "Ayaka": 5,
    "Jimmi": 6,
    "Miyu": 7,
}


def labels_by_name(comp: list[dict], labels: dict[int, str]) -> dict[str, str]:
    names = {m["id"]: m["name"] for m in comp}
    return {names[actor_id]: label for actor_id, label in labels.items()}


def test_slot_ranks_uses_median_slot_per_player():
    swapped = {**BASE_SLOTS, "Ginko": 1, "Arthur": 0}
    pulls = [
        {"meta": {"comp": named_comp(BASE_SLOTS)}},
        {"meta": {"comp": named_comp(BASE_SLOTS)}},
        {"meta": {"comp": named_comp(swapped)}},
    ]
    ranks = slot_ranks(pulls)
    assert ranks["Ginko"] == 0
    assert ranks["Arthur"] == 1


def test_role_labels_stable_when_slot_values_shuffle_between_pulls():
    swapped = {**BASE_SLOTS, "Ginko": 1, "Arthur": 0}
    pulls = [
        {"meta": {"comp": named_comp(BASE_SLOTS)}},
        {"meta": {"comp": named_comp(BASE_SLOTS)}},
        {"meta": {"comp": named_comp(swapped)}},
    ]
    ranks = slot_ranks(pulls)
    base = named_comp(BASE_SLOTS)
    other = named_comp(swapped)
    assert labels_by_name(base, role_labels(base, ranks))["Ginko"] == "MT"
    assert labels_by_name(other, role_labels(other, ranks))["Ginko"] == "MT"
    assert labels_by_name(other, role_labels(other, ranks))["Arthur"] == "OT"


def test_role_labels_third_ranged_fills_empty_melee_lane():
    comp = named_comp(BASE_SLOTS)
    by_name = labels_by_name(comp, role_labels(comp, slot_ranks([{"meta": {"comp": comp}}])))
    assert by_name["Descin"] == "M1"
    assert by_name["Ayaka"] == "R1"
    assert by_name["Jimmi"] == "R2"
    assert by_name["Miyu"] == "M2"
    assert "R3" not in by_name.values()


def test_role_labels_substitute_inherits_replaced_players_lane():
    sub_slots = {k: v for k, v in BASE_SLOTS.items() if k != "Rune"}
    pulls = [{"meta": {"comp": named_comp(BASE_SLOTS)}}] * 3
    ranks = slot_ranks(pulls)
    comp = [
        *(m for m in named_comp(sub_slots)),
        comp_member(99, "Healer", 3, name="Ignis"),
    ]
    by_name = labels_by_name(comp, role_labels(comp, ranks))
    assert by_name["Mies"] == "H1"
    assert by_name["Ignis"] == "H2"


def test_role_labels_falls_back_to_prefix_when_pool_is_full():
    comp = [*STANDARD_COMP, comp_member(9, "Tank", 8), comp_member(10, "Tank", 9)]
    labels = role_labels(comp, slot_ranks([{"meta": {"comp": comp}}]))
    assert labels[9] == "T3"
    assert labels[10] == "T4"


def track(actor_id: int, player: bool, samples: list[dict], oid: int = 0) -> dict:
    return {"id": actor_id, "oid": oid, "player": player, "samples": samples}


def sample(t: float, state: int, pos: list[float]) -> dict:
    return {"t": t, "stateId": state, "pos": pos, "heading": 0.0}


def death(actor_id: int, t: float, state: int, pos: list[float]) -> dict:
    return {"id": actor_id, "t": t, "stateId": state, "pos": pos, "killingAid": None}


def pull_with(
    comp: list[dict],
    tracks: list[dict],
    deaths: list[dict] | None = None,
    waymarks: dict[str, list[float]] | None = None,
    arena: dict | None = None,
) -> dict:
    base = load_fixture()
    meta = {**base["meta"], "comp": comp, "waymarks": waymarks or {}, "arena": arena}
    return {**base, "meta": meta, "tracks": tracks, "deaths": deaths or []}


def test_last_sample_in_state_selected():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[
            track(
                1,
                True,
                [sample(20.0, 32, [100.0, 0.0, 90.0]), sample(25.0, 32, [100.0, 0.0, 95.0])],
            )
        ],
    )
    result = successful_samples([pull])
    (entry,) = result[(32, "MT")]
    assert entry.t == 25.0
    assert entry.pos == (100.0, 95.0)


def test_death_in_state_excludes_whole_state():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(25.0, 32, [100.0, 0.0, 95.0])])],
        deaths=[death(1, 30.0, 32, [100.0, 0.0, 90.0])],
    )
    result = successful_samples([pull])
    assert (32, "MT") not in result
    assert result == {}


def test_death_in_other_state_does_not_exclude_this_one():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[
            track(
                1,
                True,
                [sample(5.0, 16, [100.0, 0.0, 92.0]), sample(25.0, 32, [100.0, 0.0, 95.0])],
            )
        ],
        deaths=[death(1, 30.0, 32, [100.0, 0.0, 90.0])],
    )
    result = successful_samples([pull])
    assert (32, "MT") not in result
    (entry,) = result[(16, "MT")]
    assert entry.pos == (100.0, 92.0)


def test_boss_pos_nearest_in_time():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[
            track(1, True, [sample(25.0, 32, [100.0, 0.0, 95.0])]),
            track(
                999,
                False,
                [sample(19.0, 32, [10.0, 0.0, 20.0]), sample(26.0, 32, [11.0, 0.0, 21.0])],
                oid=123,
            ),
        ],
    )
    result = successful_samples([pull])
    (entry,) = result[(32, "MT")]
    assert entry.boss_pos == (11.0, 21.0)


def test_boss_pos_none_without_non_player_track():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(25.0, 32, [100.0, 0.0, 95.0])])],
    )
    result = successful_samples([pull])
    (entry,) = result[(32, "MT")]
    assert entry.boss_pos is None


def test_waymarks_and_arena_center_from_meta():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(25.0, 32, [103.0, 0.0, 94.0])])],
        waymarks={"A": [100.0, 0.0, 90.0]},
        arena={"center": [100.0, 100.0], "boundsType": "ArenaBoundsCircle", "radius": 20.0},
    )
    result = successful_samples([pull])
    (entry,) = result[(32, "MT")]
    assert entry.waymarks == {"A": (100.0, 90.0)}
    assert entry.arena_center == (100.0, 100.0)


def test_arena_center_none_when_meta_arena_is_null():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(25.0, 32, [100.0, 0.0, 95.0])])],
        arena=None,
    )
    result = successful_samples([pull])
    (entry,) = result[(32, "MT")]
    assert entry.arena_center is None


def test_multiple_actors_produce_separate_keys():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0), comp_member(2, "Healer", 1)],
        tracks=[
            track(1, True, [sample(20.0, 32, [100.0, 0.0, 90.0])]),
            track(2, True, [sample(20.0, 32, [90.0, 0.0, 80.0])]),
        ],
    )
    result = successful_samples([pull])
    assert result[(32, "MT")][0].pos == (100.0, 90.0)
    assert result[(32, "H1")][0].pos == (90.0, 80.0)


def test_pull_index_recorded_across_multiple_pulls():
    pull_a = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(20.0, 32, [100.0, 0.0, 90.0])])],
    )
    pull_b = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(20.0, 32, [105.0, 0.0, 95.0])])],
    )
    result = successful_samples([pull_a, pull_b])
    entries = result[(32, "MT")]
    assert [e.pull_index for e in entries] == [0, 1]
    assert entries[0].pos == (100.0, 90.0)
    assert entries[1].pos == (105.0, 95.0)


def test_successful_samples_does_not_mutate_input():
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(20.0, 32, [100.0, 0.0, 90.0])])],
        deaths=[death(1, 30.0, 32, [100.0, 0.0, 90.0])],
    )
    snapshot = json.dumps(pull, sort_keys=True)
    successful_samples([pull])
    assert json.dumps(pull, sort_keys=True) == snapshot


def test_tail_sentinel_state_zero_does_not_shadow_genuine_state_zero():
    # fixture timeline's last exit is 40.0 (state 32); a stateId-0 sample at t=500 is an
    # unanchored-tail sentinel emitted by the extractor after that exit, and must never shadow
    # the genuine in-timeline state-0 sample at t=2.0 just because it has a larger t.
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[
            track(
                1,
                True,
                [
                    sample(2.0, 0, [100.0, 0.0, 90.0]),
                    sample(500.0, 0, [999.0, 0.0, 999.0]),
                ],
            )
        ],
    )
    result = successful_samples([pull])
    (entry,) = result[(0, "MT")]
    assert entry.t == 2.0
    assert entry.pos == (100.0, 90.0)


def _timeline_entry(state: int, exit_t: float) -> dict:
    return {"id": state, "name": "X", "comment": "", "enter": 0.0, "exit": exit_t, "phase": 0}


def test_stale_sample_dropped_with_guard():
    # timeline state 32 exit=30.0; only track sample in state 32 at t=20.0
    # -> present with max_staleness=None, absent with max_staleness=4.0
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(20.0, 32, [100.0, 0.0, 90.0])])],
    )
    pull = {**pull, "timeline": [_timeline_entry(32, 30.0)]}
    assert (32, "MT") in successful_samples([pull])
    assert (32, "MT") not in successful_samples([pull], max_staleness=4.0)


def test_fresh_sample_kept_with_guard():
    # sample at t=27.5, exit=30.0 -> kept with max_staleness=4.0
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(27.5, 32, [100.0, 0.0, 90.0])])],
    )
    pull = {**pull, "timeline": [_timeline_entry(32, 30.0)]}
    result = successful_samples([pull], max_staleness=4.0)
    assert (32, "MT") in result


def test_state_missing_from_timeline_exempt_from_guard():
    # samples tagged a stateId with no timeline entry -> kept either way
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(20.0, 99, [100.0, 0.0, 90.0])])],
    )
    pull = {**pull, "timeline": [_timeline_entry(32, 30.0)]}
    assert (99, "MT") in successful_samples([pull])
    assert (99, "MT") in successful_samples([pull], max_staleness=4.0)


def test_sample_is_frozen_dataclass():
    entry = Sample(
        pull_index=0,
        pos=(1.0, 2.0),
        t=0.0,
        boss_pos=None,
        waymarks={},
        arena_center=None,
    )
    with pytest.raises(AttributeError):
        setattr(entry, "pos", (3.0, 4.0))  # noqa: B010 -- exercising frozen-dataclass immutability


def test_duplicate_timeline_entries_uses_max_exit():
    # timeline has TWO entries for state 32 with smaller exit LAST in list (positions would
    # matter to buggy last-wins dict). Sample at t=26.0 is fresh relative to the max exit of
    # 35.0 but stale relative to the smaller exit of 25.0.
    # With max-exit logic (correct): 35.0 - 26.0 = 9.0 > 4.0, dropped
    # With buggy last-wins: 25.0 - 26.0 = -1.0 not > 4.0, kept
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(26.0, 32, [100.0, 0.0, 90.0])])],
    )
    pull = {
        **pull,
        "timeline": [
            _timeline_entry(32, 35.0),
            _timeline_entry(32, 25.0),  # smaller exit, but comes last in list
        ],
    }
    # With correct max-exit logic, sample is too stale and should be dropped
    result = successful_samples([pull], max_staleness=4.0)
    assert (32, "MT") not in result


def test_staleness_boundary_equality_keeps_sample():
    # Spec: drop condition is strict >, so a sample with exit - t == max_staleness exactly
    # must be KEPT, not dropped.
    pull = pull_with(
        comp=[comp_member(1, "Tank", 0)],
        tracks=[track(1, True, [sample(26.0, 32, [100.0, 0.0, 90.0])])],
    )
    pull = {**pull, "timeline": [_timeline_entry(32, 30.0)]}
    # 30.0 - 26.0 = 4.0, which is NOT > 4.0, so should be kept
    result = successful_samples([pull], max_staleness=4.0)
    assert (32, "MT") in result
