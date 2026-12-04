import importlib.util
from pathlib import Path

import pytest

from etch_for_altium.library_state import canonical, content_hash


SCRIPT = Path(__file__).parents[1] / "scripts" / "verify-minimum-silk-native-plan.py"
SPEC = importlib.util.spec_from_file_location("verify_minimum_silk_native_plan", SCRIPT)
MODULE = importlib.util.module_from_spec(SPEC)
assert SPEC.loader is not None
SPEC.loader.exec_module(MODULE)


def fixtures():
    before = canonical({"schema": "org.etch.library-bundle", "version": "1.0.0",
        "library_kind": "PcbLib", "library_name": "fixture", "complete": True,
        "loss_report": {"schema": "org.etch.library-loss-report", "version": "1.0.0",
                        "complete": True, "issues": []},
        "resources": [{"address": "pcblib.footprint.a", "kind": "footprint", "name": "A",
                       "spec": {"primitives": [{"kind": "track", "width_internal": 10}]}}]})
    after = canonical({**before, "content_hash": before["content_hash"],
        "resources": [{"address": "pcblib.footprint.a", "kind": "footprint", "name": "A",
                       "spec": {"primitives": [{"kind": "track", "width_internal": 20}]}}]})
    after = canonical({key: value for key, value in after.items() if key != "content_hash"})
    remediation = {"schema": "org.etch.minimum-silk-remediation-plan", "version": "1.1.0",
        "bindings": {"desired_bundle_hash": before["content_hash"]},
        "summary": {"resource_count": 1},
        "mutations": [{"resource_address": "pcblib.footprint.a"}]}
    remediation["plan_hash"] = content_hash(remediation)
    native = canonical({"schema": "org.etch.library-plan", "version": "1.0.0",
        "library_kind": "PcbLib", "desired_hash": after["content_hash"],
        "observed_hash": before["content_hash"], "operations": [{
            "address": "pcblib.footprint.a", "name": "A", "action": "update",
            "reason": "semantic state differs", "before_hash": "sha256:" + "1" * 64,
            "after_hash": "sha256:" + "2" * 64, "risks": [], "required_approvals": [],
            "property_changes": [{"path": "$/primitives/0/width_internal", "before": 10, "after": 20}],
        }], "blockers": [], "summary": {"operation_count": 1, "change_count": 1,
            "blocker_count": 0, "electrical_risk_count": 0, "property_change_count": 1,
            "render_targets": {"before": ["A"], "after": ["A"]}}})
    return before, after, remediation, native


def test_exact_native_plan_equivalence_passes():
    receipt = MODULE.verify(*fixtures())
    assert receipt["status"] == "passed"
    assert receipt["property_change_count"] == 1


def test_extra_native_change_fails_closed():
    before, after, remediation, native = fixtures()
    native["operations"][0]["property_changes"].append(
        {"path": "$/description", "before": None, "after": "surprise"})
    native = canonical({key: value for key, value in native.items() if key != "content_hash"})
    with pytest.raises(ValueError, match="differs from approved desired delta"):
        MODULE.verify(before, after, remediation, native)
