"""design.variant.delete: owner-ruled UI route (Variant Management), explicit UID target,
mandatory Edit-description check before Delete/Yes, standard save and byte-exact rollback."""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (POC / "VariantDeleteActions.cs").read_text()
POLICY = (POC / "ActionDialogPolicy.cs").read_text()


def _aliases():
    profiles = json.loads((ROOT / "config/dialog-structural-identities.json").read_text())["profiles"]
    return {alias: profile for profile in profiles for alias in profile["aliases"]}


def test_every_declared_variant_dialog_alias_is_an_audited_profile():
    aliases = _aliases()
    for alias, class_name, title in (
        ("sha256:871ce0bd8d358e25fc626029c140ab08d96ea87ba66f144ba557302ef3371b37", "TVariantManagementForm", "Variant Management"),
        ("sha256:ea7b0a5a6ddbb8a75cf8adb8aaa24c9329a129afd0dbbbc47da5929516a74412", "TEditProjectVariantForm", "Edit Project Variant"),
        ("sha256:c2af8f43fe2091f30e5aef49380a9d6659300c865d372cc0904d76251297d0c5", "TMessageForm", "Confirm Delete Variant"),
    ):
        assert alias in SOURCE
        assert aliases[alias]["class_name"] == class_name
        assert aliases[alias]["normalized_title"] == title


def test_ui_route_only_with_explicit_uid_and_description_identity():
    # The typed route is raw-byte unequal to the UI: never used for deletion.
    for forbidden in ("DM_RemoveVariant(", "DM_RemoveProjectVariant(", "DM_Export_ToFile(", "DM_SetWasSelected(", "CleanUpProjectOptions(", "File.WriteAllText"):
        assert forbidden not in SOURCE, forbidden
    assert '"variant_uid"' in SOURCE and '"expected_project_sha256"' in SOURCE
    assert '"VARIANT_TARGET_DESCRIPTION_AMBIGUOUS"' in SOURCE
    assert '"VARIANT_CURRENT_DELETE_DENIED"' in SOURCE and '"VARIANT_OUTPUT_REFERENCE_DELETE_DENIED"' in SOURCE
    # Edit shows the target description before Delete; Yes requires that proof.
    assert 'node.AutomationId == "Edit_Description"' in SOURCE and '"UI_SELECTED_VARIANT_MISMATCH"' in SOURCE
    assert 'Volatile.Read(ref proven) == 1 ? "TARGET_PROVEN"' in SOURCE
    assert 'AfterChild: new("TXPBitBtn", "Delete Variant...", ActionDialogPolicy.ControlActivation.UiaInvoke)' in SOURCE
    # Every button: one declared UI Automation Invoke route.
    assert SOURCE.count("ActionDialogPolicy.ControlActivation.UiaInvoke") == 5
    assert "ButtonMessage" not in SOURCE and "ExactControlMouse" not in SOURCE


def test_navigation_is_bounded_exact_hwnd_keyboard_never_identity():
    navigate = SOURCE[SOURCE.index("private static (string Receipt, object Navigation) Navigate("):SOURCE.index("private static string[] RequireNoOutJobReference(")]
    assert 'value.AutomationId == "Grid_Components"' in navigate
    assert "IsChild(window, handle)" in navigate and "info.Focus == handle" in navigate
    assert "SendMessageTimeout(handle, 0x0100, 0x27" in navigate and "SendMessageTimeout(handle, 0x0101, 0x27" in navigate
    assert "MaximumRightKeys" in navigate
    for forbidden in ("SendInput", "mouse_event", "SetCursorPos", "keybd_event"):
        assert forbidden not in SOURCE, forbidden
    assert "ForegroundLease.Acquire();" in SOURCE


def test_transaction_saves_natively_reopens_and_rolls_back_bytes():
    assert "DM_SaveSingleDocument(document, \"\")" in SOURCE and "EtchSelfWriteGuard.BeginSelfSave()" in SOURCE
    body = SOURCE[SOURCE.index('phase = "save";'):SOURCE.index("var result = new")]
    assert body.index("DM_SaveSingleDocument") < body.index("Close(client, workspace, path") < body.index("project = Open(workspace, path);") < body.index('"VARIANT_DELETE_READBACK_MISMATCH"')
    assert "RequireSiblingsUnchanged(" in body
    rollback = SOURCE[SOURCE.index("private static object Rollback("):SOURCE.index("private static ProjectFolderSnapshot.Outcome RequireSiblingsUnchanged(")]
    assert "File.WriteAllBytes(path, original);" in rollback and "File.Move(" in rollback and "File.Delete" not in rollback
    assert "JsonNode.DeepEquals(census, censusBefore)" in rollback
    assert '"VARIANT_DELETE_ROLLED_BACK"' in SOURCE and '"VARIANT_ROLLBACK_FAILED"' in SOURCE


def test_driver_preparation_may_enable_its_control_but_press_requires_enabled():
    assert "internal sealed record Preparation(string Name, Func<nint, string> Run, bool EnablesControl = false);" in POLICY
    assert "control.Enabled || declared.Prepare?.EnablesControl == true" in POLICY
    handle = POLICY[POLICY.index("private async Task Handle(nint window, Allow? preferred = null)"):POLICY.index("// Latch a child during the primary")]
    # After preparation the press still requires an enabled control.
    assert "NamedControl(window, fingerprint, allowed.ControlClass, allowed.ControlText, allowed.Activation) is not { Enabled: true } control" in handle


def test_after_child_follow_up_is_never_pressed_after_a_failed_child():
    after = POLICY[POLICY.index("private async Task<string?> PressAfterChild("):POLICY.index("/// <summary>Denied (license/sign-in/account/365) dialog")]
    assert after.index('"ACTION_DIALOG_AFTER_CHILD_ABORTED"') < after.index("var activation = await Activate(window, target, declared.Activation)")
