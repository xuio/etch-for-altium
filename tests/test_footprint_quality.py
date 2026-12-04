import json
from pathlib import Path

import pytest

from etch_for_altium.footprint_quality import (
    _paste_apertures,
    bounds,
    contains,
    exact_duplicate_primitive_groups,
    intersects,
    pad_has_paste_source,
    pads_overlap,
    pads_share_copper_layer,
    silk_pad_clearance_internal,
    validate,
    validate_native_model_pose,
)


@pytest.mark.monorepo
def test_native_ipc_ttf_note_uses_real_height_for_printability():
    root = Path(__file__).resolve().parents[3]
    bundle = json.loads((root / "hardware/altium/sources/polarfire-fcg484/pcblib.bundle.json").read_text())
    result = validate(bundle, root / "hardware/altium")
    assert not [finding for finding in result["findings"]
                if finding.get("footprint") == "FCG484P100_2300X2300X265"
                and finding.get("check") == "minimum_printable_silkscreen"
                and finding.get("kind") == "text"]


def test_exact_duplicate_primitive_groups_ignore_provider_identity_only():
    primitive = {"kind": "arc", "layer": "TopOverlay", "radius_internal": 100,
                 "width_internal": 20, "unique_id": "A"}
    groups = exact_duplicate_primitive_groups([
        primitive, {**primitive, "unique_id": "B"}, {**primitive, "radius_internal": 101},
    ])
    assert len(groups) == 1
    assert groups[0]["indices"] == [0, 1]
    assert groups[0]["kind"] == "arc"
    assert groups[0]["layer"] == "TopOverlay"


def test_pad_bounds_respect_rotation_and_enclosure_margin():
    pad = {"kind": "pad", "x_internal": 100, "y_internal": 200,
           "x_size_internal": 40, "y_size_internal": 80, "rotation_deg": "90"}
    assert bounds(pad) == (60, 180, 140, 220)
    assert contains((0, 0, 200, 300), bounds(pad), 10)


def test_different_designator_overlap_uses_open_area_not_edge_touch():
    assert intersects((0, 0, 10, 10), (9, 9, 20, 20))
    assert not intersects((0, 0, 10, 10), (10, 0, 20, 10))


def test_round_pad_overlap_is_shape_aware():
    left = {"kind": "pad", "shape": "rounded", "x_internal": 0, "y_internal": 0,
            "x_size_internal": 150, "y_size_internal": 150, "rotation_deg": "0"}
    right = {**left, "x_internal": 127, "y_internal": 127}
    assert not pads_overlap(left, right)  # bounding boxes overlap; circles do not


def test_paste_only_pad_is_not_copper_and_is_a_valid_paste_source():
    copper = {"kind": "pad", "layer": "TopLayer", "paste_mask_enabled": False}
    aperture = {"kind": "pad", "layer": "TopPaste", "designator": "0"}
    box = (0, 0, 100, 100)
    assert pad_has_paste_source(copper, box, [(aperture, box)])
    assert not pads_share_copper_layer(copper, aperture)
    assert pads_share_copper_layer(copper, {"kind": "pad", "layer": "MultiLayer"})
    assert not pads_share_copper_layer(copper, {"kind": "pad", "layer": "BottomLayer"})


@pytest.mark.monorepo
def test_ti_native_paste_pad_and_six_land_non_ep_regressions():
    root = Path(__file__).resolve().parents[3]
    source_root = root / "hardware/altium"
    ti = json.loads((source_root / "sources/tps54824-rnv/evidence/native-final.bundle.json").read_text())
    ti_report = validate(ti, source_root)
    assert not [finding for finding in ti_report["findings"]
                if finding.get("footprint") == "RNV0018B_TPS54824_TIDA01466"
                and finding.get("check") in {"paste_source", "different_designator_overlap"}]

    dmq = json.loads((source_root / "sources/tps62827a-dmq/native/native-final.bundle.json").read_text())
    dmq_report = validate(dmq, source_root)
    assert not [finding for finding in dmq_report["findings"]
                if finding.get("check") == "thermal_via_strategy"
                and "VSONHR6_150X150_DMQ_TPS62827A" in str(finding)]


