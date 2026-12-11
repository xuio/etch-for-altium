"""SHOVE-PAIR-ML1: a diff pair whose members have more than one leg (a via each) is shoved as one unit, leg by leg
with the pair gap kept; a pair that cannot move is refused whole (no partial pair) with the blocker named."""
from __future__ import annotations

import math

from etch_for_altium.design.header import DiffPair
from etch_for_altium.design.route import BOTTOM, TOP, Placement, Routes, ViaStyle, at, compile_routes, pad
from test_design_route_shove import NM, PADS, _blocking, _ctx, _head, _net

# N2 and N2N leave their Bottom pads (C.1, G.1) on Bottom to a via each (staggered: N2 at (2, 5), N2N at (2.5, 4.4)),
# then run on Top (y 5 and y 4.4: 0.6 mm centre gap, 0.4 mm vias) to their Top pads. The head N1 dips under KA into
# leg 1 of the pair; KP leaves room under the pair, but not under N2 alone (N2N is in the way).
ML_PADS = PADS[:3] + [("D.1", "N2", 19, 5, 0.6, 0.6), ("G.1", "N2N", 1.2, 3.9, 0.3, 0.3),
                      ("H.1", "N2N", 18, 4.4, 0.3, 0.3)]
ML_LIM = {"max_displacement": "2mm"}


def _ml_ctx(keepouts, extra=()):
    ctx = _ctx(ML_PADS + list(extra), keepouts)
    for row in ctx["pads"]["rows"]:
        if row[0] in ("C.1", "G.1"):
            row[4] = BOTTOM
        if row[0] == "A.1":  # the head starts 2.5 mm right of the pair's vias
            row[2] = 5
    return ctx


def _ml_pair(r, head=True, fixed=False):
    r.path("N2", pad("C.1"), layer=BOTTOM).auto(at("2mm", "5mm")).via("v").auto(pad("D.1"))
    r.path("N2N", pad("G.1"), layer=BOTTOM).auto(at("2.5mm", "4.4mm")).via("v").auto(pad("H.1"))
    if fixed:  # fixed copper 0.5 mm under N2N (y 3.9): the pair has no room to go down
        r.path("N3", pad("E.1"), fixed=True).go("E", "15mm")
    if head:
        _head(r)


def _run(ctx, fixed=False, **kw):
    r = Routes(width="0.2mm", style="45", vias={"v": ViaStyle("0.4mm", "0.2mm")}, shove_limits=ML_LIM, **kw)
    _ml_pair(r, fixed=fixed)
    return compile_routes(r, Placement.from_context(ctx), context=ctx)


def _seg(p, a, b):
    (ax, ay), (bx, by) = a, b
    dx, dy = bx - ax, by - ay
    t = 0.0 if dx == dy == 0 else max(0.0, min(1.0, ((p[0] - ax) * dx + (p[1] - ay) * dy) / (dx * dx + dy * dy)))
    return math.dist(p, (ax + t * dx, ay + t * dy))


def _tracks(ms, layer):
    return [m for m in ms if m["kind"] == "track" and m["layer"] == layer]


# N2 alone cannot dive under N2N. Top 3.7 (SHOVE-PAIR-ML2; was 3.75): with the head at y 5.1, 3.75 left the pair
# centreline a 0.05 mm corridor (y 4.35..4.4), so the solver took the 3.95 mm detour over KA; 3.7 leaves 0.1 mm.
KP = ("KP", 0.5, 0, 19.5, 3.7)


