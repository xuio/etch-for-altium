using System.Text.Json;
using Etch.Plugin;

if (args.Length == 2 && args[0] == "derive-profiles")
{
    // Offline mechanical derivation from explicit, audited content-hash aliases.
    // No live dialog can teach the policy a new structure implicitly.
    using var corpus = JsonDocument.Parse(File.ReadAllBytes(args[1]));
    var groups = new Dictionary<string, (DialogStructuralIdentity.Profile Profile, SortedSet<string> Aliases)>();
    foreach (var row in corpus.RootElement.EnumerateArray())
    {
        var content = row.GetProperty("fingerprint");
        var derived = DialogStructuralIdentity.FromContent(content);
        if (derived.ClassName == "TSetupHelperDlg" && derived.NormalizedTitle.StartsWith("Signal Integrity Model Assignments for ", StringComparison.Ordinal))
            derived = derived with { NormalizedTitle = "Signal Integrity Model Assignments for <board>.PcbDoc", TitlePattern = @"^Signal Integrity Model Assignments for [^\\/:]+\.PcbDoc$" };
        if (DialogStructuralIdentity.Denied(derived.ClassName, derived.NormalizedTitle)) throw new Exception("Denied corpus alias");
        if (!groups.TryGetValue(derived.Sha256, out var group)) group = (derived, new SortedSet<string>(StringComparer.Ordinal));
        group.Aliases.Add(row.GetProperty("alias").GetString()!);
        groups[derived.Sha256] = group;
    }
    var profiles = groups.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => new {
        aliases = item.Value.Aliases.ToArray(), class_name = item.Value.Profile.ClassName,
        normalized_title = item.Value.Profile.NormalizedTitle, title_pattern = item.Value.Profile.TitlePattern,
        skeleton = item.Value.Profile.Skeleton, sha256 = item.Key
    }).ToArray();
    Console.WriteLine(JsonSerializer.Serialize(new { schema = "org.etch.dialog-structural-identities", version = "1.0.0", profiles }, new JsonSerializerOptions { WriteIndented = true }));
    return;
}

var passed = new List<string>();
void Check(string name, bool result) { if (!result) throw new Exception("FAILED: " + name); passed.Add(name); }
Check("owned_enabled_dock_is_not_modal", DialogStructuralIdentity.NonModalDockFrame("TClientBarControl", "", true, true));
Check("disabled_owner_dock_fails_closed", !DialogStructuralIdentity.NonModalDockFrame("TClientBarControl", "", true, false));
Check("unowned_dock_fails_closed", !DialogStructuralIdentity.NonModalDockFrame("TClientBarControl", "", false, true));
Check("unknown_form_not_exempt", !DialogStructuralIdentity.NonModalDockFrame("UnknownForm", "", true, true));
foreach (var denied in new[] { "License", "Sign in", "Account", "Altium 365" })
    Check("dock_deny_wins_" + denied, !DialogStructuralIdentity.NonModalDockFrame("TClientBarControl", denied, true, true));
{
    // CSTRSCH9: an owned dock frame sampled while its owner is disabled for a moment (Altium closing a document)
    // is re-sampled at most twice, 250 ms apart, before it fails closed; unowned or denied frames are never re-sampled.
    var sleeps = new List<int>();
    var owner = new Queue<bool>(new[] { false, true });
    Check("transient_disabled_owner_dock_is_not_modal", DialogStructuralIdentity.NonModalDockFrameSettled("TClientBarControl", "", true, () => owner.Dequeue(), ms => sleeps.Add(ms)) && sleeps.SequenceEqual(new[] { 250 }));
    sleeps.Clear();
    Check("still_disabled_owner_dock_fails_closed", !DialogStructuralIdentity.NonModalDockFrameSettled("TClientBarControl", "", true, () => false, ms => sleeps.Add(ms)) && sleeps.SequenceEqual(new[] { 250, 250 }));
    sleeps.Clear();
    Check("unowned_dock_not_resampled", !DialogStructuralIdentity.NonModalDockFrameSettled("TClientBarControl", "", false, () => true, ms => sleeps.Add(ms)) && sleeps.Count == 0);
    Check("denied_dock_not_resampled", !DialogStructuralIdentity.NonModalDockFrameSettled("TClientBarControl", "Sign in", true, () => true, ms => sleeps.Add(ms)) && sleeps.Count == 0);
    Check("other_class_not_resampled", !DialogStructuralIdentity.NonModalDockFrameSettled("UnknownForm", "", true, () => false, ms => sleeps.Add(ms)) && sleeps.Count == 0);
    Check("enabled_owner_dock_no_sleep", DialogStructuralIdentity.NonModalDockFrameSettled("TClientBarControl", "", true, () => true, ms => sleeps.Add(ms)) && sleeps.Count == 0);
}
JsonElement Content(string title, string edit, string item, bool disabled = false, bool extra = false, bool reverse = false, string kind = "TForm_DesignRules")
{
    var controls = new List<object> {
        new { path = "0", className = "TdxTreeList", text = item, controlId = 4, style = disabled ? 1 : 0 },
        new { path = "1", className = "Edit", text = edit, controlId = 1148, style = 0 },
        new { path = "2", className = "TXPBitBtn", text = "OK", controlId = 1, style = 0 },
        new { path = "3", className = "TXPBitBtn", text = "Cancel", controlId = 2, style = 0 }
    };
    if (extra) controls.Add(new { path = "4", className = "UnknownControl", text = "", controlId = 5, style = 0 });
    if (reverse) controls.Reverse();
    return JsonSerializer.SerializeToElement(new { className = kind, title, style = disabled ? 1 : 0, controls, automationElements = new[] { new { name = item, selected = disabled } } });
}
var before = Content("Rules", "file01", "UnpouredPolygon");
var profile = DialogStructuralIdentity.FromContent(before);
Check("same_dialog_selection_edit_and_disabled_transition", DialogStructuralIdentity.Matches(profile, Content("Rules", "file02", "All Rules", true)));
Check("different_skeleton_fails_closed", !DialogStructuralIdentity.Matches(profile, Content("Rules", "file01", "All Rules", extra: true)));
Check("order_irrelevant_controls", DialogStructuralIdentity.Matches(profile, Content("Rules", "file01", "All Rules", reverse: true)));
Check("wrong_form_fails_closed", !DialogStructuralIdentity.Matches(profile, Content("Rules", "", "", kind: "UnknownDialog")));
JsonElement FileDialog(bool addressEdit, bool unrelated = false)
{
    var controls = new List<object> {
        new { path = "0", className = "WorkerW", text = "", controlId = 0, style = 0 },
        new { path = "0/0", className = "ReBarWindow32", text = "", controlId = 0, style = 0 },
        new { path = "0/0/0", className = "Address Band Root", text = "", controlId = 0, style = 0 },
        new { path = "0/0/0/0", className = "msctls_progress32", text = "", controlId = 0, style = 0 },
        new { path = "1", className = "Button", text = "&Save", controlId = 1, style = 0 },
        new { path = "2", className = "Button", text = "Cancel", controlId = 2, style = 0 }
    };
    if (addressEdit)
    {
        controls.Add(new { path = "0/0/0/0/0", className = "ComboBoxEx32", text = "", controlId = 41477, style = 0 });
        controls.Add(new { path = "0/0/0/0/0/0", className = "ComboBox", text = "", controlId = 41477, style = 0 });
        controls.Add(new { path = "0/0/0/0/0/0/0", className = "Edit", text = "C:\\work", controlId = 41477, style = 0 });
    }
    if (unrelated) controls.Add(new { path = "3", className = "Edit", text = "", controlId = 1148, style = 0 });
    return JsonSerializer.SerializeToElement(new { className = "#32770", title = "Export Rules to File", controls });
}
var breadcrumb = DialogStructuralIdentity.FromContent(FileDialog(false));
var editMode = DialogStructuralIdentity.FromContent(FileDialog(true));
Check("file_dialog_address_bar_edit_mode_matches_breadcrumb_profile", DialogStructuralIdentity.Matches(breadcrumb, FileDialog(true)));
Check("file_dialog_breadcrumb_matches_edit_mode_profile", DialogStructuralIdentity.Matches(editMode, FileDialog(false)));
Check("file_dialog_other_extra_control_fails_closed", !DialogStructuralIdentity.Matches(breadcrumb, FileDialog(true, unrelated: true)));
Check("address_bar_rows_only_ignored_for_file_dialogs", !DialogStructuralIdentity.Matches(breadcrumb with { ClassName = "TForm_Other" }, JsonSerializer.SerializeToElement(new { className = "TForm_Other", title = "Export Rules to File", controls = new object[0] })));
foreach (var denied in new[] { "License", "Sign in", "Account", "Altium 365" }) {
    var malicious = DialogStructuralIdentity.FromContent(Content(denied, "", ""));
    Check("deny_wins_" + denied, !DialogStructuralIdentity.Matches(malicious, Content(denied, "", "")));
}
Check("denied_form_class", DialogStructuralIdentity.Denied("TEnterpriseSignInForm", "Hello"));
var dynamic = DialogStructuralIdentity.FromContent(Content("Assignment for board01.PcbDoc", "", ""), "Assignment for <board>.PcbDoc", @"^Assignment for [^\\/:]+\.PcbDoc$");
Check("per_dialog_title_pattern", DialogStructuralIdentity.Matches(dynamic, Content("Assignment for other.PcbDoc", "", "")));
Check("pattern_does_not_admit_other_titles", !DialogStructuralIdentity.Matches(dynamic, Content("Other Dialog", "", "")));
Check("deny_before_normalization", !DialogStructuralIdentity.Matches(dynamic, Content("Assignment for Account.PcbDoc", "", "")));
var unitProfile = DialogStructuralIdentity.FromContent(Content("PCB Rules and Constraints Editor [mil]", "", ""), "PCB Rules and Constraints Editor [mil]", @"^PCB Rules and Constraints Editor \[(?:mil|mm)\]$");
Check("rules_editor_mm_units", DialogStructuralIdentity.Matches(unitProfile, Content("PCB Rules and Constraints Editor [mm]", "", "")));
foreach (var title in new[] { "PCB Rules and Constraints Editor [cm]", "XPCB Rules and Constraints Editor [mm]", "PCB Rules and Constraints Editor [mm] extra" })
    Check("rules_editor_title_rejected_" + title, !DialogStructuralIdentity.Matches(unitProfile, Content(title, "", "")));