def test_silkscreen_clearance_handles_diagonal_tracks_and_rotated_roundrect_pads():
    pad = {"kind": "pad", "shape": "roundedrectangular", "x_internal": 0,
           "y_internal": 0, "x_size_internal": 1000, "y_size_internal": 400,
           "corner_radius_internal": 150, "rotation_deg": "90"}
    near = {"kind": "track", "x1_internal": 150, "y1_internal": -800,
            "x2_internal": 350, "y2_internal": -400, "width_internal": 100}
    far = {**near, "x1_internal": 900, "x2_internal": 1300}
    assert silk_pad_clearance_internal(near, pad) < 200
    assert silk_pad_clearance_internal(far, pad) > 200


def test_silkscreen_clearance_treats_full_width_arc_as_filled_pin_one_dot():
    pad = {"kind": "pad", "shape": "rounded", "x_internal": 0,
           "y_internal": 0, "x_size_internal": 500, "y_size_internal": 500,
           "rotation_deg": "0"}
    dot = {"kind": "arc", "center_x_internal": 600, "center_y_internal": 0,
           "radius_internal": 100, "width_internal": 200,
           "start_deg": 0, "end_deg": 360}
    assert abs(silk_pad_clearance_internal(dot, pad)-150) < 1


def test_paste_aperture_accepts_only_internal_unit_rounding_at_ep_boundary():
    fill = {"kind": "fill", "layer": "TopPaste", "location_x_internal": 0,
            "location_y_internal": 0, "length_internal": 202,
            "width_internal": 100, "rotation_deg": "0"}
    assert _paste_apertures([fill], (-100, -50, 100, 50)) == [fill]
    too_large = {**fill, "length_internal": 206}
    assert _paste_apertures([too_large], (-100, -50, 100, 50)) == []


def test_smt_pad_requires_implicit_or_intersecting_paste_source():
    pad = {"kind": "pad", "layer": "TopLayer", "paste_mask_enabled": False}
    box = (0, 0, 100, 100)
    far = ({"kind": "fill", "layer": "TopPaste"}, (200, 200, 300, 300))
    covering = ({"kind": "fill", "layer": "TopPaste"}, (50, 50, 150, 150))
    wrong_side = ({"kind": "fill", "layer": "BottomPaste"}, (50, 50, 150, 150))
    assert not pad_has_paste_source(pad, box, [])
    assert not pad_has_paste_source(pad, box, [far, wrong_side])
    assert pad_has_paste_source({**pad, "paste_mask_enabled": True}, box, [])
    assert pad_has_paste_source(pad, box, [covering])


