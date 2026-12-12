using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// pcb.rules.import: imports an Altium-authored .RUL file through Altium's own Rules Editor
/// (Rules and Constraints Editor, rules tree context menu "Import Rules...", Import File,
/// Select Design Rules, Rule Set Already Exists choice, OK), exactly as a user would. The
/// detached RUL engine cannot reproduce the three UI choices, so it is not used. Every dialog
/// is declared up front with its audited structural identity and one control; anything else
/// fails closed. backup → UI import → native save → close → reopen → full native rule census
/// (every primary rule parameter, every clearance matrix root, cell and layer value, rule
/// sets) → per-mode oracle; any failure closes without saving and restores the exact bytes.
/// </summary>
internal static class PcbRuleImportActions
{
    internal const string Action = "pcb.rules.import";
    internal const string EditorAlias = "sha256:22ed1c8b35abaa7e5e52a3cd979f91bbc07e5cd2ca2c14de040f1a94f62528c8";
    internal const string MenuAlias = "sha256:bd8c9268ebcb604f8896977769540570e37e855eca53355a47ab1f3dc9f9abc8";
    private const string ImportFileAlias = "sha256:c00576757ae2c8181188d227ea19fb7a49db4741a0d0e5fb39358bb52993b169";
    private const string ImportFileLateAlias = "sha256:1c31c9d8f806cd63988a6c7e1b1dc757064cfb4756081b17f384a9871d90d735";
    private const string SelectorAlias = "sha256:d89ecea6fed957b2d24345a1f998325a66ce0bf282289c1958d6c47717a7668a";
    private const string ConflictAlias = "sha256:07b8828091a24f5523f12dabf2d273df6408d21f4326ff0c1535e0f8c0b79b9f";
    private const string ConflictTitle = "Rule Set Already Exists";
    // Altium recreates its SilkToBoardRegionClearance rule natively on Replace all (fresh UID).
    private const int NativeSilkToBoardRegionKind = 59;

