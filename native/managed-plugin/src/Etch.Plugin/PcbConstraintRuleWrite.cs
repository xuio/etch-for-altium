using System.IO;
using System.Text.Json;
using Altium.ConstraintsManager.Abstractions;
using Altium.ConstraintsManager.Implementation.Rules;
using Altium.ConstraintsManager.Module.DxpIntegration;
using Altium.Data.Dimensional;
using DXP;
using EDP;
namespace Etch.Plugin;

/// <summary>
/// Constraint Manager writes, slice 1: the minimum of one named clearance constraint of a Constraint Manager board.
/// Route (all metadata-public, no reflection): Altium's registered command ConstraintsManager:OpenPcbConstraintsManager
/// opens the board's Constraint Manager document; its server document (ConstraintsServerDocumentBase) exposes the
/// editor view's IConstraintDocument, whose ClearanceData rule gets a new Minimum (LengthValue); ConstraintsManager:Save
/// writes the document into the board. The board, the project and a fresh reopen are then read back through
/// IPCB_ClearanceConstraint.GetState_Gap and IPCB_BoardEx. Classic boards are refused and never converted.
/// </summary>
internal static class PcbConstraintRuleWrite
{
    internal const string PlanAction = "pcb.constraints.clearance.plan";
    internal const string ApplyAction = "pcb.constraints.clearance.apply";

    private sealed record Request(string Path, string ProjectPath, string RuleName, double MinimumMm, long MinimumNm);

