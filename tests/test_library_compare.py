"""Library compare rules, run through ProviderDataCli on the Altium-free LibraryCompare core.

Rotations compare modulo 360: Altium stores a primitive at 360 degrees but reads it back as 0 after any save, so a
footprint pulled with "360" could never converge (LIBRARY_STATE_DRIFT_REMAINS). Pull keeps emitting what Altium
reports (content hashes unchanged); plan, drift and collateral equality ignore full turns. Arc angles are not
rotations. Custom pad shapes read back point by point (layer, shape_kind, main contour, holes, order)."""
from __future__ import annotations

import copy
import json
from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
STATE = ROOT / "native/managed-plugin/src/Etch.Plugin/LibraryStateActions.cs"
MUTATION = ROOT / "native/managed-plugin/src/Etch.Plugin/LibraryMutationActions.cs"


def footprint(rotation, hole="0", arc_end="360", model=("0", "0", "0")):
    return {"primitives": [
        {"kind": "text", "rotation_deg": rotation, "text": ".Designator"},
        {"kind": "pad", "rotation_deg": "90", "hole_rotation_deg": hole},
        {"kind": "arc", "start_angle_deg": "0", "end_angle_deg": arc_end},
        {"kind": "component-body", "model_planar_rotation": model[2], "model_rotation": list(model)},
    ]}


def rotation(a, b):
    return run_json("library-compare", [{"rotation": [a, b]}])[0]


def test_full_turn_equals_zero_and_negative_angles_wrap():
    assert rotation(footprint("360"), footprint("0"))["equivalent"] is True
    assert rotation(footprint("-90"), footprint("270"))["equivalent"] is True
    assert rotation(footprint("0", hole="720"), footprint("0", hole="0"))["equivalent"] is True
    assert rotation(footprint("0", model=("360", "-180", "450")), footprint("0", model=("0", "180", "90")))["equivalent"] is True
    assert rotation({"rotation_deg": 360.0}, {"rotation_deg": 0})["equivalent"] is True


def test_real_rotation_and_arc_angle_differences_stay_different():
    assert rotation(footprint("90"), footprint("0"))["equivalent"] is False
    assert rotation(footprint("0", hole="45"), footprint("0", hole="0"))["equivalent"] is False
    # A full-circle arc (0..360) is not a rotation: it must not collapse to 0..0.
    assert rotation(footprint("0", arc_end="360"), footprint("0", arc_end="0"))["equivalent"] is False


def test_normalized_copy_keeps_strings_and_leaves_other_fields():
    normalized = rotation(footprint("360", hole="-90"), footprint("0"))["normalized_a"]
    text, pad, arc, _ = normalized["primitives"]
    assert text == {"kind": "text", "rotation_deg": "0", "text": ".Designator"}
    assert pad["rotation_deg"] == "90" and pad["hole_rotation_deg"] == "270"
    assert arc["end_angle_deg"] == "360"


def test_plan_drift_and_collateral_use_the_rotation_rule_without_changing_hashes():
    text = STATE.read_text(encoding="utf-8")
    assert text.count("NormalizedOnlyDifference(") == 4  # definition + plan + drift + collateral
    assert "afterHash = beforeHash; // differs only by a full turn (360 == 0) or a normalized custom pad size" in text
    # The content hash itself is untouched (no canonical 360 -> 0 rewrite).
    assert "LibraryCompare" not in (ROOT / "native/managed-plugin/src/Etch.ProviderData/ProviderDocuments.cs").read_text(encoding="utf-8")


SQUARE = [[0, 0], [100, 0], [100, 100], [0, 100]]
PENTAGON = [[0, 0], [100, 0], [120, 60], [50, 110], [-20, 60]]


def shape(layer="top", main=PENTAGON, holes=None, kind=0):
    row = {"layer": layer, "shape_kind": kind, "main_contour_internal": main}
    if holes is not None:
        row["holes_internal"] = holes
    return row


def match(pad, readback):
    return run_json("library-compare", [{"pad": pad, "readback": readback}])[0]


def test_custom_shape_readback_compares_every_point():
    pad = {"custom_shapes": [shape(), shape("bottom", SQUARE, holes=[[[10, 10], [20, 10], [20, 20]]])]}
    assert match(pad, pad) is True
    moved = {"custom_shapes": [shape(main=PENTAGON[:-1] + [[-20, 61]]), pad["custom_shapes"][1]]}
    assert match(pad, moved) is False
    assert match(pad, {"custom_shapes": [shape(), shape("bottom", SQUARE)]}) is False  # hole lost
    assert match(pad, {"custom_shapes": [shape("mid"), pad["custom_shapes"][1]]}) is False  # layer differs
    assert match(pad, {"custom_shapes": [shape(kind=1), pad["custom_shapes"][1]]}) is False  # kind differs
    assert match(pad, {"custom_shapes": [shape()]}) is False  # one layer lost
    assert match(pad, {"custom_shapes": list(reversed(pad["custom_shapes"]))}) is False  # order is pulled order