    private static readonly Dictionary<string, string> Modes = new(StringComparer.Ordinal)
    {
        ["replace-all"] = "Replace all",
        ["add"] = "Add to existing rules",
        ["add-replace"] = "Add and replace matching rules",
    };

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    private delegate bool EnumWindowsProc(nint window, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int capacity);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nuint wparam, nint lparam);
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo { internal uint Size, Flags; internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; internal int Left, Top, Right, Bottom; }
    private const uint WmContextMenu = 0x007b;
    private const uint WmKeyDown = 0x0100, WmKeyUp = 0x0101;
    private const nuint VkHome = 0x24;
    private const uint WmClose = 0x0010;

    internal static object Import(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, Action + " params", "path", "expected_sha256", "rules_file", "expected_rules_file_sha256", "mode", "expected_rule_names", "artifact_path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)) throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var rulesFile = config.RequireAllowedPath(Required(parameters, "rules_file"));
        if (!File.Exists(rulesFile) || !rulesFile.EndsWith(".RUL", StringComparison.OrdinalIgnoreCase)) throw new ApiException(404, "RULES_FILE_NOT_FOUND", rulesFile);
        var mode = JsonFields.String(parameters, "mode") ?? "replace-all";
        if (!Modes.TryGetValue(mode, out var choice)) throw new ApiException(400, "RULES_IMPORT_MODE_INVALID", mode, new { allowed = Modes.Keys });
        var expectedNames = parameters.TryGetProperty("expected_rule_names", out _) ? JsonFields.Strings(parameters, "expected_rule_names").Order(StringComparer.Ordinal).ToArray() : null;
        var input = PcbRuleActions.Hash(path);
        var expected = Required(parameters, "expected_sha256");
        if (!Etch.ProviderData.FileSha256.Matches(expected, input)) throw new ApiException(409, "NATIVE_STATE_STALE", path, new { expected, actual = input });
        var rulesHash = PcbRuleActions.Hash(rulesFile);
        var expectedRules = Required(parameters, "expected_rules_file_sha256");
        if (!Etch.ProviderData.FileSha256.Matches(expectedRules, rulesHash)) throw new ApiException(409, "RULES_FILE_STALE", rulesFile, new { expected = expectedRules, actual = rulesHash });
        // The selector's expected rows come from the input file itself (read-only projection).
        var projection = RulFileProjection.Read(rulesFile);
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var existing = IClientHelper.GetDocumentByPath(client, path);
        if (existing is not null && existing.GetModified()) throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        // Open state before the job: the verify cycle closes the board, the end restores it (operator-open stays open).
        var prior = PcbRuleActions.PriorDocumentState.Capture(client, path);
        AutomationModule.LeaseDocumentPaths([path]);
        PcbRuleSystem.RequireClassicAt(client, path, Action);

        var backup = PcbRuleActions.Backup(path);
        Census? before = null, after = null; string? beforeJson = null;
        var events = Array.Empty<ActionDialogPolicy.Event>();
        string? editorTitle = null; int? displayUnit = null;
        try
        {
            ForegroundLease.Acquire();
            var shown = ShowForEditor(client, path);
            var board = shown.Board;
            editorTitle = shown.Title;
            displayUnit = shown.DisplayUnit;
            var census = ReadCensus(board);
            before = census; beforeJson = JsonSerializer.Serialize(census, JsonOptions.Default);
            var rules = PcbRuleActions.Rules(board);
            var initial = rules.FirstOrDefault() ?? throw new ApiException(409, "RULE_REQUIRED", "The Rules Editor needs at least one existing rule.");

            ActionDialogPolicy.Driver? driver = null;
            var editor = new ActionDialogPolicy.Allow(EditorAlias, "TForm_DesignRules", editorTitle, "TXPBitBtn", "OK",
                Activation: ActionDialogPolicy.ControlActivation.UiaInvoke,
                Prepare: new("rules-tree-import", window => RunImportFromTree(window, editorTitle, driver!)),
                Deferred: true);
            ActionDialogPolicy.Allow[] children =
            [
                new(MenuAlias, "TdxBarSubMenuControl", "", "TClientDxBarItemLink", "Import Rules...", Activation: ActionDialogPolicy.ControlActivation.MenuItemMouse),
                new(ImportFileAlias, "#32770", "Import File", "Button", "&Open",
                    Prepare: new("exact-rul-file", window => PrepareImportFile(window, rulesFile)), Variants: [ImportFileLateAlias]),
                new(SelectorAlias, "TSelectDesignRulesForm", "Select Design Rules", "TXPBitBtn", "Import",
                    Activation: ActionDialogPolicy.ControlActivation.UiaInvoke,
                    Prepare: new("all-file-rules-checked", window => PrepareSelector(window, projection))),
                new(ConflictAlias, "TThemedTaskDialog", ConflictTitle, "TVistaSpeedButton", choice,
                    Activation: ActionDialogPolicy.ControlActivation.ExactControlMouse),
            ];
            RunEditor(Action, board, initial, editorTitle, editor, children, value => driver = value, value => events = value, "RULES_IMPORT_DIALOG_FAILED");
            RequireEpisode(events, editorTitle);

            var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            using (EtchSelfWriteGuard.BeginSelfSave())
            {
                document.SetModified(true);
                PcbPreSave.Clear(document);
                if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave(""))) throw new ApiException(422, "NATIVE_SAVE_FAILED", path);
            }
            EtchSelfWriteGuard.Note(path);
            document.SetModified(false);
            PcbRuleActions.Close(client, path);
            if (IClientHelper.OpenDocument(client, "PCB", path) is null) throw new ApiException(422, "PCBDOC_REOPEN_FAILED", path);
            var reopened = Board(path);
            if (reopened.Internal_GetState_DisplayUnit() != displayUnit) throw new ApiException(422, "PCB_DISPLAY_UNIT_CHANGED", path);
            var cold = ReadCensus(reopened);
            after = cold;
            var oracle = Oracle(mode, cold, census, projection, expectedNames);
            var output = PcbRuleActions.Hash(path);
            prior.Settle(client);
            var result = new
            {
                status = "imported",
                path,
                backup,
                mode,
                ui_choice = choice,
                input_sha256 = input,
                output_sha256 = output,
                rules_file = rulesFile,
                rules_file_sha256 = rulesHash,
                rules_file_projection = new { primary_records = projection.PrimaryRecords, supplement_records = projection.SupplementRecords, native_silk_region_records = projection.IgnoredKind59Records, selector_rows = projection.Count, selector_rows_sha256 = projection.NamesSha256 },
                editor_title = editorTitle,
                oracle,
                dialogs = events.Select(value => new { value.Status, value.DialogClass, value.DialogTitle, value.ControlClass, value.ControlText, value.Action, value.StructuralIdentitySha256, value.SettleMs, value.MonitorSettleMs, value.TransientStructureSha256, value.AckRechecks }).ToArray(),
                rules_before = Summary(census),
                rules_after = Summary(cold),
                census = parameters.TryGetProperty("artifact_path", out _) ? new { before = census, after = cold } : null,
                authority = "Altium Rules Editor UI import (declared dialog chain), native safe-save, close/reopen, typed rule/clearance-matrix census"
            };
            return InspectionArtifacts.Complete(parameters, result);
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            object? restored = null;
            try
            {
                var open = IClientHelper.GetDocumentByPath(client, path);
                if (open is not null) open.SetModified(false);
                PcbRuleActions.Close(client, path);
                File.Copy(backup, path, true);
                if (PcbRuleActions.Hash(path) != input) throw new IOException("restored hash mismatch");
                if (beforeJson is not null)
                {
                    if (IClientHelper.OpenDocument(client, "PCB", path) is null) throw new IOException("restored document did not reopen");
                    var cold = JsonSerializer.Serialize(ReadCensus(Board(path)), JsonOptions.Default);
                    var modified = IClientHelper.GetDocumentByPath(client, path)?.GetModified() ?? false;
                    PcbRuleActions.Close(client, path);
                    reloaded &= prior.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                    prior.Settle(client);
                    rollbackVerified &= prior.RollbackVerified(client, reloaded);
                    if (cold != beforeJson || modified || PcbRuleActions.Hash(path) != input) throw new IOException("restored census differs from the pre-import census");
                    restored = new { bytes_exact = true, cold_census_equal = true };
                }
                else { reloaded &= prior.ReloadRestored(client); prior.Settle(client); rollbackVerified &= prior.RollbackVerified(client, reloaded); restored = new { bytes_exact = true, cold_census_equal = (bool?)null }; }
            }
            catch (Exception rollback)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Rule import and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup });
            }
            var api = error as ApiException;
            throw new ApiException(422, "PCB_RULES_IMPORT_ROLLED_BACK", "Rule import failed; original restored.", new
            {
                rollback_verified = rollbackVerified,
                reloaded,
                error = error.Message,
                code = api?.Code,
                details = api?.Details,
                restored,
                backup,
                dialogs = events.Select(value => new { value.Status, value.DialogClass, value.DialogTitle, value.ControlText, value.Action, value.SettleMs, value.MonitorSettleMs, value.TransientStructureSha256, value.AckRechecks }).ToArray(),
                rules_after = after is null ? null : Summary(after)
            });
        }
    }

    internal sealed record EditorBoard(PCB.IPCB_Board Board, string Title, int DisplayUnit);

    /// <summary>Opens and shows the board in 2D (the Rules Editor needs the board's main view) and derives the
    /// editor's exact title from the document unit (the audited profile admits exactly mil|mm).</summary>
    internal static EditorBoard ShowForEditor(IClient client, string path)
    {
        _ = WorkspaceActions.OpenShownDocument(client, "PCB", path);
        if (!string.Equals(WorkspaceActions.CurrentViewDocumentPath(client), path, StringComparison.OrdinalIgnoreCase)) throw new ApiException(409, "PCB_VIEW_REQUIRED", path);
        var board = Board(path);
        if (!string.Equals(board.GetState_FileName(), path, StringComparison.OrdinalIgnoreCase)) throw new ApiException(409, "PCB_BOARD_MISMATCH", board.GetState_FileName());
        var displayUnit = board.Internal_GetState_DisplayUnit();
        var title = displayUnit == (int)AltiumEnum.Value<PCB.TUnit>("eMetric") ? "PCB Rules and Constraints Editor [mm]"
            : displayUnit == (int)AltiumEnum.Value<PCB.TUnit>("eImperial") ? "PCB Rules and Constraints Editor [mil]"
            : throw new ApiException(409, "PCB_DISPLAY_UNIT_UNSUPPORTED", displayUnit.ToString());
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(409, "PCB_VIEW_REQUIRED", path);
        if (graphical.Is3D())
        {
            var view = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
            foreach (var phase in new[] { 0, 1 }) { view.PrepareTo2D(phase); graphical.SetIs3D(false); System.Windows.Forms.Application.DoEvents(); }
            if (graphical.Is3D())
            {
                // Same animation-free route as the render actions: the registered 2D switch.
                var api = DXP.GlobalVars.ClientApi ?? throw new ApiException(503, "CLIENT_API_UNAVAILABLE", "");
                var previousSpeed = api.GetPrefAnimationSpeed();
                try
                {
                    api.SetPrefAnimationSpeed(0);
                    var switchParameters = "";
                    NativeProcessPolicy.Dispatch(client, "PCB:SwitchTo2D", ref switchParameters, IClientHelper.GetCurrentView(client));
                    for (var attempt = 0; attempt < 400 && graphical.Is3D(); attempt++) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(5); }
                }
                finally { api.SetPrefAnimationSpeed(previousSpeed); }
            }
            if (graphical.Is3D()) throw new ApiException(409, "PCB_2D_VIEW_REQUIRED", path);
        }
        return new(board, title, displayUnit);
    }

    /// <summary>One Rules Editor episode: the editor opens through the public IUIManager (forceDialog), the deferred
    /// editor declaration runs its tree preparation and then its one control; every child is a declared dialog of the
    /// same policy, anything else fails closed. The event snapshot is recorded even when the episode fails.</summary>
    internal static void RunEditor(string action, PCB.IPCB_Board board, PCB.IPCB_Rule initial, string editorTitle, ActionDialogPolicy.Allow editor,
        ActionDialogPolicy.Allow[] children, Action<ActionDialogPolicy.Driver> bind, Action<ActionDialogPolicy.Event[]> record, string failureCode)
    {
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(409, "PCB_VIEW_REQUIRED", board.GetState_FileName());
        using var policy = ActionDialogPolicy.Start(action, [editor, .. children], TimeSpan.FromSeconds(180));
        bind(policy);
        var parent = Task.Run(() =>
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(60); nint window;
            do { window = EditorWindow(editorTitle); if (window == 0) Thread.Sleep(25); } while (window == 0 && DateTimeOffset.UtcNow < deadline);
            if (window == 0)
            {
                // Never leave a modal editor with an unexpected title blocking the main thread:
                // close it without pressing anything and fail.
                foreach (var other in OwnVisibleWindows().Where(value => ClassName(value) == "TForm_DesignRules"))
                    _ = PostMessage(other, WmClose, 0, 0);
                throw new ApiException(422, "RULES_EDITOR_NOT_FOUND", editorTitle);
            }
            policy.HandleDeclared(window, editor).GetAwaiter().GetResult();
        });
        try
        {
            var native = (PCBInterfaces.IPCB_Board2)(object)board;
            var manager = native.GetState_UIManager() ?? throw new ApiException(409, "PCB_UI_MANAGER_REQUIRED", board.GetState_FileName());
            // Public IUIManager with forceDialog: the registered PCB:EditRules command does not open the editor here.
            manager.RunDesignRulesDialog(native, (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical, (RT_PCB.IPCB_Rule)(object)initial, null!, null!, true, "", true);
            var settle = DateTimeOffset.UtcNow.AddSeconds(30);
            while (!parent.IsCompleted && DateTimeOffset.UtcNow < settle) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
            if (!parent.IsCompleted) throw new ApiException(422, "RULES_EDITOR_EPISODE_INCOMPLETE", editorTitle);
            parent.GetAwaiter().GetResult();
            policy.Complete(TimeSpan.FromSeconds(2));
        }
        finally { record(policy.Snapshot()); }
        if (policy.Failure is not null) throw policy.Failure is ApiException api ? api : new ApiException(422, failureCode, policy.Failure.Message);
        if (EditorWindow(editorTitle) != 0) throw new ApiException(422, "RULES_EDITOR_REMAINED_OPEN", editorTitle);
    }

    /// <summary>Selects All Rules, focuses the exact rules tree and posts its keyboard-origin context menu.</summary>
    internal static void PostTreeContextMenu(nint window, string title, bool focusFirstNode = false)
    {
        var form = AutomationElement.FromHandle(window).Current;
        if (form.ClassName != "TForm_DesignRules" || form.Name != title || DialogStructuralIdentity.Denied(form.ClassName, form.Name)) throw new ApiException(409, "RULES_EDITOR_EXACT_REQUIRED", form.Name);
        var nodes = DialogAutomationCapture.Descendants(window).Elements;
        var tree = nodes.Single(node => node.ClassName == "TdxTreeList" && node.AutomationId == "RulesTree").Native;
        var all = nodes.Single(node => node.ClassName == "TdxTreeListTextNode" && node.AutomationId == "TreeNode All Rules").Native;
        if (!all.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection)) throw new ApiException(409, "RULES_TREE_ALL_RULES_REQUIRED", "");
        ((SelectionItemPattern)selection).Select();
        var handle = (nint)tree.Current.NativeWindowHandle;
        GetWindowThreadProcessId(handle, out var process);
        if (handle == 0 || process != Environment.ProcessId || !IsChild(window, handle) || !tree.Current.IsEnabled) throw new ApiException(409, "RULES_TREE_REQUIRED", "");
        tree.SetFocus();
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(GetWindowThreadProcessId(handle, out _), ref info) || info.Focus != handle) throw new ApiException(409, "RULES_TREE_FOCUS_REQUIRED", "");
        if (focusFirstNode)
        {
            // Export pre-checks the rules under the tree's focused node (UIA Select does not move it): Home focuses All Rules,
            // the first node, so the export selector opens with every rule checked.
            _ = PostMessage(handle, WmKeyDown, VkHome, 1);
            _ = PostMessage(handle, WmKeyUp, VkHome, unchecked((nint)0xC0000001));
        }
        if (!PostMessage(handle, WmContextMenu, (nuint)handle, -1)) throw new ApiException(422, "RULES_TREE_CONTEXT_REJECTED", "");
    }

    /// <summary>True while a visible top-level window of this process has the class and title.</summary>
    internal static bool OwnWindowVisible(string className, string title) => OwnVisibleWindows().Any(window => ClassName(window) == className && WindowText(window) == title);
    internal static bool EditorEnabled(nint window) => IsWindowEnabled(window);

    /// <summary>Editor preparation: select All Rules, focus the exact rules tree and post its
    /// keyboard-origin context menu; the declared menu, file, selector and conflict children are
    /// then handled by the same policy. OK is pressed only after the conflict choice was handled
    /// and every child has closed.</summary>
    private static string RunImportFromTree(nint window, string title, ActionDialogPolicy.Driver driver)
    {
        PostTreeContextMenu(window, title);
        bool Terminal() => driver.Snapshot().Any(item => item.Status == "handled" && item.DialogTitle == ConflictTitle);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
        while (DateTimeOffset.UtcNow < deadline && driver.Failure is null && !Terminal()) Thread.Sleep(25);
        if (driver.Failure is not null) throw new ApiException(422, "RULES_IMPORT_CHILD_FAILED", driver.Failure.Message);
        if (!Terminal()) throw new ApiException(422, "RULES_IMPORT_CHOICE_NOT_REACHED", "The conflict choice was not handled; OK is not pressed.");
        var closed = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < closed && (ImportFileVisible() || !IsWindowEnabled(window))) Thread.Sleep(25);
        if (ImportFileVisible() || !IsWindowEnabled(window)) throw new ApiException(422, "RULES_IMPORT_CHILD_OPEN", "");
        return "RULES_TREE_IMPORT_CHAIN_COMPLETE";
    }

    private static string PrepareImportFile(nint window, string rulesFile)
    {
        var nodes = DialogAutomationCapture.Descendants(window).Elements;
        var edit = nodes.Single(node => node.ClassName == "Edit" && node.AutomationId == "1148").Native;
        var filter = nodes.Single(node => node.ClassName == "ComboBox" && node.AutomationId == "1136").Native;
        if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out var name)) throw new ApiException(409, "IMPORT_FILE_NAME_UNAVAILABLE", "");
        string? type = filter.TryGetCurrentPattern(ValuePattern.Pattern, out var value) ? ((ValuePattern)value).Current.Value : null;
        if (type is null && filter.TryGetCurrentPattern(SelectionPattern.Pattern, out var chosen))
            type = string.Join(";", ((SelectionPattern)chosen).Current.GetSelection().Select(item => item.Current.Name));
        if (type != "PCB Rule Files (*.rul)") throw new ApiException(409, "IMPORT_FILE_TYPE_UNEXPECTED", type ?? "<unavailable>");
        ((ValuePattern)name).SetValue(rulesFile);
        var readback = ((ValuePattern)name).Current.Value;
        if (readback != rulesFile) throw new ApiException(409, "IMPORT_FILE_NAME_READBACK_FAILED", readback ?? "<null>");
        return "EXACT_RULES_FILE";
    }

    private static string PrepareSelector(nint window, RulFileProjection.Result projection)
    {
        var nodes = DialogAutomationCapture.Descendants(window).Elements;
        var target = nodes.Single(node => node.ClassName == "TXPImageComboBox" && node.AutomationId == "ComboBox_RuleSets").Native;
        var all = nodes.Single(node => node.ClassName == "TdxTreeListTextNode" && node.AutomationId == "TreeNode All Rules");
        static string? Value(AutomationElement element) => element.TryGetCurrentPattern(ValuePattern.Pattern, out var value) ? ((ValuePattern)value).Current.Value : null;
        if (target.Current.Name != "Default Rule Set" || !all.Native.Current.IsEnabled) throw new ApiException(409, "RULES_SELECTOR_TARGET_UNEXPECTED", target.Current.Name);
        var rows = nodes.Where(node => node.ClassName == "TdxTreeListTextNode").ToArray();
        var names = rows.Select(row => row.Name).Order(StringComparer.Ordinal).ToArray();
        var digest = Sha256(string.Join("\n", names));
        // Every row of the file is shown and checked; no checkbox is written.
        if (Value(all.Native) != "All Rules True " || rows.Length != projection.Count || digest != projection.NamesSha256 || rows.Any(row => Value(row.Native) != row.Name + " True "))
            throw new ApiException(409, "RULES_SELECTOR_ROWS_UNEXPECTED", "The selector must show exactly the file's rules, all checked.", new { expected_rows = projection.Count, actual_rows = rows.Length, expected_sha256 = projection.NamesSha256, actual_sha256 = digest });
        return "ALL_FILE_RULES_CHECKED_DEFAULT_RULE_SET";
    }

    private static void RequireEpisode(ActionDialogPolicy.Event[] events, string title)
    {
        var handled = events.Where(value => value.Status == "handled").ToArray();
        string[] expected = ["TdxBarSubMenuControl:", "#32770:Import File", "TSelectDesignRulesForm:Select Design Rules", "TThemedTaskDialog:" + ConflictTitle, "TForm_DesignRules:" + title];
        var actual = handled.Select(value => value.DialogClass + ":" + value.DialogTitle).ToArray();
        if (handled.Length != events.Length || !actual.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new ApiException(422, "RULES_IMPORT_EPISODE_UNEXPECTED", "Exactly the declared dialog chain must have been handled once each.", new { expected, actual = events.Select(value => value.Status + ":" + value.DialogClass + ":" + value.DialogTitle).ToArray() });
    }

    private static object Oracle(string mode, Census after, Census before, RulFileProjection.Result projection, string[]? expectedNames)
    {
        var file = projection.RuleNames.ToHashSet(StringComparer.Ordinal);
        var afterNames = after.Rules.Select(rule => rule.Name).ToArray();
        var missingFromFile = file.Where(name => !afterNames.Contains(name, StringComparer.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        var notInFile = after.Rules.Where(rule => !file.Contains(rule.Name)).ToArray();
        string Key(Rule rule) => JsonSerializer.Serialize(rule with { Parameters = rule.Parameters.Where(pair => pair[0] != "PRIORITY").ToArray() }, JsonOptions.Default);
        var afterByKey = after.Rules.Select(Key).ToHashSet(StringComparer.Ordinal);
        // Rules the mode must keep unchanged apart from Altium's priority renumbering.
        var keep = mode switch
        {
            "add" => before.Rules,
            "add-replace" => before.Rules.Where(rule => !file.Contains(rule.Name)).ToArray(),
            _ => [],
        };
        var changedKept = keep.Where(rule => !afterByKey.Contains(Key(rule))).Select(rule => rule.Name).ToArray();
        var keptMatrices = mode == "add" ? before.MatrixRoots : mode == "add-replace" ? before.MatrixRoots.Where(root => !file.Contains(root.Name)).ToArray() : [];
        string MatrixKey(MatrixRoot root) => Regex.Replace(JsonSerializer.Serialize(root.State, JsonOptions.Default), "\"PRIORITY\":\"\\d+\",?", "");
        var afterMatrices = after.MatrixRoots.Select(MatrixKey).ToHashSet(StringComparer.Ordinal);
        var changedMatrices = keptMatrices.Where(root => !afterMatrices.Contains(MatrixKey(root))).Select(root => root.Uid).ToArray();
        var failures = new List<string>();
        if (mode != "add" && missingFromFile.Length > 0) failures.Add("file rules missing after import: " + string.Join(", ", missingFromFile));
        if (mode == "replace-all" && (notInFile.Any(rule => rule.Kind != NativeSilkToBoardRegionKind) || notInFile.Length > 1))
            failures.Add("Replace all kept rules that are not in the file: " + string.Join(", ", notInFile.Select(rule => rule.Name)));
        if (mode == "add" && after.Rules.Length < before.Rules.Length) failures.Add("Add to existing lost rules");
        if (changedKept.Length > 0) failures.Add("kept rules changed: " + string.Join(", ", changedKept));
        if (changedMatrices.Length > 0) failures.Add("kept clearance matrices changed: " + string.Join(", ", changedMatrices));
        var actualNames = afterNames.Order(StringComparer.Ordinal).ToArray();
        if (expectedNames is not null && !actualNames.SequenceEqual(expectedNames, StringComparer.Ordinal)) failures.Add("expected_rule_names differ from the imported rule names");
        var result = new
        {
            mode,
            passed = failures.Count == 0,
            failures,
            file_rules = file.Count,
            rules_before = before.Rules.Length,
            rules_after = after.Rules.Length,
            kept_unchanged = keep.Length,
            kept_matrix_roots_unchanged = keptMatrices.Length,
            native_additions = notInFile.Where(rule => mode == "replace-all").Select(rule => new { rule.Name, rule.Kind }).ToArray(),
            expected_rule_names_checked = expectedNames is not null
        };
        if (failures.Count > 0) throw new ApiException(422, "RULES_IMPORT_READBACK_MISMATCH", string.Join("; ", failures), result);
        return result;
    }

    private static object Summary(Census value)
    {
        return new
        {
            count = value.Rules.Length,
            names = value.Rules.Select(rule => rule.Name).Order(StringComparer.Ordinal).ToArray(),
            matrix_roots = value.MatrixRoots.Select(root => root.Uid).ToArray(),
            custom_rule_sets = value.CustomRuleSets,
            census_sha256 = Sha256(JsonSerializer.Serialize(value, JsonOptions.Default))
        };
    }

    internal sealed record Rule(string Uid, int Kind, string Name, string Scope1, string Scope2, bool Enabled, string Comment, string CustomRuleSetId, string[][] Parameters);
    internal sealed record MatrixRoot(string Uid, string Name, object State);
    internal sealed record RuleSet(string Id, string Name, bool Enabled);
    internal sealed record Census(Rule[] Rules, MatrixRoot[] MatrixRoots, RuleSet[] CustomRuleSets);

    /// <summary>Full native rule census: every primary rule with every exported parameter, every
    /// clearance matrix root with every object/layer/cell value, and the custom rule sets.</summary>
    internal static Census ReadCensus(PCB.IPCB_Board board)
    {
        var values = PcbRuleActions.Rules(board);
        var rules = values.Select(rule =>
        {
            var text = ""; rule.Export_ToParameters_1(ref text);
            return new Rule(rule.GetState_UniqueId(), (int)PCB.IPCB_RuleHelper.GetState_RuleKind(rule), rule.GetState_Name(), rule.GetState_Scope1Expression(), rule.GetState_Scope2Expression(),
                rule.GetState_DRCEnabled(), rule.GetState_Comment() ?? "", ((PCBInterfaces.IPCB_Rule2)(object)rule).GetState_CustomRuleSetId() ?? "",
                text.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(token => token.Split('=', 2)).OrderBy(pair => pair[0], StringComparer.Ordinal).ToArray());
        }).OrderBy(rule => rule.Uid, StringComparer.Ordinal).ThenBy(rule => rule.Name, StringComparer.Ordinal).ToArray();
        var matrices = values.Where(rule => PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance"))
            .OrderBy(rule => rule.GetState_UniqueId(), StringComparer.Ordinal).ThenBy(rule => rule.GetState_Name(), StringComparer.Ordinal)
            .Select(rule => new MatrixRoot(rule.GetState_UniqueId(), rule.GetState_Name(), ClearanceMatrixCensus.Snapshot(rule))).ToArray();
        var manager = ((PCBInterfaces.IPCB_Board4)(object)board).GetState_RuleSetManager();
        var count = manager.GetCustomRuleSetCount();
        if (count is < 0 or > 64) throw new ApiException(422, "RULE_SET_CENSUS_BOUND", count.ToString());
        var sets = Enumerable.Range(0, count).Select(index => { var id = manager.GetCustomRuleSetId(index); return new RuleSet(id, manager.GetCustomRuleSetName(index), manager.GetCustomRuleSetEnabledById(id)); }).ToArray();
        return new(rules, matrices, sets);
    }

    private static nint EditorWindow(string title)
    {
        nint found = 0; var count = 0;
        foreach (var window in OwnVisibleWindows())
            if (ClassName(window) == "TForm_DesignRules" && WindowText(window) == title) { found = window; count++; }
        return count == 1 ? found : 0;
    }

    private static bool ImportFileVisible() => OwnVisibleWindows().Any(window => ClassName(window) == "#32770" && WindowText(window) == "Import File");

    private static List<nint> OwnVisibleWindows()
    {
        var result = new List<nint>();
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var process);
            if (process == Environment.ProcessId && IsWindowVisible(window)) result.Add(window);
            return true;
        }, 0);
        return result;
    }

    private static string ClassName(nint window) { var text = new StringBuilder(256); _ = GetClassName(window, text, text.Capacity); return text.ToString(); }
    private static string WindowText(nint window) { var text = new StringBuilder(512); _ = GetWindowText(window, text, text.Capacity); return text.ToString(); }
    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    private static PCB.IPCB_Board Board(string path) => PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
    private static string Required(JsonElement parameters, string name) => JsonFields.String(parameters, name) is { Length: > 0 } value && !string.IsNullOrWhiteSpace(value) ? value : throw new ApiException(400, "FIELD_REQUIRED", name);
}

