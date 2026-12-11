"""ROUTE-DSL1D-C: the rest of push-and-shove (owner H211) on synthetic boards: propagation depth > 1, springback of
displaced lines, a diff pair shoved as one unit, and the offline DRC subset after each shove."""
from __future__ import annotations

import math

import pytest

from etch_for_altium.design import DesignError, resolve
from etch_for_altium.design.header import DiffPair
from etch_for_altium.design.route import Placement, Routes, ViaStyle, at, compile_routes, pad
from test_design_route_shove import NM, PADS, _blocking, _ctx, _head, _n2, _net


def _run(build, ctx, style="45-arc", **kw):
    r = Routes(width="0.2mm", style=style, vias={"v": ViaStyle("0.6mm", "0.3mm")}, **kw)
    build(r)
    return compile_routes(r, Placement.from_context(ctx), context=ctx)


# depth: N3 sits right under N2 (its pads outside the head's span, so N2 can dip beside them); the head's dip pushes N2 down, which must push N3 down too
DEEP_PADS = [("A.1", "N1", 3, 6, 0.4, 0.4), ("B.1", "N1", 17, 6, 0.4, 0.4),
             ("C.1", "N2", 1, 5.2, 0.6, 0.6), ("D.1", "N2", 19, 5.2, 0.6, 0.6),
             ("E.1", "N3", 2, 4.6, 0.4, 0.4), ("F.1", "N3", 18, 4.6, 0.4, 0.4)]
DEEP_KO = [("KA", 7, 5.55, 13, 8), ("KL", 0, 0, 1.5, 4.5), ("KR", 18.5, 0, 20, 4.5)]


def _deep(r):
    r.path("N3", pad("E.1")).auto(pad("F.1"))
    r.path("N2", pad("C.1")).auto(pad("D.1"))
    _head(r)


def test_depth_two_chain_displaces_two_lines():
    ctx = _ctx(DEEP_PADS, DEEP_KO)
    one = _run(_deep, ctx, shove_limits={"max_displacement": "2mm"})
    assert one["shove"][0]["status"] == "walkaround", one["shove"][0]  # depth 1: N2 only fits over KA (> 2 mm)
    ir = _run(_deep, ctx, shove_limits={"max_displacement": "2mm", "max_depth": 2})
    rec = ir["shove"][0]
    assert rec["status"] == "shoved", rec
    assert [(d["net"], d["depth"]) for d in rec["displaced"]] == [("N2", 1), ("N3", 2)]
    assert all(d["displacement_nm"] <= 2 * NM for d in rec["displaced"])
    assert rec["drc"] == {"checked": rec["drc"]["checked"], "violations": 0} and rec["drc"]["checked"] > 0
    assert _blocking(ir, ctx) == []
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm", shove_limits={"max_depth": 0})
    assert e.value.code == "ROUTE_SHOVE_LIMIT"


def test_springback_keeps_line_on_original_away_from_obstacle():
    ir = _run(lambda r: (_n2(r), _head(r)), _ctx())
    assert ir["shove"][0]["status"] == "shoved"
    # away from the head (x 3..17 mm, plus the 1 mm springback pad and the bends: x < 2 mm or x > 18 mm) the
    # displaced N2 lies on its original line y = 5 mm (0.05 mm)
    pts = [p for m in _net(ir, "N2") if m["kind"] == "track" for p in (m["start_nm"], m["end_nm"])]
    far = [p for p in pts if p[0] < 2 * NM or p[0] > 18 * NM]
    assert far and all(abs(p[1] - 5 * NM) <= 50_000 for p in far), far
    assert ir["shove"][0]["displaced"][0]["springback"] is True
    # the obstacle moves away (the head walks around): N2 is back on its original, byte for byte
    back = _run(lambda r: (_n2(r), _head(r, None)), _ctx())
    alone = _run(lambda r: _n2(r), _ctx())
    assert _net(back, "N2") == _net(alone, "N2")


PAIR_PADS = PADS[:3] + [("D.1", "N2", 19, 5, 0.6, 0.6), ("G.1", "N2N", 2, 4.5, 0.3, 0.3),
                        ("H.1", "N2N", 18, 4.5, 0.3, 0.3)]


def _pair(r):
    r.path("N2", pad("C.1")).auto(pad("D.1"))
    r.path("N2N", pad("G.1")).auto(pad("H.1"))
    _head(r)


def _seg(p, a, b):
    (ax, ay), (bx, by) = a, b
    dx, dy = bx - ax, by - ay
    t = 0.0 if dx == dy == 0 else max(0.0, min(1.0, ((p[0] - ax) * dx + (p[1] - ay) * dy) / (dx * dx + dy * dy)))
    return math.dist(p, (ax + t * dx, ay + t * dy))


