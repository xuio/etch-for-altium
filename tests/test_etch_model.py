import pytest

from etch_for_altium import etch_model

CURRENT = {"origin_internal": [0, 0], "origin_mm": [0, 0], "rotation_deg": 0, "model_rotation_deg": [0, 0, 0],
           "model_dz_internal": 0, "model_dz_mm": 0, "standoff_height_internal": 0, "standoff_height_mm": 0}


def test_coarse_set_is_24_distinct_axis_aligned_orientations():
    rows = etch_model.coarse_transforms(CURRENT)
    assert len(rows) == 24 and len({row["id"] for row in rows}) == 24
    assert len({tuple(row["transform"]["model_rotation_deg"]) for row in rows}) == 24
    assert all(row["id"].replace("_", "").isalnum() for row in rows)          # host preview ids: letters, digits, - _ .
    assert CURRENT["model_rotation_deg"] == [0, 0, 0]                          # current transform not mutated


def test_fields_in_mm_set_matching_internal_units():
    transform = etch_model.with_fields(CURRENT, {"origin_mm": [-6.76, 0.855], "model_dz_mm": 0.65, "model_rotation_deg": [90, 0, 90]})
    assert transform["origin_internal"] == [-2661417, 336614]                  # native readback of the J1 connector apply
    assert transform["model_dz_internal"] == 255906
    assert transform["model_rotation_deg"] == [90, 0, 90]


def test_unknown_fields_are_rejected():
    with pytest.raises(ValueError, match="unknown transform field"):
        etch_model.with_fields(CURRENT, {"origin_internal": [1, 2]})


def test_camera_mapping_registers_plan_and_side_views():
    receipt = {"board_origin_internal": [500000000, 500000000]}
    per_mm = 62.5
    zoom = per_mm / etch_model.INTERNAL_PER_MM
    plan = {"view": "2d", "width": 1600, "height": 1000, "camera": {"look_at": [500000000, 500000000, 0], "zoom": zoom}}
    to_pixel = etch_model._mapping(receipt, plan)
    assert to_pixel(0, 0) == (800, 500)
    assert to_pixel(1, 1) == pytest.approx((800 + per_mm, 500 - per_mm))        # +y is up on screen
    front = {"view": "front", "width": 1600, "height": 1000,
             "camera": {"look_at": [500000000, 500000000, -round(0.5 * etch_model.INTERNAL_PER_MM)], "zoom": zoom}}
    to_pixel = etch_model._mapping(receipt, front)
    assert to_pixel(0, 0, 0.5) == pytest.approx((800, 500))                    # Altium 3D z is negative upwards
    assert to_pixel(0, 0, 0.0)[1] == pytest.approx(500 + 0.5 * per_mm)         # board surface below the centre
    right = dict(front, view="right")
    assert etch_model._mapping(receipt, right)(0, 1, 0.5) == pytest.approx((800, 500 - per_mm))


def test_bottom_view_is_mirrored_in_x():
    receipt = {"board_origin_internal": [0, 0]}
    zoom = 50 / etch_model.INTERNAL_PER_MM
    bottom = {"view": "bottom", "width": 1000, "height": 800, "camera": {"look_at": [0, 0, 0], "zoom": zoom}}
    to_pixel = etch_model._mapping(receipt, bottom)
    assert to_pixel(1, 1) == pytest.approx((500 - 50, 400 - 50))


def test_pad_zoom_targets_resolve_per_view():
    pads = [{"designator": "1", "center_mm": [-9.8, -1.025]}]
    assert etch_model._resolve_zoom({"name": "p", "view": "top", "pad": "1", "span_mm": 1.5}, pads)["center_mm"] == [-9.8, -1.025]
    assert etch_model._resolve_zoom({"name": "p", "view": "front", "pad": "1", "span_mm": 2}, pads)["center_mm"] == [-9.8, 0.0]
    assert etch_model._resolve_zoom({"name": "p", "view": "right", "pad": "1", "span_mm": 2}, pads)["center_mm"] == [-1.025, 0.0]
    with pytest.raises(ValueError, match="no pad"):
        etch_model._resolve_zoom({"name": "p", "view": "top", "pad": "99", "span_mm": 2}, pads)
