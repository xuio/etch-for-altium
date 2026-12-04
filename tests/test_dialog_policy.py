import json
from pathlib import Path


ROOT = Path(__file__).parents[1]


def test_dialog_policy_registry_is_operator_governed_and_candidate_only():
    registry = json.loads((ROOT / "config/dialog-policy-registry.json").read_text(encoding="utf-8"))
    assert registry["schema"] == "org.etch.dialog-policy-registry"
    assert registry["operator_ruling"]["approved_date"] == "2026-08-23"
    assert registry["operator_ruling"]["change_control"] == "operator-only"
    assert registry["environment"]["candidate_only"] is True
    assert registry["environment"]["production_content_allowed"] is False
    deny = registry["text_rules"]["hard_denylist"][0]
    assert deny["id"] == "state-critical-words"
    assert {"\\bdelete\\b", "\\boverwrite\\b", "\\bsave\\s+changes\\b"} <= set(deny["patterns"])
    safe_ack = registry["text_rules"]["safe_ack"][0]
    assert safe_ack["id"] == "reference-schlib-empty-error-ack"
    assert safe_ack["fingerprint_sha256"] == ["sha256:f54db8d227ee6ba57473318125200bcc7029bfd5f59762def3d1d6013c90d31c"]
    assert safe_ack["required_actions"] == ["library.import", "library.refresh"]
    assert safe_ack["allow_empty"] is True
    assert safe_ack["operator_approval"]["approved_date"] == "2026-08-29"
    ipc_ack = registry["text_rules"]["safe_ack"][1]
    assert ipc_ack["id"] == "candidate-ipc2581-empty-error-ack"
    assert ipc_ack["fingerprint_sha256"] == safe_ack["fingerprint_sha256"]
    assert ipc_ack["required_actions"] == ["library.model_transform.board_export_probe"]
    assert ipc_ack["marker_path"].endswith("ipc2581-output-dialog.active")
    assert ipc_ack["allow_empty"] is True
    assert ipc_ack["operator_approval"]["approved_date"] == "2026-08-29"
    assert [policy["id"] for policy in registry["policies"]] == [
        "altium-crash-recovery-information-ack",
        "altium-physical-annotation-file-added-ack",
        "altium-swap-optimizer-results-ack",
        "altium-pin-swap-preferences-delegation",
        "altium-component-rule-check-run",
        "altium-schlib-component-rule-check-run",
        "altium-schlib-component-rule-check-stable",
    ]
    physical = registry["policies"][1]
    assert physical["operator_approval"]["approved_date"] == "2026-08-24"
    assert physical["context"]["mode"] == "active-action"
    assert physical["context"]["required_active_action"] == "design.annotation_swap.*"
    optimizer = registry["policies"][2]
    assert optimizer["operator_approval"]["approved_date"] == "2026-08-25"
    assert optimizer["context"]["required_active_action"] == "design.swap_optimizer.run"
    assert optimizer["context"]["canary_active_marker"].endswith("swap-optimizer-dialog.active")
    assert optimizer["fingerprint"]["title"] == "Results From Net/Pin Optimization"
    assert optimizer["safety"]["production_behavior"] == "stop"
    preferences = registry["policies"][3]
    assert preferences["operator_approval"]["approved_date"] == "2026-08-26"
    assert preferences["context"]["required_active_action"] == "design.pin_swap_option.set"
    assert preferences["context"]["canary_active_marker"].endswith("pin-swap-preferences.active")
    assert preferences["action"]["kind"] == "delegate-active-action"
    assert preferences["safety"]["scope"] == "candidate-only"
    assert preferences["safety"]["production_behavior"] == "stop"
    rule_check = registry["policies"][4]
    assert rule_check["operator_approval"]["approved_date"] == "2026-08-26"
    assert rule_check["context"]["required_active_action"] == "library.component_rule_check"
    assert rule_check["context"]["canary_active_marker"].endswith("component-rule-check-dialog.active")
    assert rule_check["action"]["kind"] == "delegate-active-action"
    assert rule_check["fingerprint"]["class_name"] == "TComponentRuleCheck"
    assert rule_check["fingerprint"]["title"] == "Component Rule Check"
    assert {item["automation_id"] for item in rule_check["fingerprint"]["automation_elements"]} >= {
        "DuplicatePads", "DuplicatePrimitives", "DuplicateFootprints",
        "MissingPadNames", "ShortedCopper", "MirroredComponent",
        "UnconnectedCopper", "OffsetComponentRef", "CheckAllComponents", "OK", "Cancel",
    }
    sch_rule_check = registry["policies"][5]
    assert sch_rule_check["fingerprint"]["class_name"] == "TLibraryRuleCheckDialog"
    assert sch_rule_check["fingerprint"]["title"] == ""
    assert sch_rule_check["action"]["kind"] == "delegate-active-action"
    assert {item["automation_id"] for item in sch_rule_check["fingerprint"]["automation_elements"]} >= {
        "PinsInSequence", "PinName", "Description", "Footprint", "DefaultDesignator",
        "PinNumber", "ComponentNames", "Pins", "OK", "Cancel",
    }
    sch_rule_check_stable = registry["policies"][6]
    assert sch_rule_check_stable["fingerprint"]["class_name"] == "TLibraryRuleCheckDialog"
    assert sch_rule_check_stable["fingerprint"]["title"] == "Library Component Rule Check"
    assert sch_rule_check_stable["action"]["kind"] == "delegate-active-action"
    policy = registry["policies"][0]
    assert policy["operator_approval"]["approved_by"] == "operator"
    assert policy["safety"]["production_behavior"] == "stop"
    assert policy["context"]["required_prior_watchdog_event"] == "unexpected-exit"
    assert policy["context"]["require_dispatcher_idle"] is True
    assert policy["action"] == {
        "kind": "invoke-button", "control_path": "1/0", "control_id": None,
        "control_class": "TXPBitBtn", "control_text": "OK", "message": "BM_CLICK",
        "fallback": "WM_CLOSE", "timeout_ms": 2000,
    }
