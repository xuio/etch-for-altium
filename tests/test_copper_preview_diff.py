"""`etch copper preview --diff`: added/removed/moved/changed/unchanged per object, per-layer SVG, owner HTML page."""
from __future__ import annotations

import json
import re

import pytest

from etch_for_altium import copper_ir, copper_preview, etch_cli, mcp_server
from test_copper_check import BOT, MM, TOP, pad, tr, via, write


def arc(cx, cy, r, a0, a1, w=0.2, layer=TOP):
    return {"kind": "arc", "layer": layer, "width_nm": round(w * MM), "center_nm": [round(cx * MM), round(cy * MM)],
            "radius_nm": round(r * MM), "start_angle_udeg": round(a0 * 1e6), "end_angle_udeg": round(a1 * 1e6)}


PADS = [pad("U1.1", "A", 0, 0), pad("U1.2", "B", 0, 0.9)]


def _pair(tmp_path):
    before = {"A": [tr((0, 0), (5, 0)), via(5, 0), tr((5, 0), (5, 3), layer=BOT)],
              "B": [tr((0, 0.3), (3, 0.3))],
              "D": [tr((8, 0), (9, 0))],
              "E": [arc(10, 0, 1, 0, 90)],
              "F": [tr((20, 0), (21, 0))]}
    after = {"A": [tr((5, 0), (0, 0)), via(5, 0), tr((5, 0), (5, 3), w=0.4, layer=BOT)],  # reversed = same; width
             "B": [tr((0, 0.8), (3, 0.8))],  # pure move, 0.5 mm
             "C": [arc(12, 5, 1, 0, 180)],  # new net
             "E": [arc(10.2, 0, 1, 0, 90)],  # arc moved 0.2 mm
             "F": [tr((30, 0), (31, 0))]}  # 10 mm away: removed + added, not moved
    bp, xp = write(tmp_path, before, PADS, name="before")
    ap, _ = write(tmp_path, after, PADS, name="after")
    return bp, ap, xp


def _diff(tmp_path, **kw):
    bp, ap, xp = _pair(tmp_path)
    return copper_preview.diff_files(bp, ap, [xp], out_dir=str(tmp_path / "d"), rasterize=False, **kw)


def test_classification_counts(tmp_path):
    value = _diff(tmp_path)
    assert value["schema"] == copper_preview.DIFF_SCHEMA
    assert value["counts"] == {"added": 2, "removed": 2, "moved": 2, "changed": 1, "unchanged": 2}


def test_pure_move_and_arc_move_report_displacement(tmp_path):
    rows = {(r["net"], r["class"]): r for r in _diff(tmp_path)["changes"]}
    b = rows[("B", "moved")]
    assert b["kind"] == "track" and b["layer"] == TOP and b["displacement_mm"] == pytest.approx(0.5)
    assert b["length_delta_mm"] == pytest.approx(0)
    e = rows[("E", "moved")]
    assert e["kind"] == "arc" and e["displacement_mm"] == pytest.approx(0.2, abs=1e-6)
    a = rows[("A", "changed")]
    assert a["layer"] == BOT and a["width_before_mm"] == pytest.approx(0.2) and a["width_after_mm"] == pytest.approx(0.4)
    assert rows[("C", "added")]["length_delta_mm"] == pytest.approx(3.1416, abs=1e-3)
    assert rows[("D", "removed")]["length_delta_mm"] == pytest.approx(-1)
    assert ("F", "added") in rows and ("F", "removed") in rows and ("F", "moved") not in rows


def test_max_move_widens_pairing(tmp_path):
    value = _diff(tmp_path, max_move="15mm")
    assert value["counts"]["moved"] == 3 and value["counts"]["added"] == 1 and value["counts"]["removed"] == 1


def test_per_layer_svg_colours(tmp_path):
    value = _diff(tmp_path)
    layers = {rec["layer"]: rec for rec in value["layers"]}
    assert set(layers) == {TOP, BOT}
    top = open(layers[TOP]["svg"]).read()
    assert re.search(r'data-diff="moved"[^>]*data-id="B:track#0"|data-id="B:track#0"[^>]*data-diff="moved"', top)
    assert f'stroke="{copper_preview.DIFF_COLOURS["added"]}"' in top
    assert f'stroke="{copper_preview.DIFF_COLOURS["removed"]}"' in top
    assert 'data-diff="unchanged"' in top and 'opacity="0.3"' in top
    bot = open(layers[BOT]["svg"]).read()
    assert 'data-diff="changed"' in bot and "B:track" not in bot
    assert layers[TOP]["counts"]["moved"] == 2 and layers[BOT]["counts"] == {"changed": 1, "unchanged": 1}


def test_html_page(tmp_path):
    value = _diff(tmp_path, html=True)
    page = open(value["html"]).read()
    assert page.count("<svg") == 2 and "<script" not in page and "http" not in page.replace(
        "http://www.w3.org/2000/svg", "")
    assert len(re.findall(r'<tr data-class="', page)) == 7
    assert "2 added, 2 removed, 2 moved (max 0.5 mm), 1 changed, 2 unchanged" in page


def test_plan_as_after(tmp_path):
    bp, ap, xp = _pair(tmp_path)
    before = json.load(open(bp))  # last_applied = before: net D is managed, so the plan removes it
    plan = copper_ir.plan(json.load(open(ap)), before, before)
    pp = tmp_path / "plan.json"; pp.write_text(json.dumps(plan))
    value = copper_preview.diff_files(bp, str(pp), [xp], out_dir=str(tmp_path / "p"), rasterize=False)
    assert value["counts"] == {"added": 2, "removed": 2, "moved": 2, "changed": 1, "unchanged": 2}
    assert value["inputs"]["after"]["kind"] == "plan"


def test_context_as_before_is_all_added(tmp_path):
    _, ap, xp = _pair(tmp_path)
    value = copper_preview.diff_files(xp, ap, [], out_dir=str(tmp_path / "c"), rasterize=False)
    assert value["counts"] == {"added": 7, "removed": 0, "moved": 0, "changed": 0, "unchanged": 0}  # 7 AFTER members


def test_cli_and_mcp_twin(tmp_path, capsys):
    bp, ap, xp = _pair(tmp_path)
    out = tmp_path / "cli"
    assert etch_cli.main(["copper", "preview", "--diff", bp, ap, "--context", xp, "--out", str(out), "--html",
                          "--no-png"]) == 0
    cli = json.loads(capsys.readouterr().out)
    assert cli["schema"] == copper_preview.DIFF_SCHEMA and (out / "diff.html").is_file()
    twin = mcp_server._etch_copper_preview({"diff": [bp, ap], "context": [xp], "out": str(tmp_path / "m"),
                                            "html": True, "png": False})
    assert twin["counts"] == cli["counts"]
    assert etch_cli.main(["copper", "preview", bp, "--diff", bp, ap, "--out", str(out)]) == 2
    assert etch_cli.main(["copper", "preview", "--diff", bp, ap, "--out", str(out), "--focus-violations"]) == 2
    assert etch_cli.main(["copper", "preview", "--context", xp, "--out", str(out)]) == 2
