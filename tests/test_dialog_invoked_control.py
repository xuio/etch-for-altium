"""DIALOG-NAME-RECORD: a governed dialog answer records which declared control was pressed.

The action driver records `invoked_control` {name, automation_id, control_type, control_class, matched_by,
activation} on its handled event; the monitor's delegated-active-action incident records the declared control
the driver owns; design.swap_optimizer.run copies the invoked controls into its journal and receipt. Only the
control's own label is recorded (it equals the declared control text), never other window text."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"
RECORD = PLUGIN / "DialogInvokedControl.cs"
FIELDS = ("name", "automation_id", "control_type", "control_class", "matched_by", "activation")


def text(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_record_declares_snake_case_fields_and_label_only_constructors():
    source = RECORD.read_text(encoding="utf-8")
    for field in FIELDS:
        assert f'[property: JsonPropertyName("{field}")]' in source
    for matched_by in ("uia-name", "window-text", "declared-allow-list"):
        assert f'"{matched_by}"' in source
    # The recorded name is the declared label: a mismatching live label is never recorded.
    assert source.count("!= declaredText") >= 2


def test_record_is_compiled_into_worker_and_identity_tests():
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    tests = (ROOT / "native/managed-plugin/tools/DialogIdentityTests/DialogIdentityTests.csproj").read_text(encoding="utf-8")
    assert r'..\Etch.Plugin\DialogInvokedControl.cs' in worker
    assert r'src\Etch.Plugin\DialogInvokedControl.cs' in tests
    program = (ROOT / "native/managed-plugin/tools/DialogIdentityTests/Program.cs").read_text(encoding="utf-8")
    assert "invoked_control_" in program


def test_driver_records_invoked_control_on_handled_event():
    source = text("ActionDialogPolicy.cs")
    assert "public DialogInvokedControl? InvokedControl { get; init; }" in source
    handled = source.index('Enqueue(new("handled"')
    line = source[handled:source.index("\n", handled)]
    assert "InvokedControl = Invoked(fingerprint, control, allowed)" in line


def test_delegated_incident_records_declared_control():
    source = text("DialogPolicyMonitor.cs")
    assert "invoked_control = invokedControl" in source
    record = source[source.index("private static void RecordActionDelegation("):]
    record = record[:record.index("\n    }\n")]
    assert "DialogInvokedControl.FromDelegationEvidence(evidence)" in record


def test_swap_optimizer_journal_and_receipt_carry_governed_dialogs():
    source = text("SwapOptimizerActions.cs")
    assert re.search(r'journal\["governed_dialogs"\]\s*=\s*GovernedDialogs\(', source)
    receipt = source[source.index('{ "schema", "org.etch.swap-optimizer-receipt" }'):]
    receipt = receipt[:receipt.index("\n")]
    assert '{ "governed_dialogs", GovernedDialogs(' in receipt
    helper = source[source.index("private static JsonArray GovernedDialogs("):]
    helper = helper[:helper.index("\n    }\n")]
    assert '"invoked_control"' in helper and "ToJson()" in helper


def test_contract_docs_and_changelog_mention_invoked_control():
    api = (ROOT / "docs" / "MANAGED-API.md").read_text(encoding="utf-8")
    changelog = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    assert "invoked_control" in api and "governed_dialogs" in api
    unreleased = changelog[changelog.index("## Unreleased"):]
    unreleased = unreleased[:unreleased.index("\n## ", 5)]
    assert "invoked_control" in unreleased