def test_native_model_pose_gate_uses_post_transform_altium_bounds(tmp_path: Path):
    policy = tmp_path/"policy.json"
    policy.write_text(json.dumps({"entries": {
        "CENTERED": {"status": "rotate-and-seat", "model_rotation_deg": [0, 0, 0],
                     "model_planar_rotation_deg": 0, "model_dz_mm": 0,
                     "standoff_height_mm": 0},
        "OVERHANG": {"status": "identity-retained", "model_rotation_deg": [0, 0, 0],
                     "model_planar_rotation_deg": 0, "model_dz_mm": 0,
                     "standoff_height_mm": 0},
    }}))
    for name, body in (("CENTERED", (1, 2, 9, 8)), ("OVERHANG", (-20, -20, 2, 2))):
        primitives = [
            {"common": {"layer_name": "eV6_Mechanical13", "paint_bounds_mm": {
                "x1": body[0], "y1": body[1], "x2": body[2], "y2": body[3]}},
             "specific": {"kind": "component-body", "model_rotation_deg": [0, 0, 0],
                          "model_planar_rotation_deg": 0, "model_dz_mm": 0,
                          "standoff_height_mm": 0}},
            {"common": {"layer_name": "eV6_Mechanical13", "paint_bounds_mm": {
                "x1": 0, "y1": 0, "x2": 10, "y2": 10}},
             "specific": {"kind": "track"}},
        ]
        (tmp_path/f"{name}--2d.native-ir.json").write_text(json.dumps({
            "source_sha256": "candidate", "primitives": primitives}))
        for view in ("2d", "top", "bottom", "front", "right", "isometric"):
            (tmp_path/f"{name}--{view}.png").write_bytes(b"native")
    report = validate_native_model_pose(tmp_path, policy)
    assert report["status"] == "failed"
    assert report["results"]["CENTERED"]["center_delta_mm"] == ["0", "0"]
    assert report["results"]["OVERHANG"]["center_delta_mm"] != ["0", "0"]
    assert report["findings"][0]["footprint"] == "OVERHANG"

    centered = json.loads((tmp_path/"CENTERED--2d.native-ir.json").read_text())
    centered["primitives"][0]["common"]["paint_bounds_mm"]["x2"] = 11
    (tmp_path/"CENTERED--2d.native-ir.json").write_text(json.dumps(centered))
    failed = validate_native_model_pose(tmp_path, policy)
    assert failed["status"] == "failed"
    assert failed["findings"][0]["check"] == "native_model_pose_center"


def test_native_model_pose_accepts_mechanical9_assembly_and_hashes_float_readback(tmp_path: Path):
    policy = tmp_path/"policy.json"
    policy.write_text(json.dumps({"entries": {
        "PART": {"status": "rotate-and-seat", "model_rotation_deg": [0, 0, 0],
                 "model_planar_rotation_deg": 0, "model_dz_mm": "0.1",
                 "standoff_height_mm": "0.02",
                 "center_reference_layer": "Mechanical15"},
    }}))
    primitives = [
        {"common": {"layer_name": "eV6_Mechanical13", "paint_bounds_mm": {
            "x1": 0.0, "y1": 0.0, "x2": 10.0, "y2": 10.0}},
         "specific": {"kind": "component-body", "model_rotation_deg": [0, 0, 0],
                      "model_planar_rotation_deg": 0, "model_dz_mm": 0.1,
                      "standoff_height_mm": 0.02}},
        {"common": {"layer_name": "eV6_Mechanical15", "paint_bounds_mm": {
            "x1": 0.0, "y1": 0.0, "x2": 10.0, "y2": 10.0}},
         "specific": {"kind": "track"}},
    ]
    (tmp_path/"PART--2d.native-ir.json").write_text(json.dumps({
        "source_sha256": "candidate", "primitives": primitives}))
    for view in ("2d", "top", "bottom", "front", "right", "isometric"):
        (tmp_path/f"PART--{view}.png").write_bytes(b"native")
    report = validate_native_model_pose(tmp_path, policy)
    assert report["status"] == "passed"
    assert report["results"]["PART"]["z_seat"]["model_dz_mm"] == "0.1"
    assert report["results"]["PART"]["center_reference_layer"] == "Mechanical15"
    assert report["content_hash"].startswith("sha256:")


def _bundle(profile_id, roles):
    return {"layer_profile": {"id": profile_id, "roles": roles}, "resources": []}


def test_native_layer_identities_profile_uses_the_default_role_map(tmp_path):
    from etch_for_altium import footprint_quality
    seen = {}
    real = footprint_quality._released_footprints
    footprint_quality._released_footprints = lambda root: (seen.setdefault("ok", True), [])[1]
    try:
        validate(_bundle("native-layer-identities", {}), tmp_path)
    except KeyError as error:
        pytest.fail(f"native-layer-identities must resolve roles by default, got KeyError {error}")
    except Exception:
        pass                                   # later checks need policy files; the role lookup is what matters
    finally:
        footprint_quality._released_footprints = real
    assert seen.get("ok")


def test_explicit_profile_without_roles_stays_fail_closed(tmp_path):
    with pytest.raises(KeyError):
        validate(_bundle("my-profile", {}), tmp_path)