Check("rules_editor_mm_extra_structure_rejected", !DialogStructuralIdentity.Matches(unitProfile, Content("PCB Rules and Constraints Editor [mm]", "", "", extra: true)));
Check("exact_title_without_pattern", !DialogStructuralIdentity.Matches(profile, Content("Rules 2", "", "")));
Check("structure_hash_stable", profile.Sha256 == DialogStructuralIdentity.FromContent(Content("Rules", "different", "other", true)).Sha256);
JsonElement Named(string id) => JsonSerializer.SerializeToElement(new { className = "Rules", title = "Rules", controls = new[] {
    new { path = "0", className = "TXPBitBtn", text = "OK", controlId = 1 }
}, automationElements = new[] {
    new { className = "TXPBitBtn", automationId = id, frameworkId = "Win32", controlType = "ControlType.Button" }
}});
Check("different_stable_control_name_fails_closed", !DialogStructuralIdentity.Matches(DialogStructuralIdentity.FromContent(Named("Button_OK")), Named("UnexpectedButton")));
Check("encode_decode_integrity", DialogStructuralIdentity.Decode(DialogStructuralIdentity.Encode(profile)).Sha256 == profile.Sha256);
Check("real_rules_editor_selection_states_share_identity",
    DialogStructuralIdentity.Require("sha256:bc22e6f7e8bb36acd1dd4a00ac5a9f512bd0dee7ae4a2c21907fc0a471f22af5").Sha256 ==
    DialogStructuralIdentity.Require("sha256:3a76c2ae09fcf2a9ad15a235641e6eeee89137fa801dcd2ee989b41b099d9786").Sha256);
Check("real_si_assignment_states_share_identity",
    DialogStructuralIdentity.Require("sha256:32baa63599f90115da94cd98f6e7a78a898941019f63f528e5207e1a13ee9ecc").Sha256 ==
    DialogStructuralIdentity.Require("sha256:6a2f58ddf9c9dc5419b15e5910a6728c2c5771d0bfd6d234ef7fa9df16f11679").Sha256);
