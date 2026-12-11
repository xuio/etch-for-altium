"""ROUTE-DSL1D-A: opt-in push-and-shove kernel (owner H200), one level, on synthetic boards.

Board: N2 runs straight at y=5 between its pads; N1 (the head) runs from (3,6) to (17,6) above it, and keepout KA
(x 7..13, y 5.55..8) sits in its way. Walkaround must climb over KA; a shove dips under KA and pushes N2 down.
"""
from __future__ import annotations

import json
import math

import pytest

from etch_for_altium import copper_check
from etch_for_altium.design import DesignError
from etch_for_altium.design.route import BOTTOM, TOP, Placement, Routes, ViaStyle, at, compile_routes, pad

NM = 1_000_000
PADS = [("A.1", "N1", 3, 6, 0.4, 0.4), ("B.1", "N1", 17, 6, 0.4, 0.4),
        ("C.1", "N2", 1, 5, 0.6, 0.6), ("D.1", "N2", 19, 5, 0.6, 0.6)]
KA = [("KA", 7, 5.55, 13, 8)]


def _ctx(pads=PADS, keepouts=KA, outline=(0, 0, 20, 10), gap=0.2):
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


def _compile(build, ctx=None, **kw):
    ctx = ctx or _ctx()
    r = Routes(width="0.2mm", style="45-arc", vias={"v": ViaStyle("0.6mm", "0.3mm")}, **kw)
    build(r)
    return compile_routes(r, Placement.from_context(ctx), context=ctx)


def _net(ir, net):
    return next(res["members"] for res in ir["resources"] if res["net"] == net)


def _len(ms):
    tot = 0.0
    for m in ms:
        if m["kind"] == "track":
            tot += math.dist(m["start_nm"], m["end_nm"])
        elif m["kind"] == "arc":
            sweep = (m["end_angle_udeg"] - m["start_angle_udeg"]) % 360_000_000 or 360_000_000
            tot += m["radius_nm"] * math.radians(sweep / 1e6)
    return tot


def _blocking(ir, ctx=None):
    rows = copper_check.check([ir], [ctx or _ctx()])["rows"]
    return [r for r in rows if copper_check._blocking(r)]


def _octilinear(m):
    (x1, y1), (x2, y2) = m["start_nm"], m["end_nm"]
    dx, dy = abs(x2 - x1), abs(y2 - y1)
    return dx <= 2 or dy <= 2 or abs(dx - dy) <= 2


def _n2(r, **kw):
    r.path("N2", pad("C.1"), **kw).auto(pad("D.1"))


def _head(r, mode="shove"):
    r.path("N1", pad("A.1"), mode=mode).auto(pad("B.1"))


def test_line_shoved_aside_by_head():
    walk = _compile(lambda r: (_n2(r), _head(r, None)))
    ir = _compile(lambda r: (_n2(r), _head(r)))
    assert _blocking(walk) == [] and _blocking(ir) == []
    rec = ir["shove"][0]
    assert rec["net"] == "N1" and rec["status"] == "shoved", rec
    assert [d["net"] for d in rec["displaced"]] == ["N2"]
    assert _len(_net(ir, "N1")) < _len(_net(walk, "N1")) - NM  # dips under KA (14.63 mm) instead of climbing over it (15.91)
    n2 = _net(ir, "N2")
    assert n2 != _net(walk, "N2") and rec["displaced"][0]["delta_nm"] > 0
    tracks = [m for m in n2 if m["kind"] == "track"]
    assert all(_octilinear(m) for m in tracks) and any(m["kind"] == "arc" for m in n2)
    ends = [q for m in tracks for q in (m["start_nm"], m["end_nm"])]  # members are in canonical order
    assert [1 * NM, 5 * NM] in ends and [19 * NM, 5 * NM] in ends