def test_two_leg_pair_shoved_as_one_unit_keeps_gap_on_both_legs():
    ctx = _ml_ctx([("KA", 7, 5.45, 13, 8), KP])
    alone = _run(ctx)
    assert alone["shove"][0]["status"] == "walkaround", alone["shove"][0]  # N2 alone: N2N is in the way
    ir = _run(ctx, pairs=[DiffPair("P", "N2", "N2N")])
    rec = ir["shove"][0]
    assert rec["status"] == "shoved", rec
    assert sorted(d["net"] for d in rec["displaced"]) == ["N2", "N2N"]
    assert {d.get("pair") for d in rec["displaced"]} == {"P"}
    assert ir.get("refused", []) == [], ir.get("refused")
    p, n = _net(ir, "N2"), _net(ir, "N2N")
    assert n != _net(alone, "N2N") and p != _net(alone, "N2")
    # vias stay where the author put them; the Bottom legs (leg 0, not hit) are byte-identical
    for net, at_ in (("N2", [2_000_000, 5_000_000]), ("N2N", [2_500_000, 4_400_000])):
        vias = [m for m in _net(ir, net) if m["kind"] == "via"]
        assert [v["at_nm"] for v in vias] == [at_], vias
        assert _tracks(_net(ir, net), BOTTOM) == _tracks(_net(alone, net), BOTTOM)
    # leg 1 (Top): every N2N segment midpoint runs at the 0.6 mm centre gap to N2 where both are coupled
    pt = _tracks(p, TOP)
    coupled = 0
    for m in _tracks(n, TOP):
        mid = [(a + b) / 2 for a, b in zip(m["start_nm"], m["end_nm"])]
        if mid[0] > 17.8 * NM or mid[0] < 2.7 * NM:  # the staggered via ends and the pad ends are not coupled
            continue
        d = min(_seg(mid, q["start_nm"], q["end_nm"]) for q in pt)
        assert abs(d - 0.6 * NM) <= 10_000, (mid, d)
        coupled += 1
    assert coupled >= 3
    assert _blocking(ir, ctx) == []


def test_two_leg_pair_against_fixed_copper_refused_whole_with_blocker():
    ctx = _ml_ctx([("KA", 7, 5.45, 13, 8)], [("E.1", "N3", 3, 3.9, 0.3, 0.3)])
    pairs = [DiffPair("P", "N2", "N2N")]
    ir = _run(ctx, fixed=True, pairs=pairs)
    rec = ir["shove"][0]
    assert rec["status"] == "walkaround", rec
    assert "N3" in rec["reason"] and "pair P" in rec["reason"], rec["reason"]
    assert rec["displaced"] == []
    # no partial pair: both members are byte-identical to a compile where the head walks around
    r = Routes(width="0.2mm", style="45", vias={"v": ViaStyle("0.4mm", "0.2mm")}, shove_limits=ML_LIM, pairs=pairs)
    _ml_pair(r, head=False, fixed=True)
    _head(r, None)
    walk = compile_routes(r, Placement.from_context(ctx), context=ctx)
    for net in ("N2", "N2N", "N3"):
        assert _net(ir, net) == _net(walk, net)


def test_two_leg_pair_closed_in_names_blocker_not_own_vias():
    """SHOVE-PAIR-ML3 (Option A): with KA closed to the board edge the pair has no way over the head; its own vias
    are obstacles for the centreline (no path back behind them), and the refusal names the first non-head obstacle
    on the push side (N3)."""
    ctx = _ml_ctx([("KA", 7, 5.45, 13, 10)], [("E.1", "N3", 3, 3.9, 0.3, 0.3)])
    ir = _run(ctx, fixed=True, pairs=[DiffPair("P", "N2", "N2N")])
    rec = ir["shove"][0]
    assert rec["status"] == "walkaround", rec
    assert "pair P" in rec["reason"] and "blocked by N3" in rec["reason"], rec["reason"]
    assert "turns back on itself" not in rec["reason"], rec["reason"]
    assert rec["displaced"] == []


def test_pair_refusal_names_only_the_push_side_blocker():
    """BATCH-FIX8 (A): a blocked pair refusal names exactly one blocker, the push-side one; solve_leg's own
    "blocked by" text (board outline, straight-leg hit) is dropped."""
    ctx = _ml_ctx([("KA", 7, 5.45, 13, 10)], [("E.1", "N3", 3, 3.9, 0.3, 0.3)])
    ir = _run(ctx, fixed=True, pairs=[DiffPair("P", "N2", "N2N")])
    reason = ir["shove"][0]["reason"]
    assert reason.count("blocked by") == 1, reason
    assert "blocked by N3" in reason, reason
    assert "board outline" not in reason and "straight leg hits" not in reason, reason
