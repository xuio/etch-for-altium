"""U7A (H170 point 4): replies give the board unit plus integer nm next to every *_mm / *_internal length.
Pattern: existing fields stay byte-identical; added are a top-level ``board_unit`` and a ``<base>_nm`` sibling per length."""
from __future__ import annotations

import json
import re
from pathlib import Path

import pytest

from etch_for_altium import etch_lengths, etch_spatial

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"
WORKER = ROOT / "native" / "managed-plugin" / "src" / "Etch.Worker" / "Etch.Worker.csproj"


@pytest.mark.parametrize(("mm", "nm"), [(0.25, 250_000), (6.35e-05, 64), (-6.35e-05, -64), (1.2345678, 1_234_568),
                                        (0.0, 0), (-0.0000005, -1), (54.864, 54_864_000)])
def test_mm_to_nm_rounds_the_shown_decimal_ties_away(mm, nm):
    assert etch_lengths.mm_to_nm(mm) == nm


@pytest.mark.parametrize("coord", [1, 25, 75, 127, 10_000, 123_457, -25, 2_000_000_001])
def test_mm_to_nm_of_a_coordinate_equals_coord_to_nm(coord):
    assert etch_lengths.mm_to_nm(coord * 0.00000254) == etch_lengths.coord_to_nm(coord)


def test_add_nm_adds_siblings_and_board_unit_only():
    reply = {"width_mm": 0.25, "bounds_mm": [0.0, 1.5, None, -2.54], "rows": [{"min_gap_mm": 0.1, "min_gap_nm": 7}],
             "ok": True, "flag_mm": True, "name_mm": "x", "extra": {"length_mm": None}}
    before = json.dumps(reply, sort_keys=True)
    out = etch_lengths.add_nm(reply, "mm")
    assert out["board_unit"] == "mm"
    assert out["width_nm"] == 250_000 and out["bounds_nm"] == [0, 1_500_000, None, -2_540_000]
    assert out["rows"][0]["min_gap_nm"] == 7                     # an existing *_nm field is never touched
    assert "flag_nm" not in out and "name_nm" not in out         # bools / strings are not lengths
    assert out["extra"]["length_nm"] is None
    stripped = {k: v for k, v in out.items() if k not in ("board_unit", "width_nm", "bounds_nm")}
    stripped["extra"] = {"length_mm": None}
    assert json.dumps(stripped, sort_keys=True) == before        # every existing field byte-identical


def test_add_nm_internal_coords_and_areas():
    reply = {"pads": [{"x_internal": 127, "hole_size_internal": 300_000, "native_area_internal": 5.0}]}
    out = etch_lengths.add_nm(reply, None, internal=True)
    pad = out["pads"][0]
    assert pad["x_nm"] == 323 and pad["hole_size_nm"] == 762_000
    assert "native_area_nm" not in pad and out["internal_unit"] == "altium_coord" and "board_unit" not in out


def test_spatial_reply_has_board_unit_and_nm():
    from test_etch_spatial import geometry
    result = geometry()
    result["board_unit"] = "mil"
    value, _ = etch_spatial.answer(result, {"cached": True}, "net", {"net": "SPI"})
    assert value["board_unit"] == "mil" and value["units"] == "mm"
    assert value["total_track_length_nm"] == etch_lengths.mm_to_nm(value["total_track_length_mm"])
    assert "board_unit" not in value["geometry"]
    old, _ = etch_spatial.answer(geometry(), {"cached": True}, "net", {"net": "SPI"})
    assert old["board_unit"] is None                             # geometry saved before U7A: unit not recorded


def test_spatial_dispatch_adds_nm():
    source = (ROOT / "src" / "etch_for_altium" / "etch_spatial.py").read_text(encoding="utf-8")
    assert 'etch_lengths.add_nm(value, result.get("board_unit"))' in source


def test_copper_inspect_and_pcb_query_state_the_board_unit():
    copper = (PLUGIN / "PcbCopperActions.cs").read_text(encoding="utf-8")
    assert 'result["board_unit"] = ReplyUnits.BoardUnit(board)' in copper
    query = (PLUGIN / "QueryActions.cs").read_text(encoding="utf-8")
    assert "ReplyUnits.WithNm(" in query and "ReplyUnits.BoardUnit(" in query


def test_reply_units_helper_is_compiled_and_mirrors_python():
    helper = (PLUGIN / "ReplyUnits.cs").read_text(encoding="utf-8")
    assert '"_mm"' in helper and '"_internal"' in helper and "LengthCore.CoordToNm(" in helper
    assert "MidpointRounding.AwayFromZero" in helper and '"area"' in helper
    assert r'..\Etch.Plugin\ReplyUnits.cs' in WORKER.read_text(encoding="utf-8")


def test_library_pcblib_inspect_adds_nm_for_internal_coords():
    source = (PLUGIN / "LibraryActions.cs").read_text(encoding="utf-8")
    assert re.search(r"ReplyUnits\.WithNm\(InspectPcbLib\(", source)


def test_mate_item_ray_origin_is_unit_strings():
    source = (PLUGIN / "MultiBoardAssemblyActions.cs").read_text(encoding="utf-8")
    assert "ray_origin = LengthVector(ray.Item2)" in source
    assert 'OriginValue(value.GetProperty("ray_origin"))' in source
    assert 'VectorValue(value.GetProperty("ray_origin"))' not in source