def test_via_pushed_as_discrete_move():
    def n2(r, push):
        # pads are top SMD: a second (LLM-placed) via brings N2 back to the top layer before D.1
        (r.path("N2", pad("C.1")).auto(at("10mm", "5mm")).via("v", push=push).auto(at("18.2mm", "5mm"))
         .via("v").auto(pad("D.1")))
    ir = _compile(lambda r: (n2(r, True), _head(r)))
    assert _blocking(ir) == []
    rec = ir["shove"][0]
    assert rec["status"] == "shoved", rec
    moved = rec["displaced"][0]["vias_moved"]
    assert len(moved) == 1 and moved[0]["from_nm"] == [10 * NM, 5 * NM] and moved[0]["to_nm"] != [10 * NM, 5 * NM]
    vias = [m["at_nm"] for m in _net(ir, "N2") if m["kind"] == "via"]
    assert vias == [moved[0]["to_nm"], [18_200_000, 5 * NM]]
    pinned = _compile(lambda r: (n2(r, False), _head(r)))  # a via without push=True is the LLM's: it never moves
    assert _blocking(pinned) == [] and all(not d["vias_moved"] for d in pinned["shove"][0]["displaced"])
    assert _len(_net(ir, "N1")) < _len(_net(pinned, "N1"))  # pushing the via buys the head a shorter dip
    assert [m["at_nm"] for m in _net(pinned, "N2") if m["kind"] == "via"] == [[10 * NM, 5 * NM], [18_200_000, 5 * NM]]


def test_fixed_route_never_moves():
    walk = _compile(lambda r: (_n2(r, fixed=True), _head(r, None)))
    ir = _compile(lambda r: (_n2(r, fixed=True), _head(r)))
    assert ir["shove"][0]["status"] == "walkaround" and ir["shove"][0]["reason"]
    assert ir["resources"] == walk["resources"]


def test_waypoint_pinned_head_falls_back_with_reason():
    def n2(r):
        r.path("N2", pad("C.1")).auto(pad("D.1"), through=[at("10mm", "5mm")])
    walk = _compile(lambda r: (n2(r), _head(r, None)))
    ir = _compile(lambda r: (n2(r), _head(r)))
    rec = ir["shove"][0]
    assert rec["status"] == "walkaround" and "N2" in rec["reason"], rec
    assert ir["resources"] == walk["resources"]
    assert any("shove" in n for n in ir["notes"])


def test_pad_never_moves():
    pads = PADS[:3] + [("D.1", "N2", 10, 5, 0.6, 0.6)]  # N2 ends on a pad under KA
    ctx = _ctx(pads)
    walk = _compile(lambda r: (_n2(r), _head(r, None)), ctx)
    ir = _compile(lambda r: (_n2(r), _head(r)), ctx)
    assert _blocking(walk, ctx) == [] and _blocking(ir, ctx) == []
    # a shove may re-route N2 into its pad from another side, but the pad itself never moves
    ends = {tuple(p) for m in _net(ir, "N2") if m["kind"] == "track" for p in (m["start_nm"], m["end_nm"])}
    assert {(1 * NM, 5 * NM), (10 * NM, 5 * NM)} <= ends
    assert all(not d["vias_moved"] for d in ir["shove"][0]["displaced"])


def test_walkaround_default_byte_identical_and_net_mode():
    base = _compile(lambda r: (_n2(r), _head(r, None)))
    explicit = _compile(lambda r: (_n2(r), _head(r, "walkaround")))
    assert json.dumps(base, sort_keys=True) == json.dumps(explicit, sort_keys=True) and "shove" not in base
    by_net = _compile(lambda r: (_n2(r), _head(r, None)), modes={"N1": "shove"})
    again = _compile(lambda r: (_n2(r), _head(r)))
    assert json.dumps(by_net, sort_keys=True) == json.dumps(again, sort_keys=True)  # deterministic too


def test_mode_errors():
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm", mode="push")
    assert e.value.code == "ROUTE_MODE"
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm").path("N1", pad("A.1"), mode="bogus")
    assert e.value.code == "ROUTE_MODE"
    ctx = _ctx()
    r = Routes(width="0.2mm")
    _n2(r); _head(r)
    with pytest.raises(DesignError) as e:
        compile_routes(r, Placement.from_context(ctx), context=ctx, frozen=True)  # ROUTE-DSL1D-B: shove + lock works
    assert e.value.code == "ROUTE_LOCK_MODE"
