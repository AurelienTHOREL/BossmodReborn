import pytest

from pullplanner.movement.cluster import Waypoint, build_waypoints, dbscan
from pullplanner.movement.segments import Sample


def sample(
    pos: tuple[float, float],
    waymarks: dict[str, tuple[float, float]] | None = None,
    boss_pos: tuple[float, float] | None = None,
    arena_center: tuple[float, float] | None = None,
) -> Sample:
    return Sample(
        pull_index=0,
        pos=pos,
        t=0.0,
        boss_pos=boss_pos,
        waymarks=waymarks or {},
        arena_center=arena_center,
    )


def test_dbscan_recovers_two_separated_blobs_plus_noise():
    blob_a = [(0.0, 0.0), (1.0, 0.0), (0.0, 1.0), (1.0, 1.0)]
    blob_b = [(50.0, 50.0), (51.0, 50.0), (50.0, 51.0), (51.0, 51.0)]
    noise = [(200.0, 200.0)]
    labels = dbscan(blob_a + blob_b + noise)

    a_labels = set(labels[:4])
    b_labels = set(labels[4:8])
    assert len(a_labels) == 1
    assert len(b_labels) == 1
    assert a_labels != b_labels
    assert -1 not in a_labels
    assert -1 not in b_labels
    assert labels[8] == -1


def test_dbscan_border_point_absorbed_via_noise_relabeling():
    """A point visited before its core neighbor is provisionally marked -1 (noise), then
    reclaimed into the cluster when a later core point's expansion reaches it — the
    `labels[j] == -1` branch in the reference algorithm. Point 0 has only 2 neighbors of
    its own (itself + point 3), below min_pts=3, so the outer loop marks it noise first;
    points 1-3 mutually form a size-3 core clique that later absorbs point 0 as a border
    point. Point 4 is isolated and stays noise.
    """
    points = [(4.0, 0.0), (0.0, 0.0), (1.0, 0.0), (2.0, 0.0), (100.0, 100.0)]
    assert dbscan(points, eps=2.5, min_pts=3) == [0, 0, 0, 0, -1]


def test_dbscan_labels_length_matches_input_and_is_deterministic():
    points = [(0.0, 0.0), (0.1, 0.0), (5.0, 5.0)]
    first = dbscan(points)
    second = dbscan(points)
    assert len(first) == len(points)
    assert first == second


def test_waypoint_is_frozen_dataclass():
    wp = Waypoint(
        state_id=1,
        role="MT",
        ref="Absolute",
        ref_param=0,
        offset=(0.0, 0.0),
        radius=0.5,
        confidence=1.0,
        multimodal=False,
        samples=2,
    )
    with pytest.raises(AttributeError):
        setattr(wp, "radius", 1.0)  # noqa: B010 -- exercising frozen-dataclass immutability


def test_build_waypoints_skips_keys_with_fewer_than_two_samples():
    one_sample = {(1, "MT"): [sample((0.0, 0.0))]}
    empty = {(1, "MT"): []}
    assert build_waypoints(one_sample) == []
    assert build_waypoints(empty) == []


def test_build_waypoints_skips_keys_where_every_frame_is_all_noise():
    # Absolute is the only candidate frame (no waymark/arena/boss anchors), and all three
    # points are mutually farther than eps apart, so every point is its own noise cluster.
    samples = [sample((0.0, 0.0)), sample((50.0, 50.0)), sample((-50.0, -50.0))]
    assert build_waypoints({(1, "MT"): samples}) == []


def test_build_waypoints_elects_tight_waymark_frame_over_loose_absolute():
    # Waymark position varies per sample so the world-frame offset (pos - waymark) is
    # perfectly tight at (3, 4) for every sample, while the raw absolute positions are
    # spread across a 4-yalm range -- both are electable, but the waymark frame's dominant
    # cluster has zero RMS spread against the absolute frame's non-zero spread.
    deltas = [0.0, 1.0, -1.0, 2.0, -2.0]
    samples = [sample((103.0 + d, 94.0), waymarks={"A": (100.0 + d, 90.0)}) for d in deltas]
    (wp,) = build_waypoints({(5, "H1"): samples})
    assert wp.ref == "Waymark"
    assert wp.ref_param == 0
    assert wp.offset == (3.0, 4.0)
    assert wp.radius == 0.5
    assert wp.confidence == 1.0
    assert wp.multimodal is False
    assert wp.samples == 5


def test_build_waypoints_multimodal_on_symmetric_blobs():
    blob1 = [sample((0.0, 0.0)), sample((0.5, 0.0)), sample((0.0, 0.5))]
    blob2 = [sample((10.0, 10.0)), sample((10.5, 10.0)), sample((10.0, 10.5))]
    (wp,) = build_waypoints({(7, "M1"): blob1 + blob2})
    assert wp.multimodal is True
    assert wp.confidence == 0.5
    assert wp.samples == 6


def test_build_waypoints_radius_and_confidence_worked_example():
    # Dominant cluster is the scalene triangle (0,0), (1,0), (0,2); two far-apart points are
    # noise. mean = (1/3, 2/3); distances to mean are sqrt(5)/3, 2*sqrt(2)/3, sqrt(17)/3.
    # p90 (linear interpolation, n=3, idx=1.8) = distances[1]*0.2 + distances[2]*0.8.
    samples = [
        sample((0.0, 0.0)),
        sample((1.0, 0.0)),
        sample((0.0, 2.0)),
        sample((50.0, 50.0)),
        sample((-50.0, -50.0)),
    ]
    (wp,) = build_waypoints({(9, "R1"): samples})
    assert wp.ref == "Absolute"
    assert wp.offset == pytest.approx((1 / 3, 2 / 3))
    assert wp.radius == pytest.approx(1.2880566418144557)
    assert wp.confidence == 0.6
    assert wp.multimodal is False
    assert wp.samples == 5


def test_build_waypoints_orders_output_by_input_key_order():
    samples_a = [sample((0.0, 0.0)), sample((0.1, 0.0)), sample((0.0, 0.1))]
    samples_b = [sample((0.0, 0.0)), sample((0.1, 0.0)), sample((0.0, 0.1))]
    result = build_waypoints({(2, "OT"): samples_a, (1, "MT"): samples_b})
    assert [(wp.state_id, wp.role) for wp in result] == [(2, "OT"), (1, "MT")]
