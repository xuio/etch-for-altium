"""ROUTE-DSL1B: the walkaround + hugging resolver behind ``Path.auto`` (owner H198), on synthetic boards."""
from __future__ import annotations

import json
import math

import pytest

from etch_for_altium import copper_check
from etch_for_altium.design import DesignError
from etch_for_altium.copper_ir import net_resource
from etch_for_altium.design.route import BOTTOM, TOP, Placement, Routes, at, compile_routes, pad

NM = 1_000_000


def _ctx(pads, keepouts=(), outline=(0, 0, 20, 10), gap=0.2):
    nets = sorted({p[1] for p in pads})
    return {
        "units": "mm", "board_outline_mm": list(outline),
        "layers": {"columns": ["name", "kind"], "rows": [[TOP, "signal"], [BOTTOM, "signal"]]},
        "pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"],
                 "rows": [[n, net, x, y, TOP, sx, sy, 0, "rect"] for n, net, x, y, sx, sy in pads]},
        "obstacles": {"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"],
                      "rows": [["keepout", None, TOP, l, b, r, t, ref] for ref, l, b, r, t in keepouts]},
        "rules": {"clearance": {"columns": ["net", "gap", "rule"], "rows": [[n, gap, "Clearance"] for n in nets]}},
    }


TWO = [("A.1", "N1", 2, 5, 1, 1), ("B.1", "N1", 18, 5, 1, 1)]
BLOCK = TWO + [("C.1", "N2", 10, 5, 2, 2)]


def _compile(ctx, build, style="45-arc"):
    r = Routes(width="0.2mm", style=style)
    build(r)
    return compile_routes(r, Placement.from_context(ctx), context=ctx)


def _members(ir):
    return [m for res in ir["resources"] for m in res["members"]]


def _blocking(ir, ctx):
    rows = copper_check.check([ir], [ctx])["rows"]
    return [r for r in rows if copper_check._blocking(r)]


def _octilinear(m):
    (x1, y1), (x2, y2) = m["start_nm"], m["end_nm"]
    dx, dy = abs(x2 - x1), abs(y2 - y1)
    return dx <= 2 or dy <= 2 or abs(dx - dy) <= 2


def test_straight_free_path_is_one_track():
    ctx = _ctx(TWO)
    ir = _compile(ctx, lambda r: r.path("N1", pad("A.1")).auto(pad("B.1")))
    ms = _members(ir)
    assert [(m["kind"], m["start_nm"], m["end_nm"]) for m in ms] == [("track", [2 * NM, 5 * NM], [18 * NM, 5 * NM])]
    assert _blocking(ir, ctx) == []


@pytest.mark.parametrize("style", ["45", "45-arc"])
def test_pad_in_the_way_walks_around_and_hugs(style):
    ctx = _ctx(BLOCK)
    ir = _compile(ctx, lambda r: r.path("N1", pad("A.1")).auto(pad("B.1")), style)
    ms = _members(ir)
    assert all(m["kind"] == "arc" or _octilinear(m) for m in ms)
    assert _blocking(ir, ctx) == []
    # hugging: the closest approach to C.1 (2 mm square at 10,5) is clearance + half width, within two grid steps
    core = ("rect", (9 * NM, 4 * NM, 11 * NM, 6 * NM))
    d = min(copper_check._core_dist(("seg", tuple(m["start_nm"]), tuple(m["end_nm"])), core)[0]
            for m in ms if m["kind"] == "track")
    assert 0.3 * NM <= d <= 0.3 * NM + 0.1 * NM + 2
    if style == "45-arc":
        assert any(m["kind"] == "arc" for m in ms)


def test_waypoint_is_honoured_in_order():
    ctx = _ctx(BLOCK)
    ir = _compile(ctx, lambda r: r.path("N1", pad("A.1")).auto(pad("B.1"), through=[at("10mm", "8mm")]))
    ends = [tuple(p) for m in _members(ir) if m["kind"] == "track" for p in (m["start_nm"], m["end_nm"])]
    assert (10 * NM, 8 * NM) in ends
    assert _blocking(ir, ctx) == []


def test_no_path_inside_outline_is_a_typed_error_naming_the_blocker():
    ctx = _ctx(TWO, keepouts=[("KO1", 9, 0, 11, 10)])
    with pytest.raises(DesignError) as e:
        _compile(ctx, lambda r: r.path("N1", pad("A.1")).auto(pad("B.1")))
    assert e.value.code == "ROUTE_UNSOLVABLE"
    assert "KO1" in str(e.value)


def test_waypoint_inside_an_obstacle_is_refused():
    ctx = _ctx(BLOCK)
    with pytest.raises(DesignError) as e:
        _compile(ctx, lambda r: r.path("N1", pad("A.1")).auto(pad("B.1"), through=[at("10mm", "5mm")]))
    assert e.value.code == "ROUTE_SOLVE_BLOCKED" and "C.1" in str(e.value)


