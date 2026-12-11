"""COMPILE-FILLET1/2: an arc corner below the minimum feature is a plain corner (no sub-feature arc or track)."""
from __future__ import annotations

from etch_for_altium.design.route import DEFAULT_MIN_FEATURE_NM, Placement, Routes, compile_routes, pad
from etch_for_altium.etch_routing_paths import segments

MM = 1_000_000


def _placement():
    return Placement({"U1.1": [(0, 0)]})


def _members(ir, net="N1"):
    return [r for r in ir["resources"] if r["net"] == net][0]["members"]


def _kinds(ms):
    return sorted(m["kind"] for m in ms)


def _rules(net, lo):
    return {"width": {"columns": ["net", "layer", "min", "preferred", "max", "rule"],
                      "rows": [[net, "*", lo, 0.2, 1, "Width"]]}}


def _short_pieces(ms, below):
    return [m for m in ms if m["kind"] == "track" and 0 < max(abs(m["end_nm"][0] - m["start_nm"][0]),
                                                              abs(m["end_nm"][1] - m["start_nm"][1])) < below]


def test_tiny_reduced_fillet_is_a_plain_corner():
    # the BENCH1R NRST shape: a 45-degree leg, then a 10 um leg -> the fillet shrinks to r ~12 um
    rt = Routes(width="0.2mm")
    rt.path("N1", pad("U1.1")).go(45, "2mm").go("N", "0.01mm")
    ir = compile_routes(rt, _placement())
    ms = _members(ir)
    assert _kinds(ms) == ["track", "track"]
    diag, up = sorted(ms, key=lambda m: m["start_nm"])
    assert diag["end_nm"] == up["start_nm"]  # the corner vertex itself
    assert up["end_nm"][1] - up["start_nm"][1] == 10_000  # only the source's own 10 um leg, not a 5 um piece
    (c,) = ir["plain_corners"]
    assert c["net"] == "N1" and c["reason"] == "radius" and c["radius_nm"] < 20_000
    assert c["at_nm"] == diag["end_nm"] and c["min_feature_nm"] == DEFAULT_MIN_FEATURE_NM
    assert any("plain corner" in n for n in ir["notes"])


def test_fillet_leaving_a_sub_feature_leg_is_a_plain_corner():
    rt = Routes(width="0.2mm")  # 90-degree turn, r 0.4 mm -> t 0.4 mm; a 0.405 mm leg leaves 5 um
    rt.path("N1", pad("U1.1")).go("E", "0.405mm").go("N", "3mm")
    ir = compile_routes(rt, _placement())
    ms = _members(ir)
    assert _kinds(ms) == ["track", "track"] and not _short_pieces(ms, DEFAULT_MIN_FEATURE_NM)
    assert [405_000, 0] in [m["end_nm"] for m in ms] + [m["start_nm"] for m in ms] and [c["reason"] for c in ir["plain_corners"]] == ["leg"]


def test_normal_fillet_unchanged():
    rt = Routes(width="0.2mm")
    rt.path("N1", pad("U1.1")).go("E", "2mm").go("N", "3mm")
    ir = compile_routes(rt, _placement())
    ms = _members(ir)
    assert _kinds(ms) == ["arc", "track", "track"] and [m["radius_nm"] for m in ms if m["kind"] == "arc"] == [400_000]
    assert ir["plain_corners"] == []


def test_width_rule_minimum_does_not_change_the_threshold():
    rt = Routes(width="0.2mm")  # r 0.4 mm arc; the net's width rule minimum 0.5 mm is NOT the fillet threshold
    rt.path("N1", pad("U1.1")).go("E", "2mm").go("N", "3mm")
    ir = compile_routes(rt, _placement(), rules=_rules("N1", 0.5))
    assert _kinds(_members(ir)) == ["arc", "track", "track"] and ir["plain_corners"] == []


def test_min_feature_override():
    rt = Routes(width="0.2mm")
    rt.path("N1", pad("U1.1")).go("E", "2mm").go("N", "3mm")
    ir = compile_routes(rt, _placement(), min_feature="0.5mm")
    assert _kinds(_members(ir)) == ["track", "track"]
    assert ir["plain_corners"][0]["min_feature_nm"] == 500_000 and ir["plain_corners"][0]["radius_nm"] == 400_000


def test_segments_without_min_feature_keeps_old_behaviour():
    pts = [(0.0, 0.0), (0.405, 0.0), (0.405, 3.0)]
    old = segments(pts, arc_radius=0.4)
    assert [p["kind"] for p in old] == ["track", "arc", "track"]
    plain = []
    new = segments(pts, arc_radius=0.4, min_feature=0.1, plain=plain)
    assert [p["kind"] for p in new] == ["track", "track"] and plain[0]["reason"] == "leg"
