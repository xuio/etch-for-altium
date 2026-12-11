"""Execute the actual shared C# matcher; source assertions cover Windows wiring."""
import json
import os
from pathlib import Path
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


@pytest.fixture(scope="module")
def matcher_cases():
    if not shutil.which("dotnet"):
        pytest.skip("shared dialog matcher executable requires dotnet")
    project = ROOT / "native/managed-plugin/tools/DialogIdentityTests/DialogIdentityTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet", "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=60,
            env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    report = json.loads(result.stdout.strip().splitlines()[-1])
    assert report["failed"] == 0
    return set(report["cases"])


def test_same_dialog_selection_and_real_si_states_match(matcher_cases):
    assert {"same_dialog_selection_edit_and_disabled_transition", "real_rules_editor_selection_states_share_identity", "real_si_assignment_states_share_identity"} <= matcher_cases


def test_wrong_skeleton_and_form_fail_closed(matcher_cases):
    assert {"different_skeleton_fails_closed", "different_stable_control_name_fails_closed", "wrong_form_fails_closed", "order_irrelevant_controls"} <= matcher_cases


def test_deny_wins_before_matching_and_normalization(matcher_cases):
    assert {"deny_wins_License", "deny_wins_Sign in", "deny_wins_Account", "deny_wins_Altium 365", "denied_form_class", "deny_before_normalization"} <= matcher_cases


def test_per_dialog_title_patterns_do_not_broaden_form_matching(matcher_cases):
    assert {"per_dialog_title_pattern", "pattern_does_not_admit_other_titles", "exact_title_without_pattern"} <= matcher_cases


def test_floating_dock_exclusion_is_narrow_and_deny_first(matcher_cases):
    assert {"owned_enabled_dock_is_not_modal", "disabled_owner_dock_fails_closed", "unowned_dock_fails_closed", "unknown_form_not_exempt"} <= matcher_cases
    assert {"dock_deny_wins_" + title for title in ("License", "Sign in", "Account", "Altium 365")} <= matcher_cases
    source = (POC / "ActionDialogPolicy.cs").read_text()
    # CSTRSCH9: the call site re-samples a disabled owner (NonModalDockFrameSettled); the settled form still runs the
    # narrow, deny-first NonModalDockFrame check before any re-sample.
    assert "DialogStructuralIdentity.NonModalDockFrameSettled(nativeClass, nativeTitle, ownerSameProcess," in source
    identity = (POC / "DialogStructuralIdentity.cs").read_text()
    settled = identity[identity.index("internal static bool NonModalDockFrameSettled("):]
    assert settled.index("if (!NonModalDockFrame(className, title, ownerSameProcess, true))") < settled.index("ownerEnabled()")
    assert "NonDialogWindows.Enqueue" in source


def test_shared_driver_keeps_window_lease_and_complete_audit():
    source = (POC / "ActionDialogPolicy.cs").read_text()
    assert "Leases.TryGetValue(window" in source
    assert "Leases[window] = lease" in source
    assert "Leases.TryRemove(completed.Key" in source
    assert "ContentFingerprint = content" in source
    assert "StructuralIdentitySha256" in source
    assert "DialogStructuralIdentity.SameControlClass(value.ClassName, controlClass) && value.Text == controlText" in source
    assert "root.GetProperty(\"allowed_controls\")" in source
    assert "GetAncestor(window, 2) != window" in source


def test_host_raw_deny_precedes_any_structural_match_and_delegation():
    source = (POC / "DialogPolicyMonitor.cs").read_text()
    start = source.index("private static void Handle(IntPtr window)")
    deny = source.index("DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title)", start)
    match = source.index("var structuralPolicies", start)
    delegated = source.index("TryDelegateExpectedActionDialog(window", start)
    # An action-declared window is acknowledged on its first matching capture, before the registry
    # loop (an action delegation already won over a registry policy); the raw deny still comes first.
    assert deny < match and deny < delegated
    assert "structural_identity_sha256 = match.Identity.Sha256" in source
    assert "allowed_controls = matches.Select" in source
    assert "fingerprint_sha256 = \"sha256:\" + fingerprintHash" in source