def test_auto_needs_a_context():
    r = Routes(width="0.2mm")
    r.path("N1", pad("A.1")).auto(pad("B.1"))
    with pytest.raises(DesignError) as e:
        compile_routes(r, Placement.from_context(_ctx(TWO)))
    assert e.value.code == "ROUTE_SOLVE_CONTEXT"


def test_existing_copper_and_earlier_paths_are_obstacles():
    ctx = _ctx(TWO + [("D.1", "N3", 10, 1, 0.6, 0.6), ("D.2", "N3", 10, 7, 0.6, 0.6)])
    wall = {"resources": [net_resource("N3", [{"kind": "track", "layer": TOP, "width_nm": 200_000,
                                               "start_nm": [10 * NM, 1 * NM], "end_nm": [10 * NM, 7 * NM]}])]}
    r = Routes(width="0.2mm")
    r.path("N1", pad("A.1")).auto(pad("B.1"))
    ir = compile_routes(r, Placement.from_context(ctx), context=ctx, copper=[wall])
    ys = [p[1] for m in _members(ir) if m["kind"] == "track" for p in (m["start_nm"], m["end_nm"])]
    assert max(ys) > 7 * NM
    assert _blocking({"resources": ir["resources"] + wall["resources"]}, ctx) == []


def test_same_input_twice_is_byte_identical():
    ctx = _ctx(BLOCK)
    build = lambda r: r.path("N1", pad("A.1")).auto(pad("B.1"), through=[at("6mm", "8mm")])  # noqa: E731
    a, b = (json.dumps(_compile(ctx, build), sort_keys=True) for _ in range(2))
    assert a == b


def test_vias_declared_by_later_paths_are_reserved():
    """ROUTE-DSL1B2: a via a later path declares is an obstacle for earlier auto legs (BENCH1 cause of all new rows)."""
    from etch_for_altium.design.route import ViaStyle
    ctx = _ctx(TWO)
    r = Routes(width="0.2mm")
    r.vias["v"] = ViaStyle("0.6mm", "0.3mm")
    r.path("N1", pad("A.1")).auto(pad("B.1"))
    r.path("N3", at("10mm", "5mm"), TOP).via("v")
    ir = compile_routes(r, Placement.from_context(ctx), context=ctx)
    assert [b for b in _blocking(ir, ctx) if b["class"] in ("ShortCircuit", "Clearance")] == []
    n1 = [m for res in ir["resources"] if res["net"] == "N1" for m in res["members"] if m["kind"] == "track"]
    assert len(n1) > 1


def _res(net, *tracks, w=200_000):
    return net_resource(net, [{"kind": "track", "layer": TOP, "start_nm": list(a), "end_nm": list(b), "width_nm": w}
                              for a, b in tracks])


def test_copper_of_unsolved_nets_is_an_obstacle_and_solved_nets_are_replaced():
    """ROUTE-DSL1B5 fault A: the whole board's copper goes in; a re-solved net's old copper (N2 wall) is replaced,
    copper no path solves (N3 hand copper) stays an obstacle with its clearance."""
    ctx = _ctx(TWO + [("C.1", "N2", 6, 1, 1, 1), ("D.1", "N2", 14, 1, 1, 1),
                      ("E.1", "N3", 16, 2, 0.6, 0.6), ("F.1", "N3", 16, 8, 0.6, 0.6)])
    board = {"resources": [_res("N2", ((10_000_000, 300_000), (10_000_000, 9_700_000))),
                           _res("N3", ((16_000_000, 2_000_000), (16_000_000, 8_000_000)))]}
    r = Routes(width="0.2mm")
    r.path("N1", pad("A.1")).auto(pad("B.1"))
    r.path("N2", pad("C.1")).auto(pad("D.1"))
    ir = compile_routes(r, Placement.from_context(ctx), context=ctx, copper=[board])
    rows = copper_check.check([{"resources": ir["resources"] + [board["resources"][1]]}], [ctx])["rows"]
    assert [x for x in rows if copper_check._blocking(x) and x["class"] in ("Clearance", "ShortCircuit")] == []
    assert "open" not in ir


def test_open_net_is_reported_with_its_pad_islands():
    """ROUTE-DSL1B5 fault C: a net whose pads the run's copper leaves apart is named in reply["open"]."""
    ctx = _ctx(TWO + [("E.1", "N1", 10, 8, 1, 1)])
    ir = _compile(ctx, lambda r: r.path("N1", pad("A.1")).auto(pad("B.1")))
    assert ir["open"] == [{"net": "N1", "islands": [["A.1", "B.1"], ["E.1"]]}]
    assert any("N1 open (2 pad islands)" in n for n in ir["notes"])


def test_leg_ending_on_a_via_centre_joins_both_layers():
    from etch_for_altium.design.route import ViaStyle
    ctx = _ctx(TWO)
    r = Routes(width="0.2mm")
    r.vias["v"] = ViaStyle("0.6mm", "0.3mm")
    r.path("N1", pad("A.1")).auto(at("10mm", "5mm")).via("v").auto(at("16mm", "5mm")).via("v").auto(pad("B.1"))
    ir = compile_routes(r, Placement.from_context(ctx), context=ctx)
    assert "open" not in ir
