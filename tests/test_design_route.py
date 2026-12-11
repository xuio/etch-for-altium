"""ROUTE-DSL1A: typed route source compiled to canonical copper IR (anchors, units, corners, vias, part moves)."""
from __future__ import annotations

import math

import pytest

from etch_for_altium.design import DesignError
from etch_for_altium.design.route import (BOTTOM, TOP, Placement, Routes, ViaStyle, at, compile_routes, mark, pad)

MM = 1_000_000


def _placement():
    return Placement({"U1.1": [(0, 0)], "R1.1": [(5 * MM, 3 * MM)], "R1.2": [(6 * MM, 3 * MM)],
                      "S1.2": [(10 * MM, 0), (12 * MM, 0)]})


def _members(ir, net):
    return [r for r in ir["resources"] if r["net"] == net][0]["members"]


def _ends(members):
    pts = []
    for m in members:
        if m["kind"] == "track":
            pts += [tuple(m["start_nm"]), tuple(m["end_nm"])]
    return pts


def test_anchor_resolution_pad_and_offset():
    rt = Routes(width="0.2mm", style="45")
    rt.path("N1", pad("U1.1")).to(pad("R1.1"))
    rt.path("N2", pad("S1.2#1").off("0mm", "-1mm")).to(pad("S1.2#0"))
    ir = compile_routes(rt, _placement())
    ends = _ends(_members(ir, "N1"))
    assert (0, 0) in ends and (5 * MM, 3 * MM) in ends
    assert (12 * MM, -1 * MM) in _ends(_members(ir, "N2")) and (10 * MM, 0) in _ends(_members(ir, "N2"))


@pytest.mark.parametrize("bad", [1, 1.5, "1", "abc"])
def test_bare_numbers_refused(bad):
    rt = Routes(width="0.2mm")
    with pytest.raises(DesignError) as e:
        rt.path("N1", pad("U1.1")).go("E", bad)
    assert e.value.code in {"BARE_LENGTH", "FLOAT_QUANTITY", "LENGTH_SYNTAX"}
    with pytest.raises(DesignError):
        at(5, "1mm")
    with pytest.raises(DesignError):
        Routes(width=0.2)


def test_45_arc_corner_default_and_shrink():
    rt = Routes(width="0.2mm")  # default style 45 deg with arc corners (H197), radius 0.4 mm
    rt.path("N1", pad("U1.1")).to(pad("R1.1"))
    arcs = [m for m in _members(compile_routes(rt, _placement()), "N1") if m["kind"] == "arc"]
    assert len(arcs) == 1 and arcs[0]["radius_nm"] == 400_000
    plain = Routes(width="0.2mm", style="45")
    plain.path("N1", pad("U1.1")).to(pad("R1.1"))
    ms = _members(compile_routes(plain, _placement()), "N1")
    assert [m["kind"] for m in ms] == ["track", "track"]
    short = Routes(width="0.2mm", arc_radius="2mm")
    short.path("N1", pad("U1.1")).go("E", "0.5mm").go("N", "3mm")
    ir = compile_routes(short, _placement())
    arc = [m for m in _members(ir, "N1") if m["kind"] == "arc"][0]
    assert arc["radius_nm"] < 2 * MM and any("reduced" in n for n in ir["notes"])


def test_direction_words_and_angles():
    rt = Routes(width="0.2mm", style="any")
    rt.path("N1", pad("U1.1")).go("N", "1mm").go(45, "1mm").go("W", "2mm")
    ends = _ends(_members(compile_routes(rt, _placement()), "N1"))
    d = round(MM / math.sqrt(2))
    near = lambda p: any(abs(p[0] - q[0]) <= 10 and abs(p[1] - q[1]) <= 10 for q in ends)  # IR grid 10 nm
    assert near((0, MM)) and near((d, MM + d)) and near((d - 2 * MM, MM + d))


def test_part_shift_moves_route():
    rt = Routes(width="0.2mm")
    rt.path("N1", pad("U1.1")).y("3mm").to(pad("R1.2"))
    base = compile_routes(rt, _placement())
    moved = compile_routes(rt, _placement().moved("R1", "0.5mm", "0mm"))
    assert (6 * MM, 3 * MM) in _ends(_members(base, "N1"))
    assert (6_500_000, 3 * MM) in _ends(_members(moved, "N1"))
    assert (6 * MM, 3 * MM) not in _ends(_members(moved, "N1"))


def test_layer_change_via_named_style():
    rt = Routes(width="0.2mm", style="45", vias={"sig": ViaStyle("0.6mm", "0.3mm", tent=True)})
    rt.path("N1", pad("U1.1")).go("E", "2mm").via("sig").go("N", "2mm").mark("t").to(pad("R1.1"))
    rt.path("N1", mark("N1.t")).go("NW", "1mm")
    ms = _members(compile_routes(rt, _placement()), "N1")
    vias = [m for m in ms if m["kind"] == "via"]
    assert len(vias) == 1 and vias[0]["at_nm"] == [2 * MM, 0] and vias[0]["diameter_nm"] == 600_000
    assert vias[0]["hole_diameter_nm"] == 300_000 and vias[0].get("tent_top") and vias[0].get("tent_bottom")
    layers = {(tuple(m["start_nm"]), tuple(m["end_nm"])): m["layer"] for m in ms if m["kind"] == "track"}
    assert layers[((0, 0), (2 * MM, 0))] == TOP
    assert layers[((2 * MM, 0), (2 * MM, 2 * MM))] == BOTTOM
    at_t = [k for k, lay in layers.items() if (2 * MM, 2 * MM) in k and lay == BOTTOM]
    assert len(at_t) == 3  # riser, onward leg and the branch from the mark
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm").path("N1", pad("U1.1")).via("nope")
    assert e.value.code == "VIA_STYLE_UNKNOWN"


