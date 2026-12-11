"""Route feasibility report (ROUTE-FEAS1, H223): advisory gap capacity, pin escape and per-edge path checks."""
import copy

import pytest

from etch_for_altium.design import DesignError
from etch_for_altium.design.feasibility import feasibility_text, route_feasibility
from test_design_route_resolve import BOTTOM, TOP, _ctx

# two crossing edges (N1 A.1-B.1, N2 C.1-D.1) that both pass x=10 at y=5
CROSS = [("A.1", "N1", 2, 3, 1, 1), ("B.1", "N1", 18, 7, 1, 1), ("C.1", "N2", 2, 7, 1, 1), ("D.1", "N2", 18, 3, 1, 1)]


def _gap_ctx(lo, hi):
    return _ctx(CROSS, keepouts=[("KS", 9.9, 0, 10.1, lo), ("KN", 9.9, hi, 10.1, 10)])


def test_narrow_gap_one_track_two_edges_is_over_by_one():
    rep = route_feasibility(_gap_ctx(4.65, 5.35))  # gap 0.7 mm: one 0.2 mm track + 0.2 mm clearance
    rows = [g for g in rep["gaps"] if g["between"] == ["KN", "KS"]]
    assert len(rows) == 1, rep["gaps"]
    g = rows[0]
    assert (g["layer"], g["capacity"], g["demand"], g["over"]) == (TOP, 1, 2, 1)
    assert g["code"] == "ROUTE_FEAS_GAP_OVER"
    assert sorted(e.split()[0] for e in g["edges"]) == ["N1", "N2"]
    assert rep["advisory"] is True and rep["summary"]["gaps_over"] == len(rep["gaps"])


def test_wide_gap_has_no_row():
    rep = route_feasibility(_gap_ctx(4.3, 5.7))  # gap 1.4 mm: three tracks fit
    assert not [g for g in rep["gaps"] if g["between"] == ["KN", "KS"]]


def _boxed_ctx():
    pads = [("P.1", "N1", 10, 5, 1, 1), ("Q.1", "N1", 17, 5, 1, 1)]
    ring = [("RW", 8.7, 3.7, 9.2, 6.3), ("RE", 10.8, 3.7, 11.3, 6.3),
            ("RS", 8.7, 3.7, 11.3, 4.2), ("RN", 8.7, 5.8, 11.3, 6.3)]
    return _ctx(pads, keepouts=ring)


def test_boxed_pad_escape_blocked_names_blocker_and_no_via_in_pad():
    rep = route_feasibility(_boxed_ctx(), edges=[("N1", "P.1", "Q.1")])
    esc = {r["pad"]: r for r in rep["escapes"]}
    assert esc["P.1"]["ok"] is False and esc["P.1"]["code"] == "ROUTE_FEAS_ESCAPE_BLOCKED"
    assert esc["P.1"]["blockers"] and set(esc["P.1"]["blockers"]) <= {"RW", "RE", "RS", "RN"}
    assert esc["Q.1"]["ok"] is True and esc["Q.1"]["by"] == "via site"
    x, y = esc["Q.1"]["via_site_mm"]
    assert max(abs(x - 17), abs(y - 5)) >= 0.8 - 1e-9  # outside the 1 mm pad by the via radius
    (e,) = rep["edges"]
    assert e["possible"] is False and e["code"] == "ROUTE_FEAS_NO_PATH"
    assert set(e["wall"]) & {"RW", "RE", "RS", "RN"}


def _wall_ctx(closed):
    ctx = _ctx([("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1)], keepouts=[("KW", 9.9, 0, 10.1, 10)])
    if closed:
        ctx["obstacles"]["rows"].append(["keepout", None, BOTTOM, 9.9, 0, 10.1, 10, "KWB"])
    return ctx


def test_closed_corridor_is_impossible_with_wall_named():
    rep = route_feasibility(_wall_ctx(True))
    (e,) = rep["edges"]
    assert e["possible"] is False and e["code"] == "ROUTE_FEAS_NO_PATH"
    assert set(e["wall"]) & {"KW", "KWB"}
    assert rep["summary"]["impossible"] == 1


def test_wall_names_the_movable_copper_whose_removal_opens_the_edge():
    """A fixed pad of another part closes Top (many hits) and a thin N2 track closes Bottom: the wall is the track
    (removing N2's copper opens the edge), not the most-hit pad (ROUTE-FEAS1C, BENCH1R west wall)."""
    ctx = _ctx([("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1), ("U9.1", "N3", 10, 5, 1, 10)])
    bridge = {"resources": [{"net": "N2", "members": [
        {"kind": "track", "layer": BOTTOM, "start_nm": [10_000_000, 0], "end_nm": [10_000_000, 10_000_000],
         "width_nm": 200_000}]}]}
    rep = route_feasibility(ctx, [bridge])
    (e,) = rep["edges"]
    assert e["possible"] is False and e["code"] == "ROUTE_FEAS_NO_PATH"
    assert e["wall"] == ["N2 track 0"] and e["wall_net"] == "N2"
    assert route_feasibility(ctx, [bridge])["report_sha256"] == rep["report_sha256"]


def test_open_edge_is_possible_through_a_via():
    rep = route_feasibility(_wall_ctx(False))
    (e,) = rep["edges"]
    assert e["possible"] is True and e["how"] == "search" and BOTTOM in e["layers"]
    clear = route_feasibility(_ctx([("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1)]))
    assert clear["edges"][0]["possible"] is True and clear["edges"][0]["how"] == "straight"


def test_report_is_deterministic_and_input_is_untouched():
    ctx = _boxed_ctx()
    before = copy.deepcopy(ctx)
    a = route_feasibility(ctx, edges=[("N1", "P.1", "Q.1")])
    b = route_feasibility(ctx, edges=[("N1", "P.1", "Q.1")])
    assert a == b and a["report_sha256"] == b["report_sha256"] and ctx == before
    assert "P.1" in feasibility_text(a)


def test_bad_input_is_route_feas_input():
    with pytest.raises(DesignError) as ei:
        route_feasibility({"nope": 1})
    assert ei.value.code == "ROUTE_FEAS_INPUT"
    with pytest.raises(DesignError) as ei:
        route_feasibility(_boxed_ctx(), edges=[("N1", "P.1", "Z.9")])
    assert ei.value.code == "ROUTE_FEAS_INPUT"
