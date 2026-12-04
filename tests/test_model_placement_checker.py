import hashlib
import json

from etch_for_altium.model_placement_checker import check_applied_model_placement, check_model_placement


def test_numeric_checker_accepts_exact_two_terminal_pose(tmp_path):
    step = tmp_path / "two.step"
    step.write_text("""ISO-10303-21;DATA;
#1=CARTESIAN_POINT('',(-1.,0.,0.));#2=VERTEX_POINT('',#1);
#3=CARTESIAN_POINT('',(-1.,0.,.2));#4=VERTEX_POINT('',#3);
#5=MANIFOLD_SOLID_BREP('lead_1',#2);
#6=CARTESIAN_POINT('',(1.,0.,0.));#7=VERTEX_POINT('',#6);
#8=CARTESIAN_POINT('',(1.,0.,.2));#9=VERTEX_POINT('',#8);
#10=MANIFOLD_SOLID_BREP('lead_2',#7);
ENDSEC;END-ISO-10303-21;""", encoding="utf-8")
    raw = hashlib.sha256(step.read_bytes()).hexdigest()
    transform = {"origin_mm": [0, 0], "rotation_deg": 0, "model_rotation_deg": [0, 0, 0],
                 "model_dz_mm": 0, "standoff_height_mm": 0}
    component = {"footprint": "X", "models": [{"body_unique_id": "B"}], "pads": [
        {"center_mm": [-1, 0], "size_mm": [.6, .6], "hole_size_mm": 0, "plated": True},
        {"center_mm": [1, 0], "size_mm": [.6, .6], "hole_size_mm": 0, "plated": True},
    ]}
    canonical_pads = [{"designator": "", "center_mm": pad["center_mm"], "size_mm": pad["size_mm"],
                       "rotation_deg": 0, "hole_size_mm": 0, "plated": True,
                       "is_surface_mount": True, "role": "signal"} for pad in component["pads"]]
    pad_hash = hashlib.sha256(json.dumps(canonical_pads, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
    plan = {"footprint": "X", "body_unique_id": "B", "step_identity": {"raw_sha256": raw},
            "pad_set_sha256": pad_hash, "plan_hash": "1" * 64, "proposed_transform": transform,
            "selected_class": {"class_id": "+Z:0:proper"}}
    result = check_model_placement(plan, component, step)
    assert result["verdict"] == "accept"
    assert result["measurements"]["terminal_rms_mm"] == 0
    assert len(result["assertion_sha256"]) == 64

    component["models"][0]["transform"] = transform
    applied = check_applied_model_placement(plan, component, step,
                                            expected_native_sha256="a" * 64,
                                            observed_native_sha256="sha256:" + "a" * 64)
    assert applied["verdict"] == "accept"
    assert applied["checker"] == "independent-applied-step-pad-assertion-v1"
    component["models"][0]["transform"] = {**transform, "origin_mm": [0.25, 0]}
    stale = check_applied_model_placement(plan, component, step)
    assert stale["verdict"] == "review"
    assert "APPLIED_TRANSFORM_MISMATCH" in stale["reasons"]
    operator = check_applied_model_placement({**plan, "current_transform": component["models"][0]["transform"]},
                                             component, step, expected_transform_key="current_transform")
    assert "APPLIED_TRANSFORM_MISMATCH" not in operator["reasons"]
    assert operator["expected_transform_role"] == "operator-ground-truth-readback"
