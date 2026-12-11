"""ROUTE-VERIFY1: compile_routes verifies every emitted member (hand legs .go / .via included) against the obstacle
field and refuses an offending path per edge instead of returning copper the copper check calls a short."""
from __future__ import annotations

import json

from etch_for_altium import copper_check
from etch_for_altium.copper_ir import net_resource
from etch_for_altium.design.route import Placement, Routes, ViaStyle, compile_routes, pad

from test_design_route_resolve import NM, _ctx

PADS = [("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1), ("C.1", "N2", 10, 8, 1, 1)]
# a foreign N2 track crossing the board top to bottom at x = 10 mm (input copper of a net this run does not solve)
WALL = {"resources": [net_resource("N2", [{"kind": "track", "layer": "Top Layer", "width_nm": 200_000,
                                            "start_nm": [10 * NM, 1 * NM], "end_nm": [10 * NM, 9 * NM]}])]}


def _routes():
    return Routes(width="0.2mm", style="45", vias={"v": ViaStyle("0.6mm", "0.3mm")})


def _compile(build, copper=(WALL,), ctx=None):
    ctx = ctx or _ctx(PADS)
    r = _routes()
    build(r)
    return compile_routes(r, Placement.from_context(ctx), context=ctx, copper=copper)


def _nets(ir):
    return sorted(res["net"] for res in ir["resources"] if res["members"])


def _shorts(ir, copper=(WALL,)):
    rows = copper_check.check([*copper, {"resources": ir["resources"]}], [_ctx(PADS)])["rows"]
    return [r for r in rows if r["class"] in ("ShortCircuit", "Clearance")]


def test_hand_go_leg_crossing_a_foreign_track_is_refused_per_edge():
    ir = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "16mm"))
    assert ir["refused"] == [{"code": "ROUTE_VERIFY_SHORT", "edge": "N1 path 0", "net": "N1", "path": 0,
                              "member": "N1 track 0", "object": "N2 track 0", "gap_nm": -200_000,
                              "required_nm": 200_000}]
    assert _nets(ir) == [] and _shorts(ir) == []
    assert any("N1 path 0: refused" in n for n in ir["notes"])


def test_hand_stub_before_an_auto_leg_is_verified_too():
    # the .go stub crosses the wall; the auto leg from its end would be fine on its own
    ir = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "9mm").auto(pad("B.1")))
    assert [x["code"] for x in ir["refused"]] == ["ROUTE_VERIFY_SHORT"]
    assert ir["refused"][0]["object"] == "N2 track 0" and _shorts(ir) == []


def test_hand_via_inside_the_clearance_of_foreign_copper_is_refused():
    # via (r 0.3 mm) at x = 9.5 mm: its edge 9.8 mm is 0.1 mm from the wall copper edge at 9.9 mm (clearance 0.2)
    ir = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "7.5mm").via("v"))
    (ref,) = ir["refused"]
    assert ref["code"] == "ROUTE_VERIFY_CLEARANCE" and ref["member"] == "N1 via 1"
    assert ref["object"] == "N2 track 0" and 0 < ref["gap_nm"] < ref["required_nm"] == 200_000
    assert abs(ref["gap_nm"] - 100_000) <= 2
    assert _nets(ir) == [] and _shorts(ir) == []


def test_a_via_is_judged_on_every_layer():
    wall = {"resources": [net_resource("N2", [{"kind": "track", "layer": "Bottom Layer", "width_nm": 200_000,
                                                "start_nm": [10 * NM, 1 * NM], "end_nm": [10 * NM, 9 * NM]}])]}
    ir = _compile(lambda r: r.path("N1", pad("A.1")).go("E", "8mm").via("v"), copper=(wall,))
    assert [x["object"] for x in ir["refused"]] == ["N2 track 0"]


def test_the_later_path_is_refused_and_the_earlier_one_kept():
    def build(r):
        r.path("N2", pad("C.1")).go("S", "6mm")  # x = 10, y 8 -> 2
        r.path("N1", pad("A.1")).go("E", "16mm")  # crosses it at (10, 5)
    ir = _compile(build, copper=())
    assert [(x["edge"], x["object"]) for x in ir["refused"]] == [("N1 path 1", "N2 track 0")]
    assert _nets(ir) == ["N2"] and _shorts(ir, copper=()) == []


def test_only_the_offending_path_of_a_net_is_dropped():
    def build(r):
        r.path("N1", pad("A.1")).go("E", "2mm")
        r.path("N1", pad("B.1")).go("W", "16mm")  # crosses the wall
    ir = _compile(build)
    assert [x["edge"] for x in ir["refused"]] == ["N1 path 1"]
    (res,) = ir["resources"]
    assert [(m["start_nm"], m["end_nm"]) for m in res["members"]] == [([2 * NM, 5 * NM], [4 * NM, 5 * NM])]


def test_clean_hand_routes_keep_their_reply_byte_identical():
    def build(r):
        r.path("N1", pad("A.1")).go("E", "2mm").via("v").go("E", "2mm")
    with_ctx = _compile(build)
    r = _routes()
    build(r)
    bare = compile_routes(r, Placement.from_context(_ctx(PADS)))
    assert "refused" not in with_ctx
    assert json.dumps(with_ctx, sort_keys=True) == json.dumps(bare, sort_keys=True)


def test_solved_net_input_copper_is_replaced_not_an_obstacle():
    # input copper of a net this run solves (an auto leg) is dropped from the field for every net: an N2 hand leg
    # across old N1 copper passes, so the caller must apply the reply as a replacement of N1's copper
    old = {"resources": [net_resource("N1", [{"kind": "track", "layer": "Top Layer", "width_nm": 200_000,
                                               "start_nm": [15 * NM, 6 * NM], "end_nm": [15 * NM, 9 * NM]}])]}
    def build(r):
        r.path("N1", pad("A.1")).auto(pad("B.1"))
        r.path("N2", pad("C.1")).go("E", "7mm")
    ir = _compile(build, copper=(old,))
    assert "refused" not in ir and _nets(ir) == ["N1", "N2"]
    kept = _compile(lambda r: r.path("N2", pad("C.1")).go("E", "7mm"), copper=(old,))
    assert [x["object"] for x in kept["refused"]] == ["N1 track 0"]  # N1 not solved: its copper stays an obstacle
