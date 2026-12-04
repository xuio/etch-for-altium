from __future__ import annotations

import importlib.util
from pathlib import Path

import pytest


SCRIPT = Path(__file__).parents[1] / "scripts" / "plan-minimum-silk-remediation.py"
SPEC = importlib.util.spec_from_file_location("plan_minimum_silk_remediation", SCRIPT)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MODULE)


def bundle() -> dict:
    value = {
        "library_kind": "PcbLib",
        "library_name": "candidate.PcbLib",
        "resources": [{
            "address": "pcblib.footprint.test",
            "kind": "footprint",
            "name": "TEST",
            "spec": {"primitives": [
                {"kind": "track", "layer": "TopOverlay", "width_internal": 39370, "enabled": True, "keepout": False, "x1_internal": 0},
                {"kind": "track", "layer": "Mechanical13", "width_internal": 39370, "enabled": True, "keepout": False, "x1_internal": 0},
                {"kind": "arc", "layer": "BottomOverlay", "width_internal": 59055, "enabled": True, "keepout": False, "radius_internal": 1},
            ]},
        }],
    }
    value["content_hash"] = MODULE.content_hash(value)
    return value


def report(value: dict) -> dict:
    return {
        "bundle_hash": value["content_hash"],
        "content_hash": "sha256:quality",
        "findings": [{
            "check": "minimum_printable_silkscreen",
            "footprint": "TEST",
            "kind": "track",
            "minimum_line_width_mm": "0.15",
            "observed_width_internal": 39370,
        }],
    }


def test_plan_is_exact_hash_bound_and_never_mutates_input():
    value = bundle()
    before = MODULE.content_hash(value)
    plan = MODULE.build_plan(value, report(value), "0.15")
    assert MODULE.content_hash(value) == before
    assert plan["apply_status"] == "not_applied"
    assert plan["approval_required"] is True
    assert plan["summary"] == {
        "resource_count": 1,
        "mutation_count": 1,
        "top_overlay_count": 1,
        "bottom_overlay_count": 0,
        "ring_arc_count": 0,
        "solid_dot_arc_count": 0,
    }
    assert plan["mutations"][0]["before_width_internal"] == 39370
    assert plan["mutations"][0]["after_width_internal"] == 59055
    assert plan["bindings"]["desired_bundle_hash"] == value["content_hash"]


def test_plan_fails_closed_when_report_does_not_match_candidates():
    value = bundle()
    bad = report(value)
    bad["findings"][0]["observed_width_internal"] = 50000
    with pytest.raises(ValueError, match="candidate mismatch"):
        MODULE.build_plan(value, bad, "0.15")


def test_plan_fails_closed_when_report_is_bound_to_another_bundle():
    value = bundle()
    bad = report(value)
    bad["bundle_hash"] = "sha256:other"
    with pytest.raises(ValueError, match="not bound"):
        MODULE.build_plan(value, bad, "0.15")


@pytest.mark.parametrize(
    "width,radius,role,after_radius",
    [(10, 10, "ring", 30), (20, 10, "solid-dot", 15)],
)
def test_arc_marker_role_is_preserved(width, radius, role, after_radius):
    primitive = {"kind": "arc", "layer": "TopOverlay", "width_internal": width,
                 "radius_internal": radius, "enabled": True, "keepout": False}
    value = {"library_kind": "PcbLib", "library_name": "candidate.PcbLib",
             "resources": [{"address": "pcblib.footprint.arc", "kind": "footprint",
                            "name": "ARC", "spec": {"primitives": [primitive]}}]}
    value["content_hash"] = MODULE.content_hash(value)
    quality = {"bundle_hash": value["content_hash"], "content_hash": "sha256:quality",
               "findings": [{"check": "minimum_printable_silkscreen",
                             "footprint": "ARC", "kind": "arc",
                             "observed_width_internal": width}]}
    plan = MODULE.build_plan(value, quality, str(30 * 2540 / 1_000_000_000))
    mutation = plan["mutations"][0]
    assert mutation["arc_role"] == role
    assert mutation["after_radius_internal"] == after_radius


def test_unknown_arc_construction_fails_closed():
    with pytest.raises(ValueError, match="unsupported width/radius relation"):
        MODULE.arc_after_state({"width_internal": 11, "radius_internal": 7}, 30)
