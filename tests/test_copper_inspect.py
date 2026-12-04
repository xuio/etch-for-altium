"""pcb.copper.inspect: SDK-free shaping (CopperGeometryCore via ProviderDataCli copper-shape) on synthetic fixtures,
plus source/catalogue assertions for the native reader (PcbCopperActions.cs)."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "PcbCopperActions.cs").read_text(encoding="utf-8")

ORIGIN = [10_000_000, 20_000_000]
STACK = [{"name": "Top Layer", "kind": "signal"}, {"name": "GND", "kind": "signal"},
         {"name": "PWR", "kind": "signal"}, {"name": "Bottom Layer", "kind": "signal"}]


def smd(designator, pin, net, x, y, side="top"):
    layer = "Top Layer" if side == "top" else "Bottom Layer"
    return {"designator": designator, "pin": pin, "net": net, "unique_id": f"P{designator}{pin}", "x_nm": x, "y_nm": y,
            "rotation_deg": 90.0, "layer": layer, "side": side, "mode": 0,
            "copper": [{"layer": layer, "shape": "eRoundedRectangular", "x_nm": 600_000, "y_nm": 900_000}], "hole": None, "unavailable": []}


def tht(designator, pin, net, x, y):
    copper = [{"layer": name, "shape": "eRounded", "x_nm": 1_700_000, "y_nm": 1_700_000} for name in ("Top Layer", "GND", "PWR")]
    copper.append({"layer": "Bottom Layer", "shape": "eRectangular", "x_nm": 1_700_000, "y_nm": 1_700_000})
    return {"designator": designator, "pin": pin, "net": net, "unique_id": f"P{designator}{pin}", "x_nm": x, "y_nm": y,
            "rotation_deg": 0.0, "layer": "Multi-Layer", "side": "multilayer", "mode": 1, "copper": copper,
            "hole": {"size_nm": 1_000_000, "slot_nm": 1_000_000, "type": 0, "plated": True, "rotation_deg": 0.0}, "unavailable": []}


def via(uid, net, x, y, layers=("Top Layer", "GND", "PWR", "Bottom Layer")):
    return {"unique_id": uid, "net": net, "x_nm": x, "y_nm": y, "diameter_nm": 600_000, "hole_nm": 300_000,
            "high_layer": layers[0], "low_layer": layers[-1], "layers": list(layers), "removed_layers": [], "unavailable": []}


def fixture(**filter_):
    outline = {"segments": [{"kind": "line", "vertex_nm": [10_000_000, 20_000_000]}, {"kind": "line", "vertex_nm": [60_000_000, 20_000_000]},
                            {"kind": "arc", "vertex_nm": [60_000_000, 50_000_000], "center_nm": [55_000_000, 50_000_000], "radius_nm": 5_000_000,
                             "start_angle_deg": 0.0, "end_angle_deg": 90.0},
                            {"kind": "line", "vertex_nm": [10_000_000, 55_000_000]}],
               "contours": [{"is_hole": False, "points_nm": [[10_000_000, 20_000_000], [60_000_000, 20_000_000], [60_000_000, 55_000_000], [10_000_000, 55_000_000]]}],
               "cutouts": [{"unique_id": "CUT1", "contours": [{"is_hole": False, "points_nm": [[20_000_000, 30_000_000], [22_000_000, 30_000_000], [22_000_000, 32_000_000]]}], "unavailable": []}],
               "unavailable": []}
    return {"board_origin_nm": ORIGIN, "layer_stack": STACK, "filter": filter_,
            "pads": [smd("U1", "10", "GND", 15_000_000, 25_000_000), smd("U1", "2", "VCC", 16_000_000, 25_000_000),
                     smd("R5", "1", "SIG", 40_000_000, 40_000_000, side="bottom"), tht("J1", "1", "GND", 30_000_000, 30_000_000)],
            "vias": [via("V2", "GND", 31_000_000, 30_000_000), via("V1", "VCC", 12_000_000, 22_000_000, ("Top Layer", "GND"))],
            "outline": outline}


def run(tmp_path: Path, document: dict) -> subprocess.CompletedProcess[str]:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "copper.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    return subprocess.run(["dotnet", str(CLI), "copper-shape", "--input", str(path)], text=True, capture_output=True)


def shape(tmp_path: Path, **filter_) -> dict:
    result = run(tmp_path, fixture(**filter_))
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def test_whole_board_in_mm_from_board_origin(tmp_path):
    out = shape(tmp_path)
    assert out["schema"] == "org.etch.pcb-copper" and out["units"] == "mm" and out["board_origin_nm"] == ORIGIN
    assert out["counts"] == {"pads_on_board": 4, "pads_matching": 4, "pads_returned": 4, "vias_on_board": 2, "vias_matching": 2, "vias_returned": 2, "rows_with_unavailable": 0}
    assert out["truncated"] is False and out["truncated_kinds"] == []
    assert [(p["designator"], p["pin"]) for p in out["pads"]] == [("J1", "1"), ("R5", "1"), ("U1", "2"), ("U1", "10")]
    u1 = out["pads"][3]
    assert (u1["x_mm"], u1["y_mm"], u1["size_mm"], u1["shape"], u1["layers"], u1["hole"]) == (5.0, 5.0, [0.6, 0.9], "rounded-rectangular", ["Top Layer"], None)
    assert "layer_overrides" not in u1 and "unavailable" not in u1
    j1 = out["pads"][0]
    assert j1["side"] == "multilayer" and j1["layers"] == ["Top Layer", "GND", "PWR", "Bottom Layer"]
    assert j1["layer_overrides"] == [{"layer": "Bottom Layer", "shape": "rectangular", "size_mm": [1.7, 1.7]}]
    assert j1["hole"] == {"diameter_mm": 1.0, "slot_length_mm": None, "shape": "round", "plated": True, "rotation_deg": 0.0}
    assert [v["unique_id"] for v in out["vias"]] == ["V1", "V2"]
    assert out["vias"][0] == {"unique_id": "V1", "net": "VCC", "x_mm": 2.0, "y_mm": 2.0, "diameter_mm": 0.6, "hole_mm": 0.3,
                              "high_layer": "Top Layer", "low_layer": "GND", "layers": ["Top Layer", "GND"], "plane_layers": []}
    outline = out["outline"]
    assert outline["bbox_mm"] == [0.0, 0.0, 50.0, 35.0] and outline["size_mm"] == [50.0, 35.0] and outline["closed"] is True
    assert outline["segments"][2]["center_mm"] == [45.0, 30.0] and outline["segments"][2]["radius_mm"] == 5.0
    assert "center_mm" not in outline["segments"][0]
    assert outline["cutouts"][0]["contours"][0]["points_mm"][0] == [10.0, 10.0]


def test_filters_layer_net_designator_region(tmp_path):
    gnd_layer = shape(tmp_path, layers=["gnd"])  # case-insensitive board layer name
    assert [p["designator"] for p in gnd_layer["pads"]] == ["J1"] and {v["unique_id"] for v in gnd_layer["vias"]} == {"V1", "V2"}
    by_net = shape(tmp_path, nets=["VCC"])
    assert [(p["designator"], p["pin"]) for p in by_net["pads"]] == [("U1", "2")] and [v["unique_id"] for v in by_net["vias"]] == ["V1"]
    by_designator = shape(tmp_path, designators=["U1"])
    assert len(by_designator["pads"]) == 2 and by_designator["vias"] == [] and by_designator["counts"]["vias_matching"] == 0
    region = shape(tmp_path, region_mm=[25, 15, 19, 9])  # corners in any order
    assert [p["designator"] for p in region["pads"]] == ["J1"] and [v["unique_id"] for v in region["vias"]] == ["V2"]
    assert region["filter"]["region_mm"] == [19.0, 9.0, 25.0, 15.0]
    only_outline = shape(tmp_path, include=["outline"])
    assert only_outline["pads"] == [] and only_outline["vias"] == [] and only_outline["outline"] is not None
    no_outline = shape(tmp_path, include=["pads"])
    assert no_outline["outline"] is None and no_outline["counts"]["vias_matching"] == 0


def test_zero_size_layers_are_reported_as_no_copper(tmp_path):
    document = fixture()
    removed = tht("X1", "1", "N1", 50_000_000, 50_000_000)
    for layer in removed["copper"][1:3]:
        layer["x_nm"] = layer["y_nm"] = 0
    npth = tht("", "", None, 51_000_000, 51_000_000)
    npth.update(designator=None, pin=None, mode=7)
    npth["hole"]["plated"] = False
    for layer in npth["copper"]:
        layer["x_nm"] = layer["y_nm"] = 0
    document["pads"] += [removed, npth]
    document["filter"] = {"layers": ["GND"]}
    out = json.loads(run(tmp_path, document).stdout)
    assert "PX11" not in {p["unique_id"] for p in out["pads"]}  # no copper on GND, so a GND-layer query skips it
    out = json.loads(run(tmp_path, fixture() | {"pads": document["pads"]}).stdout)
    x1 = next(p for p in out["pads"] if p["unique_id"] == "PX11")
    assert x1["layers"] == ["Top Layer", "Bottom Layer"] and x1["no_copper_layers"] == ["GND", "PWR"] and x1["mode_name"] == "local-stack"
    hole = next(p for p in out["pads"] if p["unique_id"] == "P")
    assert hole["layers"] == [] and hole["shape"] is None and hole["size_mm"] is None and "unavailable" not in hole
    assert hole["mode"] == 7 and hole["mode_name"] is None and hole["hole"]["plated"] is False
    assert len(hole["no_copper_layers"]) == 4


def test_limit_truncates_per_kind(tmp_path):
    out = shape(tmp_path, limit=1)
    assert out["truncated"] is True and out["truncated_kinds"] == ["pads", "vias"]
    assert len(out["pads"]) == 1 and len(out["vias"]) == 1
    assert out["counts"]["pads_matching"] == 4 and out["counts"]["pads_returned"] == 1


def test_unavailable_values_are_null_with_reason_never_sentinels(tmp_path):
    document = fixture()
    pad = document["pads"][0]
    pad["x_nm"] = None
    pad["unavailable"] = [{"field": "x", "reason": "native sentinel value 2147483647"}]
    pad["copper"] = []
    document["pads"][3]["hole"]["type"] = 7
    result = run(tmp_path, document)
    assert result.returncode == 0, result.stderr
    out = json.loads(result.stdout)
    broken = next(p for p in out["pads"] if p["unique_id"] == "PU110")
    assert broken["x_mm"] is None and broken["size_mm"] is None and broken["shape"] is None
    assert {u["field"] for u in broken["unavailable"]} == {"x", "layers"}
    j1 = next(p for p in out["pads"] if p["designator"] == "J1")
    assert j1["hole"]["shape"] is None and j1["unavailable"] == [{"field": "hole.shape", "reason": "unknown native hole type 7"}]
    assert "2147483647" not in json.dumps([p["x_mm"] for p in out["pads"]])
    # a region filter never matches a pad without a centre
    document["filter"] = {"region_mm": [-1000, -1000, 1000, 1000]}
    out = json.loads(run(tmp_path, document).stdout)
    assert "PU110" not in {p["unique_id"] for p in out["pads"]}


@pytest.mark.parametrize("filter_,code", [({"limit": 0}, "LIMIT_INVALID"), ({"region_mm": [1, 2, 3]}, "REGION_INVALID"), ({"frame": "page"}, "FRAME_INVALID"),
                                          ({"include": ["texts"]}, "INCLUDE_UNKNOWN"), ({"layers": []}, "FILTER_ARRAY_REQUIRED")])
def test_invalid_filters_fail_closed(tmp_path, filter_, code):
    result = run(tmp_path, fixture(**filter_))
    assert result.returncode == 2 and result.stderr.startswith(code)


def test_native_reader_is_read_only_and_registered():
    assert 'JsonFields.Only(parameters, "pcb.copper.inspect params", "path", "layers", "nets", "designators", "region_mm", "frame", "include", "limit", "artifact_path", "simplify_mm", "max_contour_points")' in SOURCE
    # never repours or edits a polygon: no pour/shelve setters, no repour calls in the reader
    for forbidden in ("SetState_", "Rebuild", "CopperPourValidate", "SetShelved", ".Repour(", "PolygonRepour"):
        assert forbidden not in SOURCE.replace("iterator.SetState_FilterAll()", "")
    # review finding 3: a detected flip must stay visible, so the reader never resets the modified flag
    assert 'new ApiException(500, "READ_ONLY_COPPER_INSPECTION_MUTATED_FILE", message, details)' in SOURCE and "SetModified" not in SOURCE
    assert "IPCB_StackObjectHelper.GetState_IsPadRemoved" in SOURCE and "GetState_BoardRegionManager" in SOURCE
    assert "CopperGeometryCore.IsSentinel" in SOURCE and "board.LayerName(" in SOURCE
    for forbidden in ("SaveDocument", "SetState_", "BeginModify", "RemovePCBObject", "AddPCBObject"):
        assert forbidden not in SOURCE.replace("iterator.SetState_FilterAll()", "")
    catalogue = (POC / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert 'new("pcb.copper.inspect", "pcb-state", "available", false,' in catalogue
    assert '"pcb.copper.inspect" => PcbCopperActions.Inspect(client, parameters)' in (POC / "ManagedActions.cs").read_text(encoding="utf-8")
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert "PcbCopperActions.cs" in worker
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))
    rows = actions if isinstance(actions, list) else actions.get("actions", [])
    assert any((row.get("action") or row.get("name")) == "pcb.copper.inspect" for row in rows)


def test_removed_pad_flag_marks_no_copper_even_with_nonzero_size(tmp_path):
    document = fixture()
    pad = tht("X301", "1", "N1", 50_000_000, 50_000_000)
    for layer in pad["copper"]:
        layer["removed"] = layer["layer"] in ("GND", "PWR")  # native size stays 1.7 x 1.7 mm on removed layers
    document["pads"] = [pad]
    document["vias"] = [via("V9", "N1", 12_000_000, 22_000_000) | {"removed_layers": ["GND"]}]
    out = json.loads(run(tmp_path, document).stdout)
    x = out["pads"][0]
    assert x["layers"] == ["Top Layer", "Bottom Layer"] and x["no_copper_layers"] == ["GND", "PWR"] and x["removed_pad_layers"] == ["GND", "PWR"]
    v = out["vias"][0]
    assert v["layers"] == ["Top Layer", "PWR", "Bottom Layer"] and v["no_copper_layers"] == ["GND"] and v["high_layer"] == "Top Layer"
    document["filter"] = {"layers": ["GND"]}
    assert json.loads(run(tmp_path, document).stdout)["counts"]["pads_matching"] == 0


def test_plane_layers_listed_for_plated_through_pads_and_vias(tmp_path):
    document = fixture()
    document["layer_stack"] = [STACK[0], {"name": "GND", "kind": "plane"}, STACK[2], STACK[3]]
    pad = tht("J1", "1", "GND", 30_000_000, 30_000_000)
    pad["copper"] = [layer for layer in pad["copper"] if layer["layer"] != "GND"]  # the reader resolves sizes on signal layers only
    npth = tht("J2", "M", None, 31_000_000, 31_000_000)
    npth["copper"] = [layer | {"x_nm": 0, "y_nm": 0} for layer in npth["copper"] if layer["layer"] != "GND"]
    npth["hole"]["plated"] = False
    document["pads"] = [pad, npth, smd("U1", "1", "GND", 15_000_000, 25_000_000)]
    out = json.loads(run(tmp_path, document).stdout)
    rows = {p["designator"]: p for p in out["pads"]}
    # layers = copper only; a plated hole passing a plane goes to plane_layers (connection vs antipad not determined)
    assert rows["J1"]["layers"] == ["Top Layer", "PWR", "Bottom Layer"] and rows["J1"]["plane_layers"] == ["GND"]
    assert rows["J2"]["layers"] == [] and rows["J2"]["plane_layers"] == []
    assert rows["U1"]["plane_layers"] == []
    assert out["vias"][1]["plane_layers"] == ["GND"] and "GND" not in out["vias"][1]["layers"]
    document["filter"] = {"layers": ["GND"]}
    filtered = json.loads(run(tmp_path, document).stdout)
    assert filtered["counts"]["pads_matching"] == 0 and filtered["counts"]["vias_matching"] == 0


def test_frame_absolute_matches_pcb_query_bounds(tmp_path):
    board = shape(tmp_path, region_mm=[4, 4, 5.5, 6])
    absolute = shape(tmp_path, frame="absolute", region_mm=[14, 24, 15.5, 26])
    assert board["frame"] == "board" and board["filter"]["frame"] == "board" and absolute["frame"] == "absolute"
    assert [p["unique_id"] for p in board["pads"]] == [p["unique_id"] for p in absolute["pads"]] == ["PU110"]
    assert absolute["pads"][0]["x_mm"] == 15.0 and board["pads"][0]["x_mm"] == 5.0
    assert absolute["outline"]["bbox_mm"] == [10.0, 20.0, 60.0, 55.0] and absolute["board_origin_nm"] == ORIGIN


def test_phantom_cutouts_are_excluded_with_reason(tmp_path):
    document = fixture()
    outline = document["outline"]
    whole = {"unique_id": "CUTW", "is_board_region": False, "layer": "Keep-Out Layer", "owner": "ecad", "object_id": 11, "point_count": 4,
             "contours": [{"is_hole": False, "points_nm": [[10_000_000, 20_000_000], [60_000_004, 20_000_000], [60_000_000, 55_000_000], [10_000_000, 55_000_000]]}]}
    region = dict(outline["cutouts"][0], unique_id="CUTR", is_board_region=True)
    outline["cutouts"] += [whole, region]
    out = json.loads(run(tmp_path, document).stdout)["outline"]
    assert [c["unique_id"] for c in out["cutouts"]] == ["CUT1"]
    excluded = {c["unique_id"]: c for c in out["excluded_cutouts"]}
    assert "board outline" in excluded["CUTW"]["reason"] and excluded["CUTW"]["owner"] == "ecad" and excluded["CUTW"]["point_count"] == 4
    assert "IPCB_BoardRegion" in excluded["CUTR"]["reason"]


def test_bbox_fallback_uses_arc_extent_not_arc_vertex(tmp_path):
    document = fixture()
    outline = document["outline"]
    outline["contours"] = []
    # quarter arc centred (55, 50) r 5 from 0 to 90 deg: true extent reaches x 60 and y 55; the arc vertex is a far-away placeholder
    outline["segments"][2]["vertex_nm"] = [0, 0]
    out = json.loads(run(tmp_path, document).stdout)["outline"]
    assert out["bbox_source"] == "segments" and out["bbox_mm"] == [0.0, 0.0, 50.0, 35.0]
    outline["segments"][2].update(start_angle_deg=90.0, end_angle_deg=270.0)  # left half: endpoints (55,55)/(55,45), crossing 180 deg at x 50
    outline["segments"] = [outline["segments"][0], outline["segments"][2]]
    out = json.loads(run(tmp_path, document).stdout)["outline"]
    assert out["bbox_mm"] == [0.0, 0.0, 45.0, 35.0]


def test_edge_touching_cutout_is_kept_outline_copy_excluded(tmp_path):
    document = fixture()
    outline = document["outline"]
    # diagonal triangle touching all four edges of the 50 x 35 mm outline: bbox equals the outline, area is far below 99 %
    triangle = {"unique_id": "CUTT", "is_board_region": False, "contours": [{"is_hole": False, "points_nm": [[10_000_000, 20_000_000], [60_000_000, 30_000_000], [30_000_000, 55_000_000]]}]}
    copy = {"unique_id": "CUTW", "is_board_region": False, "contours": [{"is_hole": False, "points_nm": [[10_000_000, 20_000_000], [60_000_000, 20_000_000], [60_000_000, 55_000_000], [10_000_000, 55_000_000]]}]}
    outline["cutouts"] = [triangle, copy]
    out = json.loads(run(tmp_path, document).stdout)["outline"]
    assert [c["unique_id"] for c in out["cutouts"]] == ["CUTT"] and out["cutouts"][0]["outline_sized_bbox"] is True
    assert [c["unique_id"] for c in out["excluded_cutouts"]] == ["CUTW"] and "100 % of its area" in out["excluded_cutouts"][0]["reason"]


@pytest.mark.parametrize("start,end,bbox", [(270.0, 90.0, [45.0, 25.0, 50.0, 35.0]), (90.0, 270.0, [40.0, 25.0, 45.0, 35.0]), (0.0, 360.0, [40.0, 25.0, 50.0, 35.0])])
def test_arc_extent_across_zero_and_full_circle(tmp_path, start, end, bbox):
    document = fixture()
    outline = document["outline"]
    outline["contours"] = []
    arc = outline["segments"][2] | {"vertex_nm": [0, 0], "start_angle_deg": start, "end_angle_deg": end}
    outline["segments"] = [arc]
    out = json.loads(run(tmp_path, document).stdout)["outline"]
    assert out["bbox_source"] == "segments" and out["bbox_mm"] == bbox


def test_unavailable_is_counted_top_level_and_unknown_layers_never_read_as_copper(tmp_path):
    document = fixture()
    pad = tht("X1", "1", "N1", 30_000_000, 30_000_000)
    pad["copper"][1] |= {"removed": None, "removed_unknown": True}
    pad["unavailable"] = [{"field": "removed_pad:GND", "reason": "native IsPadRemoved failed"}]
    document["pads"] = [pad, smd("U1", "1", "GND", 15_000_000, 25_000_000)]
    document["vias"] = [via("V1", "N1", 12_000_000, 22_000_000) | {"unknown_layers": ["PWR"], "unavailable": [{"field": "removed_pad:PWR", "reason": "x"}]}]
    document["outline"]["cutouts"][0]["unavailable"] = [{"field": "contours", "reason": "native region contour getter failed"}]
    document["outline"]["unavailable"] = [{"field": "board_regions", "reason": "manager null"}]
    document["filter"] = {"designators": ["U1"]}  # failures outside the filter still count
    out = json.loads(run(tmp_path, document).stdout)
    assert out["counts"]["rows_with_unavailable"] == 4
    assert out["unavailable_fields"] == {"cutouts.contours": 1, "outline.board_regions": 1, "pads.removed_pad": 1, "vias.removed_pad": 1}
    assert out["outline"]["cutouts"][0]["unavailable"][0]["field"] == "contours"
    document["filter"] = {}
    out = json.loads(run(tmp_path, document).stdout)
    x = next(p for p in out["pads"] if p["designator"] == "X1")
    assert x["layers"] == ["Top Layer", "PWR", "Bottom Layer"] and x["unknown_copper_layers"] == ["GND"] and "no_copper_layers" not in x
    assert out["vias"][0]["layers"] == ["Top Layer", "GND", "Bottom Layer"] and out["vias"][0]["unknown_copper_layers"] == ["PWR"]
    clean = shape(tmp_path)
    assert clean["counts"]["rows_with_unavailable"] == 0 and clean["unavailable_fields"] == {}


def test_read_only_flag_is_unverified_when_document_already_modified():
    assert 'result["read_only_unchanged"] = unchanged;' in SOURCE and "var unchanged = guard.Verify();" in SOURCE  # verdict: test_read_only_guard.py
    assert "foreach (var note in notes) unavailable.Add" in SOURCE  # board-region notes survive an outline getter failure


# ---- U8: polygons (poured copper), regions, fills -------------------------------------------------------------------

def run_ok(tmp_path: Path, document: dict) -> dict:
    completed = run(tmp_path, document)
    assert completed.returncode == 0, completed.stderr
    return json.loads(completed.stdout)


def square(x0, y0, x1, y1, hole=False):
    return {"is_hole": hole, "points_nm": [[x0, y0], [x1, y0], [x1, y1], [x0, y1]]}


def circle(cx, cy, r, n=64):
    import math
    return {"is_hole": False, "points_nm": [[round(cx + r * math.cos(2 * math.pi * i / n)), round(cy + r * math.sin(2 * math.pi * i / n))] for i in range(n)]}


def poured_fixture(**filter_):
    doc = fixture(**filter_)
    # GND pour on layer "GND": 10x10 mm piece at board (5..15, 5..15) with a 2x2 mm hole at (9..11, 9..11)
    piece = {"unique_id": "R1", "contours": [square(15_000_000, 25_000_000, 25_000_000, 35_000_000), square(19_000_000, 29_000_000, 21_000_000, 31_000_000, hole=True)]}
    doc["polygons"] = [
        {"name": "GND_L02_P000", "unique_id": "POLY1", "layer": "GND", "net": "GND", "pour_index": 0, "polygon_type": "eSignalLayerPolygon",
         "hatch_style": "ePolySolid", "poured": True, "copper_pour_invalid": False, "in_repour": False, "shelved": False, "native_area_internal": 1.0,
         "segments": [{"kind": "line", "vertex_nm": [15_000_000, 25_000_000]}, {"kind": "line", "vertex_nm": [25_000_000, 25_000_000]},
                      {"kind": "line", "vertex_nm": [25_000_000, 35_000_000]}, {"kind": "line", "vertex_nm": [15_000_000, 35_000_000]}],
         "pieces": [piece], "child_counts": {"regions": 1, "tracks": 0, "arcs": 0, "other": 0}, "unavailable": []},
        {"name": "VCC_L03_P001", "unique_id": "POLY2", "layer": "PWR", "net": "VCC", "pour_index": 1, "polygon_type": "eSignalLayerPolygon",
         "hatch_style": "ePolyHatch45", "poured": True, "copper_pour_invalid": True, "in_repour": False, "shelved": False, "native_area_internal": 1.0,
         "segments": [], "pieces": [], "child_counts": {"regions": 0, "tracks": 12, "arcs": 2, "other": 0}, "unavailable": []},
        {"name": "GND_L04_P002", "unique_id": "POLY3", "layer": "Bottom Layer", "net": "GND", "pour_index": 2, "polygon_type": "eSignalLayerPolygon",
         "hatch_style": "ePolySolid", "poured": False, "copper_pour_invalid": False, "in_repour": False, "shelved": True, "native_area_internal": 1.0,
         "segments": [], "pieces": [], "child_counts": {"regions": 0, "tracks": 0, "arcs": 0, "other": 0}, "unavailable": []},
    ]
    def region(uid, layer, net, kind="eRegionKind_Copper", keepout=False, owner="free", designator=None, skipped=None, contours=None):
        return {"unique_id": uid, "name": None, "layer": layer, "net": net, "region_kind": kind, "keepout": keepout, "owner": owner,
                "designator": designator, "polygon": None, "skipped": skipped, "contours": contours or [], "unavailable": []}
    doc["regions"] = [
        region("RG1", "Top Layer", "SIG", contours=[square(40_000_000, 40_000_000, 41_000_000, 42_000_000)], owner="component", designator="U1"),
        region("RG2", "GND", "GND", keepout=True, contours=[square(30_000_000, 30_000_000, 31_000_000, 31_000_000)]),
        region("RG3", "Top Layer", None, kind="eRegionKind_Cutout", contours=[square(32_000_000, 30_000_000, 33_000_000, 31_000_000)]),
        region("RG4", "GND", "GND", owner="polygon", skipped="polygon_owned"),
        region("RG5", "Top Paste", None, owner="component", designator="U1", skipped="non_copper_layer"),
        region("RG6", "Multi-Layer", None, kind="eRegionKind_BoardCutout", skipped="board_cutout"),
    ]
    doc["fills"] = [{"unique_id": "F1", "layer": "Top Layer", "net": "GND", "keepout": False, "owner": "free", "designator": None, "rotation_deg": 0.0,
                     "skipped": None, "contours": [square(45_000_000, 45_000_000, 47_000_000, 46_000_000)], "unavailable": []}]
    return doc


def test_default_include_keeps_u7_result_shape(tmp_path):
    result = run_ok(tmp_path, poured_fixture())
    assert result["version"] == "1.5.0"
    assert result["filter"]["include"] == ["pads", "vias", "outline"]
    assert "polygons" not in result and "regions" not in result and "fills" not in result and "simplification" not in result


def test_polygons_pour_state_pieces_with_holes_and_area(tmp_path):
    result = run_ok(tmp_path, poured_fixture(include=["polygons"]))
    rows = {row["name"]: row for row in result["polygons"]}
    gnd = rows["GND_L02_P000"]
    assert (gnd["layer"], gnd["net"], gnd["pour_state"], gnd["hatch_style"], gnd["polygon_type"]) == ("GND", "GND", "poured", "solid", "signal")
    assert gnd["poured_area_mm2"] == pytest.approx(100 - 4)
    assert [c["hole"] for c in gnd["pieces"][0]["contours"]] == [False, True]
    assert gnd["pieces"][0]["contours"][1]["points_mm"][0] == [9.0, 9.0]
    assert gnd["bbox_mm"] == [5.0, 5.0, 15.0, 15.0]
    assert len(gnd["outline"]["segments"]) == 4
    assert rows["VCC_L03_P001"]["pour_state"] == "needs_repour"
    assert any(u["field"] == "poured.strokes" for u in rows["VCC_L03_P001"]["unavailable"])
    assert rows["GND_L04_P002"]["pour_state"] == "shelved"
    assert result["counts"]["polygons_not_up_to_date"] == 2
    assert [row["name"] for row in result["polygons"]] == ["GND_L02_P000", "VCC_L03_P001", "GND_L04_P002"]  # stack order


def test_regions_and_fills_kinds_owner_keepout_and_skips(tmp_path):
    result = run_ok(tmp_path, poured_fixture(include=["regions", "fills"]))
    rows = {row["unique_id"]: row for row in result["regions"]}
    assert set(rows) == {"RG1", "RG2", "RG3"}
    assert (rows["RG1"]["kind"], rows["RG1"]["copper"], rows["RG1"]["owner"], rows["RG1"]["designator"]) == ("region", True, "component", "U1")
    assert (rows["RG2"]["copper"], rows["RG2"]["keepout"]) == (False, True)
    assert (rows["RG3"]["kind"], rows["RG3"]["copper"]) == ("polygon-cutout", False)
    assert rows["RG1"]["area_mm2"] == pytest.approx(2.0)
    assert result["counts"]["regions_skipped"] == {"board_cutout": 1, "non_copper_layer": 1, "polygon_owned": 1}
    assert result["counts"]["regions_on_board"] == 6 and result["counts"]["regions_returned"] == 3
    assert result["counts"]["regions_non_copper_layers"] == {"Top Paste": 1}
    fill = result["fills"][0]
    assert (fill["kind"], fill["copper"], fill["net"], fill["area_mm2"]) == ("fill", True, "GND", pytest.approx(2.0))


def test_new_kinds_filters_layer_net_designator_and_bbox_intersect(tmp_path):
    result = run_ok(tmp_path, poured_fixture(include=["polygons", "regions", "fills"], nets=["GND"], layers=["GND"]))
    assert [row["name"] for row in result["polygons"]] == ["GND_L02_P000"]
    assert [row["unique_id"] for row in result["regions"]] == ["RG2"] and result["fills"] == []
    # region_mm touching only the pour's corner keeps it (bounding-box intersection, contours not clipped)
    result = run_ok(tmp_path, poured_fixture(include=["polygons", "regions"], region_mm=[14.5, 14.5, 20, 20]))
    assert [row["name"] for row in result["polygons"]] == ["GND_L02_P000"]
    assert len(result["polygons"][0]["pieces"][0]["contours"][0]["points_mm"]) == 4
    result = run_ok(tmp_path, poured_fixture(include=["polygons", "regions"], designators=["U1"]))
    assert result["polygons"] == [] and [row["unique_id"] for row in result["regions"]] == ["RG1"]


def test_contour_simplification_is_stated_never_silent(tmp_path):
    doc = poured_fixture(include=["polygons"], max_contour_points=16)
    doc["polygons"][0]["pieces"][0]["contours"] = [circle(20_000_000, 30_000_000, 4_000_000, n=360)]
    result = run_ok(tmp_path, doc)
    contour = result["polygons"][0]["pieces"][0]["contours"][0]
    assert len(contour["points_mm"]) <= 16 and contour["simplified_from_points"] == 360 and contour["simplify_tolerance_mm"] > 0
    summary = result["simplification"]
    assert summary["applied"] is True and summary["contours_simplified"] == 1 and summary["points_before"] >= 360
    assert summary["contours_still_over_cap"] == 0
    # area stays the unsimplified one
    assert result["polygons"][0]["poured_area_mm2"] == pytest.approx(3.14159 * 16, rel=1e-3)
    exact = run_ok(tmp_path, poured_fixture(include=["polygons"]))
    assert exact["simplification"]["applied"] is False


@pytest.mark.parametrize("filter_,code", [({"include": ["copper"]}, "INCLUDE_UNKNOWN"), ({"simplify_mm": 0}, "SIMPLIFY_INVALID"),
                                          ({"max_contour_points": 3}, "MAX_CONTOUR_POINTS_INVALID")])
def test_new_parameters_fail_closed(tmp_path, filter_, code):
    completed = run(tmp_path, poured_fixture(**filter_))
    assert completed.returncode == 2 and code in completed.stderr


# ---- etch copper-at (Mac-side, from a saved result) ------------------------------------------------------------------

def test_copper_at_solid_partial_none_and_holes(tmp_path):
    from etch_for_altium import etch_copper_at
    doc = poured_fixture(include=["pads", "polygons", "regions", "fills"])
    # pads on board mm: U1.10 at (5, 5) 0.6x0.9 rot 90 -> inside the GND pour corner region? pour spans 5..15 -> pad straddles its edge
    doc["pads"] += [smd("U9", "1", "GND", 22_000_000, 27_000_000), smd("U9", "2", "GND", 20_000_000, 30_000_000),
                    smd("U9", "3", "GND", 40_000_000, 50_000_000)]
    result = run_ok(tmp_path, doc)
    solid = etch_copper_at.copper_at(result, "U9.1", "GND", "GND", project=True)
    assert (solid["verdict"], solid["covered_percent"], solid["centre_covered"]) == ("solid", 100.0, True)
    assert solid["covering"] == [{"kind": "polygon", "id": "GND_L02_P000"}] and not any("not up to date" in w or "truncated" in w for w in solid["warnings"])
    in_hole = etch_copper_at.copper_at(result, "U9.2", "GND", "GND", project=True)  # centre of the 2x2 mm hole
    assert in_hole["verdict"] == "none" and in_hole["centre_covered"] is False
    edge = etch_copper_at.copper_at(result, "U1.10", "GND", "GND", project=True)  # centred on the pour's corner (5, 5)
    assert edge["verdict"] == "partial" and 0 < edge["covered_percent"] < 100
    other = etch_copper_at.copper_at(result, "U9.1", "GND", "VCC", project=True)
    assert other["verdict"] == "none" and other["other_nets_at_pad_points"] == ["GND"]
    assert etch_copper_at.copper_at(result, "U9.3", "PWR", "VCC", project=True)["warnings"]  # hatched VCC pour on PWR: no pieces -> warned


def test_copper_at_refuses_results_without_pads_and_warns_on_filters(tmp_path):
    from etch_for_altium import etch_copper_at
    result = run_ok(tmp_path, poured_fixture(include=["polygons"]))
    with pytest.raises(ValueError, match="no pads"):
        etch_copper_at.copper_at(result, "U1.10", "GND", "GND", project=True)
    filtered = run_ok(tmp_path, poured_fixture(include=["pads", "polygons"], nets=["GND"], max_contour_points=4))
    value = etch_copper_at.copper_at(filtered, "U1.10", "GND", "GND", project=True)
    assert value["verdict"] == "indeterminate"
    assert "regions" in " ".join(value["indeterminate_reasons"]) and "filtered" in " ".join(value["warnings"])


# ---- sessionJ2 review fixes: never a confident wrong verdict --------------------------------------------------------------

def _at(result, pad, layer, net, project=True):
    from etch_for_altium import etch_copper_at
    return etch_copper_at.copper_at(result, pad, layer, net, project=project)


@pytest.mark.parametrize("filter_,needle,net", [({"designators": ["U9"]}, "designators", "GND"), ({"nets": ["GND"]}, "without 'VCC'", "VCC"),
                                                ({"layers": ["Top Layer"]}, "layers", "GND"), ({"limit": 1}, "truncated", "GND"),
                                                ({"region_mm": [11.9, 6.9, 12.1, 7.1]}, "beyond region_mm", "GND")])
def test_copper_at_filters_that_can_hide_copper_are_indeterminate(tmp_path, filter_, needle, net):
    doc = poured_fixture(include=["pads", "polygons", "regions", "fills"], **filter_)
    doc["pads"] = [smd("U9", "1", "GND", 22_000_000, 27_000_000)] + ([smd("Z1", "1", "GND", 15_000_000, 25_000_000)] if "limit" in filter_ else [])
    doc["regions"].append(dict(doc["regions"][0], unique_id="RG7", layer="GND", net="GND"))  # second GND-layer row so limit 1 truncates regions
    result = run_ok(tmp_path, doc)
    value = _at(result, "U9.1", "GND", net)
    assert value["verdict"] == "indeterminate" and needle in " ".join(value["indeterminate_reasons"])
    plain = _at(run_ok(tmp_path, poured_fixture(include=["pads", "polygons", "regions", "fills"]) | {"pads": doc["pads"]}), "U9.1", "GND", "GND")
    assert plain["verdict"] == "solid" and plain["indeterminate_reasons"] == []


def test_copper_at_uses_layer_override_offset_and_refuses_no_copper_layers(tmp_path):
    doc = poured_fixture(include=["pads", "polygons", "regions", "fills"])
    pad = tht("J1", "1", "GND", 30_000_000, 30_000_000)
    pad["copper"][3]["offset_x_nm"] = 500_000
    pad["copper"][2]["removed"] = True  # PWR: removed unused pad
    doc["pads"] = [pad]
    result = run_ok(tmp_path, doc)
    row = result["pads"][0]
    assert row["layer_overrides"] == [{"layer": "Bottom Layer", "shape": "rectangular", "size_mm": [1.7, 1.7], "offset_mm": [0.5, 0.0]}]
    assert row["no_copper_layers"] == ["PWR"] and "offset_mm" not in row
    bottom = _at(result, "J1.1", "Bottom Layer", "GND")
    assert (bottom["shape"], bottom["offset_mm"], bottom["centre_mm"]) == ("rectangular", [0.5, 0.0], [20.5, 10.0])
    assert bottom["projected"] is False
    pwr = _at(result, "J1.1", "PWR", "GND")
    assert pwr["verdict"] == "indeterminate" and "no copper on PWR" in " ".join(pwr["indeterminate_reasons"])


def test_plane_layer_areas_are_voids_and_copper_at_is_indeterminate(tmp_path):
    doc = poured_fixture(include=["pads", "polygons", "regions", "fills"])
    doc["layer_stack"] = [dict(layer, kind="plane") if layer["name"] == "PWR" else layer for layer in STACK]
    doc["regions"] += [{"unique_id": "PL1", "name": None, "layer": "PWR", "net": "GND", "region_kind": "eRegionKind_Copper", "keepout": False, "owner": "free",
                        "designator": None, "polygon": None, "skipped": None, "contours": [square(10_000_000, 20_000_000, 60_000_000, 55_000_000)], "unavailable": []},
                       {"unique_id": "LU1", "name": None, "layer": None, "net": None, "region_kind": "eRegionKind_Copper", "keepout": False, "owner": "free",
                        "designator": None, "polygon": None, "skipped": "layer_unavailable", "contours": [], "unavailable": [{"field": "layer", "reason": "x"}]}]
    result = run_ok(tmp_path, doc)
    plane = next(row for row in result["regions"] if row["unique_id"] == "PL1")
    assert plane["copper"] is False and "void" in plane["copper_note"]
    assert result["counts"]["regions_skipped"]["layer_unavailable"] == 1
    value = _at(result, "J1.1", "PWR", "GND")
    reasons = " ".join(value["indeterminate_reasons"])
    assert value["verdict"] == "indeterminate" and "plane layer" in reasons and "unreadable layer" in reasons


def test_hatched_target_pour_and_duplicate_pads_and_obround_outline(tmp_path):
    doc = poured_fixture(include=["pads", "polygons", "regions", "fills"])
    obround = smd("U9", "5", "GND", 22_000_000, 27_000_000)
    obround["rotation_deg"] = 0.0
    obround["copper"][0].update(shape="eRounded", x_nm=2_000_000, y_nm=1_000_000)
    import math
    stadium = []  # copper hugging the 2 x 1 mm stadium (r 0.52 around the 0.5 mm half-length spine): box corners fall outside
    for i in range(64):
        t = 2 * math.pi * i / 64
        cx = 22_000_000 + (500_000 if math.cos(t) >= 0 else -500_000)
        stadium.append([round(cx + 520_000 * math.cos(t)), round(27_000_000 + 520_000 * math.sin(t))])
    doc["regions"].append({"unique_id": "ST1", "name": None, "layer": "Top Layer", "net": "SIG", "region_kind": "eRegionKind_Copper", "keepout": False,
                           "owner": "free", "designator": None, "polygon": None, "skipped": None, "contours": [{"is_hole": False, "points_nm": stadium}], "unavailable": []})
    doc["pads"] += [obround, smd("U9", "1", "GND", 22_000_000, 27_000_000), smd("U9", "1", "GND", 40_000_000, 50_000_000)]
    result = run_ok(tmp_path, doc)
    value = _at(result, "U9.5", "Top Layer", "SIG")
    assert value["verdict"] == "solid" and value["shape"] == "rounded" and "coverage, not connectivity" in value["method"]
    duplicate = _at(result, "U9.1", "GND", "GND")
    assert duplicate["verdict"] == "partial" and len(duplicate["pads"]) == 2 and {p["verdict"] for p in duplicate["pads"]} == {"solid", "none"}
    assert any("2 pads named U9.1" in w for w in duplicate["warnings"])
    hatched = _at(result, "U9.5", "PWR", "VCC")
    assert hatched["verdict"] == "indeterminate" and "VCC_L03_P001" in " ".join(hatched["indeterminate_reasons"])
    absent = _at(result, "U9.5", "Top Layer", "NOPE")
    assert absent["verdict"] == "indeterminate" and any("'NOPE' is not in the result" in r for r in absent["indeterminate_reasons"])


def test_simplification_clamps_tolerance_checks_topology_and_keeps_raw_bbox(tmp_path):
    doc = poured_fixture(include=["polygons"], simplify_mm=10, max_contour_points=4)
    doc["polygons"][0]["pieces"][0]["contours"] = [circle(20_000_000, 30_000_000, 40_000_000, n=360)]
    contour = run_ok(tmp_path, doc)["polygons"][0]["pieces"][0]["contours"][0]
    assert contour["simplify_tolerance_mm"] == 10  # first cap step was simplify_mm * 2 = 20 mm before the clamp
    doc = poured_fixture(include=["polygons"], simplify_mm=1)
    outer = {"is_hole": False, "points_nm": [[15_000_000, 25_000_000], [25_000_000, 25_000_000], [25_000_000, 35_000_000], [20_000_000, 35_500_000], [15_000_000, 35_000_000]]}
    hole = {"is_hole": True, "points_nm": [[19_500_000, 34_500_000], [20_500_000, 34_500_000], [20_000_000, 35_200_000]]}
    doc["polygons"][0]["pieces"][0]["contours"] = [outer, hole]
    result = run_ok(tmp_path, doc)
    gnd = result["polygons"][0]
    assert gnd["bbox_mm"] == [5.0, 5.0, 15.0, 15.5]  # raw extent, the simplified outer stops at 15.0
    assert gnd["pieces"][0]["contours"][1]["topology_violation"] is True
    assert result["simplification"]["topology_violations"] == 1 and "not guaranteed" in result["simplification"]["method"]


def test_unpoured_polygon_matches_region_on_outline_and_pour_state_unknown(tmp_path):
    doc = poured_fixture(include=["polygons"], region_mm=[31, 21, 32, 22])
    shelved = doc["polygons"][2]
    shelved["segments"] = [{"kind": "line", "vertex_nm": [40_000_000, 40_000_000]}, {"kind": "line", "vertex_nm": [45_000_000, 40_000_000]},
                           {"kind": "line", "vertex_nm": [45_000_000, 45_000_000]}, {"kind": "line", "vertex_nm": [40_000_000, 45_000_000]}]
    shelved["shelved"] = None
    result = run_ok(tmp_path, doc)
    assert [row["name"] for row in result["polygons"]] == ["GND_L04_P002"]
    row = result["polygons"][0]
    assert row["bbox_mm"] is None and row["outline_bbox_mm"] == [30.0, 20.0, 35.0, 25.0]
    assert row["pour_state"] == "unknown" and "cannot be told apart" in row["pour_state_note"]


def test_phantom_predicate_is_shared_by_copper_mcad_and_object_records(tmp_path):
    doc = fixture(include=["outline"])
    doc["outline"]["cutouts"].append({"unique_id": "BR1", "is_board_region": True,
                                      "contours": [{"is_hole": False, "points_nm": [[1, 1], [2, 1], [2, 2]]}], "unavailable": []})
    outline = run_ok(tmp_path, doc)["outline"]
    assert [c["unique_id"] for c in outline["cutouts"]] == ["CUT1"]
    assert [c["unique_id"] for c in outline["excluded_cutouts"]] == ["BR1"] and "planning regions" in outline["excluded_cutouts"][0]["reason"]
    mcad = (POC / "McadActions.cs").read_text(encoding="utf-8")
    records = (POC / "ObjectRecords.cs").read_text(encoding="utf-8")
    assert "PcbCopperActions.PhantomReason(" in mcad and "boardRegions.Contains(" not in mcad
    assert "PcbCopperActions.PhantomReason(" in records and '"board-region"' in records
    assert "CopperGeometryCore.PhantomCutoutReason(" in SOURCE


# ---- U8b follow-ups: synthetic results, hand-computed geometry -------------------------------------------------------

def _square(x0, y0, x1, y1, hole=False, **extra):
    return {"hole": hole, "points_mm": [[x0, y0], [x1, y0], [x1, y1], [x0, y1]], **extra}


def _region(uid, net, *contours, layer="L2"):
    return {"kind": "region", "unique_id": uid, "net": net, "layer": layer, "copper": True, "contours": list(contours)}


def _pad(x=5.0, y=5.0, size=(1.0, 1.0), layers=("L2",), uid="P1", **extra):
    return {"designator": "U1", "pin": "1", "net": "GND", "layers": list(layers), "side": "top", "x_mm": x, "y_mm": y,
            "size_mm": list(size), "shape": "rectangular", "rotation_deg": 0.0, "unique_id": uid, **extra}


def _result(pads, regions, polygons=(), **extra):
    return {"version": "1.4.0", "filter": {"include": ["pads", "polygons", "regions", "fills"]}, "frame": "board",
            "layer_stack": [{"name": "Top Layer", "kind": "signal"}, {"name": "L2", "kind": "signal"}],
            "pads": list(pads), "regions": list(regions), "polygons": list(polygons), "fills": [], **extra}


def test_sub_grid_hole_and_slit_are_caught_by_the_exact_edge_test():
    from etch_for_altium import etch_copper_at as ca
    # 1 x 1 mm pad at (5, 5): grid offsets are multiples of 1/15 mm (0.0667); outline points at +-0.495 and 0.
    plain = ca.copper_at(_result([_pad()], [_region("R1", "GND", _square(0, 0, 10, 10))]), "U1.1", "L2", "GND")
    assert plain["verdict"] == "solid" and plain["covered_percent"] == 100.0
    # 0.01 mm hole at 5.05..5.06: between the 0.0 and 0.0667 offsets, so every sample is covered; its edges cross the pad
    holed = _result([_pad()], [_region("R1", "GND", _square(0, 0, 10, 10), _square(5.05, 5.05, 5.06, 5.06, hole=True))])
    value = ca.copper_at(holed, "U1.1", "L2", "GND")
    assert (value["verdict"], value["covered_percent"]) == ("partial", 100.0)
    # 0.01 mm slit at x 5.00..5.01 under a pad centred at 5.23: samples at 4.963 and 5.030 straddle it
    slit = _result([_pad(x=5.23)], [_region("A", "GND", _square(0, 0, 5.0, 10)), _region("B", "GND", _square(5.01, 0, 10, 10))])
    assert ca.copper_at(slit, "U1.1", "L2", "GND")["verdict"] == "partial"
    # overlapping pieces of the net: their inner edges (x 4 and x 6) cross the pad, both sides covered -> still solid
    overlap = _result([_pad()], [_region("A", "GND", _square(0, 0, 6, 10)), _region("B", "GND", _square(4, 0, 10, 10))])
    assert ca.copper_at(overlap, "U1.1", "L2", "GND")["verdict"] == "solid"
    # sliver 5.30..5.31 (between the 0.2667 and 0.3333 offsets) inside the pad: grid none, edges inside -> partial
    sliver = _result([_pad()], [_region("S", "GND", _square(5.30, 4.8, 5.31, 5.2))])
    assert ca.copper_at(sliver, "U1.1", "L2", "GND")["verdict"] == "partial"


def test_simplified_edge_near_the_pad_is_indeterminate_only_within_its_tolerance():
    from etch_for_altium import etch_copper_at as ca
    # region edge at x 5.6; the full-size pad ends at 5.5: distance 0.1 mm
    near = _result([_pad()], [_region("R1", "GND", _square(0, 0, 5.6, 10, simplify_tolerance_mm=0.2))],
                   simplification={"applied": True, "topology_violations": 0})
    value = ca.copper_at(near, "U1.1", "L2", "GND")
    assert value["verdict"] == "indeterminate" and any("simplification tolerance (0.2 mm)" in r for r in value["indeterminate_reasons"])
    far = _result([_pad()], [_region("R1", "GND", _square(0, 0, 5.6, 10, simplify_tolerance_mm=0.05))],
                  simplification={"applied": True, "topology_violations": 0})
    assert ca.copper_at(far, "U1.1", "L2", "GND")["verdict"] == "solid"


def test_duplicate_pads_unknown_and_wrong_case_nets_scope_projection_shelved_and_missing_y():
    from etch_for_altium import etch_copper_at as ca
    copper = _region("R1", "GND", _square(0, 0, 10, 10))
    custom = _pad(x=20.0, uid="P2", shape="custom")
    mixed = ca.copper_at(_result([_pad(), _pad(x=20.0, uid="P2")], [copper]), "U1.1", "L2", "GND")
    assert mixed["verdict"] == "partial" and [p["verdict"] for p in mixed["pads"]] == ["solid", "none"]
    assert ca.copper_at(_result([_pad(), custom], [copper]), "U1.1", "L2", "GND")["verdict"] == "indeterminate"
    with pytest.raises(ValueError, match="did you mean 'GND'"):
        ca.copper_at(_result([_pad()], [copper]), "U1.1", "L2", "gnd")
    unknown = ca.copper_at(_result([_pad()], [copper]), "U1.1", "L2", "NOPE")
    assert unknown["verdict"] == "indeterminate" and any("'NOPE' is not in the result" in r for r in unknown["indeterminate_reasons"])
    assert mixed["scope"] == {"counted": ["polygons", "regions", "fills"], "not_counted": ["tracks", "arcs", "pads", "vias"],
                              "tracks_in_result": False, "projected": False, "note": mixed["scope"]["note"]}
    top = _result([_pad(layers=("Top Layer",))], [copper])
    off = ca.copper_at(top, "U1.1", "L2", "GND")
    assert off["verdict"] == "indeterminate" and any("--project" in r for r in off["indeterminate_reasons"])
    on = ca.copper_at(top, "U1.1", "L2", "GND", project=True)
    assert on["verdict"] == "solid" and on["projected"] is True and on["scope"]["projected"] is True
    shelved = {"name": "GND_L2", "net": "GND", "layer": "L2", "pour_state": "shelved", "pieces": []}
    value = ca.copper_at(_result([_pad()], [copper], polygons=[shelved]), "U1.1", "L2", "GND")
    assert value["verdict"] == "solid" and any("GND_L2" in w and "shelved" in w for w in value["warnings"])
    no_y = ca.copper_at(_result([_pad(y=None)], [copper]), "U1.1", "L2", "GND")
    assert no_y["verdict"] == "indeterminate" and any("no position or size" in r for r in no_y["indeterminate_reasons"])


def test_bounding_box_prefilter_skips_far_pieces(monkeypatch):
    from etch_for_altium import etch_copper_at as ca
    far = [_region(f"F{i}", "GND", _square(100 + i, 100, 100.5 + i, 100.5)) for i in range(50)]
    calls = []
    real = ca.inside_piece
    monkeypatch.setattr(ca, "inside_piece", lambda point, contours: calls.append(1) or real(point, contours))
    value = ca.copper_at(_result([_pad()], [_region("R1", "GND", _square(0, 0, 10, 10)), *far]), "U1.1", "L2", "GND")
    # 15x15 grid + 8 outline + centre for the verdict, 9 covering points twice (target and all pieces): only R1 is tested
    assert value["verdict"] == "solid" and len(calls) == 225 + 8 + 1 + 9 + 9


def test_frame_cutout_with_a_hole_is_a_real_cutout_not_a_phantom(tmp_path):
    document = fixture()
    outline = document["outline"]
    frame = {"unique_id": "CUTF", "is_board_region": False, "contours": [
        {"is_hole": False, "points_nm": [[10_000_000, 20_000_000], [60_000_000, 20_000_000], [60_000_000, 55_000_000], [10_000_000, 55_000_000]]},
        {"is_hole": True, "points_nm": [[12_000_000, 22_000_000], [58_000_000, 22_000_000], [58_000_000, 53_000_000], [12_000_000, 53_000_000]]}]}
    outline["cutouts"].append(frame)
    out = json.loads(run(tmp_path, document).stdout)["outline"]
    # net area (50*35 - 46*31) / (50*35) = 324 / 1750 = 18.5 % < 99 %: kept
    assert [c["unique_id"] for c in out["cutouts"]] == ["CUT1", "CUTF"] and out["excluded_cutouts"] == []


def test_edge_test_splits_crossing_edges_at_other_target_edges():
    from etch_for_altium import etch_copper_at as ca
    # Review O finding 1. Plane A with a 0.01 mm slit hole x 5.03..5.04, y 4.0..5.3 under the 1 x 1 mm pad at (5, 5); region B
    # of the same net covers y >= 4.85. Uncovered inside the pad: x 5.03..5.04, y 4.505..4.85. Grid samples sit at multiples of
    # 1/15 mm from 5.0 (5.0, 5.0667): none falls in the slit, so 100 % sampled. The slit edges clipped to the pad run
    # y 4.505..5.295 (midpoint 4.90, covered by B on both sides) and B's edge y 4.85 has its midpoint at x 5.0 (A both sides):
    # a midpoint-only test reads solid. Split at B's edge, the slit sub-segment y 4.505..4.85 has copper on one side only.
    slit = _result([_pad()], [_region("A", "GND", _square(0, 0, 10, 10), _square(5.03, 4.0, 5.04, 5.3, hole=True)),
                              _region("B", "GND", _square(0, 4.85, 10, 10))])
    value = ca.copper_at(slit, "U1.1", "L2", "GND")
    assert (value["verdict"], value["covered_percent"]) == ("partial", 100.0)
    assert not any(ca.inside_piece((5.035, 4.7), p["contours"]) for p in ca.copper_pieces(slit, "L2"))
    # control: B covers y >= 4.0, so the whole slit part inside the pad is filled; every sub-segment is covered both sides
    filled = _result([_pad()], [_region("A", "GND", _square(0, 0, 10, 10), _square(5.03, 4.0, 5.04, 5.3, hole=True)),
                               _region("B", "GND", _square(0, 4.0, 10, 10))])
    assert ca.copper_at(filled, "U1.1", "L2", "GND")["verdict"] == "solid"
    # crossings: a->b split where c->d meets it; collinear overlap gives both ends; parallel apart gives nothing
    assert ca._crossings((0, 0), (10, 0), (5, -1), (5, 1)) == [0.5]
    assert ca._crossings((0, 0), (10, 0), (2, 0), (7, 0)) == [0.2, 0.7]
    assert ca._crossings((0, 0), (10, 0), (2, 1), (7, 1)) == []


def _line(uid, net, layer, **extra):
    row = {"unique_id": uid, "net": net, "layer": layer, "keepout": False, "owner": "free", "designator": None, "skipped": None, "unavailable": []}
    row.update(extra)
    return row


def test_tracks_arcs_components_are_opt_in_shaped_and_filtered(tmp_path):
    document = fixture(include=["tracks", "arcs", "components"], region_mm=[0, 0, 12, 12])
    document["tracks"] = [
        _line("T1", "SIG", "PWR", start_nm=[12_000_000, 22_000_000], end_nm=[15_000_000, 26_000_000], width_nm=200_000),
        _line("T2", "SIG", "Top Layer", start_nm=[40_000_000, 40_000_000], end_nm=[45_000_000, 40_000_000], width_nm=200_000),
        _line("T3", None, "Top Overlay", start_nm=[12_000_000, 22_000_000], end_nm=[13_000_000, 22_000_000], width_nm=150_000, skipped="non_copper_layer"),
        _line("T4", "GND", "GND", start_nm=[12_000_000, 22_000_000], end_nm=[13_000_000, 22_000_000], width_nm=150_000, owner="polygon", skipped="polygon_owned"),
        _line("T5", None, "Top Layer", start_nm=[11_000_000, 21_000_000], end_nm=[13_000_000, 21_000_000], width_nm=100_000, keepout=True)]
    document["arcs"] = [_line("A1", "SIG", "Top Layer", center_nm=[11_000_000, 21_000_000], radius_nm=1_000_000, width_nm=200_000, start_deg=0.0, end_deg=90.0)]
    document["components"] = [{"designator": "U1", "unique_id": "C1", "layer": "Top Layer", "x_nm": 15_000_000, "y_nm": 25_000_000, "rotation_deg": 0.0,
                               "pattern": "QFN", "bounds_nm": [14_000_000, 24_000_000, 17_000_000, 26_000_000], "unavailable": []},
                              {"designator": "R9", "unique_id": "C2", "layer": "Bottom Layer", "x_nm": 50_000_000, "y_nm": 50_000_000, "rotation_deg": 0.0,
                               "pattern": "0402", "bounds_nm": [49_000_000, 49_000_000, 51_000_000, 51_000_000], "unavailable": []}]
    result = run(tmp_path, document)
    assert result.returncode == 0, result.stderr
    value = json.loads(result.stdout)
    assert value["version"] == "1.5.0"
    assert [row["unique_id"] for row in value["tracks"]] == ["T5", "T1"]  # T2 outside region, T3/T4 skipped; stack order Top before PWR
    t1 = value["tracks"][1]
    assert t1["start_mm"] == [2.0, 2.0] and t1["end_mm"] == [5.0, 6.0] and t1["length_mm"] == 5.0 and t1["width_mm"] == 0.2 and t1["copper"] is True
    assert value["tracks"][0]["copper"] is False  # keepout line is never copper
    assert value["counts"]["tracks_skipped"] == {"non_copper_layer": 1, "polygon_owned": 1}
    arc = value["arcs"][0]
    assert arc["center_mm"] == [1.0, 1.0] and arc["sweep_deg"] == 90.0 and abs(arc["length_mm"] - 1.570796) < 1e-6
    assert [row["designator"] for row in value["components"]] == ["U1"] and value["components"][0]["bounds_mm"] == [4.0, 4.0, 7.0, 6.0]
    assert "pads" in value and value["filter"]["include"] == ["tracks", "arcs", "components"]


def test_track_limit_truncates_and_default_include_has_no_lines(tmp_path):
    document = fixture(include=["tracks"], limit=1)
    document["tracks"] = [_line(f"T{i}", "SIG", "Top Layer", start_nm=[12_000_000 + i, 22_000_000], end_nm=[13_000_000, 22_000_000], width_nm=100_000) for i in range(3)]
    value = json.loads(run(tmp_path, document).stdout)
    assert value["truncated"] is True and "tracks" in value["truncated_kinds"] and len(value["tracks"]) == 1
    assert "tracks" not in shape(tmp_path)


def test_rounded_corner_radius_and_custom_pad_outline(tmp_path):
    # N11/F1 (recheck 2026-12-03): corner radius of rounded-rectangle pads and custom-pad outlines as polygons, in the pad's frame.
    document = fixture()
    rounded = document["pads"][0]["copper"][0]
    rounded.update({"corner_radius_percent": 25, "corner_radius_nm": 75_000})
    custom = document["pads"][1]
    custom["copper"][0].update({"shape": "eRoundedRectangular", "outline_frame": "pad-local", "outline": [{"is_hole": False, "points_nm": [
        [-300_000, -450_000], [300_000, -450_000], [300_000, 450_000]]}]})   # pad-local, pad at (16, 25) mm rotated 90 deg
    result = run(tmp_path, document)
    assert result.returncode == 0, result.stderr
    pads = {(row["designator"], row["pin"]): row for row in json.loads(result.stdout)["pads"]}
    assert pads[("U1", "10")]["corner_radius_percent"] == 25 and pads[("U1", "10")]["corner_radius_mm"] == 0.075
    outline = pads[("U1", "2")]["outline"]
    ox, oy = ORIGIN[0] / 1e6, ORIGIN[1] / 1e6
    assert outline[0]["hole"] is False
    assert outline[0]["points_mm"][1] == [round(16.45 - ox, 6), round(25.3 - oy, 6)]
    assert "corner_radius_mm" not in pads[("R5", "1")]


def test_custom_pad_outline_without_pad_local_frame_is_absolute(tmp_path):
    # review 9: only a native row marked outline_frame "pad-local" is placed at the pad; anything else is absolute.
    document = fixture()
    document["pads"][1]["copper"][0].update({"outline": [{"is_hole": False, "points_nm": [[17_000_000, 26_000_000], [18_000_000, 26_000_000], [18_000_000, 27_000_000]]}]})
    result = run(tmp_path, document)
    assert result.returncode == 0, result.stderr
    pads = {(row["designator"], row["pin"]): row for row in json.loads(result.stdout)["pads"]}
    ox, oy = ORIGIN[0] / 1e6, ORIGIN[1] / 1e6
    assert pads[("U1", "2")]["outline"][0]["points_mm"][0] == [round(17 - ox, 6), round(26 - oy, 6)]
