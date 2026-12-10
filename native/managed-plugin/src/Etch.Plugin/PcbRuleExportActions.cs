using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// pcb.rules.export: writes a board's design rules to a .RUL file through Altium's own Rules Editor, exactly as a
/// user would (PCB Rules and Constraints Editor, rules tree context menu "Export Rules...", Select Design Rules with
/// every rule checked, Export, the Windows save dialog with the exact file name, then Cancel on the editor: nothing in
/// the board changes). Every dialog is declared with its audited structural identity and one control; anything else
/// fails closed. Altium is the only .RUL writer; etch never serializes rule files. Readback: the written file is
/// projected with the same reader pcb.rules.import uses, and its primary rule names must equal the board's native rule
/// names. The PcbDoc is never saved: its bytes must be unchanged afterwards. The written file is a valid
/// pcb.rules.import input.
/// </summary>
internal static class PcbRuleExportActions
{
    internal const string Action = "pcb.rules.export";
    private const int NativeSilkToBoardRegionKind = 59;
    private const string SelectorAlias = "sha256:d3f36c70bb2f0cfbdc1930d271a1ad3db4d7bcac8333a12df8e2ace60eece66c";
    // The Windows save dialog of Export Rules (audited live capture on 26.12).
    private const string SaveFileAlias = "sha256:6ed2d9fffc0c711f15552d5854d43a340c3907af313f807d3bb0206537832457";
    private const string SaveFileTitle = "Export Rules to File";

