from __future__ import annotations

from pathlib import Path

from etch_for_altium.library_obligations import (
    build_markdown_register, markdown_register_items, validate,
)


def test_missing_obligation_evidence_fails_closed(tmp_path: Path) -> None:
    source = tmp_path / "hardware" / "altium"
    (source / "components").mkdir(parents=True)
    (source / "footprints").mkdir()
    for name in ("symbols.csv", "passive-components.csv", "exact-components.csv"):
        (source / "components" / name).write_text("symbol_name,status,source,datasheet,manual_symbol,notes\n", encoding="utf-8")
    (source / "footprints" / "manufacturing-policy.json").write_text(
        '{"silkscreen":{"per_resource_clearance_exceptions":{}}}', encoding="utf-8")
    register = {"release": "test", "policy": {"allowed_outcomes": ["changed"]},
                "obligations": [{"id": "V1", "outcome": "changed", "resources": ["U-X"],
                                 "assertions": [{"kind": "symbol_pin_name", "designator": "1", "name": "A"}]}]}
    report = validate(register, {"resources": []}, {"resources": []}, {"results": []}, {}, source)
    assert report["status"] == "failed"
    assert report["findings"][0]["obligation"] == "V1"


def test_changed_outcome_requires_machine_assertion(tmp_path: Path) -> None:
    source = tmp_path / "hardware" / "altium"
    source.mkdir(parents=True)
    register = {"release": "test", "policy": {"allowed_outcomes": ["changed"]},
                "obligations": [{"id": "E1", "outcome": "changed", "resources": ["X"], "assertions": []}]}
    report = validate(register, {"resources": []}, {"resources": []}, {}, {}, source)
    assert report["status"] == "failed"
    assert report["findings"][0]["reason"] == "changed outcome has no machine assertion"


def test_pose_audit_consumes_native_gate_result_map(tmp_path: Path) -> None:
    source = tmp_path / "hardware" / "altium"
    source.mkdir(parents=True)
    register = {"release": "test", "policy": {"allowed_outcomes": ["changed"]},
                "obligations": [{"id": "E16", "outcome": "changed", "resources": ["J-X"],
                    "assertions": [{"kind": "pose_policy_checked",
                                    "forbid_classifications": ["identity-retained"],
                                    "maximum_center_delta_mm": 0.05}]}]}
    pose = {"results": {"J-X": {"status": "rotate-and-seat",
                                  "center_delta_mm": ["0.01", "-0.02"]}}, "findings": []}
    report = validate(register, {"resources": []}, {"resources": []}, {}, pose, source)
    assert report["status"] == "passed"


def test_markdown_register_is_complete_including_citations_and_ranges(tmp_path: Path) -> None:
    register = tmp_path / "LIBRARY-REVIEW.md"
    register.write_text(
        "# Review\n- V1 primary mentions E2 and G1-G3.\n"
        "- O7 decision.\n",
        encoding="utf-8",
    )
    items = markdown_register_items([register])
    assert set(items) == {"V1", "E2", "G1", "G2", "G3", "O7"}
    assert items["V1"]["primary"] is True
    assert items["E2"]["primary"] is False
    compiled = build_markdown_register([register], "v-test", "receipt.json")
    assert {row["id"] for row in compiled["obligations"]} == set(items)
    assert all(row["outcome"] == "blocked-with-receipt" for row in compiled["obligations"])


def test_closure_by_deletion_policy_is_enforced(tmp_path: Path) -> None:
    source = tmp_path / "hardware" / "altium"
    source.mkdir(parents=True)
    register = {
        "release": "test",
        "policy": {"allowed_outcomes": ["changed"], "closure_by_deletion": False},
        "obligations": [{"id": "E13", "outcome": "changed", "resources": ["MISSING"],
                         "assertions": [{"kind": "symbol_pin_name", "designator": "1",
                                         "name": "A"}]}],
    }
    report = validate(register, {"resources": []}, {"resources": []}, {}, {}, source)
    assert report["status"] == "failed"
    assert any(item.get("reason") == "closure by deletion is forbidden"
               for item in report["findings"])


def test_resource_present_assertion() -> None:
    register = {"release": "test", "policy": {"allowed_outcomes": ["changed"]},
                "obligations": [{"id": "E17", "outcome": "changed", "resources": ["FP"],
                                 "assertions": [{"kind": "resource_present"}]}]}
    report = validate(register, {"resources": [{"name": "FP", "spec": {}}]},
                      {"resources": []}, {}, {}, Path("."))
    assert report["status"] == "passed"
