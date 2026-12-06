using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// pcb.rules.export: writes a board's design rules to a .RUL file through Altium's own rule file writer
/// (the typed IPCB_BoardEx.SaveRulesToFile, the writer behind the Rules Editor's Export Rules). Altium is the only
/// .RUL writer; etch never serializes rule files. Readback: the written file is projected with the same reader
/// pcb.rules.import uses, and its primary rule names must equal the board's native rule names. The PcbDoc is never
/// saved: its bytes must be unchanged afterwards. The written file is a valid pcb.rules.import input.
/// </summary>
internal static class PcbRuleExportActions
{
    internal const string Action = "pcb.rules.export";
    private const string SelectorAlias = "sha256:d3f36c70bb2f0cfbdc1930d271a1ad3db4d7bcac8333a12df8e2ace60eece66c";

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
        if (JsonFields.String(parameters, "expected_sha256") is { Length: > 0 } expected && !string.Equals(expected, input, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new { expected, actual = input });
        var existing = IClientHelper.GetDocumentByPath(client, path);
        if (existing is not null && existing.GetModified()) throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        AutomationModule.LeaseDocumentPaths([path]);
        var opened = existing is null;
        try
        {
            if (opened && IClientHelper.OpenDocument(client, "PCB", path) is null) throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var native = PcbRuleActions.Rules(board).Select(rule => rule.GetState_Name()).Order(StringComparer.Ordinal).ToArray();
            if (native.Length == 0) throw new ApiException(409, "RULE_REQUIRED", "The board has no design rule to export.");
            Directory.CreateDirectory(Path.GetDirectoryName(rulesFile)!);
            var temporary = rulesFile + ".etch-tmp.RUL";
            if (File.Exists(temporary)) File.Delete(temporary);
            // The writer shows Altium's rule selector (Select Design Rules, Export): declared with its audited structure;
            // Export is pressed only when every rule row is checked; any other dialog fails closed.
            var selector = new ActionDialogPolicy.Allow(SelectorAlias, "TSelectDesignRulesForm", "Select Design Rules", "TXPBitBtn", "Export",
                Activation: ActionDialogPolicy.ControlActivation.UiaInvoke, Prepare: new("all-rules-checked", window => PrepareSelector(window, native.Length)));
            ForegroundLease.Acquire();
            bool written;
            ActionDialogPolicy.Event[] events;
            using (var policy = ActionDialogPolicy.Start(Action, [selector], TimeSpan.FromSeconds(120)))
            {
                try { written = ((RT_PCB.IPCB_BoardEx)(object)board).SaveRulesToFile(temporary); policy.Complete(TimeSpan.FromSeconds(2)); }
                finally { events = policy.Snapshot(); }
                if (policy.Failure is not null) { if (File.Exists(temporary)) File.Delete(temporary); throw policy.Failure is ApiException api ? api : new ApiException(422, "RULES_EXPORT_DIALOG_FAILED", policy.Failure.Message); }
            }
            if (!written || !File.Exists(temporary))
                throw new ApiException(422, "RULES_EXPORT_REJECTED", "Altium's rule file writer did not write the file.", new { rules_file = rulesFile, written, dialogs = Dialogs(events) });
            RulFileProjection.Result projection;
            try { projection = RulFileProjection.Read(temporary); }
            catch (ApiException error) { File.Delete(temporary); throw new ApiException(422, "RULES_EXPORT_UNREADABLE", error.Message, new { code = error.Code, details = error.Details }); }
            if (!projection.RuleNames.SequenceEqual(native, StringComparer.Ordinal))
            {
                File.Delete(temporary);
                throw new ApiException(422, "RULES_EXPORT_READBACK_MISMATCH", "The written file's rule names differ from the board's rules.", new
                {
                    missing = native.Except(projection.RuleNames, StringComparer.Ordinal).ToArray(),
                    extra = projection.RuleNames.Except(native, StringComparer.Ordinal).ToArray()
                });
            }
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
                dialogs = Dialogs(events),
                projection = new { primary_records = projection.PrimaryRecords, supplement_records = projection.SupplementRecords, native_silk_region_records = projection.IgnoredKind59Records, selector_rows = projection.Count },
                authority = "Altium's rule file writer (typed IPCB_BoardEx.SaveRulesToFile); readback through the pcb.rules.import file projection against the native rule names; PcbDoc bytes unchanged"
            };
        }
        finally
        {
            if (opened)
            {
                var open = IClientHelper.GetDocumentByPath(client, path);
                if (open is not null) { open.SetModified(false); PcbRuleActions.Close(client, path); }
            }
        }
    }

    /// <summary>The selector lists the board's rules; every row (and All Rules) must already be checked. No checkbox is written.</summary>
    private static string PrepareSelector(nint window, int ruleCount)
    {
        var nodes = DialogAutomationCapture.Descendants(window).Elements;
        static string? Value(AutomationElement element) => element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) ? ((ValuePattern)value).Current.Value : null;
        var rows = nodes.Where(node => node.ClassName == "TdxTreeListTextNode").ToArray();
        // Seen on 26.12 through the typed writer: the selector's tree exposes no rows. Export is then pressed and the
        // written file alone decides (its rule names must equal the board's).
        if (rows.Length == 0) return "SELECTOR_ROWS_NOT_EXPOSED";
        var all = rows.SingleOrDefault(node => node.AutomationId == "TreeNode All Rules") ?? throw new ApiException(409, "RULES_SELECTOR_ALL_RULES_REQUIRED", "", new { nodes = nodes.Take(40).Select(node => new { node.ClassName, node.AutomationId, node.Name, value = Value(node.Native) }).ToArray() });
        var unchecked_ = rows.Where(row => Value(row.Native) != row.Name + " True ").Select(row => row.Name).ToArray();
        if (Value(all.Native) != "All Rules True " || unchecked_.Length != 0 || rows.Length < ruleCount)
            throw new ApiException(409, "RULES_SELECTOR_ROWS_UNEXPECTED", "The export selector must show every rule, all checked.", new { rows = rows.Length, rule_count = ruleCount, unchecked_rows = unchecked_.Take(20).ToArray() });
        return "ALL_RULES_CHECKED";
    }

    private static object[] Dialogs(ActionDialogPolicy.Event[] events) => events.Select(value => (object)new { value.Status, value.DialogClass, value.DialogTitle, value.ControlText, value.Action, value.StructuralIdentitySha256, value.SettleMs }).ToArray();

    private static string Required(JsonElement parameters, string name) => JsonFields.String(parameters, name) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : throw new ApiException(400, "FIELD_REQUIRED", name);
}