JsonElement Wpf(string guid, string save = "Save All", string discard = "Save None", bool winForm = false) => JsonSerializer.SerializeToElement(new
{
    className = winForm ? "WindowsForms10.Window" : $"HwndWrapper[DefaultDomain;;{guid}]", title = "Unsaved Changes",
    controls = Array.Empty<object>(),
    automationElements = new[] {
        new { controlType = "ControlType.Text", className = "TextBlock", name = "2 documents have unsaved changes", automationId = "", frameworkId = "WPF" },
        new { controlType = "ControlType.List", className = "ListBox", name = "", automationId = "DocumentList", frameworkId = "WPF" },
        new { controlType = "ControlType.ListItem", className = "ListBoxItem", name = guid, automationId = "", frameworkId = "WPF" },
        new { controlType = "ControlType.Button", className = "Button", name = save, automationId = "", frameworkId = "WPF" },
        new { controlType = "ControlType.Button", className = "Button", name = discard, automationId = "", frameworkId = "WPF" },
        new { controlType = "ControlType.Button", className = "Button", name = "Cancel", automationId = "CancelButton", frameworkId = "WPF" },
    }
});
var wpfProfile = DialogStructuralIdentity.FromContent(Wpf("a8b6392b-a04d-402d-a7b1-aa84bed89552"));
Check("wpf_host_class_guid_normalized", wpfProfile.ClassName == "HwndWrapper[DefaultDomain;;*]");
Check("wpf_same_dialog_other_process_matches", DialogStructuralIdentity.Matches(wpfProfile, Wpf("0f0e0d0c-0b0a-0908-0706-050403020100")));
Check("wpf_button_caption_is_structure", !DialogStructuralIdentity.Matches(wpfProfile, Wpf("0f0e0d0c-0b0a-0908-0706-050403020100", discard: "Discard")));
Check("wpf_rows_only_for_wpf_hosts", !DialogStructuralIdentity.Matches(wpfProfile, Wpf("x", winForm: true)) && DialogStructuralIdentity.FromContent(Wpf("x", winForm: true)).Skeleton.All(row => !row.Contains("wpf-")));
Check("wpf_list_rows_are_content", wpfProfile.Skeleton.Any(row => row.Contains("DocumentList")) && wpfProfile.Skeleton.All(row => !row.Contains("ListBoxItem")));
Check("wpf_deny_before_match", !DialogStructuralIdentity.Matches(wpfProfile, JsonSerializer.SerializeToElement(new { className = "HwndWrapper[DefaultDomain;;0f0e0d0c-0b0a-0908-0706-050403020100]", title = "Sign in", controls = Array.Empty<object>(), automationElements = Array.Empty<object>() })));
// DISMISS-WPF-CLASS: recovery accepts the raw WPF host class exactly as GetClassName reports it, and nothing looser.
var rawWpf = "HwndWrapper[DefaultDomain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]";
Check("recovery_class_wpf_raw_accepted", DialogStructuralIdentity.IsRecoveryWindowClass(rawWpf));
Check("recovery_class_wpf_upper_guid_accepted", DialogStructuralIdentity.IsRecoveryWindowClass("HwndWrapper[DefaultDomain;;EF15F2F7-3C1A-4B8E-9D2F-0A1B2C3D4E5F]"));
Check("recovery_class_wpf_named_domain_accepted", DialogStructuralIdentity.IsRecoveryWindowClass("HwndWrapper[X2.exe;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"));
Check("recovery_class_win32_still_accepted", new[] { "#32770", "TForm", "TMessageForm", "WindowsForms10.Window.8.app.0.1320344_r3_ad1" }.All(DialogStructuralIdentity.IsRecoveryWindowClass));
foreach (var (name, value) in new[]
{
    ("empty", ""), ("canonical_star", "HwndWrapper[DefaultDomain;;*]"), ("trailing_newline", rawWpf + "\n"), ("win32_trailing_newline", "TForm\n"),
    ("embedded_newline", "HwndWrapper[Default\nDomain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"), ("control_char", "HwndWrapper[DefaultDomain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]\u0001"),
    ("nul", "TForm\0"), ("short_guid", "HwndWrapper[DefaultDomain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5]"), ("guid_no_dashes", "HwndWrapper[DefaultDomain;;ef15f2f73c1a4b8e9d2f0a1b2c3d4e5f0000]"),
    ("guid_braces", "HwndWrapper[DefaultDomain;;{ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f}]"), ("single_separator", "HwndWrapper[DefaultDomain;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"),
    ("extra_field", "HwndWrapper[DefaultDomain;;x;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"), ("nested_bracket", "HwndWrapper[Default]Domain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"),
    ("space_in_domain", "HwndWrapper[Default Domain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"), ("other_prefix", "Hwnd[DefaultDomain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"),
    ("suffix_after_bracket", rawWpf + "x"), ("prefix_before", "x" + rawWpf), ("quote", "HwndWrapper[Default\"Domain;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"),
    ("empty_domain", "HwndWrapper[;;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"), ("domain_over_64", "HwndWrapper[" + new string('a', 65) + ";;ef15f2f7-3c1a-4b8e-9d2f-0a1b2c3d4e5f]"),
    ("win32_over_128", new string('a', 129)), ("bracket_set_win32", "TForm[1]"), ("semicolon_win32", "TForm;TApplication"),
})
    Check("recovery_class_rejects_" + name, !DialogStructuralIdentity.IsRecoveryWindowClass(value));
Check("wpf_profile_encode_decode", DialogStructuralIdentity.Decode(DialogStructuralIdentity.Encode(wpfProfile)).Sha256 == wpfProfile.Sha256);
JsonElement Menu(string[] items, string kind = "TdxBarSubMenuControl", string title = "") => JsonSerializer.SerializeToElement(new
{
    className = kind, title, controls = Array.Empty<object>(),
    automationElements = new object[] { new { controlType = "ControlType.Pane", className = "TdxBarShadowPart", name = "", automationId = "", frameworkId = "Win32" } }
        .Concat(items.Select(item => (object)new { controlType = "ControlType.MenuItem", className = "TClientDxBarItemLink", name = item, automationId = item, frameworkId = "" })).ToArray()
});
var rulesMenu = new[] { "Add Rule", "Duplicate Rule", "Move to", "Delete Rule...", "Report...", "Export Rules...", "Import Rules..." };
var menuProfile = DialogStructuralIdentity.FromContent(Menu(rulesMenu));
Check("menu_entries_are_structure", menuProfile.Skeleton.Length == rulesMenu.Length && DialogStructuralIdentity.Matches(menuProfile, Menu(rulesMenu.Reverse().ToArray())));
Check("menu_added_entry_fails_closed", !DialogStructuralIdentity.Matches(menuProfile, Menu(rulesMenu.Append("Delete All Rules").ToArray())));
Check("menu_missing_entry_fails_closed", !DialogStructuralIdentity.Matches(menuProfile, Menu(rulesMenu.Where(item => item != "Report...").ToArray())));
Check("menu_renamed_entry_fails_closed", !DialogStructuralIdentity.Matches(menuProfile, Menu(rulesMenu.Select(item => item == "Import Rules..." ? "Import Rules" : item).ToArray())));
Check("menu_rows_only_for_menu_windows", DialogStructuralIdentity.FromContent(Menu(rulesMenu, kind: "TForm_Other")).Skeleton.All(row => !row.Contains("menu-item")));
Check("menu_deny_before_match", !DialogStructuralIdentity.Matches(menuProfile, Menu(rulesMenu, title: "Sign in")));
Check("menu_items_are_uia_targets_only_in_menus", DialogStructuralIdentity.IsUiaInvokeTarget("TdxBarSubMenuControl", "ControlType.MenuItem") &&
    !DialogStructuralIdentity.IsUiaInvokeTarget("TForm_DesignRules", "ControlType.MenuItem") && DialogStructuralIdentity.IsUiaInvokeTarget("TForm_DesignRules", "ControlType.Button"));
Check("real_rules_tree_menu_profile", DialogStructuralIdentity.Require("sha256:bd8c9268ebcb604f8896977769540570e37e855eca53355a47ab1f3dc9f9abc8").Sha256 == menuProfile.Sha256);
Check("menu_shadow_while_menu_open", DialogStructuralIdentity.MenuShadow("TdxBarShadowPart", "", true, 0, true));
Check("menu_shadow_without_menu_fails_closed", !DialogStructuralIdentity.MenuShadow("TdxBarShadowPart", "", true, 0, false));
Check("menu_shadow_with_children_or_title_fails_closed", !DialogStructuralIdentity.MenuShadow("TdxBarShadowPart", "", true, 1, true) &&
    !DialogStructuralIdentity.MenuShadow("TdxBarShadowPart", "Shadow", true, 0, true) && !DialogStructuralIdentity.MenuShadow("TdxBarShadowPart", "", false, 0, true));
Check("menu_shadow_class_is_exact", !DialogStructuralIdentity.MenuShadow("TdxBarShadowPartX", "", true, 0, true));
Check("heads_up_overlay_without_controls_is_passive", DialogStructuralIdentity.HeadsUpInfoOverlay("TForm_HeadsUpInfoTranslucent", "Form4", 0, 0));
Check("heads_up_overlay_with_controls_fails_closed", !DialogStructuralIdentity.HeadsUpInfoOverlay("TForm_HeadsUpInfoTranslucent", "Form4", 1, 0) &&
    !DialogStructuralIdentity.HeadsUpInfoOverlay("TForm_HeadsUpInfoTranslucent", "Form4", 0, 1));
Check("heads_up_overlay_class_is_exact", !DialogStructuralIdentity.HeadsUpInfoOverlay("TForm_HeadsUpInfo", "Form4", 0, 0) &&
    !DialogStructuralIdentity.HeadsUpInfoOverlay("TForm_HeadsUpInfoTranslucentX", "Form4", 0, 0));
