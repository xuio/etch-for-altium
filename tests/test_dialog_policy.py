import copy
import hashlib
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
        "altium-constraint-manager-advanced-key-error-close",
        "altium-constraint-manager-advanced-key-error-send-variant-close",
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


ADVANCED_KEY_TEXT = "The given key 'Advanced' was not present in the dictionary."


def _content_sha256(fingerprint: dict) -> str:
    """The plugin's content hash: the fingerprint record in camelCase, compact, with .NET's default JSON escaping."""
    def camel(key: str) -> str:
        head, *rest = key.split("_")
        return head + "".join(part.title() for part in rest)

    def convert(value):
        if isinstance(value, dict):
            return {camel(key): convert(item) for key, item in value.items()}
        if isinstance(value, list):
            return [convert(item) for item in value]
        return value

    text = json.dumps(convert(fingerprint), separators=(",", ":"), ensure_ascii=False)
    for raw, escaped in (("'", "\\u0027"), ("&", "\\u0026"), ("<", "\\u003C"), (">", "\\u003E"), ("+", "\\u002B")):
        text = text.replace(raw, escaped)
    return "sha256:" + hashlib.sha256(text.encode()).hexdigest()


def _advanced_key_policy() -> dict:
    registry = json.loads((ROOT / "config/dialog-policy-registry.json").read_text())
    return next(policy for policy in registry["policies"] if policy["id"] == "altium-constraint-manager-advanced-key-error-close")


def test_constraint_manager_error_policy_is_operator_approved_and_bound_to_board_migration():
    policy = _advanced_key_policy()
    assert policy["operator_approval"]["approved_by"] == "operator"
    assert policy["operator_approval"]["approved_date"] == "2026-12-07"
    assert "[H67]" in policy["operator_approval"]["ruling"] and "Admit, verify after" in policy["operator_approval"]["ruling"]
    assert policy["context"]["mode"] == "active-action"
    assert policy["context"]["required_active_action"] == "project.constraint_manager.migrate|pcb.constraints.clearance.apply|pcb.constraints.rule.apply"
    assert policy["action"]["kind"] == "delegate-active-action"
    assert (policy["action"]["control_class"], policy["action"]["control_text"]) == ("TXPSplitButton", "Close")
    assert policy["safety"] == {**policy["safety"], "scope": "candidate-only", "data_affecting": False, "production_behavior": "stop"}
    fingerprint = policy["fingerprint"]
    assert (fingerprint["class_name"], fingerprint["title"]) == ("TShowException", "Error")
    assert [control["text"] for control in fingerprint["controls"] if control["class_name"] in ("TcxMemo", "TcxCustomInnerMemo")] == [ADVANCED_KEY_TEXT] * 2
    # Close is the only button-like control; nothing else can be pressed.
    assert [control["text"] for control in fingerprint["controls"] if "Button" in control["class_name"] or "Btn" in control["class_name"]] == ["Close"]
    identities = json.loads((ROOT / "config/dialog-structural-identities.json").read_text())["profiles"]
    profile = next(item for item in identities if policy["fingerprint_sha256"] in item["aliases"])
    assert (profile["class_name"], profile["normalized_title"]) == ("TShowException", "Error")
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbBoardConstraintMigration.cs").read_text()
    assert f'AdvancedKeyErrorPolicyId = "{policy["id"]}"' in source
    assert f'AdvancedKeyErrorAlias = "{policy["fingerprint_sha256"]}"' in source