def test_structural_manifest_is_audited_and_embedded_in_both_sides():
    manifest = json.loads((ROOT / "config/dialog-structural-identities.json").read_text())
    assert manifest["schema"] == "org.etch.dialog-structural-identities"
    aliases = [alias for profile in manifest["profiles"] for alias in profile["aliases"]]
    assert len(set(aliases)) == len(aliases)
    assert all(profile["skeleton"] for profile in manifest["profiles"])
    for project in ("Etch.Plugin", "Etch.Worker"):
        csproj = ROOT / "native/managed-plugin/src" / project / f"{project}.csproj"
        assert "Etch.DialogStructures.json" in csproj.read_text()


def test_driver_presses_each_declared_control_through_exactly_one_route():
    """BM_CLICK, exact-control mouse (controls that ignore BM_CLICK) or UIA Invoke (WPF); never two."""
    source = (POC / "ActionDialogPolicy.cs").read_text()
    activate = source[source.index("private async Task<(bool Delivered, bool ChildModalOpened, string Route)> Activate("):]
    activate = activate[:activate.index("internal sealed record DeclaredControl(")]
    uia, rest = activate.split("if (activation == ControlActivation.ButtonMessage)")
    button, mouse = rest.split("if (!GetClientRect(target.Handle, out var bounds))")
    assert "InvokePattern" in uia and "BmClick" not in uia and "WmLButtonDown" not in uia
    assert "BmClick" in button and "WmLButtonDown" not in button and "InvokePattern" not in button
    assert "WmLButtonDown" in mouse and "BmClick" not in mouse and "InvokePattern" not in mouse
    assert source.count("await Activate(") == 5   # primary, observed Then primary, Then, declared Cancel, AfterChild; no route fallback

def test_driver_has_no_research_hooks():
    source = (POC / "ActionDialogPolicy.cs").read_text()
    assert "Research" not in source and "research." not in source


def test_denied_dialogs_are_reclosed_but_throttled():
    source = (POC / "DialogPolicyMonitor.cs").read_text()
    assert "? DeniedRetryDue(candidate) : Seen.TryAdd(candidate, 0)" in source
    assert "TimeSpan.FromSeconds(2)" in source[source.index("private static bool DeniedRetryDue"):]


def test_wpf_dialogs_match_across_processes_and_fail_closed(matcher_cases):
    assert {"wpf_host_class_guid_normalized", "wpf_same_dialog_other_process_matches", "wpf_button_caption_is_structure",
            "wpf_rows_only_for_wpf_hosts", "wpf_list_rows_are_content", "wpf_deny_before_match", "wpf_profile_encode_decode"} <= matcher_cases


def test_wpf_buttons_are_pressed_only_through_a_unique_uia_invoke_route():
    source = (POC / "ActionDialogPolicy.cs").read_text()
    assert "UiaInvoke" in source and "InvokePattern.Pattern" in source
    resolve = source[source.index("private static DeclaredControl? NamedControl("):source.index("/// <summary>Wait for <see cref=\"DialogPolicyMonitor\"/>")]
    assert "DialogStructuralIdentity.IsUiaInvokeTarget(windowClass, type)) && DialogStructuralIdentity.SameControlClass(kind, controlClass) && name == controlText" in resolve
    assert "!= 1" in resolve and "live.Length == 1" in resolve
    monitor = (POC / "DialogPolicyMonitor.cs").read_text()
    assert 'route is "UiaInvoke" or "MenuItemMouse"' in monitor


def test_both_sides_capture_automation_with_the_same_robust_walker():
    capture = (POC / "DialogAutomationCapture.cs").read_text()
    assert "TreeWalker.RawViewWalker" in capture and '"partial:"' in capture
    for name in ("ActionDialogPolicy.cs", "DialogPolicyMonitor.cs"):
        source = (POC / name).read_text()
        assert "DialogAutomationCapture.Descendants(window)" in source, name
        capture_fn = source[source.index("CaptureAutomation("):]
        assert "root.FindAll(TreeScope.Descendants" not in capture_fn[:capture_fn.index("}")], name


