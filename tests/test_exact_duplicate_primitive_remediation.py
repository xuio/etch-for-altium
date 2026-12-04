from __future__ import annotations

import importlib.util
from pathlib import Path

from etch_for_altium.library_state import content_hash


SCRIPT = Path(__file__).parents[1] / "scripts" / "exact-duplicate-primitive-remediation.py"
SPEC = importlib.util.spec_from_file_location("exact_duplicate_primitive_remediation", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def test_plan_and_apply_remove_exactly_one_bound_duplicate():
    primitive = {"kind": "arc", "layer": "TopOverlay", "radius_internal": 10,
                 "width_internal": 20}
    bundle = {"schema": "org.etch.ecad.pcblib", "version": "1",
              "library_kind": "PcbLib", "resources": [{
                  "address": "pcblib.footprint.fp", "name": "FP", "kind": "footprint",
                  "spec": {"primitives": [primitive, dict(primitive)]},
              }]}
    bundle["content_hash"] = content_hash(bundle)
    primitive_hash = content_hash(primitive)
    quality = {"bundle_hash": bundle["content_hash"], "findings": [{
        "footprint": "FP", "check": "exact_duplicate_primitive",
        "primitive_hash": primitive_hash, "count": 2,
    }]}
    quality["content_hash"] = content_hash(quality)
    plan = MODULE.build_plan(bundle, quality)
    desired, receipt = MODULE.apply_plan(bundle, plan, plan["plan_hash"], "operator:test")
    assert len(desired["resources"][0]["spec"]["primitives"]) == 1
    assert receipt["primitive_deletion_count"] == 1
    assert receipt["plan_hash"] == plan["plan_hash"]