def test_ordinary_pads_and_malformed_rings():
    assert match({"shape": "rectangular"}, {"shape": "rectangular"}) is True
    assert match({"shape": "rectangular"}, {"custom_shapes": [shape()]}) is False
    assert match({"custom_shapes": [shape()]}, {}) is False
    assert match({"custom_shapes": [shape(main=[[0, 0], [1, 1]])]}, {"custom_shapes": [shape(main=[[0, 0], [1, 1]])]}) is False
    assert match({"custom_shapes": [shape(main=[[0, 0], [1, 1], ["2", 2]])]}, {"custom_shapes": [shape()]}) is False


def test_converge_writer_uses_the_shared_point_compare():
    text = MUTATION.read_text(encoding="utf-8")
    assert "PadCustomShapesMatch(JsonElement expected, JsonElement specific) => Etch.LibraryCompare.CustomShapesMatch(" in text
    assert "if (!PadCustomShapesMatch(expected, specific))" in text
    assert '"PAD_CUSTOM_SHAPE_KIND_UNSUPPORTED"' in text and '"ecustomshape" => AltiumEnum.Value<PCB.TShape>("eCustomShape")' in text



def test_pad_offsets_are_one_per_pad_in_every_mode():
    # Seen live: simple, top-mid-bottom and full-stack pads all reopen with the last offset written on every layer.
    text = MUTATION.read_text(encoding="utf-8")
    assert text.count('"PAD_OFFSET_ONE_PER_PAD"') == 2 and "if (mx != tx || my != ty || bx != tx || by != ty)" in text
    assert "PAD_OFFSET_SHARED_IN_SIMPLE_MODE" not in text and "PAD_STACK_LAYER_OFFSET_UNSUPPORTED" not in text
    assert '"PAD_STACK_MID_LAYER1_IS_SUMMARY"' in text


RESAVE = ROOT / "tests/fixtures/library_compare/custom_pad_resave.json"


def pad_pair():
    data = json.loads(RESAVE.read_text(encoding="utf-8"))
    return data["written"], data["resaved"]


def test_custom_pad_size_normalized_by_a_later_save_is_not_a_change():
    # Seen live: an etch-written custom pad reads back 10000x10000 after a whole-library save of another
    # footprint, which made converge of an unrelated footprint refuse LIBRARY_COLLATERAL_CHANGE.
    written, resaved = pad_pair()
    assert written["x_size_internal"] == 728346 and resaved["x_size_internal"] == 10000
    result = rotation({"primitives": [written]}, {"primitives": [resaved]})
    assert result["equivalent"] is True
    normalized = result["normalized_a"]["primitives"][0]
    assert not {"x_size_internal", "y_size_internal", "mid_x_size_internal", "bottom_y_size_internal"} & set(normalized)
    assert normalized["custom_shapes"] == written["custom_shapes"] and normalized["hole_size_internal"] == 0


def test_custom_pad_outline_position_layer_and_shape_still_compare():
    written, resaved = pad_pair()
    moved_point = copy.deepcopy(resaved)
    moved_point["custom_shapes"][0]["main_contour_internal"][0][0] += 1
    moved_pad = dict(resaved, x_internal=resaved["x_internal"] + 1)
    other_layer = dict(resaved, layer="BottomLayer")
    not_custom = dict(written, shape="rectangular", top_shape="rectangular", mid_shape="rectangular", bottom_shape="rectangular")
    for changed in (moved_point, moved_pad, other_layer, not_custom):
        assert rotation({"primitives": [written]}, {"primitives": [changed]})["equivalent"] is False
    # Ordinary pads keep comparing their size; only the customshape layer drops it (top custom, bottom rectangular).
    rect = {"kind": "pad", "shape": "rectangular", "x_size_internal": 100, "y_size_internal": 50}
    assert rotation(rect, dict(rect, x_size_internal=10000))["equivalent"] is False
    mixed = dict(rect, shape="customshape", top_shape="customshape", bottom_shape="rectangular", bottom_x_size_internal=100)
    assert rotation(dict(mixed, x_size_internal=10000), mixed)["equivalent"] is True
    assert rotation(dict(mixed, bottom_x_size_internal=10000), mixed)["equivalent"] is False