def test_monitor_acknowledges_declared_dialogs_before_slow_text_evidence():
    source = (POC / "DialogPolicyMonitor.cs").read_text()
    handle = source[source.index("private static void Handle(IntPtr window)"):]
    handle = handle[:handle.index("\n    private static ")]
    assert handle.index("TryDelegateExpectedActionDialog(") < handle.index("var unownedText = CaptureNativeTextEvidence(window);")
    driver = (POC / "ActionDialogPolicy.cs").read_text()
    assert "WaitForDelegation(window, allowed, TimeSpan.FromSeconds(30))" in driver


def test_popup_menus_match_their_complete_entry_list_and_fail_closed(matcher_cases):
    assert {"menu_entries_are_structure", "menu_added_entry_fails_closed", "menu_missing_entry_fails_closed",
            "menu_renamed_entry_fails_closed", "menu_rows_only_for_menu_windows", "menu_deny_before_match",
            "menu_items_are_uia_targets_only_in_menus", "real_rules_tree_menu_profile"} <= matcher_cases


def test_monitor_never_acknowledges_a_denylisted_menu_entry():
    """Only the entry etch presses is text-checked; the rest of a declared menu is its identity."""
    source = (POC / "DialogPolicyMonitor.cs").read_text()
    delegate = source[source.index("private static bool TryDelegateExpectedActionDialog("):source.index("private static readonly DateTimeOffset ProcessStartedUtc")]
    assert "DialogStructuralIdentity.IsUiaInvokeTarget(fingerprint.ClassName, element.ControlType)" in delegate
    assert "DialogStructuralIdentity.IsMenuItemTarget(fingerprint.ClassName, element.ControlType)" in delegate
    assert "DialogStructuralIdentity.IsMenuWindow(fingerprint.ClassName) && TextDenied(controlText)" in delegate
    assert delegate.index("TextDenied(controlText)") < delegate.index("matches.Add(")
    denied = source[source.index("private static bool TextDenied("):]
    assert "_registry is not { } registry ||" in denied[:denied.index(";")]


def test_popup_menu_shadow_windows_are_decoration_only_while_a_menu_is_open(matcher_cases):
    assert {"menu_shadow_while_menu_open", "menu_shadow_without_menu_fails_closed",
            "menu_shadow_with_children_or_title_fails_closed", "menu_shadow_class_is_exact"} <= matcher_cases
    source = (POC / "ActionDialogPolicy.cs").read_text()
    observe = source[source.index("private async Task Observe()"):source.index("private async Task HandleSafe(")]
    assert observe.index("DialogStructuralIdentity.MenuShadow(") < observe.index("handlers[window.Handle] = HandleSafe(window.Handle)")
    assert 'classification = "popup-menu-shadow", controls_pressed = false' in observe


def test_heads_up_info_overlay_is_passive_only_without_controls(matcher_cases):
    """H88-B14C: the control-less TForm_HeadsUpInfoTranslucent overlay is neither clicked nor closed."""
    assert {"heads_up_overlay_without_controls_is_passive", "heads_up_overlay_with_controls_fails_closed",
            "heads_up_overlay_class_is_exact", "heads_up_overlay_deny_first"} <= matcher_cases
    source = (POC / "ActionDialogPolicy.cs").read_text()
    observe = source[source.index("private async Task Observe()"):source.index("private async Task HandleSafe(")]
    assert observe.index("DialogStructuralIdentity.HeadsUpInfoOverlay(") < observe.index("handlers[window.Handle] = HandleSafe(window.Handle)")
    assert 'classification = "passive-heads-up-overlay", grant = "H88-B14C", controls_pressed = false' in observe