Check("heads_up_overlay_deny_first", !DialogStructuralIdentity.HeadsUpInfoOverlay("TForm_HeadsUpInfoTranslucent", "Sign in", 0, 0));
var importFile = DialogStructuralIdentity.Require("sha256:c00576757ae2c8181188d227ea19fb7a49db4741a0d0e5fb39358bb52993b169");
var importFileLate = DialogStructuralIdentity.Require("sha256:1c31c9d8f806cd63988a6c7e1b1dc757064cfb4756081b17f384a9871d90d735");
Check("import_file_variant_is_the_audited_late_structure", importFileLate.Sha256 == "sha256:1b53f2f741e702a9ffdcfcc4b9d9e7b0cd515bb06ba2031b17980d0cede18bac" &&
    importFile.Sha256 == "sha256:bd561e4c98bdb66b3a69f3148f35885f8dba4b836ba9c4c534351f2a54f15ff0");
Check("import_file_variant_differs_only_by_late_stable_names", importFileLate.ClassName == importFile.ClassName && importFileLate.NormalizedTitle == importFile.NormalizedTitle &&
    importFileLate.Skeleton.Except(importFile.Skeleton).Order(StringComparer.Ordinal).SequenceEqual(new[] { "[\"stable-name\",\"Address Band Root\",\"41477\"]", "[\"stable-name\",\"ComboBoxEx32\",\"1148\"]" }) &&
    !importFile.Skeleton.Except(importFileLate.Skeleton).Any());
Check("mba_menu_class_is_a_menu", DialogStructuralIdentity.IsMenuWindow("TxpBarSubMenuControl") && DialogStructuralIdentity.MenuShadow("TdxBarShadowPart", "", true, 0, true) &&
    DialogStructuralIdentity.FromContent(Menu(rulesMenu, kind: "TxpBarSubMenuControl")).Skeleton.Length == rulesMenu.Length);
Check("menu_item_mouse_targets_only_menu_items_in_menus", DialogStructuralIdentity.IsMenuItemTarget("TdxBarSubMenuControl", "ControlType.MenuItem") &&
    !DialogStructuralIdentity.IsMenuItemTarget("TdxBarSubMenuControl", "ControlType.Button") && !DialogStructuralIdentity.IsMenuItemTarget("TForm_DesignRules", "ControlType.MenuItem"));
// Drawing-race settle (C2 Import File before its address band). A fake clock advances only by the
// settle's own sleeps; the settle receives no press/close/input callback at all, and the recorder
// proves it calls nothing but capture, classify and sleep.
(DialogDeclaredSettle.Outcome Outcome, DialogDeclaredSettle State, List<string> Calls, JsonElement Last) Settle(JsonElement initial, Func<int, JsonElement?> nth, DialogStructuralIdentity.Profile[] declaredProfiles)
{
    var calls = new List<string>(); var now = DateTimeOffset.Parse("2026-10-06T00:00:00Z"); var captures = 0;
    var state = new DialogDeclaredSettle(declaredProfiles);
    var outcome = DialogDeclaredSettle.Run(state, new Box(initial),
        () => { calls.Add("capture"); var next = nth(captures++); return next is { } value ? new Box(value) : null; },
        box => box.Content,
        box => { calls.Add("classify"); return declaredProfiles.Any(declared => DialogStructuralIdentity.Matches(declared, box.Content)); },
        () => now, delay => { calls.Add("sleep"); now += delay; }, out var last);
    return (outcome, state, calls, last.Content);
}
var drawn = Content("Rules", "file01", "All Rules");
var drawing = Content("Rules", "file01", "All Rules", extra: true);
var declaredRules = new[] { DialogStructuralIdentity.FromContent(drawn) };
Check("settle_transient_is_not_the_declared_structure", !DialogStructuralIdentity.Matches(declaredRules[0], drawing));
var settled = Settle(drawing, index => index < 2 ? drawing : drawn, declaredRules);
Check("settle_then_match", settled.Outcome == DialogDeclaredSettle.Outcome.Matched && DialogStructuralIdentity.Matches(declaredRules[0], settled.Last));
Check("settle_records_settle_ms_and_transient_structures", settled.State.SettleMs(settled.State.FirstUnmatchedUtc!.Value + TimeSpan.FromMilliseconds(300)) == 300 &&
    settled.State.TransientStructureSha256.SequenceEqual(new[] { DialogStructuralIdentity.FromContent(drawing).Sha256 }));
Check("settle_recaptures_every_interval", settled.Calls.Count(call => call == "capture") == 3 && settled.Calls.Count(call => call == "sleep") == 3 && DialogDeclaredSettle.Interval == TimeSpan.FromMilliseconds(100));
Check("settle_presses_nothing", settled.Calls.All(call => call is "capture" or "classify" or "sleep") &&
    typeof(DialogDeclaredSettle).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly) // etch-self-reflection
        .All(method => method.Name is "get_FirstUnmatchedUtc" or "set_FirstUnmatchedUtc" or "get_TransientStructureSha256" or "DeclaredForm" or "Unmatched" or "SettleMs" or "Run"));
var timedOut = Settle(drawing, _ => drawing, declaredRules);
Check("settle_timeout_fails_closed", timedOut.Outcome == DialogDeclaredSettle.Outcome.TimedOut && !DialogStructuralIdentity.Matches(declaredRules[0], timedOut.Last));
Check("settle_timeout_is_bounded", DialogDeclaredSettle.Window == TimeSpan.FromMilliseconds(1500) && timedOut.Calls.Count(call => call == "sleep") == 15 && timedOut.Calls.All(call => call is "capture" or "classify" or "sleep"));
Check("settle_timeout_records_transient_structure", timedOut.State.FirstUnmatchedUtc is not null && timedOut.State.TransientStructureSha256.Length == 1);
var undeclared = Settle(Content("Other Dialog", "file01", "All Rules", extra: true), _ => drawn, declaredRules);
Check("undeclared_never_settles", undeclared.Outcome == DialogDeclaredSettle.Outcome.NotDeclared && undeclared.Calls.Count == 0 && undeclared.State.FirstUnmatchedUtc is null);
var otherForm = Settle(Content("Rules", "file01", "All Rules", extra: true, kind: "TOtherForm"), _ => drawn, declaredRules);
Check("undeclared_class_never_settles", otherForm.Outcome == DialogDeclaredSettle.Outcome.NotDeclared && otherForm.Calls.Count == 0);
var retitled = Settle(drawing, index => index < 1 ? drawing : Content("Other Dialog", "file01", "All Rules"), declaredRules);
Check("settle_stops_when_form_becomes_undeclared", retitled.Outcome == DialogDeclaredSettle.Outcome.NotDeclared && retitled.Calls.Count(call => call == "capture") == 2);
var deniedMidway = Settle(drawing, index => index < 1 ? drawing : Content("Sign in", "", ""), declaredRules);
Check("settle_deny_wins", deniedMidway.Outcome == DialogDeclaredSettle.Outcome.Denied && deniedMidway.Calls.All(call => call is "capture" or "classify" or "sleep"));
Check("settle_denied_initial_never_settles", Settle(Content("Sign in", "", ""), _ => drawn, declaredRules) is { Outcome: DialogDeclaredSettle.Outcome.Denied, Calls.Count: 0 });
Check("settle_window_gone", Settle(drawing, _ => null, declaredRules).Outcome == DialogDeclaredSettle.Outcome.Gone);
Check("settle_without_declarations_never_settles", Settle(drawing, _ => drawn, []) is { Outcome: DialogDeclaredSettle.Outcome.NotDeclared, Calls.Count: 0 });
var patterned = new DialogDeclaredSettle(new[] { dynamic });
Check("settle_declared_form_uses_title_pattern", patterned.DeclaredForm(Content("Assignment for other.PcbDoc", "", "")) && !patterned.DeclaredForm(Content("Assignment for other.SchDoc", "", "")));
var importFiles = new DialogDeclaredSettle(new[] { importFile, importFileLate });
var importTransient = JsonSerializer.SerializeToElement(new { className = "#32770", title = "Import File", controls = new[] { new { path = "0", className = "DUIViewWndClassName", text = "", controlId = 0 } }, automationElements = Array.Empty<object>() });
Check("real_import_file_transient_is_a_declared_form", importFiles.DeclaredForm(importTransient) && !DialogStructuralIdentity.Matches(importFile, importTransient) && !DialogStructuralIdentity.Matches(importFileLate, importTransient) &&
    !importFiles.DeclaredForm(JsonSerializer.SerializeToElement(new { className = "#32770", title = "Open", controls = Array.Empty<object>(), automationElements = Array.Empty<object>() })));