def test_escape_hatch_exact_coordinate_no_bend():
    rt = Routes(width="0.2mm", style="45")
    rt.path("N1", pad("U1.1")).at("1mm", "0.3mm").to(pad("R1.1"))
    ends = _ends(_members(compile_routes(rt, _placement()), "N1"))
    assert ((0, 0) in ends) and ((MM, 300_000) in ends)


def test_width_from_rules_and_unknown_pad():
    ctx = {"rules": {"width": {"columns": ["net", "layer", "min", "preferred", "max", "rule"],
                               "rows": [["N1", "*", 0.3, 0.35, 1, "W"]]}}}
    rt = Routes(width="0.2mm")
    rt.path("N1", pad("U1.1")).go("E", "1mm")
    rt.path("N2", pad("U1.1")).go("W", "1mm")
    ir = compile_routes(rt, _placement(), rules=ctx["rules"])
    assert _members(ir, "N1")[0]["width_nm"] == 350_000 and _members(ir, "N2")[0]["width_nm"] == 200_000
    bad = Routes(width="0.2mm")
    bad.path("N1", pad("Q9.1")).go("E", "1mm")
    with pytest.raises(DesignError) as e:
        compile_routes(bad, _placement())
    assert e.value.code == "ROUTE_ANCHOR_UNKNOWN"


def test_from_context_and_deterministic():
    ctx = {"pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"],
                    "rows": [["U1.1", "N1", 0.0, 0.0, "Top Layer", 1, 1, 0, "rect"],
                             ["R1.1", "N1", 5.0, 3.0, "Top Layer", 1, 1, 0, "rect"]]},
           "obstacles": {"columns": ["kind", "net", "layer", "l", "b", "r", "t", "ref"],
                         "rows": [["pad", "N9", "Top Layer", 1.0, 2.0, 2.0, 3.0, "S1.2"],
                                  ["pad", "N9", "Top Layer", 3.0, 2.0, 4.0, 3.0, "S1.2"]]}}
    rt = Routes(width="0.2mm")
    rt.path("N1", pad("U1.1")).to(pad("R1.1"))
    a = compile_routes(rt, Placement.from_context(ctx))
    assert a == compile_routes(rt, Placement.from_context(ctx))
    assert a["resources"][0]["schema"] and a["resources"][0]["address"]
    assert Placement.from_context(ctx).pad("S1.2#1") == (3_500_000, 2_500_000)


def test_diagonal_go_lands_on_exact_45_grid_point():
    # ROUTE-DSL1A2: Bench1 source written with 4-decimal diagonal lengths ("1.2728mm" ~ 0.9 mm * sqrt 2) put the
    # vias after them 10-30 nm off the hand vias; 6 decimals land exactly on the 10 nm IR grid. Pins that contract.
    r = Routes(width="0.2mm", style="45", vias={"v": ViaStyle("0.6mm", "0.3mm")})
    r.path("N", pad("U1.1")).go("NE", "1.272792mm").go("SW", "0.141421mm").go(-45, "0.848528mm").via("v")
    ms = _members(compile_routes(r, _placement()), "N")
    assert set(_ends(ms)) == {(0, 0), (900_000, 900_000), (800_000, 800_000), (1_400_000, 200_000)}
    assert [m["at_nm"] for m in ms if m["kind"] == "via"] == [[1_400_000, 200_000]]
    assert all(c % 10 == 0 for m in ms if m["kind"] == "track" for c in m["start_nm"] + m["end_nm"])
    r2 = Routes(width="0.2mm", style="45")
    r2.path("N", pad("U1.1")).go("NE", "1.2728mm")
    (x, y), = [tuple(m["end_nm"]) for m in _members(compile_routes(r2, _placement()), "N")]
    assert x == y and x % 10 == 0 and abs(x - 900_000) <= 50


def test_path_opening_with_via_places_it_and_continues_on_other_layer():
    # ROUTE-DSL1A2: a branch that starts at an existing via is written path(at(...)).via(); the via is emitted
    # once at the start and the path continues on the far layer (Bench1 lost 5 hand vias without it).
    r = Routes(width="0.2mm", vias={"v": ViaStyle("0.6mm", "0.3mm")})
    r.path("N", at("2mm", "2mm")).via("v").x("4mm")
    r.path("N", at("2mm", "2mm"), BOTTOM).y("5mm")
    ms = _members(compile_routes(r, _placement()), "N")
    assert [m["at_nm"] for m in ms if m["kind"] == "via"] == [[2 * MM, 2 * MM]]
    assert [m["layer"] for m in ms if m["kind"] == "track"] == [BOTTOM, BOTTOM]
