"""Length-tuning meander geometry (MeanderCore, used by pcb.routing.tuning.plan/apply), driven through the
ProviderDataCli `meander-plan` command. Distances are re-measured here in Python, independent of the C# checks."""
import math

from providerdata_cli import run_json

BASE = {"start_nm": [0, 0], "end_nm": [10_000_000, 0], "width_nm": 250_000, "extra_nm": 3_000_000,
        "gap_nm": 500_000, "max_amplitude_nm": 1_000_000, "clearance_nm": 200_000}


def plan(**changes):
    return run_json("meander-plan", [{**BASE, **changes}])[0]


def length(points):
    return sum(math.dist(points[i - 1], points[i]) for i in range(1, len(points)))


def point_segment(p, a, b):
    dx, dy = b[0] - a[0], b[1] - a[1]
    t = 0 if dx == dy == 0 else max(0, min(1, ((p[0] - a[0]) * dx + (p[1] - a[1]) * dy) / (dx * dx + dy * dy)))
    return math.dist(p, (a[0] + t * dx, a[1] + t * dy))


def segment_distance(a, b, c, d):
    return min(point_segment(a, c, d), point_segment(b, c, d), point_segment(c, a, b), point_segment(d, a, b))


def test_adds_the_requested_length_and_keeps_the_endpoints():
    result = plan()
    points = result["points_nm"]
    assert result["ok"] and points[0] == [0, 0] and points[-1] == [10_000_000, 0]
    assert abs(length(points) - 10_000_000 - 3_000_000) < 10
    assert abs(result["added_nm"] - 3_000_000) < 10
    assert result["amplitude_nm"] <= 1_000_000


def test_is_deterministic():
    request = {**BASE, "start_nm": [1_234_567, 2_345_678], "end_nm": [9_876_543, 7_654_321]}
    first, second = run_json("meander-plan", [request, request])
    assert first == second and first["ok"]


def test_diagonal_track_keeps_exact_length():
    result = plan(start_nm=[1_000_000, 1_000_000], end_nm=[9_000_000, 7_000_000], extra_nm=1_234_000)
    assert result["ok"]
    assert abs(length(result["points_nm"]) - 10_000_000 - 1_234_000) < 20


def test_more_bumps_when_one_would_exceed_the_amplitude_limit():
    few = plan(extra_nm=1_000_000)
    many = plan(extra_nm=6_000_000)
    # 6 mm at 1 mm needs 3 plain bumps; the mitre loss pushes the amplitude over the limit, so 4.
    assert few["bumps"] == 1 and many["bumps"] == 4
    assert many["amplitude_nm"] <= 1_000_000


def test_neighbouring_legs_keep_the_clearance():
    points = plan()["points_nm"]
    segments = list(zip(points, points[1:]))
    # Segments four or more apart are separate legs or baseline runs (closer ones share a mitred corner).
    for i, (a, b) in enumerate(segments):
        for c, d in segments[i + 4:]:
            assert segment_distance(a, b, c, d) - BASE["width_nm"] >= BASE["clearance_nm"] - 1


def test_obstacle_on_the_left_moves_the_meander_to_the_right_with_clearance():
    obstacle = {"kind": "segment", "x1": 0, "y1": 800_000, "x2": 10_000_000, "y2": 800_000, "half_width_nm": 125_000, "label": "track:OTHER"}
    result = plan(obstacles=[obstacle])
    assert result["ok"] and result["side"] == "right"
    for a, b in zip(result["points_nm"], result["points_nm"][1:]):
        gap = segment_distance(a, b, (0, 800_000), (10_000_000, 800_000)) - 125_000 - BASE["width_nm"] / 2
        assert gap >= BASE["clearance_nm"] - 1


def test_rect_obstacle_and_blocked_sides_report_the_blocker():
    pads = [{"kind": "rect", "x1": 2_000_000, "y1": 300_000, "x2": 8_000_000, "y2": 2_000_000, "label": "pad:U1-1"},
            {"kind": "rect", "x1": 2_000_000, "y1": -2_000_000, "x2": 8_000_000, "y2": -300_000, "label": "pad:U1-2"}]
    result = plan(obstacles=pads)
    assert not result["ok"] and result["reason"] == "no-free-space" and result["blocked_by"].startswith("pad:U1-")


def test_requested_side_is_honoured():
    assert plan(side="right")["side"] == "right"


def test_board_outline_blocks_bumps_outside_it():
    outline = [[-1_000_000, -500_000], [11_000_000, -500_000], [11_000_000, 3_000_000], [-1_000_000, 3_000_000]]
    result = plan(outline_nm=outline, outline_clearance_nm=250_000)
    assert result["ok"] and result["side"] == "left"
    tight = [[-1_000_000, -500_000], [11_000_000, -500_000], [11_000_000, 500_000], [-1_000_000, 500_000]]
    blocked = plan(outline_nm=tight, outline_clearance_nm=250_000)
    assert not blocked["ok"] and blocked["blocked_by"] == "board-outline"


def test_rejects_invalid_requests():
    assert plan(end_nm=[2_000_000, 0], max_amplitude_nm=300_000)["reason"].startswith("track-too-short")
    assert plan(gap_nm=100_000)["reason"] == "gap-below-clearance"
    assert plan(extra_nm=0)["reason"] == "nothing-to-add"
    assert plan(side="up")["reason"] == "side-invalid"


def test_bumps_slide_along_the_track_around_an_obstacle_at_the_centre():
    pad = {"kind": "rect", "x1": 4_500_000, "y1": -600_000, "x2": 5_500_000, "y2": 600_000, "label": "pad:R5-1"}
    result = plan(extra_nm=1_000_000, obstacles=[pad])
    assert result["ok"] and result["bumps"] == 1
    xs = [p[0] for p in result["points_nm"][1:-1]]
    assert max(xs) <= 4_500_000 - 125_000 - 200_000 + 1 or min(xs) >= 5_500_000 + 125_000 + 200_000 - 1
    assert abs(length(result["points_nm"]) - 11_000_000) < 10
