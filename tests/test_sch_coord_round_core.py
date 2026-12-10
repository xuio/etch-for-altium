"""schematic.coords.round.plan pure core (SchCoordRoundCore via ProviderDataCli round-coords-plan)."""

from providerdata_cli import run_json

G = 100000  # 10 mil internal


def plan(points=(), wires=()):
    return run_json("round-coords-plan", {"grid": G, "points": list(points), "wires": list(wires)})


def test_on_grid_document_plans_nothing():
    result = plan([{"kind": "component", "id": "U1", "x": 2 * G, "y": -3 * G}], [{"id": "W1", "vertices": [[0, 0], [5 * G, 0]]}])
    assert result["off_grid_count"] == 0 and result["conflict_count"] == 0


def test_off_grid_point_and_vertex_snap_to_nearest_halves_away_from_zero():
    result = plan([{"kind": "port", "id": "P1", "x": G + G // 2, "y": -(G + G // 2)}], [{"id": "W1", "vertices": [[0, 0], [3 * G + 40000, 0]]}])
    assert result["points"] == [{"kind": "port", "id": "P1", "from": [150000, -150000], "to": [200000, -200000]}]
    assert result["wire_vertices"] == [{"id": "W1", "index": 2, "from": [340000, 0], "to": [300000, 0]}]
    assert result["conflict_count"] == 0


def test_snap_that_collapses_a_segment_is_a_conflict():
    result = plan(wires=[{"id": "W1", "vertices": [[0, 0], [20000, 0]]}])
    assert [c["code"] for c in result["conflicts"]] == ["SEGMENT_COLLAPSED"]


def test_snap_that_overlaps_two_wires_is_a_conflict():
    wires = [{"id": "A", "vertices": [[0, 0], [5 * G, 0]]}, {"id": "B", "vertices": [[G, 30000], [4 * G, 30000]]}]
    result = plan(wires=wires)
    assert [c["code"] for c in result["conflicts"]] == ["WIRE_OVERLAP"]


def test_snap_that_lands_a_wire_end_on_another_wire_is_a_new_touch():
    wires = [{"id": "A", "vertices": [[0, 0], [5 * G, 0]]}, {"id": "B", "vertices": [[2 * G, 3 * G], [2 * G, 30000]]}]
    result = plan(wires=wires)
    assert [c["code"] for c in result["conflicts"]] == ["WIRE_NEW_TOUCH"]


def test_existing_touch_is_not_a_conflict():
    wires = [{"id": "A", "vertices": [[0, 0], [5 * G, 0]]}, {"id": "B", "vertices": [[2 * G, 3 * G + 1], [2 * G, 0]]}]
    assert plan(wires=wires)["conflict_count"] == 0