def test_constraint_manager_error_policy_accepts_only_the_exact_recorded_dialog():
    policy = _advanced_key_policy()
    fingerprint = policy["fingerprint"]
    # Exact match: the recorded fingerprint reproduces the registry hash the plugin compares against.
    assert _content_sha256(fingerprint) == policy["fingerprint_sha256"]
    rejected = []
    other_text = copy.deepcopy(fingerprint)
    for control in other_text["controls"]:
        if control["text"] == ADVANCED_KEY_TEXT:
            control["text"] = "The given key 'Basic' was not present in the dictionary."
    rejected.append(other_text)
    other_class = copy.deepcopy(fingerprint)
    other_class["class_name"] = "TMessageForm"
    rejected.append(other_class)
    other_title = copy.deepcopy(fingerprint)
    other_title["title"] = "Warning"
    rejected.append(other_title)
    other_button = copy.deepcopy(fingerprint)
    for control in other_button["controls"]:
        if control["class_name"] == "TXPSplitButton":
            control["text"] = "Send and Close"
    rejected.append(other_button)
    for candidate in rejected:
        assert _content_sha256(candidate) != policy["fingerprint_sha256"]
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbBoardConstraintMigration.cs").read_text()
    matches = source[source.index("internal static bool AdvancedKeyErrorMatches(string observed, string registered, string alias)"):]
    matches = matches[:matches.index(";") + 1]
    assert "string.Equals(observed, registered, StringComparison.Ordinal)" in matches
    assert "string.Equals(registered, alias, StringComparison.Ordinal)" in matches
    assert "AdvancedKeyErrorMatches(observed, registered, AdvancedKeyErrorAlias);" in source


def _send_variant_policy() -> dict:
    registry = json.loads((ROOT / "config/dialog-policy-registry.json").read_text())
    return next(policy for policy in registry["policies"] if policy["id"] == "altium-constraint-manager-advanced-key-error-send-variant-close")


def test_constraint_manager_send_variant_policy_closes_the_window_and_never_presses_send():
    close, send = _advanced_key_policy(), _send_variant_policy()
    fingerprint = send["fingerprint"]
    assert send["fingerprint_sha256"] == "sha256:5d581130fb5c6782af4123509f41ae7015dc6b5e0a81f90b141747ea403e51e6"
    assert _content_sha256(fingerprint) == send["fingerprint_sha256"]
    # The same dialog as the H67 entry except its one button caption.
    expected = copy.deepcopy(close["fingerprint"])
    for control in expected["controls"]:
        if control["class_name"] == "TXPSplitButton":
            control["text"] = "Send and Close"
    for element in expected["automation_elements"]:
        if element["class_name"] == "TXPSplitButton":
            element["name"] = "Send and Close"
    assert fingerprint == expected
    assert send["action"] == {**close["action"], "control_text": "Send and Close", "message": "WM_CLOSE"}
    assert send["context"] == close["context"] and send["context"]["required_active_action"] == "project.constraint_manager.migrate|pcb.constraints.clearance.apply|pcb.constraints.rule.apply"
    approval = send["operator_approval"]
    assert approval["approved_by"] == "operator" and approval["approved_date"] == "2026-12-07" and "[H87]" in approval["ruling"]
    assert send["safety"]["scope"] == "candidate-only" and send["safety"]["production_behavior"] == "stop"
    identities = json.loads((ROOT / "config/dialog-structural-identities.json").read_text())["profiles"]
    profile = next(item for item in identities if close["fingerprint_sha256"] in item["aliases"])
    assert send["fingerprint_sha256"] in profile["aliases"]
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbBoardConstraintMigration.cs").read_text()
    assert f'AdvancedKeyErrorSendVariantPolicyId = "{send["id"]}"' in source
    assert f'AdvancedKeyErrorSendVariantAlias = "{send["fingerprint_sha256"]}"' in source
    # The host accepts WM_CLOSE only as an active-action delegation; invoke-button still presses only through BM_CLICK.
    monitor = (ROOT / "native/managed-plugin/src/Etch.Plugin/DialogPolicyMonitor.cs").read_text()
    assert '(actionKind == "delegate-active-action" && actionMessage == "WM_CLOSE")' in monitor
    policy = (ROOT / "native/managed-plugin/src/Etch.Plugin/ActionDialogPolicy.cs").read_text()
    window_close = policy[policy.index("if (activation == ControlActivation.WindowClose)"):]
    window_close = window_close[:window_close.index("}") + 1]
    assert "PostMessage(window, WmClose, 0, 0)" in window_close and "BmClick" not in window_close and "target" not in window_close