def test_menu_items_can_be_pressed_by_exact_item_messages(matcher_cases):
    """Rules Editor menu items accept UIA Invoke without running the command (seen live)."""
    assert {"menu_item_mouse_targets_only_menu_items_in_menus", "mba_menu_class_is_a_menu"} <= matcher_cases
    source = (POC / "ActionDialogPolicy.cs").read_text()
    route = source[source.index("private async Task<(bool Delivered, bool ChildModalOpened, string Route)> ActivateMenuItem("):source.index("private static bool Contains(")]
    assert "hits.Length != 1 || !Automation.Compare(hits[0].Native, target.Element)" in route
    assert "point.X < client.Left || point.X >= client.Right" in route
    assert "PostMessage(window, WmLButtonDown, 1, packed) && PostMessage(window, WmLButtonUp, 0, packed)" in route
    assert "InvokePattern" not in route and "BmClick" not in route and "SetCursorPos" not in source and "SendInput" not in source
    activate = source[source.index("private async Task<(bool Delivered, bool ChildModalOpened, string Route)> Activate("):]
    assert activate.index("ControlActivation.MenuItemMouse") < activate.index("if (activation == ControlActivation.UiaInvoke)")
    assert "(value.Activation == ControlActivation.MenuItemMouse && !DialogStructuralIdentity.IsMenuWindow(profile.ClassName))" in source
    monitor = (POC / "DialogPolicyMonitor.cs").read_text()
    assert 'route is "UiaInvoke" or "MenuItemMouse"' in monitor


def test_declared_dialogs_may_name_audited_structure_variants(matcher_cases):
    """A file dialog adds its address-bar rows after it opens (seen live, Import File)."""
    assert {"import_file_variant_is_the_audited_late_structure", "import_file_variant_differs_only_by_late_stable_names"} <= matcher_cases
    source = (POC / "ActionDialogPolicy.cs").read_text()
    assert "structural_identity_variants = Structures(value).Skip(1).Select(DialogStructuralIdentity.Encode).ToArray()" in source
    assert "variant.ClassName != profile.ClassName || variant.NormalizedTitle != profile.NormalizedTitle" in source
    assert 'Structures(allowed).Any(profile => profile.Sha256 == root.GetProperty("structural_identity_sha256").GetString())' in source
    monitor = (POC / "DialogPolicyMonitor.cs").read_text()
    assert 'allowed.TryGetProperty("structural_identity_variants", out var listed)' in monitor
    assert "variant.ClassName != declared.ClassName || variant.NormalizedTitle != declared.NormalizedTitle" in monitor


def test_monitor_offers_popup_menus_of_non_modal_editors_only_to_exact_delegation():
    """Session 4 P04: the multi-board editor's Edit menu leaves its owner enabled, so the
    blocking-dialog scan never saw it and the declared menu was never acknowledged."""
    source = (POC / "DialogPolicyMonitor.cs").read_text()
    loop = source[source.index("private static void MonitorLoop()"):source.index("private static void Handle(IntPtr window)")]
    assert loop.index("DelegateExpectedPopupMenus();") < loop.index("FindBlockingDialog();")
    popups = source[source.index("private static void DelegateExpectedPopupMenus()"):source.index("private static bool TryDelegateExpectedBatchDialog(")]
    assert "string.IsNullOrWhiteSpace(_dispatcher?.DialogRunningAction)" in popups
    assert "DialogStructuralIdentity.IsMenuWindow(ClassName(window))" in popups
    assert "DialogStructuralIdentity.Denied(fingerprint.ClassName, fingerprint.Title)" in popups
    assert "TryDelegateExpectedActionDialog(window, fingerprint, fingerprintHash, out var evidence)" in popups
    assert "TimeSpan.FromMilliseconds(200)" in popups
    # A non-blocking popup is never an incident: no block, latch, close or control input here.
    for forbidden in ("Block(", "WriteIncident(", "PostMessage(", "InvokePolicy(", "_hardStop"):
        assert forbidden not in popups, forbidden