// Sign-in classifier (owner rule: never sign in). Every sign-in/account/365 window gets the named sign-in code;
// licence windows keep the licence code; ordinary dialogs are not denied at all.
foreach (var (cls, title) in new[] { ("TEnterpriseSignInForm", "Hello"), ("TForm", "Sign in"), ("TForm", "Sign In to Altium 365"), ("TA365LoginDlg", ""),
    ("TForm", "Altium 365"), ("TForm", "Log in"), ("TAccountForm", ""), ("HwndWrapper[Altium.Workspace;;*]", "Workspace Sign-in"), ("TForm", "Account Settings") })
    Check("sign_in_code_" + cls + "_" + title, DialogStructuralIdentity.Denied(cls, title) && DialogStructuralIdentity.DeniedCode(cls, title) == DialogStructuralIdentity.SignInCode
        && DialogStructuralIdentity.DeniedMessage(cls, title, "other") == DialogStructuralIdentity.SignInMessage);
foreach (var (cls, title) in new[] { ("TLicenseForm", "License Management"), ("TForm", "Licensing") })
    Check("licence_code_" + title, DialogStructuralIdentity.Denied(cls, title) && DialogStructuralIdentity.DeniedCode(cls, title) == "ACTION_DIALOG_SIGNIN_LICENSE_DENIED");
foreach (var (cls, title) in new[] { ("TMessageForm", "Information"), ("WindowsForms10.Window.8.app.0.1320344_r3_ad1", "Draftsman"), ("TForm_DesignRules", "PCB Rules and Constraints Editor [mil]") })
    Check("not_denied_" + title, !DialogStructuralIdentity.Denied(cls, title));