# KP under the pair: N2 cannot dive under N2N, so N2 alone has no room (max 2 mm: no detour over KA either)
PAIR_KO = [("KA", 7, 5.55, 13, 8), ("KP", 0.5, 0, 19.5, 3.9)]
PAIR_LIM = {"max_displacement": "2mm"}


def test_pair_shoved_as_one_unit_keeps_gap():
    ctx = _ctx(PAIR_PADS, PAIR_KO)
    alone = _run(_pair, ctx, style="45", shove_limits=PAIR_LIM)
    assert alone["shove"][0]["status"] == "walkaround"  # N2 alone cannot leave room: the pair partner is in the way
    ir = _run(_pair, ctx, style="45", shove_limits=PAIR_LIM, pairs=[DiffPair("P", "N2", "N2N")])
    rec = ir["shove"][0]
    assert rec["status"] == "shoved", rec
    assert sorted(d["net"] for d in rec["displaced"]) == ["N2", "N2N"]
    assert {d.get("pair") for d in rec["displaced"]} == {"P"}
    p, n = _net(ir, "N2"), _net(ir, "N2N")
    assert n != _net(alone, "N2N")
    for m in n:  # every N2N segment runs at the 0.5 mm centre gap to N2 (+-0.01 mm, at its midpoint); a vertex at a
        # 45 degree bend lies on the miter: 0.5 mm on the inside, 0.5 / cos(22.5 deg) mm on the outside of the bend
        mid = [(a + b) / 2 for a, b in zip(m["start_nm"], m["end_nm"])]
        assert abs(_seg_min(mid, p) - 0.5 * NM) <= 10_000, (mid, _seg_min(mid, p))
        for q in (m["start_nm"], m["end_nm"]):
            assert 0.5 * NM - 10_000 <= _seg_min(q, p) <= 0.5 * NM / math.cos(math.pi / 8) + 10_000, (q, _seg_min(q, p))
    assert _blocking(ir, ctx) == []
    with pytest.raises(DesignError) as e:
        Routes(width="0.2mm", pairs=[("N2",)])
    assert e.value.code == "ROUTE_SHOVE_PAIR"


def test_pair_shove_legs_recorded_in_lock(tmp_path):
    ctx, lock = _ctx(PAIR_PADS, PAIR_KO), tmp_path / "p.routes.lock.json"

    def go(**kw):
        r = Routes(width="0.2mm", style="45", vias={"v": ViaStyle("0.6mm", "0.3mm")}, shove_limits=PAIR_LIM,
                   pairs=[DiffPair("P", "N2", "N2N")])
        _pair(r)
        return compile_routes(r, Placement.from_context(ctx), context=ctx, **kw)

    def dump(ir):
        return {k: v for k, v in ir.items() if k != "lock"}

    fresh = go()
    first = go(lock=lock)
    assert first["shove"][0]["status"] == "shoved" and dump(first) == dump(fresh)
    shoved = first["lock"]["shoved"]  # forced pair legs are legs like any other: keyed, fingerprinted, shoved_by
    assert sorted(k.split("#")[0] for k in shoved) == ["N2", "N2N"], shoved
    assert all(k.endswith("^pair") for k in shoved), shoved
    second = go(lock=lock)
    assert second["lock"]["resolved"] == [] and second["lock"]["written"] is False
    assert second["lock"]["shoved"] == shoved and dump(second) == dump(fresh)
    assert dump(go(lock=lock, frozen=True)) == dump(fresh)


def _seg_min(q, ms):
    return min(_seg(q, m["start_nm"], m["end_nm"]) for m in ms if m["kind"] == "track")


def test_drc_subset_rejects_bad_shove_and_falls_back(monkeypatch):
    real, calls = resolve.solve_leg, []

    def fake(field, a, b, **kw):  # the displaced N2 comes back as a straight line through the head (a broken shove)
        calls.append(kw["net"])
        if kw["net"] == "N2" and calls.count("N2") > 1:
            return [a, b]
        return real(field, a, b, **kw)
    monkeypatch.setattr(resolve, "solve_leg", fake)
    ir = _run(lambda r: (_n2(r), _head(r)), _ctx())
    rec = ir["shove"][0]
    assert rec["status"] == "walkaround" and "offline DRC" in rec["reason"], rec
    assert rec["drc"]["violations"] > 0
    assert any("offline DRC" in n for n in ir["notes"])
    monkeypatch.setattr(resolve, "solve_leg", real)
    assert _net(ir, "N2") == _net(_run(lambda r: (_n2(r), _head(r, None)), _ctx()), "N2")