def test_driver_never_presses_a_dialog_while_its_own_modal_child_is_open():
    """Gap session P03-E: a parent Cancel ran while the export selector it had opened was still active.
    Windows disables the parent window but not its buttons, so the control check alone allowed it."""
    source = (POC / "ActionDialogPolicy.cs").read_text()
    assert "private static bool ModalChildOpen(nint window) => IsWindow(window) && !IsWindowEnabled(window);" in source
    handle = source[source.index("private async Task Handle(nint window, Allow? preferred = null)"):source.index("/// <summary>Press the declared follow-up control")]
    assert "if (!ModalChildOpen(window) && NamedControl(" in handle
    assert "ModalChildOpen(window) && Leases.ContainsKey(window) && DateTimeOffset.UtcNow < Deadline" in handle
    assert handle.index("WaitWhileModalChild(window)") < handle.index("var activation = await Activate(")
    assert '"ACTION_DIALOG_PARENT_BUSY"' in handle
    assert "if (ModalChildOpen(window) || Match(window, fingerprint, preferred) is null" in handle


def test_declared_dialog_drawing_race_settle_behaviour(matcher_cases):
    """C2 Import File was captured before its address band drew (test machine, 1 in 9): a declared
    class/title gets a bounded, press-free re-capture; everything else is unchanged."""
    assert {"settle_then_match", "settle_records_settle_ms_and_transient_structures", "settle_recaptures_every_interval",
            "settle_presses_nothing", "settle_timeout_fails_closed", "settle_timeout_is_bounded",
            "settle_timeout_records_transient_structure", "undeclared_never_settles", "undeclared_class_never_settles",
            "settle_stops_when_form_becomes_undeclared", "settle_deny_wins", "settle_denied_initial_never_settles",
            "settle_window_gone", "settle_without_declarations_never_settles", "settle_declared_form_uses_title_pattern",
            "real_import_file_transient_is_a_declared_form"} <= matcher_cases


def test_monitor_settle_is_scoped_press_free_and_fails_closed_unchanged():
    source = (POC / "DialogPolicyMonitor.cs").read_text()
    handle = source[source.index("private static void Handle(IntPtr window)"):]
    handle = handle[:handle.index("\n    private static ")]
    region = handle[handle.index("var settleNote = \"\";"):handle.index("var unownedText = CaptureNativeTextEvidence(window);")]
    # Only after the unchanged first delegation attempt, only without a registry policy, only for
    # profiles the CURRENT running action armed, and before the unknown/latch path.
    assert handle.index("TryDelegateExpectedActionDialog(window, fingerprint, fingerprintHash, out var actionDialogEvidence)") < handle.index("var settleNote")
    assert "if (policy is null)" in region and "new DialogDeclaredSettle(ArmedDeclaredProfiles())" in region
    assert region.index("DialogDeclaredSettle.Run(") < handle.index('"DIALOG_POLICY_UNKNOWN"')
    # The settle itself never presses, closes or latches; only a hard-deny title change closes (as today).
    settle_call = region[region.index("DialogDeclaredSettle.Run("):region.index("fingerprintHash = HashFingerprint(fingerprint);")]
    for forbidden in ("PostMessage(", "InvokePolicy(", "InvokeFingerprintBoundAck(", "Block(", "WriteIncident("):
        assert forbidden not in settle_call, forbidden
    assert "DialogStructuralIdentity.DeniedCode(fingerprint.ClassName, fingerprint.Title)" in region[region.index("Outcome.Denied"):]
    assert "settle_ms = settleMs" in source and "transient_structure_sha256 = transientStructures" in source
    armed = source[source.index("private static DialogStructuralIdentity.Profile[] ArmedDeclaredProfiles()"):source.index("private static bool TryDelegateExpectedActionDialog(")]
    assert "string.IsNullOrWhiteSpace(running)) return [];" in armed and "ArmedExpectation(document.RootElement, running)" in armed
    assert "variant.ClassName != declared.ClassName || variant.NormalizedTitle != declared.NormalizedTitle" in armed
    delegate = source[source.index("private static bool TryDelegateExpectedActionDialog("):source.index("private static readonly DateTimeOffset ProcessStartedUtc")]
    assert "if (!ArmedExpectation(value, running))" in delegate
    assert "value.GetProperty(\"action\").GetString() == running && value.GetProperty(\"expires_utc\").GetDateTimeOffset() > DateTimeOffset.UtcNow" in source