// Draftsman "Updating Board Information" progress window (captured live on 26.12): waited for, never pressed.
const string Wf = "WindowsForms10.Window.8.app.0.1320344_r3_ad1", WfLabel = "WindowsForms10.Static.app.0.1320344_r3_ad1", WfBar = "WindowsForms10.Window.b.app.0.1320344_r3_ad1";
JsonElement Progress(string title = "Draftsman", string cls = Wf, bool button = false, bool edit = false, int bars = 1, string label = "Updating Board Information")
{
    var automation = new List<object> {
        new { path = "0", controlType = "ControlType.Pane", className = cls, name = "", automationId = "Panel_Border", frameworkId = "WinForm" },
        new { path = "1", controlType = "ControlType.Text", className = WfLabel, name = label, automationId = "OperationTitleLabel", frameworkId = "WinForm" },
        new { path = "2", controlType = "ControlType.Text", className = WfLabel, name = "Waiting for background tasks", automationId = "MessageLabel", frameworkId = "WinForm" },
        new { path = "4", controlType = "ControlType.TitleBar", className = "", name = title, automationId = "TitleBar", frameworkId = "WinForm" } };
    var controls = new List<object> {
        new { path = "0", className = cls, text = "", controlId = (int?)null },
        new { path = "0/0", className = WfLabel, text = "", controlId = (int?)null },
        new { path = "0/1", className = WfLabel, text = "", controlId = (int?)null } };
    for (var i = 0; i < bars; i++)
    {
        automation.Add(new { path = "3" + i, controlType = "ControlType.ProgressBar", className = WfBar, name = label, automationId = "ProgressBar", frameworkId = "WinForm" });
        controls.Add(new { path = "0/2" + i, className = WfBar, text = "", controlId = (int?)null });
    }
    if (button)
    {
        automation.Add(new { path = "6", controlType = "ControlType.Button", className = "WindowsForms10.BUTTON.app.0.1320344_r3_ad1", name = "Cancel", automationId = "CancelButton", frameworkId = "WinForm" });
        controls.Add(new { path = "0/3", className = "WindowsForms10.BUTTON.app.0.1320344_r3_ad1", text = "Cancel", controlId = (int?)null });
    }
    if (edit)
        controls.Add(new { path = "0/4", className = "WindowsForms10.EDIT.app.0.1320344_r3_ad1", text = "", controlId = (int?)null });
    return JsonSerializer.SerializeToElement(new { className = cls, title, controls, automationElements = automation });
}
Check("progress_window_live_capture_waits", DialogStructuralIdentity.ProgressWindow(Progress()));
Check("progress_window_other_build_suffix", DialogStructuralIdentity.ProgressWindow(Progress(cls: "WindowsForms10.Window.8.app.0.2bf8098_r9_ad1")));
Check("progress_window_with_button_is_not_waited", !DialogStructuralIdentity.ProgressWindow(Progress(button: true)));
Check("progress_window_with_edit_is_not_waited", !DialogStructuralIdentity.ProgressWindow(Progress(edit: true)));
Check("progress_window_needs_exactly_one_bar", !DialogStructuralIdentity.ProgressWindow(Progress(bars: 0)) && !DialogStructuralIdentity.ProgressWindow(Progress(bars: 2)));
Check("progress_window_other_title_is_not_waited", !DialogStructuralIdentity.ProgressWindow(Progress(title: "Altium Designer")));
Check("progress_window_vcl_class_is_not_waited", !DialogStructuralIdentity.ProgressWindow(Progress(cls: "TMessageForm")));
Check("progress_window_sign_in_text_is_denied", !DialogStructuralIdentity.ProgressWindow(Progress(label: "Sign in to Altium 365")));
Check("progress_window_denied_title_is_not_waited", !DialogStructuralIdentity.ProgressWindow(Progress(title: "Sign in")));
// Privacy: a synthetic Windows save dialog whose folder list, address bar, file name edit and title
// carry a fake private name. The public identity keeps structure and button captions only.
const string Secret = "Zebrafish-Orchard-7Q";
JsonElement SaveDialog(string title) => JsonSerializer.SerializeToElement(new
{
    className = "#32770", title, controlId = (int?)null, style = 0, extendedStyle = 0, automationStatus = "ok",
    controls = new object[] {
        new { path = "0", className = "DUIViewWndClassName", text = "", controlId = (int?)null },
        new { path = "0/0", className = "ToolbarWindow32", text = @"Address: C:\Users\cad\" + Secret, controlId = (int?)1001 },
        new { path = "1", className = "Edit", text = Secret + ".RUL", controlId = (int?)1148 },
        new { path = "2", className = "Button", text = "&Save", controlId = (int?)1 },
        new { path = "3", className = "Button", text = "Cancel", controlId = (int?)2 } },
    automationElements = new object[] {
        new { path = "0", controlType = "ControlType.TreeItem", className = "", name = Secret, automationId = "", frameworkId = "Win32" },
        new { path = "1", controlType = "ControlType.ListItem", className = "", name = Secret + " (quick access)", automationId = "", frameworkId = "DirectUI" },
        new { path = "2", controlType = "ControlType.Edit", className = "Edit", name = "File name:", automationId = "1148", frameworkId = "Win32" } }
});
var plain = SaveDialog("Export Rules to File");
var identity = JsonSerializer.Serialize(DialogPrivacy.PublicIdentity(plain, "sha256:abc"));
using (var parsed = JsonDocument.Parse(identity))
{
    var root = parsed.RootElement;
    Check("privacy_identity_never_carries_window_text", !identity.Contains(Secret, StringComparison.OrdinalIgnoreCase) && !identity.Contains("Users", StringComparison.Ordinal));
    Check("privacy_identity_keeps_structure", root.GetProperty("dialog_class").GetString() == "#32770" && root.GetProperty("dialog_title").GetString() == "Export Rules to File" &&
        root.GetProperty("structural_identity_sha256").GetString() == DialogStructuralIdentity.FromContent(plain).Sha256 &&
        !root.GetProperty("structural_identity").GetProperty("redacted").GetBoolean() &&
        root.GetProperty("buttons").EnumerateArray().Select(value => value.GetString()).SequenceEqual(new[] { "&Save", "Cancel" }) &&
        root.GetProperty("control_count").GetInt32() == 5 && root.GetProperty("automation_element_count").GetInt32() == 3);
}
var titled = JsonSerializer.Serialize(DialogPrivacy.PublicIdentity(SaveDialog(@"Confirm - C:\Work\" + Secret + @"\board.PcbDoc")));
Check("privacy_title_path_redacted", !titled.Contains(Secret, StringComparison.Ordinal) && titled.Contains("\u0022redacted\u0022:true", StringComparison.Ordinal) || !titled.Contains(Secret, StringComparison.Ordinal) && titled.Contains("\"redacted\":true", StringComparison.Ordinal));
Check("privacy_text_keeps_labels", DialogPrivacy.PublicText("Select Design Rules") == "Select Design Rules" && DialogPrivacy.PublicText("Import/Export") == "Import/Export" &&
    DialogPrivacy.PublicText("Altium Designer (26.12)") == "Altium Designer (26.12)" && DialogPrivacy.PublicText("Export Rules...") == "Export Rules...");
Check("privacy_text_redacts_paths_and_files", DialogPrivacy.PublicText(Secret + ".PrjPcb - Altium") == "<redacted> - Altium" &&
    DialogPrivacy.PublicText(@"\\server\share\" + Secret) == "<redacted>" && DialogPrivacy.PublicText("open /home/" + Secret + " now") == "open <redacted> now" &&
    !DialogPrivacy.PublicText(@"D:\" + Secret + " folder").Contains(Secret, StringComparison.Ordinal));
var menu = JsonSerializer.SerializeToElement(new
{
    className = "TdxBarSubMenuControl", title = "", controls = Array.Empty<object>(),
    automationElements = new object[] { new { path = "0", controlType = "ControlType.MenuItem", className = "TdxBarItemLink", name = "1 " + Secret + ".PrjPcb", automationId = "", frameworkId = "Win32" } }
});
var menuIdentity = JsonSerializer.Serialize(DialogPrivacy.PublicIdentity(menu));
Check("privacy_menu_item_file_redacted", !menuIdentity.Contains(Secret, StringComparison.Ordinal) && menuIdentity.Contains("\"redacted\":true", StringComparison.Ordinal));
// Import Wizard start page: audited structure (stable component names included) with exactly one unique
// XP bit button the driver may name. No Yes/No "Confirm" is declared: the wizard never answers one.
var wizardStart = DialogStructuralIdentity.Require("sha256:88f59a876a6ad32f276d8378149baee20fbc62710cc3fa953e4345a46134c2a5");
Check("import_wizard_start_profile", wizardStart.ClassName == "TImporterManagerForm" && wizardStart.NormalizedTitle == "Import Wizard" &&
    wizardStart.Skeleton.Count(row => row == "[\"TXPBitBtn\",\"\",\"TXPExtPanel\",\"\\u0026Next\"]") == 1 &&
    wizardStart.Skeleton.Contains("[\"stable-name\",\"TXPTabSheet\",\"Sheet_Start\"]"));
// The generic "Confirm" No/Yes structure is audited only under the compare action's content alias
// (RECOVER1F, H88: project.documents.compare answers No); no other alias, so no other action can name it.
var wizardConfirmDeclared = true;
try { _ = DialogStructuralIdentity.Require("sha256:60f9e9ff0dbddd1e414370028fd7d251eb0925c2f2a0473951653186931fc8bb"); }
catch (System.IO.InvalidDataException) { wizardConfirmDeclared = false; }
Check("import_wizard_declares_no_confirm", !wizardConfirmDeclared);
var compareConfirm = DialogStructuralIdentity.Require("sha256:9c89d78d164305fe592fc79ef41139a5c96196bb4de79b4bf6d12b09eb485ea5");
Check("compare_confirm_profile", compareConfirm.ClassName == "TMessageForm" && compareConfirm.NormalizedTitle == "Confirm" &&
    compareConfirm.Sha256 == "sha256:60f9e9ff0dbddd1e414370028fd7d251eb0925c2f2a0473951653186931fc8bb");
// RECOVER1J LOW1: the captured Delphi Confirm content (XP panel with &No/&Yes) derives exactly the audited
// structure and matches; one more button (&Cancel) is another dialog and does not match.
JsonElement CompareConfirm(bool cancel = false)
{
    var controls = new List<object> {
        new { path = "0", className = "TXPExtPanel", text = "" },
        new { path = "0/0", className = "TXPBitBtn", text = "&No" },
        new { path = "0/1", className = "TXPBitBtn", text = "&Yes" } };
    if (cancel) controls.Add(new { path = "0/2", className = "TXPBitBtn", text = "&Cancel" });
    var automation = new object[] {
        new { className = "TXPBitBtn", automationId = "WinXPButtons.TXPBitBtn", frameworkId = "Win32", controlType = "ControlType.Button" },
        new { className = "TXPExtPanel", automationId = "XPPanels.TXPExtPanel", frameworkId = "Win32", controlType = "ControlType.Pane" } };
    return JsonSerializer.SerializeToElement(new { className = "TMessageForm", title = "Confirm", controls, automationElements = automation });
}
Check("compare_confirm_content_derives_audited_structure",
    DialogStructuralIdentity.FromContent(CompareConfirm()).Sha256 == "sha256:60f9e9ff0dbddd1e414370028fd7d251eb0925c2f2a0473951653186931fc8bb");
Check("compare_confirm_content_matches", DialogStructuralIdentity.Matches(compareConfirm, CompareConfirm()));
Check("compare_confirm_extra_cancel_does_not_match", !DialogStructuralIdentity.Matches(compareConfirm, CompareConfirm(cancel: true)));
// WinForms forms (KiCad Import Wizard): the app-domain suffix of every class is dropped, the designer
// control names are stable-name rows, and the structure is used only after two equal captures >= 250 ms apart.
JsonElement KiCad(string suffix = "0.1320344_r3_ad1", bool settled = true, string form = "ImporterWizardForm_KiCad", bool extraButton = false, string title = "KiCad Import Wizard")
{
    string W(string kind) => "WindowsForms10." + kind + ".app." + suffix;
    var controls = new List<object> {
        new { path = "0", className = W("Window.8"), text = "", controlId = (int?)15875992 },
        new { path = "0/0", className = W("Window.8"), text = "", controlId = (int?)11937196 },
        new { path = "0/0/0", className = W("Window.b"), text = "&Cancel", controlId = (int?)9058808 },
        new { path = "0/0/1", className = W("Window.b"), text = "< &Back", controlId = (int?)16723702 },
        new { path = "0/0/2", className = W("Window.b"), text = "&Next >", controlId = (int?)26164764 },
        new { path = "0/0/3", className = W("Window.b"), text = "&Finish", controlId = (int?)40000 } };
    if (settled)
        controls.AddRange(new object[] {
            new { path = "0/1", className = W("Window.8"), text = "", controlId = (int?)7677478 },
            new { path = "0/1/0", className = W("Window.8"), text = "", controlId = (int?)26950198 },
            new { path = "0/1/0/0", className = W("Window.b"), text = "Add", controlId = (int?)9968544 } });
    if (extraButton)
        controls.Add(new { path = "0/0/4", className = W("Window.b"), text = "&Help", controlId = (int?)1234567 });
    var automation = new List<object> {
        new { path = "0", controlType = "ControlType.Pane", className = W("Window.8"), name = "", automationId = "main_TableLayoutPanel", frameworkId = "WinForm" },
        new { path = "1", controlType = "ControlType.Button", className = W("Window.b"), name = "Next >", automationId = "button_Next", frameworkId = "WinForm" },
        new { path = "2", controlType = "ControlType.Tree", className = W("Window.8"), name = "Add KiCad designs", automationId = "treeList_DesignFiles", frameworkId = "WinForm" },
        new { path = "3", controlType = "ControlType.TreeItem", className = "", name = "C:\\Etch\\board.kicad_pcb", automationId = "row_0", frameworkId = "WinForm" },
        new { path = "4", controlType = "ControlType.MenuBar", className = "", name = "System Menu Bar", automationId = form, frameworkId = "WinForm" },
        new { path = "5", controlType = "ControlType.Button", className = "", name = "Remove", automationId = "", frameworkId = "" } };
    if (extraButton)
        automation.Add(new { path = "6", controlType = "ControlType.Button", className = W("Window.b"), name = "Help", automationId = "button_Help", frameworkId = "WinForm" });
    return JsonSerializer.SerializeToElement(new { className = W("Window.8"), title, controls, automationElements = automation });
}
var kicad = DialogStructuralIdentity.FromContent(KiCad());
Check("winforms_class_canonical", DialogStructuralIdentity.CanonicalClass("WindowsForms10.Window.8.app.0.1320344_r3_ad1") == "WindowsForms10.Window.8.app" &&
    DialogStructuralIdentity.CanonicalClass("WindowsForms10.BUTTON.app.0.2bf8098_r9_ad1") == "WindowsForms10.BUTTON.app" && kicad.ClassName == "WindowsForms10.Window.8.app");
Check("winforms_class_only_exact_shape", DialogStructuralIdentity.CanonicalClass("WindowsForms10.Window.8.app.0.1320344") == "WindowsForms10.Window.8.app.0.1320344" &&
    DialogStructuralIdentity.CanonicalClass("XWindowsForms10.Window.8.app.0.1320344_r3_ad1") == "XWindowsForms10.Window.8.app.0.1320344_r3_ad1" &&
    DialogStructuralIdentity.CanonicalClass("TImporterManagerForm") == "TImporterManagerForm" && !DialogStructuralIdentity.IsWinFormsForm("TImporterManagerForm"));
Check("winforms_skeleton_has_no_suffix_or_handle_ids", kicad.Skeleton.All(row => !row.Contains("1320344", StringComparison.Ordinal) && !row.Contains("40000", StringComparison.Ordinal)));
Check("winforms_stable_names", kicad.Skeleton.Contains("[\"winforms-name\",\"ControlType.Button\",\"WindowsForms10.Window.b.app\",\"button_Next\"]") &&
    kicad.Skeleton.Contains("[\"winforms-name\",\"ControlType.MenuBar\",\"\",\"ImporterWizardForm_KiCad\"]") &&
    kicad.Skeleton.Contains("[\"winforms-name\",\"ControlType.Tree\",\"WindowsForms10.Window.8.app\",\"treeList_DesignFiles\"]") &&
    !kicad.Skeleton.Any(row => row.Contains("row_0", StringComparison.Ordinal) || row.Contains("board", StringComparison.Ordinal)));
Check("winforms_suffix_variant_matches", DialogStructuralIdentity.Matches(kicad, KiCad(suffix: "0.2bf8098_r9_ad1")) && DialogStructuralIdentity.Matches(kicad, KiCad(suffix: "0.1320344_r12_ad3")));
Check("winforms_other_controls_do_not_match", !DialogStructuralIdentity.Matches(kicad, KiCad(extraButton: true)) && !DialogStructuralIdentity.Matches(kicad, KiCad(settled: false)));
Check("winforms_other_form_name_does_not_match", !DialogStructuralIdentity.Matches(kicad, KiCad(form: "ImporterWizardForm_Eagle")));
Check("winforms_other_title_does_not_match", !DialogStructuralIdentity.Matches(kicad, KiCad(title: "Eagle Import Wizard")));
Check("winforms_control_class_rule", DialogStructuralIdentity.SameControlClass("WindowsForms10.Window.b.app.0.2bf8098_r9_ad1", "WindowsForms10.Window.b.app") &&
    !DialogStructuralIdentity.SameControlClass("WindowsForms10.Window.b.app.0.2bf8098_r9_ad1", "WindowsForms10.Window.8.app") &&
    DialogStructuralIdentity.SameControlClass("TXPBitBtn", "TXPBitBtn") && !DialogStructuralIdentity.SameControlClass("TXPBitBtnX", "TXPBitBtn") &&
    !DialogStructuralIdentity.SameControlClass("TXPBitBtn", "TXPBitBtn.app"));
Check("winforms_privacy_names_are_not_captions", !((string[])DialogPrivacy.PublicIdentity(KiCad())["buttons"]!).Any(value => value.Contains('_')));
// Settle with a fake clock: captures are returned in order; the clock advances by each sleep.
bool SettleKiCad(Box[] captures, out Box last, out int captured, Box? first = null)
{
    var now = DateTimeOffset.UnixEpoch;
    var index = 0;
    var result = WinFormsSettle.Run<Box>(first ?? captures[index++], () => index < captures.Length ? captures[index++] : null, box => box.Content, () => now, step => now += step, out last);
    captured = index;
    return result;
}
var partial = new Box(KiCad(settled: false));
var full = new Box(KiCad());
Check("winforms_settle_after_two_equal_captures", SettleKiCad([partial, full, full], out var settledLast, out _) && DialogStructuralIdentity.Matches(kicad, settledLast.Content));
{
    // The first capture already has the declared structure, but the next one differs: not matched.
    var flipClock = DateTimeOffset.UnixEpoch;
    var flips = 0;
    var unsettled = WinFormsSettle.Matches<Box>(kicad, full, () => flips++ % 2 == 0 ? partial : full, box => box.Content, () => flipClock, step => flipClock += step, out _);
    Check("winforms_unsettled_not_matched", DialogStructuralIdentity.Matches(kicad, full.Content) && !unsettled);
}
{
    var flip = 0;
    var clock = DateTimeOffset.UnixEpoch;
    var alternating = WinFormsSettle.Matches<Box>(kicad, new Box(KiCad(settled: false)), () => new Box(KiCad(settled: flip++ % 2 == 0)), box => box.Content, () => clock, step => clock += step, out _);
    Check("winforms_alternating_never_settles", !alternating && clock - DateTimeOffset.UnixEpoch >= WinFormsSettle.Timeout);
    var single = WinFormsSettle.Matches<Box>(kicad, full, () => null, box => box.Content, () => clock, step => clock += step, out _);
    Check("winforms_single_capture_not_matched", !single);
    var noGap = 0;
    var fast = WinFormsSettle.Run<Box>(full, () => full, box => box.Content, () => DateTimeOffset.UnixEpoch.AddMilliseconds(noGap++ * 10), _ => { }, out _);
    Check("winforms_captures_closer_than_gap_not_settled", !fast);
}
{
    var calls = 0;
    var rules = new Box(Content("Rules", "", ""));
    Check("non_winforms_settle_is_a_no_op", WinFormsSettle.Run<Box>(rules, () => { calls++; return rules; }, box => box.Content, () => DateTimeOffset.UnixEpoch, _ => calls++, out var same) && calls == 0 && ReferenceEquals(same, rules));
}
// Dialog text matching: linear, bounded, fail closed for deny lists (the Fanout Options regex-timeout crash).
{
    string[] deny = [@"\bdelete\b", @"\bremove\b", @"\bconvert\b", @"\bupdate\s+(?:the\s+)?file\b", @"\boverwrite\b", @"\brecover(?:y|ed|ing)?\b", @"\bsave\s+changes\b"];
    DialogTextMatch.Warm(deny);
    var rows = string.Join("\n", Enumerable.Range(0, 200).Select(i => $"Fanout option {i}: Via placement mode Fanout_Inwards ✓ αβγ {new string('x', 7)}"));
    Check("dialog_text_large_input_is_bounded", rows.Length <= DialogTextMatch.MaxInput);
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var any = false;
    for (var n = 0; n < 40; n++)
        foreach (var pattern in deny)
            any |= DialogTextMatch.Deny(rows, pattern);
    Check("dialog_text_large_dialog_no_deny_word", !any);
    Check("dialog_text_large_dialog_is_fast", clock.Elapsed < TimeSpan.FromSeconds(20));
    Check("dialog_text_deny_word_matches", DialogTextMatch.Deny(rows + "\nDo you want to Delete it?", deny[0]));
    var oversize = new string('a', DialogTextMatch.MaxInput + 1);
    Check("dialog_text_oversize_deny_fails_closed", DialogTextMatch.Deny(oversize, deny[0]));
    Check("dialog_text_oversize_allow_fails_open", !DialogTextMatch.Allow(oversize, "a+"));
    Check("dialog_denied_oversize_title_fails_closed", DialogStructuralIdentity.Denied("TFanoutOptionsForm", oversize));
    Check("dialog_denied_plain_title_passes", !DialogStructuralIdentity.Denied("TFanoutOptionsForm", "Fanout Options"));
    Check("dialog_sign_in_still_denied", DialogStructuralIdentity.SignIn("TForm", "Sign in to Altium 365"));
}
{
    // DIALOG-NAME-RECORD: the invoked control is recorded by its own declared label only.
    var uia = DialogInvokedControl.Uia("OK", "TXPBitBtn", "ControlType.Button", "", "OK", "TXPBitBtn", "UiaInvoke");
    Check("invoked_control_uia_records_label", uia is { Name: "OK", MatchedBy: "uia-name", ControlType: "ControlType.Button", AutomationId: null, Activation: "UiaInvoke" });
    Check("invoked_control_uia_mismatch_is_null", DialogInvokedControl.Uia("Cancel", "TXPBitBtn", "ControlType.Button", "7", "OK", "TXPBitBtn", "UiaInvoke") is null);
    var win32 = DialogInvokedControl.Win32("&Yes", "TButton", 6, "&Yes", "TButton", "ButtonMessage");
    Check("invoked_control_win32_records_label_and_id", win32 is { Name: "&Yes", MatchedBy: "window-text", AutomationId: "6", ControlType: null });
    Check("invoked_control_win32_mismatch_is_null", DialogInvokedControl.Win32("Secret row text", "TButton", 6, "&Yes", "TButton", "ButtonMessage") is null);
    var json = uia!.ToJson().ToJsonString();
    Check("invoked_control_json_snake_case", json.Contains("\"automation_id\":null") && json.Contains("\"matched_by\":\"uia-name\"") && json.Contains("\"control_class\":\"TXPBitBtn\""));
    Check("invoked_control_serializer_snake_case", JsonSerializer.Serialize(uia, new JsonSerializerOptions(JsonSerializerDefaults.Web)).Contains("\"control_type\":\"ControlType.Button\""));
    var one = new { allowed_controls = new[] { new { control_class = "TXPBitBtn", control_text = "OK" } } };
    Check("invoked_control_delegation_single", DialogInvokedControl.FromDelegationEvidence(one) is { Name: "OK", ControlClass: "TXPBitBtn", MatchedBy: "declared-allow-list", Activation: null });
    var two = new { allowed_controls = new[] { new { control_class = "TXPBitBtn", control_text = "OK" }, new { control_class = "TXPBitBtn", control_text = "Cancel" } } };
    Check("invoked_control_delegation_ambiguous_is_null", DialogInvokedControl.FromDelegationEvidence(two) is null);
    Check("invoked_control_delegation_missing_is_null", DialogInvokedControl.FromDelegationEvidence(null) is null && DialogInvokedControl.FromDelegationEvidence(new { other = 1 }) is null);
}
// BATCH-FIX20 F25a: a TMessageForm's message text (label read in process), title and buttons excluded, redacted, <= 512.
{
    (string, string, string, string[])[] confirm =
    [
        ("root", "ControlType.Window", "TMessageForm", ["Confirm", "Confirm", ""]),
        ("root/0", "ControlType.Pane", "TXPExtPanel", ["", ""]),
        ("root/0/0", "ControlType.Button", "TXPBitBtn", ["&No", "No"]),
        ("root/0/1", "ControlType.Button", "TXPBitBtn", ["&Yes", "Yes"]),
        ("root/1", "ControlType.Text", "", ["Save changes to " + @"C:\work\" + Secret + ".SchDoc" + "?", "No"]),
    ];
    var text = DialogPrivacy.MessageText("TMessageForm", "Confirm", confirm);
    Check("message_form_text_is_the_label_without_title_and_buttons", text == "Save changes to <redacted>");
    Check("message_form_text_redacts_paths", text is not null && !text.Contains(Secret, StringComparison.Ordinal));
    Check("message_text_only_for_message_forms", DialogPrivacy.MessageText("TOpenDialog", "Confirm", confirm) is null);
    Check("message_form_without_label_text_is_null", DialogPrivacy.MessageText("TMessageForm", "Confirm", confirm.Take(4).ToArray()) is null);
    var longText = DialogPrivacy.MessageText("TMessageForm", "Information", [("root/1", "ControlType.Text", "", [new string('x', 900)])]);
    Check("message_form_text_is_bounded_to_512", longText is not null && longText.Length == 513 && longText.EndsWith("…", StringComparison.Ordinal));
}
Console.WriteLine(JsonSerializer.Serialize(new { passed = passed.Count, failed = 0, cases = passed }));

sealed record Box(JsonElement Content);
