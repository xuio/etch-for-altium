"""OUTLINECTX1: offline BoardOutlineClearance from the routing-context board_outline block (synthetic contexts)."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import copper_check, copper_ir

MM = 1_000_000
TOP, BOT = "Top Layer", "Bottom Layer"


def _p(x, y):
    return [round(x * MM), round(y * MM)]


def tr(a, b, w=0.2, layer=TOP):
    return {"kind": "track", "layer": layer, "width_nm": round(w * MM), "start_nm": _p(*a), "end_nm": _p(*b)}


def via(x, y, d=0.6, h=0.3):
    return {"kind": "via", "at_nm": _p(x, y), "diameter_nm": round(d * MM), "hole_diameter_nm": round(h * MM),
            "start_layer": TOP, "stop_layer": BOT}


def line(x, y):
    return {"kind": "line", "vertex_nm": _p(x, y)}


# 20 x 10 mm board; the top-right corner is a 2 mm arc (centre 18,8) running from (20,8) to (18,10)
OUTER = [line(0, 0), line(20, 0),
         {"kind": "arc", "vertex_nm": _p(20, 8), "center_nm": _p(18, 8), "radius_nm": 2 * MM,
          "start_angle_udeg": 0, "end_angle_udeg": 90_000_000},
         line(18, 10), line(0, 10)]
CUTOUT = {"unique_id": "CUT1", "rings": [{"hole": False, "points_nm": [_p(8, 4), _p(12, 4), _p(12, 6), _p(8, 6)]}]}


def outline(cutouts=(CUTOUT,), complete=True):
    return {"frame": "board", "units": "nm", "outer": OUTER, "cutouts": list(cutouts), "complete": complete, "notes": []}


def rul(tmp_path, *rules):
    """rules: (name, scope, gap_mm, priority)."""
    path = tmp_path / "outline.rul"
    text = "".join(f"|RULEKIND=BoardOutlineClearance|SCOPE1EXPRESSION={scope}|SCOPE2EXPRESSION=All|NAME={name}"
                   f"|ENABLED=TRUE|PRIORITY={prio}|GAP={gap}mm\r\n" for name, scope, gap, prio in rules)
    path.write_bytes(text.encode("latin-1"))
    return str(path)


def run(tmp_path, nets, *, board_outline=None, pads=(), rules=(("Edge", "All", 0.25, 1),), pours=None):
    copper = {"resources": [{"schema": "org.etch.pcb-copper-net", "version": 1, "address": copper_ir.address(n),
                             "net": n, "grid_nm": 10, "members": m} for n, m in nets.items()]}
    ctx = {"units": "mm", "layers": {"columns": ["name", "kind"], "rows": [[TOP, "signal"], [BOT, "signal"]]},
           "pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape"],
                    "rows": list(pads)}}
    if board_outline is not None:
        ctx["board_outline"] = board_outline
    if pours is not None:
        ctx["pours"] = pours
    cp, xp = tmp_path / "c-copper.json", tmp_path / "c-ctx.json"
    cp.write_text(json.dumps(copper)); xp.write_text(json.dumps(ctx))
    return copper_check.check_files([str(cp)], [str(xp)], top=50, rules=rul(tmp_path, *rules) if rules else None)


def rows(v):
    return [r for r in v["top"] if r["class"] == "BoardOutlineClearance"]


def test_track_near_the_outer_edge_is_a_row(tmp_path):
    v = run(tmp_path, {"A": [tr((2, 0.25), (6, 0.25))]}, board_outline=outline())
    got = rows(v)
    assert len(got) == 1 and got[0]["objects"][1] == "board outline" and got[0]["rule"] == "Edge"
    assert got[0]["measured_mm"] == pytest.approx(0.15, abs=1e-4) and got[0]["required_mm"] == 0.25
    assert v["coverage"]["board_outline"]["state"] == "checked"
    assert "BoardOutlineClearance" in v["coverage"]["checked_classes"]


def test_track_near_a_cutout_is_a_row(tmp_path):
    v = run(tmp_path, {"A": [tr((9, 3.75), (11, 3.75))]}, board_outline=outline())
    got = rows(v)
    assert len(got) == 1 and got[0]["objects"][1] == "cutout CUT1"
    assert got[0]["measured_mm"] == pytest.approx(0.15, abs=1e-4)
    assert v["coverage"]["board_outline"]["cutouts"] == 1


def test_copper_outside_the_gap_has_no_row(tmp_path):
    v = run(tmp_path, {"A": [tr((2, 2), (6, 2)), tr((9, 3.5), (11, 3.5))]}, board_outline=outline())
    assert rows(v) == [] and v["coverage"]["board_outline"]["state"] == "checked"


def test_via_near_the_arc_corner_is_measured_against_the_arc(tmp_path):
    # centre 1.5 mm from the arc centre at 45 deg, 0.3 mm radius: 2 - 1.5 - 0.3 = 0.2 mm to the arc edge
    c = 1.5 / 2 ** 0.5
    v = run(tmp_path, {"A": [via(18 + c, 8 + c)]}, board_outline=outline())
    got = rows(v)
    assert len(got) == 1 and got[0]["objects"][1] == "board outline"
    assert got[0]["measured_mm"] == pytest.approx(0.2, abs=2e-4)
    # the same via 0.4 mm clear of the arc: the arc is not its bounding corner (20,10), so no row
    v = run(tmp_path, {"A": [via(18 + 1.3 / 2 ** 0.5, 8 + 1.3 / 2 ** 0.5)]}, board_outline=outline())
    assert rows(v) == []


def test_pad_near_the_edge_and_copper_inside_a_cutout(tmp_path):
    v = run(tmp_path, {"A": [tr((10, 5), (10.5, 5))]}, board_outline=outline(),
            pads=[["P1", "A", 19.6, 3, TOP, 0.6, 0.6, 0, "rect"]])
    inside = [r for r in rows(v) if r["objects"][1] == "inside cutout"]
    assert len(inside) == 1 and inside[0]["measured_mm"] == 0
    assert any(r["objects"][0].startswith("P1") and r["measured_mm"] == pytest.approx(0.1, abs=1e-4) for r in rows(v))


def test_rule_priority_and_scope(tmp_path):
    nets = {"A": [tr((2, 0.25), (6, 0.25))], "B": [tr((2, 9.75), (6, 9.75))]}
    v = run(tmp_path, nets, board_outline=outline(),
            rules=(("EdgeB", "InNet('B')", 0.1, 1), ("Edge", "All", 0.25, 2)))
    got = rows(v)
    assert [r["nets"] for r in got] == [["A"]] and got[0]["rule"] == "Edge"


def test_no_outline_in_the_context_is_reported_never_silent(tmp_path):
    v = run(tmp_path, {"A": [tr((2, 0.25), (6, 0.25))]})
    cov = v["coverage"]["board_outline"]
    assert rows(v) == [] and cov["state"].startswith("outline unavailable")
    assert "outline unavailable" in v["coverage"]["summary"]
    assert cov["silk"] == "silk-to-outline native-only (advisory)"
    # nothing judged: the rules stay native only with a reason, not "checked"
    assert "BoardOutlineClearance" not in v["coverage"]["checked_classes"]
    assert {(n["kind"], n["reason"]) for n in v["coverage"]["native_only"]} >= {("BoardOutlineClearance", "no board_outline in the context")}


def test_no_rules_file_judges_nothing_but_says_so(tmp_path):
    v = run(tmp_path, {"A": [tr((2, 0.25), (6, 0.25))]}, board_outline=outline(), rules=())
    assert rows(v) == [] and v["coverage"]["board_outline"]["state"] == "no rules file: not judged"


def test_incomplete_outline_is_named(tmp_path):
    v = run(tmp_path, {"A": [tr((2, 0.25), (6, 0.25))]}, board_outline=dict(outline(), complete=False,
                                                                             notes=["cutout X contour not read"]))
    assert len(rows(v)) == 1 and v["coverage"]["board_outline"]["state"].startswith("outline incomplete")


# OUTLINECTXLIVE1B C1 (par8, m1): GND Bottom pour around the cutout corner (5, 6) mm, as the host listed it: the
# 0.25 mm clearance arc as tangent edges, vertices 254.857-254.892 um from the corner, feet 249.962-249.974 um
# (100 nm vertex grid); native BoardOutlineClearance none. Shifted by (+3, -2) mm onto CUTOUT's corner (8, 4).
CORNER_POUR = [(7.75, 4.5), (7.75, 4.0), (7.75, 3.9503), (7.7881, 3.8584), (7.8584, 3.7881), (7.9503, 3.75),
               (8.0, 3.75), (8.5, 3.75), (8.5, 3.0), (7.0, 3.0), (7.0, 4.5)]


def _corner_pour(arc_approx_nm=None):
    cols, row = ["net", "layer", "pieces", "shapes"], ["GND", BOT, 1, [[{"hole": False, "points": CORNER_POUR}]]]
    if arc_approx_nm is not None:
        cols, row = cols + ["arc_approximation_nm"], row + [arc_approx_nm]
    return {"columns": cols, "rows": [row]}


def test_pour_arc_around_a_cutout_corner_is_measured_to_the_true_arc(tmp_path):
    """OUTLINEARC1: the tangent edges dip 38 nm under the 0.25 mm gap (chord 0.249962 mm); native measures the true
    arc: no row. The arc run is found with the pour's Arc Approximation (fallback 12.7 um); with 100 nm listed the
    edges are not an arc run and the chord row comes back, naming no arc allowance."""
    nets = {"N": [tr((15, 2), (16, 2))]}
    v = run(tmp_path, nets, board_outline=outline(), pours=_corner_pour())
    assert [r for r in rows(v) if r["nets"] == ["GND"]] == []
    v = run(tmp_path, nets, board_outline=outline(), pours=_corner_pour(arc_approx_nm=100))
    got = [r for r in rows(v) if r["nets"] == ["GND"]]
    assert len(got) == 1 and got[0]["objects"][1] == "cutout CUT1" and 0.2499 < got[0]["measured_mm"] <= 0.25
    assert "arc_approx_source" not in got[0]


def test_pour_arc_fans_take_the_tangent_ends_as_the_true_radius():
    """OUTLINEARC1: run = the three short edges; radius = the tangent neighbour edges (exactly 0.25 mm), never more
    than the Arc Approximation beyond the run's feet; a long edge passing a corner is no arc run."""
    ring = [(round(x * MM), round(y * MM)) for x, y in CORNER_POUR]
    fans = copper_check._pour_arc_fans(ring, [(8 * MM, 4 * MM)], copper_check.POUR_ARC_DEV_NM)
    assert sorted(fans) == [2, 3, 4] and {rad for k in fans for _q, rad in fans[k]} == {250_000}
    long_edge = [(7 * MM, 3_750_000), (9 * MM, 3_750_000), (9 * MM, 3 * MM), (7 * MM, 3 * MM)]
    assert copper_check._pour_arc_fans(long_edge, [(8 * MM, 4 * MM)], copper_check.POUR_ARC_DEV_NM) == {}


def test_stale_pour_arc_closer_than_the_gap_is_still_a_row(tmp_path):
    """OUTLINEARC1: the arc allowance never hides a pour poured with a smaller gap: the same arc at 0.2 mm (scaled
    toward the corner) is a row at 0.2 mm."""
    k = 0.2 / 0.25
    pts = [(8 + (x - 8) * k, 4 + (y - 4) * k) if abs(x - 8) <= 0.25 and abs(y - 4) <= 0.25 else (x, y)
           for x, y in CORNER_POUR]
    pts = [(round(x, 4), round(y, 4)) for x, y in pts]
    pours = {"columns": ["net", "layer", "pieces", "shapes"], "rows": [["GND", BOT, 1, [[{"hole": False, "points": pts}]]]]}
    v = run(tmp_path, {"N": [tr((15, 2), (16, 2))]}, board_outline=outline(), pours=pours)
    got = [r for r in rows(v) if r["nets"] == ["GND"]]
    assert got and min(r["measured_mm"] for r in got) <= 0.2001