/// <summary>Typed clearance-matrix census through the public PCB SDK: the root's 15x15 object
/// clearances and layer gaps, every different-net/same-net matrix cell with its own object and
/// layer values, and the default same-net rule.</summary>
internal static class ClearanceMatrixCensus
{
    private static void Release(object value) { if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }

    private static object Constraint(RT_PCB.IPCB_ClearanceConstraint value, bool readLayers)
    {
        var text = "";
        ((PCB.IPCB_Rule)(object)value).Export_ToParameters_1(ref text);
        var fields = new SortedDictionary<string, string>(text.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(token => token.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => pair.Length == 2 ? pair[1] : "", StringComparer.Ordinal), StringComparer.Ordinal);
        var pairs = new List<object>();
        for (var first = 0; first <= 14; first++)
            for (var second = 0; second <= 14; second++)
                pairs.Add(new { first, second, gap = value.GetClearance((RT_PCB.TObjectClearanceId)first, (RT_PCB.TObjectClearanceId)second) });
        var layers = new List<(string Type, long Id, object Rule)>();
        if (readLayers && ((RT_PCB.IPCB_ClearanceGapByLayerConstraint2)value).GetItems() is { } items)
        {
            try
            {
                var count = items.GetCount();
                if (count is < 0 or > 128) throw new ApiException(422, "CLEARANCE_MATRIX_LAYER_BOUND", count.ToString());
                for (var index = 0; index < count; index++)
                {
                    var key = items.GetKey(index);
                    var child = items.GetValue(index) ?? throw new ApiException(422, "CLEARANCE_MATRIX_LAYER_NULL", index.ToString());
                    try { layers.Add((key.LayerType.ToString(), key.Layer.ID, Constraint(child, false))); }
                    finally { if (!ReferenceEquals(child, value)) Release(child); }
                }
            }
            finally { Release(items); }
        }
        return new { parameters = fields, gap = value.GetState_Gap(), mode = value.GetState_Mode().ToString(), is_matrix = value.GetState_IsMatrix(), object_clearances = pairs,
            layers = layers.OrderBy(item => item.Type, StringComparer.Ordinal).ThenBy(item => item.Id).Select(item => new { layer_type = item.Type, layer_id = item.Id, rule = item.Rule }).ToArray() };
    }