    internal static object Export(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, Action + " params", "path", "expected_sha256", "rules_file", "overwrite");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)) throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var rulesFile = config.RequireAllowedPath(Required(parameters, "rules_file"));
        if (!rulesFile.EndsWith(".RUL", StringComparison.OrdinalIgnoreCase)) throw new ApiException(400, "RULES_FILE_EXTENSION_INVALID", rulesFile);
        var overwrite = JsonFields.Bool(parameters, "overwrite", false);
        if (File.Exists(rulesFile) && !overwrite) throw new ApiException(409, "RULES_FILE_EXISTS", rulesFile);
        var input = PcbRuleActions.Hash(path);
        if (JsonFields.String(parameters, "expected_sha256") is { Length: > 0 } expected && !Etch.ProviderData.FileSha256.Matches(expected, input))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new { expected, actual = input });
        var existing = IClientHelper.GetDocumentByPath(client, path);
        if (existing is not null && existing.GetModified()) throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        AutomationModule.LeaseDocumentPaths([path]);
        PcbRuleSystem.RequireClassicAt(client, path, Action);
        var opened = existing is null;
        Directory.CreateDirectory(Path.GetDirectoryName(rulesFile)!);
        // Altium writes a fresh temporary name (no overwrite prompt); it replaces the target only after the readback.
        var temporary = Path.Combine(Path.GetDirectoryName(rulesFile)!, Path.GetFileNameWithoutExtension(rulesFile) + ".etch-tmp.RUL");
        if (File.Exists(temporary)) File.Delete(temporary);
        var events = Array.Empty<ActionDialogPolicy.Event>();
        try
        {
            ForegroundLease.Acquire();
            var shown = PcbRuleImportActions.ShowForEditor(client, path);
            var nativeRules = PcbRuleActions.Rules(shown.Board);
            var native = nativeRules.Select(rule => rule.GetState_Name()).Order(StringComparer.Ordinal).ToArray();
            // The Rules Editor never lists Altium's SilkToBoardRegionClearance rule, and its export does not write it (seen on
            // 26.12; Altium recreates that rule itself): the selector rows and the name readback cover the other rules.
            var silkRegion = nativeRules.Count(rule => (int)PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == NativeSilkToBoardRegionKind);
            var listed = nativeRules.Where(rule => (int)PCB.IPCB_RuleHelper.GetState_RuleKind(rule) != NativeSilkToBoardRegionKind).Select(rule => rule.GetState_Name()).Order(StringComparer.Ordinal).ToArray();
            var initial = PcbRuleActions.Rules(shown.Board).FirstOrDefault() ?? throw new ApiException(409, "RULE_REQUIRED", "The board has no design rule to export.");
            ActionDialogPolicy.Driver? driver = null;
            var editor = new ActionDialogPolicy.Allow(PcbRuleImportActions.EditorAlias, "TForm_DesignRules", shown.Title, "TXPBitBtn", "Cancel",
                Activation: ActionDialogPolicy.ControlActivation.UiaInvoke,
                Prepare: new("rules-tree-export", window => RunExportFromTree(window, shown.Title, driver!, temporary)),
                Deferred: true);
            ActionDialogPolicy.Allow[] children =
            [
                new(PcbRuleImportActions.MenuAlias, "TdxBarSubMenuControl", "", "TClientDxBarItemLink", "Export Rules...", Activation: ActionDialogPolicy.ControlActivation.MenuItemMouse),
                new(SelectorAlias, "TSelectDesignRulesForm", "Select Design Rules", "TXPBitBtn", "Export",
                    Activation: ActionDialogPolicy.ControlActivation.UiaInvoke, Prepare: new("all-rules-checked", window => PrepareSelector(window, listed.Length))),
                new(SaveFileAlias, "#32770", SaveFileTitle, "Button", "&Save",
                    Prepare: new("exact-rul-file", window => PrepareSaveFile(window, temporary))),
            ];
            PcbRuleImportActions.RunEditor(Action, shown.Board, initial, shown.Title, editor, children, value => driver = value, value => events = value, "RULES_EXPORT_DIALOG_FAILED");
            RequireEpisode(events, shown.Title);
            if (!File.Exists(temporary))
                throw new ApiException(422, "RULES_EXPORT_REJECTED", "Altium's Rules Editor export did not write the file.", new { rules_file = rulesFile, dialogs = Dialogs(events) });
            RulFileProjection.Result projection;
            try { projection = RulFileProjection.Read(temporary); }
            // B19: a rule kind missing from the kind table is named (all of them), not a generic unreadable file.
            catch (ApiException error) when (error.Code == "RULES_FILE_KIND_UNQUALIFIED") { throw new ApiException(422, "RULES_EXPORT_KIND_UNQUALIFIED", error.Message, error.Details); }
            catch (ApiException error) { throw new ApiException(422, "RULES_EXPORT_UNREADABLE", error.Message, new { code = error.Code, details = error.Details }); }
            if (!projection.RuleNames.SequenceEqual(listed, StringComparer.Ordinal) || projection.IgnoredKind59Records is not 0 && projection.IgnoredKind59Records != silkRegion)
                throw new ApiException(422, "RULES_EXPORT_READBACK_MISMATCH", "The written file's rule names differ from the board's rules.", new
                {
                    missing = listed.Except(projection.RuleNames, StringComparer.Ordinal).ToArray(),
                    extra = projection.RuleNames.Except(listed, StringComparer.Ordinal).ToArray(),
                    silk_to_board_region = new { board = silkRegion, file = projection.IgnoredKind59Records }
                });
            if (IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true) throw new ApiException(500, "PCBDOC_MODIFIED_BY_EXPORT", path);
            File.Move(temporary, rulesFile, true);
            var output = PcbRuleActions.Hash(path);
            if (output != input) throw new ApiException(500, "PCBDOC_CHANGED_BY_EXPORT", path, new { before = input, after = output });
            return new
            {
                status = "exported",
                path,
                pcb_sha256 = input,
                rules_file = rulesFile,
                rules_file_sha256 = PcbRuleActions.Hash(rulesFile),
                rule_count = native.Length,
                rule_names = native,
                exported_rule_names = listed,
                not_exported = new { silk_to_board_region_rules = silkRegion - projection.IgnoredKind59Records },
                editor_title = shown.Title,
                dialogs = Dialogs(events),
                projection = new { primary_records = projection.PrimaryRecords, supplement_records = projection.SupplementRecords, native_silk_region_records = projection.IgnoredKind59Records, selector_rows = projection.Count },
                authority = "Altium Rules Editor UI export (declared dialog chain: Export Rules..., Select Design Rules, save dialog, editor Cancel); readback through the pcb.rules.import file projection against the native rule names; PcbDoc bytes unchanged"
            };
        }
        catch (ApiException error) when (error.Code is "ACTION_DIALOG_UNKNOWN" or "ACTION_DIALOG_UNKNOWN_CLOSE_FAILED")
        {
            throw new ApiException(error.HttpStatus, error.Code, error.Message, new { details = error.Details, dialogs = Dialogs(events) });
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is not null && (opened || open.GetModified()))
            {
                // The export never changes the board: discard any editor-side mark and close what the action opened.
                open.SetModified(false);
                if (opened) PcbRuleActions.Close(client, path);
            }
        }
    }

    /// <summary>Editor preparation: post the tree's context menu (All Rules selected); the declared menu item, selector
    /// and save dialog are handled by the same policy. Cancel is pressed only after the save dialog was handled, the
    /// file exists and every child has closed.</summary>
    private static string RunExportFromTree(nint window, string title, ActionDialogPolicy.Driver driver, string temporary)
    {
        PcbRuleImportActions.PostTreeContextMenu(window, title, focusFirstNode: true);
        bool Terminal() => driver.Snapshot().Any(item => item.Status == "handled" && item.DialogTitle == SaveFileTitle && item.DialogClass == "#32770");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
        while (DateTimeOffset.UtcNow < deadline && driver.Failure is null && !Terminal()) Thread.Sleep(25);
        if (driver.Failure is not null) throw new ApiException(422, "RULES_EXPORT_CHILD_FAILED", driver.Failure.Message);
        if (!Terminal()) throw new ApiException(422, "RULES_EXPORT_SAVE_NOT_REACHED", "The save dialog was not handled; Cancel is not pressed.");
        var closed = DateTimeOffset.UtcNow.AddSeconds(30);
        bool Busy() => PcbRuleImportActions.OwnWindowVisible("#32770", SaveFileTitle) || PcbRuleImportActions.OwnWindowVisible("TSelectDesignRulesForm", "Select Design Rules") || !PcbRuleImportActions.EditorEnabled(window) || !File.Exists(temporary);
        while (DateTimeOffset.UtcNow < closed && Busy()) Thread.Sleep(25);
        if (Busy()) throw new ApiException(422, "RULES_EXPORT_CHILD_OPEN", "", new { file_written = File.Exists(temporary) });
        return "RULES_TREE_EXPORT_CHAIN_COMPLETE";
    }

    /// <summary>The selector lists every rule kind and rule of the board. With All Rules focused in the editor (see
    /// RunExportFromTree) every row is checked; nothing is written here: every row must read checked and the rows must
    /// cover the board's rules.</summary>
    private static string PrepareSelector(nint window, int ruleCount)
    {
        static string? Value(AutomationElement element) => element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) ? ((ValuePattern)value).Current.Value : null;
        var rows = DialogAutomationCapture.Descendants(window).Elements.Where(node => node.ClassName == "TdxTreeListTextNode").ToArray();
        var all = rows.SingleOrDefault(node => node.AutomationId == "TreeNode All Rules") ?? throw new ApiException(409, "RULES_SELECTOR_ALL_RULES_REQUIRED", "", new { rows = rows.Length });
        var unchecked_ = rows.Where(row => Value(row.Native) != row.Name + " True ").Select(row => row.Name).ToArray();
        if (Value(all.Native) != "All Rules True " || unchecked_.Length != 0 || rows.Length < ruleCount)
            throw new ApiException(409, "RULES_SELECTOR_ROWS_UNEXPECTED", "The export selector must show every rule, all checked.", new { rows = rows.Length, rule_count = ruleCount, unchecked_rows = unchecked_.Take(20).ToArray() });
        return "ALL_RULES_CHECKED";
    }

    /// <summary>The save dialog gets the exact temporary file name; its file type must be Altium's rule file type.</summary>
    private static string PrepareSaveFile(nint window, string temporary)
    {
        var nodes = DialogAutomationCapture.Descendants(window).Elements;
        var edit = nodes.Single(node => node.ClassName == "Edit" && node.AutomationId == "1001").Native;
        if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out var name)) throw new ApiException(409, "SAVE_FILE_NAME_UNAVAILABLE", "");
        var filter = nodes.SingleOrDefault(node => node.AutomationId == "FileTypeControlHost")?.Native;
        string? type = null;
        if (filter is not null && filter.TryGetCurrentPattern(ValuePattern.Pattern, out var value)) type = ((ValuePattern)value).Current.Value;
        if (type is null && filter is not null && filter.TryGetCurrentPattern(SelectionPattern.Pattern, out var chosen))
            type = string.Join(";", ((SelectionPattern)chosen).Current.GetSelection().Select(item => item.Current.Name));
        if (type != "PCB Rule Files (*.rul)") throw new ApiException(409, "SAVE_FILE_TYPE_UNEXPECTED", type ?? "<unavailable>");
        ((ValuePattern)name).SetValue(temporary);
        var readback = ((ValuePattern)name).Current.Value;
        if (readback != temporary) throw new ApiException(409, "SAVE_FILE_NAME_READBACK_FAILED", readback ?? "<null>");
        return "EXACT_RULES_FILE";
    }

    private static void RequireEpisode(ActionDialogPolicy.Event[] events, string title)
    {
        var handled = events.Where(value => value.Status == "handled").ToArray();
        string[] expected = ["TdxBarSubMenuControl:", "TSelectDesignRulesForm:Select Design Rules", "#32770:" + SaveFileTitle, "TForm_DesignRules:" + title];
        var actual = handled.Select(value => value.DialogClass + ":" + value.DialogTitle).ToArray();
        if (handled.Length != events.Length || !actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new ApiException(422, "RULES_EXPORT_EPISODE_UNEXPECTED", "Exactly the declared dialog chain must have been handled once each.", new { expected, actual = events.Select(value => value.Status + ":" + value.DialogClass + ":" + value.DialogTitle).ToArray() });
    }

    private static object[] Dialogs(ActionDialogPolicy.Event[] events) => events.Select(value => (object)new { value.Status, value.DialogClass, value.DialogTitle, value.ControlText, value.Action, value.StructuralIdentitySha256, value.SettleMs }).ToArray();

    private static string Required(JsonElement parameters, string name) => JsonFields.String(parameters, name) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : throw new ApiException(400, "FIELD_REQUIRED", name);
}