def test_driver_settle_is_declared_only_capture_only_and_recorded():
    source = (POC / "ActionDialogPolicy.cs").read_text()
    handle = source[source.index("private async Task Handle(nint window, Allow? preferred = null)"):source.index("var fingerprint = CaptureFingerprint(window);\n            var hash")]
    assert "new DialogDeclaredSettle(AllowList.SelectMany(Structures))" in handle
    assert "!AllowList.Any(value => StructureMatches(value, current)) &&" in handle
    assert "if (DateTimeOffset.UtcNow >= unknownSettle && !drawing) break;" in handle
    for forbidden in ("PostMessage(", "Activate(", "BmClick", "Prepare", "Abandon("):
        assert forbidden not in handle, forbidden
    assert "Settles.TryRemove(window, out _)" in handle
    assert "SettleMs = Settles.TryGetValue(window, out var settle) ? settle.SettleMs : null" in source
    assert "MonitorSettles[window] = monitorSettle.GetInt32();" in source
    rules = (POC / "PcbRuleImportActions.cs").read_text()
    assert rules.count("value.SettleMs, value.MonitorSettleMs, value.TransientStructureSha256") == 2


def test_public_identity_withholds_window_text(matcher_cases):
    assert {"privacy_identity_never_carries_window_text", "privacy_identity_keeps_structure", "privacy_title_path_redacted",
            "privacy_text_keeps_labels", "privacy_text_redacts_paths_and_files", "privacy_menu_item_file_redacted"} <= matcher_cases


def test_winforms_identity_rule_is_narrow():
    identity = (ROOT / "native/managed-plugin/src/Etch.Plugin/DialogStructuralIdentity.cs").read_text()
    # Only the exact WinForms class shape is rewritten; the settle is press-free and bounded.
    assert r'^WindowsForms10\.(?<kind>[A-Za-z]+(?:\.[0-9a-f]+)?)\.app\.0\.[0-9a-f]+_r[0-9]+_ad[0-9]+$' in identity
    assert "raw == declared || (IsWinFormsForm(raw) && CanonicalClass(raw) == declared)" in identity
    settle = identity[identity.index("internal static class WinFormsSettle"):identity.index("internal sealed class DialogDeclaredSettle")]
    assert "TimeSpan.FromMilliseconds(250)" in settle and "TimeSpan.FromSeconds(3)" in settle
    assert not any(word in settle for word in ("PostMessage", "SendMessage", "BM_CLICK", "WM_CLOSE"))
    monitor = (ROOT / "native/managed-plugin/src/Etch.Plugin/DialogPolicyMonitor.cs").read_text()
    assert "DialogStructuralIdentity.IsWinFormsForm(fingerprint.ClassName)" in monitor and "WinFormsSettle.Run<DialogWindowFingerprint>(" in monitor


def test_message_form_text_is_read_bounded_and_redacted(matcher_cases):
    assert {"message_form_text_is_the_label_without_title_and_buttons", "message_form_text_redacts_paths",
            "message_text_only_for_message_forms", "message_form_without_label_text_is_null",
            "message_form_text_is_bounded_to_512"} <= matcher_cases


def test_message_form_text_is_never_a_vcl_class_name(matcher_cases):
    # F25A-FIX: the live F25A-LIVE3 Confirm returned "XPPanels.TXPExtPanel" (a panel's UIA name).
    assert {"message_form_text_is_never_a_vcl_class_name", "message_form_text_reads_a_windowed_label",
            "message_form_text_skips_class_name_texts"} <= matcher_cases