    internal static object Snapshot(PCB.IPCB_Rule rule)
    {
        var root = (RT_PCB.IPCB_ClearanceMatrixConstraint)(object)rule;
        object? Infrastructure(RT_PCB.IPCB_ClearanceMatrixInfrastructure? infra, string scope)
        {
            if (infra is null) return null;
            try
            {
                var enumerator = infra.GetMatrixItemsEnumerator() ?? throw new ApiException(422, "CLEARANCE_MATRIX_ENUMERATOR_NULL", scope);
                var items = new List<(string Name, RT_PCB.TMatrixItemType Type)>();
                try
                {
                    var name = enumerator.ItemName(); var type = enumerator.ItemType();
                    if (!string.IsNullOrEmpty(name) && type != AltiumEnum.Value<RT_PCB.TMatrixItemType>("mtNone")) items.Add((name, type));
                    while (enumerator.Next())
                    {
                        if (items.Count >= 32) throw new ApiException(422, "CLEARANCE_MATRIX_ITEM_BOUND", scope);
                        name = enumerator.ItemName(); type = enumerator.ItemType();
                        if (string.IsNullOrEmpty(name) || type == AltiumEnum.Value<RT_PCB.TMatrixItemType>("mtNone")) throw new ApiException(422, "CLEARANCE_MATRIX_ITEM_INVALID", scope);
                        items.Add((name, type));
                    }
                }
                finally { Release(enumerator); }
                items = items.OrderBy(item => (int)item.Type).ThenBy(item => item.Name, StringComparer.Ordinal).ToList();
                var cells = new List<object>();
                foreach (var row in items)
                    foreach (var column in items)
                    {
                        var cell = infra.GetCellRule(row.Name, row.Type, column.Name, column.Type);
                        try { cells.Add(new { row = row.Name, row_type = row.Type.ToString(), column = column.Name, column_type = column.Type.ToString(), rule = cell is null ? null : Constraint(cell, true) }); }
                        finally { if (cell is not null && !ReferenceEquals(cell, root)) Release(cell); }
                    }
                return new { items = items.Select(item => new { name = item.Name, type = item.Type.ToString() }).ToArray(), cells };
            }
            finally { Release(infra); }
        }
        var rootState = Constraint(root, true);
        var different = Infrastructure(root.GetState_ClearanceRulesInfrastructure(), "different-net");
        var same = Infrastructure(root.GetState_SameClearanceRulesInfrastructure(), "same-net");
        var defaultSame = root.GetState_DefaultSameClearanceRule();
        object? defaultState;
        try { defaultState = defaultSame is null ? null : Constraint(defaultSame, false); }
        finally { if (defaultSame is not null && !ReferenceEquals(defaultSame, root)) Release(defaultSame); }
        return new { root = rootState, different_net = different, same_net = same, default_same_net = defaultState };
    }
}
