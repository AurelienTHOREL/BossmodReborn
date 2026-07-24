from pullplanner.movement.frames import candidate_frames, offsets
from pullplanner.movement.segments import Sample


def sample(
    pos: tuple[float, float],
    boss_pos: tuple[float, float] | None = None,
    waymarks: dict[str, tuple[float, float]] | None = None,
    arena_center: tuple[float, float] | None = None,
    pull_index: int = 0,
    t: float = 0.0,
) -> Sample:
    return Sample(
        pull_index=pull_index,
        pos=pos,
        t=t,
        boss_pos=boss_pos,
        waymarks=waymarks or {},
        arena_center=arena_center,
    )


def test_absolute_always_a_candidate_even_with_no_anchors():
    assert candidate_frames([sample((1.0, 2.0))]) == [("Absolute", 0)]


def test_arena_center_candidate_requires_every_sample_to_have_it():
    with_center = sample((1.0, 2.0), arena_center=(0.0, 0.0))
    without_center = sample((1.0, 2.0))
    assert ("ArenaCenter", 0) in candidate_frames([with_center, with_center])
    assert ("ArenaCenter", 0) not in candidate_frames([with_center, without_center])


def test_boss_fixed_candidate_requires_every_sample_to_have_it():
    with_boss = sample((1.0, 2.0), boss_pos=(5.0, 5.0))
    without_boss = sample((1.0, 2.0))
    assert ("BossFixed", 0) in candidate_frames([with_boss, with_boss])
    assert ("BossFixed", 0) not in candidate_frames([with_boss, without_boss])


def test_waymark_candidate_requires_every_sample_to_have_it():
    with_a = sample((1.0, 2.0), waymarks={"A": (100.0, 90.0)})
    with_b_only = sample((1.0, 2.0), waymarks={"B": (0.0, 0.0)})
    frames = candidate_frames([with_a, with_b_only])
    assert ("Waymark", 0) not in frames  # A missing from the second sample
    assert ("Waymark", 1) not in frames  # B missing from the first sample

    both_have_a = [with_a, sample((3.0, 3.0), waymarks={"A": (100.0, 90.0)})]
    assert ("Waymark", 0) in candidate_frames(both_have_a)


def test_waymark_index_mapping_order():
    letters = ("A", "B", "C", "D", "N1", "N2", "N3", "N4")
    all_waymarks = {name: (0.0, 0.0) for name in letters}
    frames = candidate_frames([sample((1.0, 1.0), waymarks=all_waymarks)])
    waymark_frames = [f for f in frames if f[0] == "Waymark"]
    assert waymark_frames == [("Waymark", i) for i in range(8)]


def test_offsets_worked_example_waymark():
    s = sample((103.0, 94.0), waymarks={"A": (100.0, 90.0)})
    assert offsets([s], ("Waymark", 0)) == [(3.0, 4.0)]


def test_offsets_absolute_is_raw_position():
    s = sample((3.0, 4.0))
    assert offsets([s], ("Absolute", 0)) == [(3.0, 4.0)]


def test_offsets_arena_center():
    s = sample((103.0, 94.0), arena_center=(100.0, 90.0))
    assert offsets([s], ("ArenaCenter", 0)) == [(3.0, 4.0)]


def test_offsets_boss_fixed():
    s = sample((103.0, 94.0), boss_pos=(100.0, 90.0))
    assert offsets([s], ("BossFixed", 0)) == [(3.0, 4.0)]


def test_offsets_multiple_samples_preserve_order():
    s1 = sample((103.0, 94.0), arena_center=(100.0, 90.0))
    s2 = sample((90.0, 80.0), arena_center=(100.0, 90.0))
    assert offsets([s1, s2], ("ArenaCenter", 0)) == [(3.0, 4.0), (-10.0, -10.0)]


def test_offsets_none_when_any_sample_missing_anchor():
    with_a = sample((103.0, 94.0), waymarks={"A": (100.0, 90.0)})
    without_a = sample((10.0, 10.0))
    assert offsets([with_a, without_a], ("Waymark", 0)) is None


def test_offsets_none_for_empty_waymark_dict():
    s = sample((103.0, 94.0))
    assert offsets([s], ("Waymark", 3)) is None
