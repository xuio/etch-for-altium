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


def _track(net, x):
    return {"net": net, "members": [{"kind": "track", "layer": BOTTOM, "start_nm": [x, 0], "end_nm": [x, 10_000_000],
                                     "width_nm": 200_000}]}


def test_multi_net_wall_is_one_wall_naming_both_nets():
    """Top closed by a fixed pad, Bottom by two tracks of N2 and N4 side by side: no single net's copper opens the
    edge, the pair does; one wall row names both nets and the pieces of both (ROUTE-FEAS2, SWDIO cut)."""
    ctx = _ctx([("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1), ("U9.1", "N3", 10, 5, 1, 10)])
    doc = {"resources": [_track("N2", 9_000_000), _track("N4", 11_000_000)]}
    rep = route_feasibility(ctx, [doc])
    (e,) = rep["edges"]
    assert e["possible"] is False and e["code"] == "ROUTE_FEAS_NO_PATH"
    assert e["wall_nets"] == ["N2", "N4"] and "wall_net" not in e
    assert sorted(e["wall"]) == ["N2 track 0", "N4 track 0"]
    assert "wall nets N2+N4" in rep["text"]
    single = route_feasibility(ctx, [{"resources": [_track("N2", 9_000_000)]}])["edges"][0]
    assert single["wall_net"] == "N2" and single["wall_nets"] == ["N2"]


def _via_doc(net, x, y):
    return {"resources": [{"net": net, "members": [{"kind": "via", "at_nm": [x, y], "diameter_nm": 600_000,
                                                    "hole_nm": 300_000}]}]}


def test_via_is_an_edge_target():
    """An edge may end on a via of its net (its copper label, or a free via site via@X,Y in mm): the via reaches
    every signal layer, so a Top wall is passed on Bottom; no escape row for a via end (X1.6#2-fv, ROUTE-FEAS1C)."""
    ctx = _ctx([("A.1", "N1", 2, 5, 1, 1)], keepouts=[("KW", 9.9, 0, 10.1, 10)])
    rep = route_feasibility(ctx, [_via_doc("N1", 18_000_000, 5_000_000)], edges=[("N1", "A.1", "N1 via 0")])
    (e,) = rep["edges"]
    assert (e["from"], e["to"], e["possible"]) == ("A.1", "N1 via 0", True) and BOTTOM in e["layers"]
    assert [r["pad"] for r in rep["escapes"]] == ["A.1"]
    site = route_feasibility(ctx, edges=[("N1", "A.1", "via@18,5")])["edges"][0]
    assert site["possible"] is True and site["to"] == "via@18,5" and site["length_mm"] == 16.0
    with pytest.raises(DesignError) as exc:
        route_feasibility(ctx, [_via_doc("N2", 18_000_000, 5_000_000)], edges=[("N1", "A.1", "N2 via 0")])
    assert exc.value.code == "ROUTE_FEAS_INPUT"


# ---------------------------------------------------------------- ROUTE-FEAS3 (BENCH1R-4N tool feedback)
def _bridge(*xs, net="N2"):
    return {"resources": [{"net": net, "members": [
        {"kind": "track", "layer": BOTTOM, "start_nm": [x, 0], "end_nm": [x, 10_000_000], "width_nm": 200_000}
        for x in xs]}]}


def test_wall_names_every_object_on_the_path_not_only_the_first():
    """Two N2 tracks lie on top of each other across Bottom: every step of the path hits both, the old wall named only
    the first (index order) and removing it left the edge closed (4N: OSC_IN via 0 alone was not enough). The wall
    names both and removing exactly the wall opens the edge (``wall_opens``)."""
    ctx = _ctx([("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1), ("U9.1", "N3", 10, 5, 1, 10)])
    rep = route_feasibility(ctx, [_bridge(10_000_000, 10_050_000)])
    (e,) = rep["edges"]
    assert e["possible"] is False and sorted(e["wall"]) == ["N2 track 0", "N2 track 1"], e
    assert e["wall_opens"] is True
    one = route_feasibility(ctx, [_bridge(10_050_000)])["edges"][0]  # the first wall piece removed
    assert one["possible"] is False and one["wall"] == ["N2 track 0"]


def _shared_ctx(lo, hi):
    ctx = _gap_ctx(lo, hi)
    ctx["obstacles"]["rows"].append(["keepout", None, BOTTOM, 9.9, 0, 10.1, 10, "KWB"])
    return ctx


def test_two_edges_sharing_the_only_gap_get_a_shared_gap_note():
    """N1 and N2 each pass the one-track Top gap alone (Bottom closed): both "possible", but not together. Each
    row says so (4N: NRST and OSC_OUT through the one C12-north gap)."""
    rep = route_feasibility(_shared_ctx(4.65, 5.35))
    rows = {r["net"]: r for r in rep["edges"]}
    assert rows["N1"]["possible"] is True and rows["N2"]["possible"] is True
    for net, other in (("N1", "N2 C.1-D.1"), ("N2", "N1 A.1-B.1")):
        (s,) = rows[net]["shared_gap"]
        assert s["code"] == "ROUTE_FEAS_SHARED_GAP" and s["layer"] == TOP and s["between"] == ["KN", "KS"]
        assert s["with"] == [other] and s["capacity"] == 1 and s["gap_mm"] == pytest.approx(0.7)
    assert rep["summary"]["shared_gap"] == 2
    assert f"shared gap {TOP} KN | KS" in rep["text"]


def test_wide_gap_has_no_shared_gap_note():
    rep = route_feasibility(_shared_ctx(4.3, 5.7))
    assert all(r["possible"] is True and "shared_gap" not in r for r in rep["edges"])
    assert rep["summary"]["shared_gap"] == 0


def test_object_keys_survive_removing_another_object():
    """Labels are member-list indices: removing N2's first track on a copy shifts the wall from 'N2 track 1' to
    'N2 track 0'. The content key (net, kind, layer, geometry) stays the same."""
    ctx = _ctx([("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1), ("U9.1", "N3", 10, 5, 1, 10)])
    far = {"kind": "track", "layer": BOTTOM, "start_nm": [1_000_000, 9_000_000], "end_nm": [3_000_000, 9_000_000],
           "width_nm": 200_000}
    full = _bridge(10_000_000)
    full["resources"][0]["members"].insert(0, far)
    a = route_feasibility(ctx, [full])["edges"][0]
    b = route_feasibility(ctx, [_bridge(10_000_000)])["edges"][0]
    assert a["wall"] == ["N2 track 1"] and b["wall"] == ["N2 track 0"]
    assert a["wall_keys"] == b["wall_keys"] == [f"N2 track {BOTTOM} 10.000,0.000>10.000,10.000"]


def _sites(rep, pad):
    return next(r for r in rep["via_sites"] if r["pad"] == pad)


def test_via_sites_use_board_frame_pad_size_of_a_rotated_pad():
    """A pad turned 90 degrees: the context's size_x / size_y are already in board orientation (0.4 wide, 1.6 tall).
    A via whose hole clears the pad sits 0.4 mm west / east; swapping the sizes (BENCH1R-4O's tool bug) would put
    the nearest site 0.4 mm north / south instead."""
    ctx = _ctx([("R.1", "N1", 10, 5, 0.4, 1.6), ("S.1", "N1", 17, 5, 1, 1)])
    ctx["pads"]["rows"][0][7] = 90
    s = _sites(route_feasibility(ctx, edges=[("N1", "R.1", "S.1")]), "R.1")
    assert s["code"] == "ROUTE_FEAS_VIA_SITES" and s["count"] > 0
    assert (s["via_d_mm"], s["hole_mm"]) == (0.6, 0.3)
    assert s["nearest_mm"] == [9.6, 5.0] and s["nearest_dist_mm"] == pytest.approx(0.4)
    assert s["contact"] == ["R.1"]  # the annulus overlaps its own pad: allowed


def test_via_site_touching_an_own_net_pad_is_legal():
    """P.1 is boxed in by other-net keepouts; the only free row lies between P.1 and the own-net pad T.1, where the
    via annulus touches both pads (holes outside them). Contact with own-net pads is allowed."""
    ring = [("RW", 8.7, 3.7, 9.2, 7.1), ("RE", 10.8, 3.7, 11.3, 7.1), ("RS", 8.7, 3.7, 11.3, 4.2),
            ("RN", 8.7, 6.6, 11.3, 7.1)]
    ctx = _ctx([("P.1", "N1", 10, 5, 1, 1), ("T.1", "N1", 10, 6.2, 1, 0.6), ("Q.1", "N1", 17, 5, 1, 1)],
               keepouts=ring)
    s = _sites(route_feasibility(ctx, edges=[("N1", "P.1", "Q.1")]), "P.1")
    assert s["count"] > 0, s
    assert s["nearest_mm"] == [10.0, 5.7] and s["contact"] == ["P.1", "T.1"]
    assert {k for r in s["refused"] for k in r["blocker_keys"]} <= {"RW", "RE", "RS", "RN", "T.1"}  # T.1: hole in pad


def test_refused_via_site_names_its_blocker_key():
    """An N2 track on Bottom east of P.1: the east sites are refused (a via spans every signal layer) and name the
    track by its content key; the nearest legal site is west."""
    ctx = _ctx([("P.1", "N1", 10, 5, 1, 1), ("Q.1", "N1", 17, 5, 1, 1)])
    s = _sites(route_feasibility(ctx, [_bridge(10_900_000)], edges=[("N1", "P.1", "Q.1")]), "P.1")
    key = f"N2 track {BOTTOM} 10.900,0.000>10.900,10.000"
    assert s["nearest_mm"] == [9.3, 5.0]
    assert s["refused"][0]["at_mm"] == [10.7, 5.0] and s["refused"][0]["blocker_keys"] == [key]
    assert s["refused_by"][key] == s["refused_count"] > 0
