from copy import deepcopy
import importlib.util
from pathlib import Path

import pytest

from etch_for_altium.library_state import content_hash


SCRIPT = Path(__file__).parents[1] / "scripts" / "apply-minimum-silk-remediation.py"
SPEC = importlib.util.spec_from_file_location("apply_minimum_silk_remediation", SCRIPT)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MODULE)


def fixture_bundle_and_plan():
    primitive = {"kind": "track", "layer": "TopOverlay", "width_internal": 10,
                 "x1_internal": 0, "y1_internal": 0, "x2_internal": 1, "y2_internal": 1}
    bundle = {"schema": "bundle", "library_kind": "PcbLib", "library_name": "fixture",
              "resources": [{"address": "pcblib.footprint.fixture", "kind": "footprint",
                             "name": "FIXTURE", "spec": {"primitives": [primitive]}}]}
    bundle["content_hash"] = content_hash(bundle)
    after = deepcopy(primitive)
    after["width_internal"] = 20
    plan = {
        "schema": MODULE.SCHEMA, "version": MODULE.VERSION, "status": "planned",
        "apply_status": "not_applied", "approval_required": True,
        "scope": {}, "bindings": {"desired_bundle_hash": bundle["content_hash"]},
        "summary": {"mutation_count": 1, "resource_count": 1},
        "mutations": [{"resource_address": "pcblib.footprint.fixture",
                       "resource_name": "FIXTURE", "primitive_kind": "track",
                       "layer": "TopOverlay", "before_primitive_hash": content_hash(primitive),
                       "before_hash_occurrence": 0, "before_width_internal": 10,
                       "after_width_internal": 20, "after_primitive_hash": content_hash(after)}],
    }
    plan["plan_hash"] = content_hash(plan)
    return bundle, plan


def fixture_arc_bundle_and_plan(role):
    radius = 10
    width = 10 if role == "ring" else 20
    primitive = {"kind": "arc", "layer": "TopOverlay", "width_internal": width,
                 "radius_internal": radius, "center_x_internal": 0, "center_y_internal": 0}
    bundle = {"schema": "bundle", "library_kind": "PcbLib", "library_name": "fixture",
              "resources": [{"address": "pcblib.footprint.fixture", "kind": "footprint",
                             "name": "FIXTURE", "spec": {"primitives": [primitive]}}]}
    bundle["content_hash"] = content_hash(bundle)
    after = deepcopy(primitive)
    after["width_internal"] = 30
    after["radius_internal"] = 30 if role == "ring" else 15
    plan = {
        "schema": MODULE.SCHEMA, "version": MODULE.VERSION, "status": "planned",
        "apply_status": "not_applied", "approval_required": True,
        "scope": {}, "bindings": {"desired_bundle_hash": bundle["content_hash"]},
        "summary": {"mutation_count": 1, "resource_count": 1},
        "mutations": [{"resource_address": "pcblib.footprint.fixture",
                       "resource_name": "FIXTURE", "primitive_kind": "arc",
                       "layer": "TopOverlay", "arc_role": role,
                       "before_primitive_hash": content_hash(primitive),
                       "before_hash_occurrence": 0, "before_width_internal": width,
                       "before_radius_internal": radius, "after_width_internal": 30,
                       "after_radius_internal": after["radius_internal"],
                       "after_primitive_hash": content_hash(after)}],
    }
    plan["plan_hash"] = content_hash(plan)
    return bundle, plan


def test_exact_approved_plan_applies_and_receipts():
    bundle, plan = fixture_bundle_and_plan()
    desired, receipt = MODULE.apply_plan(bundle, plan, plan["plan_hash"], "operator:test")
    primitive = desired["resources"][0]["spec"]["primitives"][0]
    assert primitive["width_internal"] == 20
    assert receipt["mutation_count"] == 1
    assert receipt["before_bundle_hash"] == bundle["content_hash"]
    assert receipt["after_bundle_hash"] == desired["content_hash"]


def test_materialize_preview_is_read_only_and_requires_no_approval():
    bundle, plan = fixture_bundle_and_plan()
    before = deepcopy(bundle)
    preview = MODULE.materialize_plan(bundle, plan)
    assert bundle == before
    assert preview["resources"][0]["spec"]["primitives"][0]["width_internal"] == 20


@pytest.mark.parametrize("role,expected_radius", [("ring", 30), ("solid-dot", 15)])
def test_arc_marker_role_is_preserved(role, expected_radius):
    bundle, plan = fixture_arc_bundle_and_plan(role)
    preview = MODULE.materialize_plan(bundle, plan)
    arc = preview["resources"][0]["spec"]["primitives"][0]
    assert arc["width_internal"] == 30
    assert arc["radius_internal"] == expected_radius


def test_apply_rejects_wrong_approval_or_changed_bundle():
    bundle, plan = fixture_bundle_and_plan()
    with pytest.raises(ValueError, match="approval does not bind"):
        MODULE.apply_plan(bundle, plan, "sha256:wrong", "operator:test")
    changed = deepcopy(bundle)
    changed["resources"][0]["spec"]["primitives"][0]["x2_internal"] = 2
    changed["content_hash"] = content_hash({key: value for key, value in changed.items()
                                            if key != "content_hash"})
    with pytest.raises(ValueError, match="does not match the plan binding"):
        MODULE.apply_plan(changed, plan, plan["plan_hash"], "operator:test")


def test_apply_rejects_tampered_plan():
    bundle, plan = fixture_bundle_and_plan()
    plan["mutations"][0]["after_width_internal"] = 30
    with pytest.raises(ValueError, match="plan hash is invalid"):
        MODULE.apply_plan(bundle, plan, plan["plan_hash"], "operator:test")