    private static Request Read(JsonElement parameters, string action, params string[] extra)
    {
        JsonFields.Only(parameters, action + " params", ["path", "project_path", "rule_name", "minimum_mm", .. extra]);
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "PATH_REQUIRED", action + " requires params.path (a PcbDoc)."));
        var projectPath = config.RequireAllowedPath(JsonFields.String(parameters, "project_path") ?? throw new ApiException(400, "PROJECT_PATH_REQUIRED", action + " requires params.project_path."));
        var name = JsonFields.String(parameters, "rule_name");
        if (string.IsNullOrWhiteSpace(name))
            throw new ApiException(400, "RULE_NAME_REQUIRED", action + " requires params.rule_name (the clearance constraint's name).");
        if (!parameters.TryGetProperty("minimum_mm", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var mm) || !(mm > 0) || mm > 100)
            throw new ApiException(400, "MINIMUM_MM_INVALID", "params.minimum_mm must be a number above 0 and at most 100 (millimetres).");
        return new(path, projectPath, name!, mm, (long)Math.Round(mm * 1_000_000));
    }

    /// <summary>Validates project, board and rule; returns the open board and its clearance rule.</summary>
    private static (IProject Project, PCB.IPCB_Board Board, PCB.IPCB_ClearanceConstraint Rule) Resolve(IClient client, Request request)
    {
        if (!File.Exists(request.Path))
            throw new ApiException(404, "FILE_NOT_FOUND", request.Path);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = request.ProjectPath }, JsonOptions.Default));
        if (!PcbBoardConstraintMigration.PcbPaths(project).Contains(Path.GetFullPath(request.Path), StringComparer.OrdinalIgnoreCase))
            throw new ApiException(409, "BOARD_NOT_IN_PROJECT", request.Path, new { project_path = request.ProjectPath });
        if (PcbRuleSystem.ProjectRuleSystem(project) != PcbRuleSystem.ConstraintManager)
            throw new ApiException(409, "PROJECT_NOT_CONSTRAINT_MANAGER",
                "The project uses classic rules; edit them with pcb.rules.apply. etch never converts a project on its own (project.constraint_manager.migrate needs an explicit confirm).", new { project_path = request.ProjectPath });
        var board = PcbBoardConstraintMigration.OpenBoard(client, request.Path);
        if (!PcbRuleSystem.UsesConstraintManager(board))
            throw new ApiException(409, "BOARD_NOT_CONSTRAINT_MANAGER",
                "The project uses the Constraint Manager but this board still has classic rules (board migration pending: project.constraint_manager.migrate scope=board).", new { path = request.Path });
        return (project, board, FindRule(board, request.RuleName));
    }

    private static PCB.IPCB_ClearanceConstraint FindRule(PCB.IPCB_Board board, string name)
    {
        var rule = PcbRuleActions.Rules(board).FirstOrDefault(value => string.Equals(value.GetState_Name(), name, StringComparison.Ordinal))
            ?? throw new ApiException(404, "CONSTRAINT_RULE_NOT_FOUND", name);
        if (rule is not PCB.IPCB_ClearanceConstraint clearance)
            throw new ApiException(409, "CONSTRAINT_RULE_KIND_MISMATCH", "The named rule is not a clearance rule.", new { rule_name = name });
        return clearance;
    }

    private static long GapNm(PCB.IPCB_ClearanceConstraint rule) => NativeUnits.CoordToNanometers(rule.GetState_Gap());

    /// <summary>Equal when both land on the same Altium coordinate (1 coord = 2.54 nm), one coordinate of slack for the
    /// millimetre-to-mil conversion of the Constraint Manager's LengthValue.</summary>
    private static bool Same(long nanometers, long targetNm) =>
        Math.Abs(NativeUnits.NanometersToCoord(nanometers) - (long)NativeUnits.NanometersToCoord(targetNm)) <= 1;

    internal static object Plan(IClient client, JsonElement parameters)
    {
        var request = Read(parameters, PlanAction);
        var wasOpen = IClientHelper.GetDocumentByPath(client, request.Path) is not null;
        var sha = PcbRuleSystem.Sha256(request.Path);
        var (_, board, rule) = Resolve(client, request);
        var current = GapNm(rule);
        var modified = IClientHelper.GetDocumentByPath(client, request.Path)?.GetModified() == true;
        if (PcbRuleSystem.Sha256(request.Path) != sha)
            throw new ApiException(500, "PCB_CONSTRAINTS_PLAN_MUTATED_FILE", request.Path);
        return new
        {
            status = Same(current, request.MinimumNm) ? "unchanged" : "planned",
            path = request.Path,
            project_path = request.ProjectPath,
            rule_name = request.RuleName,
            rule_system = PcbRuleSystem.Of(board),
            current_minimum_nm = current,
            planned_minimum_nm = request.MinimumNm,
            is_matrix = ((RT_PCB.IPCB_ClearanceConstraint)(object)rule).GetState_IsMatrix(),
            expected_sha256 = "sha256:" + sha,
            board_was_open = wasOpen,
            unsaved_changes = modified,
            apply = ApplyAction + " with the same params and expected_sha256",
            authority = "IPCB_BoardEx.GetState_UseConstraintManager, IPCB_ClearanceConstraint.GetState_Gap; read-only"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        var request = Read(parameters, ApplyAction, "expected_sha256", "probe_route");
        var objectRoute = JsonFields.String(parameters, "probe_route") == "object";
        var expected = JsonFields.String(parameters, "expected_sha256") ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256");
        if (!ServerConfig.IsCandidateOrDaily(request.Path))
            throw new ApiException(403, "CANDIDATE_TARGET_REQUIRED",
                "Constraint Manager writes run only on a candidate target (below the work root's canaries folder or the daily work root, never a release root).", new { path = request.Path });
        if (!File.Exists(request.Path))
            throw new ApiException(404, "FILE_NOT_FOUND", request.Path);
        var actual = PcbRuleSystem.Sha256(request.Path);
        if (!string.Equals(actual, expected.Replace("sha256:", ""), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", request.Path, new { expected, actual });
        AutomationModule.LeaseDocumentPaths([request.ProjectPath, request.Path]);
        if (IClientHelper.GetDocumentByPath(client, request.Path) is { } dirty && dirty.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", request.Path);
        var (project, board, rule) = Resolve(client, request);
        if (IProjectHelper.DM_ServerDocument(project) is { } projectDocument && projectDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", request.ProjectPath);
        var beforeNm = GapNm(rule);
        var beforeData = ((RT_PCB.IPCB_BoardEx)(object)board).GetState_ConstraintManagerData() ?? "";
        if (Same(beforeNm, request.MinimumNm))
            return new { status = "unchanged", changed = false, path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName, minimum_nm = beforeNm, files_changed = Array.Empty<string>(), sha256 = actual };

        var folder = Path.GetDirectoryName(request.ProjectPath)!;
        var filesBefore = PcbBoardConstraintMigration.Files(folder);
        var backup = Path.Combine(folder, EtchSidecars.Backups, "constraint-clearance-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(backup);
        foreach (var file in filesBefore.Keys)
            File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false);
        var phase = "start";
        object? model = null;
        long afterNm = beforeNm;
        string afterData = beforeData;
        PcbBoardConstraintMigration.DisarmAdvancedKeyError();
        PcbBoardConstraintMigration.DrainAbsorbed();
        object[] dialogs = [];
        try
        {
            // One dialog session covers every native step: only Altium's 'Advanced' key error box is declared
            // (registry policy shared with the board migration, H88) and only after the Constraint Manager
            // document closes; any other window fails the action and the folder is restored.
            using var policy = ActionDialogPolicy.Start(ApplyAction, PcbBoardConstraintMigration.AdvancedKeyErrorOnly, TimeSpan.FromSeconds(300));
            _policy = policy;
            if (objectRoute)
            {
                phase = "edit-object";
                var pcbServer = PCB.GlobalVars.PCBServer!;
                pcbServer.PreProcess();
                try { rule.BeginModify(); try { rule.SetState_Gap(NativeUnits.NanometersToCoord(request.MinimumNm)); } finally { rule.EndModify(); } }
                finally { pcbServer.PostProcess(); }
                IClientHelper.GetDocumentByPath(client, request.Path)?.SetModified(true);
                model = new { route = "IPCB_ClearanceConstraint.SetState_Gap", live_gap_nm = GapNm(rule), live_data_changed = (((RT_PCB.IPCB_BoardEx)(object)board).GetState_ConstraintManagerData() ?? "") != beforeData };
            }
            else {
            phase = "open-constraint-manager";
            var openParameters = "";
            NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.OpenProcess, ref openParameters, IClientHelper.GetCurrentView(client));
            Pump(1500);
            var server = PcbBoardConstraintMigration.ConstraintViews(client, request.Path).FirstOrDefault()
                ?? throw new ApiException(422, "CONSTRAINT_MANAGER_VIEW_NOT_OPENED", PcbBoardConstraintMigration.OpenProcess, new { current_kind = PcbBoardConstraintMigration.CurrentKind(client) });
            phase = "edit-constraint";
            var (typed, unwrap) = ManagedConstraintDocument(server);
            if (typed is null || typed.GetEditorView()?.Document is not IConstraintDocument document)
                throw new ApiException(422, "CONSTRAINT_MANAGER_MODEL_UNAVAILABLE", "The Constraint Manager document does not expose its constraint model.", new { type = ((object)server).GetType().FullName, unwrap, has_view = typed?.GetEditorView() is not null });
            var data = document.AllRules.Values.SelectMany(rules => rules).Where(value => string.Equals(value.Name, request.RuleName, StringComparison.Ordinal)).ToArray();
            if (data.Length != 1 || data[0] is not ClearanceData clearance)
                throw new ApiException(422, "CONSTRAINT_MODEL_RULE_NOT_FOUND", "The Constraint Manager model has no single clearance constraint of that name.", new { matches = data.Select(value => value.GetType().Name).ToArray() });
            if (clearance.IsAdvancedMode)
                throw new ApiException(409, "CONSTRAINT_CLEARANCE_MATRIX_UNSUPPORTED", "The clearance constraint uses the per-object-type matrix; slice 1 writes the single minimum only.");
            var before = clearance.Minimum;
            var millimetre = LengthValue.Parse("1mm").Unit;
            // LengthValue is a struct: an unset minimum reads as default(LengthValue); keep the board's unit when one is set.
            var hasBefore = !before.Equals(default(LengthValue));
            var target = new LengthValue(request.MinimumMm, millimetre);
            clearance.Minimum = hasBefore ? target.ConvertTo(before.Unit) : target;
            model = new { before = hasBefore ? before.ToInvariantAsIsString() : null, after = clearance.Minimum.ToInvariantAsIsString(), dirty = clearance.IsDirty };
            server.SetModified(true);
            phase = "save-constraint-manager";
            var saveParameters = "";
            NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.SaveProcess, ref saveParameters, IClientHelper.GetCurrentView(client));
            Pump(1500);
            var live = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, request.Path)
                ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", request.Path);
            if (!Same(GapNm(FindRule(live, request.RuleName)), request.MinimumNm))
                throw new ApiException(422, "CONSTRAINT_SAVE_DID_NOT_UPDATE_RULE", PcbBoardConstraintMigration.SaveProcess, new { gap_nm = GapNm(FindRule(live, request.RuleName)), model });
            }
            phase = "save-board";
            if (IClientHelper.GetDocumentByPath(client, request.Path) is { } doc && doc.GetModified())
                doc.DoSafeFileSave("");
            Pump(500);
            if (IClientHelper.GetDocumentByPath(client, request.Path)?.GetModified() == true)
                throw new ApiException(422, "PCBDOC_SAVE_FAILED", request.Path);
            phase = "save-project";
            SaveProject(project, request.ProjectPath);
            // Same close order as the board migration: the Constraint Manager document through its own File » Close,
            // then the board.
            phase = "close-constraint-manager-view";
            PcbBoardConstraintMigration.ArmAdvancedKeyError(phase);
            if (PcbBoardConstraintMigration.ConstraintViews(client, request.Path).Count != 0
                && string.Equals(PcbBoardConstraintMigration.CurrentKind(client), PcbBoardConstraintMigration.ViewKind, StringComparison.OrdinalIgnoreCase))
            {
                var closeParameters = "ObjectKind=Document";
                NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.CloseProcess, ref closeParameters, IClientHelper.GetCurrentView(client));
                Pump(1500);
            }
            phase = "close-board";
            PcbBoardConstraintMigration.CloseBoardWithConstraintViews(client, request.Path);
            Pump(500);
            phase = "reopen-board";
            var reopened = PcbBoardConstraintMigration.OpenBoard(client, request.Path);
            afterNm = GapNm(FindRule(reopened, request.RuleName));
            afterData = ((RT_PCB.IPCB_BoardEx)(object)reopened).GetState_ConstraintManagerData() ?? "";
            phase = "readback";
            var problems = new List<string>();
            if (!PcbRuleSystem.UsesConstraintManager(reopened)) problems.Add("the board no longer uses the Constraint Manager");
            if (!Same(afterNm, request.MinimumNm)) problems.Add("the clearance after a fresh open differs from the requested minimum");
            if (afterData.Length == 0 || afterData == beforeData) problems.Add("the board's constraint data did not change");
            if (problems.Count != 0)
                throw new ApiException(422, "CONSTRAINT_WRITE_READBACK_MISMATCH", string.Join("; ", problems), new { before_nm = beforeNm, after_nm = afterNm, model });
            if (objectRoute)
            {
                // Probe: does the Constraint Manager keep the object write after it opens (sync from the board) and saves?
                phase = "probe-cm-open";
                var probeOpen = "";
                NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.OpenProcess, ref probeOpen, IClientHelper.GetCurrentView(client));
                Pump(1500);
                var probeViews = PcbBoardConstraintMigration.ConstraintViews(client, request.Path).Count;
                phase = "probe-cm-save";
                var probeSave = "";
                NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.SaveProcess, ref probeSave, IClientHelper.GetCurrentView(client));
                Pump(1500);
                var liveAfterCm = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, request.Path);
                var cmLiveNm = liveAfterCm is null ? -1 : GapNm(FindRule(liveAfterCm, request.RuleName));
                if (IClientHelper.GetDocumentByPath(client, request.Path) is { } cmDoc && cmDoc.GetModified())
                    cmDoc.DoSafeFileSave("");
                SaveProject(project, request.ProjectPath);
                phase = "probe-cm-close";
                PcbBoardConstraintMigration.ArmAdvancedKeyError(phase);
                if (PcbBoardConstraintMigration.ConstraintViews(client, request.Path).Count != 0
                    && string.Equals(PcbBoardConstraintMigration.CurrentKind(client), PcbBoardConstraintMigration.ViewKind, StringComparison.OrdinalIgnoreCase))
                {
                    var probeClose = "ObjectKind=Document";
                    NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.CloseProcess, ref probeClose, IClientHelper.GetCurrentView(client));
                    Pump(1500);
                }
                PcbBoardConstraintMigration.CloseBoardWithConstraintViews(client, request.Path);
                Pump(500);
                phase = "probe-cm-reopen";
                var again = PcbBoardConstraintMigration.OpenBoard(client, request.Path);
                var againNm = GapNm(FindRule(again, request.RuleName));
                var againData = ((RT_PCB.IPCB_BoardEx)(object)again).GetState_ConstraintManagerData() ?? "";
                model = new { route = "IPCB_ClearanceConstraint.SetState_Gap", first_reopen_nm = afterNm, first_data_changed = afterData != beforeData, cm_views = probeViews, cm_live_nm = cmLiveNm, cm_reopen_nm = againNm, cm_data_changed = againData != afterData, still_cm = PcbRuleSystem.UsesConstraintManager(again) };
                if (!Same(againNm, request.MinimumNm))
                    throw new ApiException(422, "PROBE_CM_SYNC_REVERTED", "The Constraint Manager round trip did not keep the object write.", model);
                afterNm = againNm; afterData = againData;
            }
            phase = "save-project-after-reopen";
            SaveProject(project, request.ProjectPath);
            if (PcbBoardConstraintMigration.ProjectModified(project))
                throw new ApiException(422, "PROJECT_CHANGED_AFTER_SAVE", request.ProjectPath);
        }
        catch (Exception error)
        {
            _policy = null;
            PcbBoardConstraintMigration.DisarmAdvancedKeyError();
            PcbBoardConstraintMigration.Restore(client, folder, backup, filesBefore, request.Path, project);
            var api = error as ApiException;
            throw new ApiException(422, "CONSTRAINT_WRITE_ROLLED_BACK", "The Constraint Manager write failed; the project folder was restored from the backup.",
                new { error = error.Message, code = api?.Code, details = api?.Details, phase, model, backup, dialogs = PcbBoardConstraintMigration.DrainAbsorbed() });
        }
        finally
        {
            _policy = null;
            PcbBoardConstraintMigration.DisarmAdvancedKeyError();
        }
        dialogs = PcbBoardConstraintMigration.DrainAbsorbed();
        var filesAfter = PcbBoardConstraintMigration.Files(folder);
        return new
        {
            status = "applied",
            dialogs,
            changed = true,
            path = request.Path,
            project_path = request.ProjectPath,
            rule_name = request.RuleName,
            before_minimum_nm = beforeNm,
            after_minimum_nm = afterNm,
            model,
            constraint_data_length = afterData.Length,
            files_changed = filesAfter.Where(pair => !filesBefore.TryGetValue(pair.Key, out var hash) || hash != pair.Value).Select(pair => pair.Key).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            backup,
            sha256 = PcbRuleSystem.Sha256(request.Path),
            authority = "ConstraintsManager:OpenPcbConstraintsManager + typed IConstraintDocument/ClearanceData.Minimum + ConstraintsManager:Save, native save, fresh-open IPCB_ClearanceConstraint readback"
        };
    }

    [ThreadStatic] private static ActionDialogPolicy.Driver? _policy;

    /// <summary>Lets Altium process its message queue under the apply's dialog session: a dialog the session fails
    /// (anything but the declared box) surfaces here and the apply rolls back.</summary>
    private static void Pump(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until && _policy?.Failure is null) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
        if (_policy?.Failure is { } failure)
            throw failure;
    }

    private static void SaveProject(IProject project, string projectPath)
    {
        if (IProjectHelper.DM_ServerDocument(project) is not { } document || !document.GetModified())
            return;
        document.DoSafeFileSave("");
        Pump(500);
        if (document.GetModified())
            throw new ApiException(422, "PROJECT_SAVE_FAILED", projectPath);
    }

    /// <summary>
    /// The Constraint Manager's server document is a managed object, but the client's module/document lists hand it
    /// out as a COM wrapper (System.__ComObject). The runtime's public ComWrappers.TryGetObject returns the managed
    /// object behind such a wrapper when Altium exposed it through ComWrappers; nothing private is touched.
    /// </summary>
    internal static (ConstraintsServerDocumentBase? Document, string Route) ManagedConstraintDocument(object server)
    {
        if (server is ConstraintsServerDocumentBase direct) return (direct, "direct");
        if (!System.Runtime.InteropServices.Marshal.IsComObject(server)) return (null, "not-com:" + server.GetType().FullName);
        var unknown = System.Runtime.InteropServices.Marshal.GetIUnknownForObject(server);
        try
        {
            if (!System.Runtime.InteropServices.ComWrappers.TryGetObject(unknown, out var managed)) return (null, "comwrappers-miss");
            return managed is ConstraintsServerDocumentBase typed ? (typed, "comwrappers") : (null, "comwrappers-type:" + managed.GetType().FullName);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.Release(unknown);
        }
    }
}
