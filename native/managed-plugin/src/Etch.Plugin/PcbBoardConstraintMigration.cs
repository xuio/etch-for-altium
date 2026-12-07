using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DXP;
using EDP;
namespace Etch.Plugin;

/// <summary>
/// Board scope of project.constraint_manager.migrate: moves one PcbDoc of a Constraint Manager project from classic
/// rules to the Constraint Manager through Altium's own registered Constraint Manager commands (the ones its menu
/// runs): ConstraintsManager:OpenPcbConstraintsManager opens the board's Constraint Manager document, and
/// ConstraintsManager:Save writes it into the board (IPCB_BoardEx.UseConstraintManager becomes true and the board
/// carries constraint data). No dialog is expected: the commands run under an action dialog session in which every
/// dialog is unknown, so any dialog is closed without pressing anything, the action fails and the folder is restored.
/// Candidate targets only, explicit confirm flag, folder backup, fresh-open readback, restore on any mismatch.
/// </summary>
internal static class PcbBoardConstraintMigration
{
    internal const string OpenProcess = "ConstraintsManager:OpenPcbConstraintsManager";
    internal const string SaveProcess = "ConstraintsManager:Save";
    private const string ViewKind = "CmPcbDoc";

    // ActionDialogPolicy needs one declaration. A deferred one is only ever handled by an explicit HandleDeclared
    // call, which this action never makes, so every dialog that appears is unknown: closed unpressed, action failed.
    private static readonly ActionDialogPolicy.Allow[] NoDialogs =
        [new(QueryActions.ParserPromptAlias, "#32770", "X2", "Button", "Cancel", Deferred: true)];

    internal static object Migrate(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, PcbRuleSystem.MigrateAction + " params", "scope", "path", "project_path", "expected_sha256", "confirm_migration");
        if (!parameters.TryGetProperty("confirm_migration", out var confirm) || confirm.ValueKind != JsonValueKind.True)
            throw new ApiException(400, "MIGRATION_CONFIRM_REQUIRED",
                "Migration of a board to the Constraint Manager is one-way in Altium; pass confirm_migration=true to run it.");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", PcbRuleSystem.MigrateAction + " scope=board requires params.path (a PcbDoc)."));
        var projectPath = config.RequireAllowedPath(JsonFields.String(parameters, "project_path")
            ?? throw new ApiException(400, "PROJECT_PATH_REQUIRED", PcbRuleSystem.MigrateAction + " scope=board requires params.project_path."));
        var expected = JsonFields.String(parameters, "expected_sha256") ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256");
        if (!ServerConfig.IsCandidateOrDaily(path))
            throw new ApiException(403, "CANDIDATE_TARGET_REQUIRED",
                "Board migration runs only on a candidate target (below the work root's canaries folder or the daily work root, never a release root).", new { path });
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var actual = PcbRuleSystem.Sha256(path);
        if (!string.Equals(actual, expected.Replace("sha256:", ""), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new { expected, actual });
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        if (!PcbPaths(project).Contains(Path.GetFullPath(path), StringComparer.OrdinalIgnoreCase))
            throw new ApiException(409, "BOARD_NOT_IN_PROJECT", path, new { project_path = projectPath });
        AutomationModule.LeaseDocumentPaths([projectPath, path]);
        if (IClientHelper.GetDocumentByPath(client, path) is { } dirty && dirty.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        if (IProjectHelper.DM_ServerDocument(project) is { } projectDocument && projectDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", projectPath);
        if (PcbRuleSystem.ProjectRuleSystem(project) != PcbRuleSystem.ConstraintManager)
            throw new ApiException(409, "PROJECT_NOT_CONSTRAINT_MANAGER",
                "The project still uses classic rules; migrate the project first (project.constraint_manager.migrate without scope).", new { project_path = projectPath });
        var before = Snapshot(OpenBoard(client, path));
        if (before.RuleSystem == PcbRuleSystem.ConstraintManager)
            return new { status = "already_constraint_manager", migrated = false, path, project_path = projectPath, before = before.Public(), after = before.Public(), files_changed = Array.Empty<string>() };

        var folder = Path.GetDirectoryName(projectPath)!;
        var filesBefore = Files(folder);
        var backup = Path.Combine(folder, EtchSidecars.Backups, "constraint-board-migration-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(backup);
        foreach (var file in filesBefore.Keys)
            File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false);
        ActionDialogPolicy.Event[] events = [];
        BoardSnapshot after;
        string[] advanced;
        try
        {
            using (var policy = ActionDialogPolicy.Start(PcbRuleSystem.MigrateAction, NoDialogs, TimeSpan.FromSeconds(300)))
            {
                try
                {
                    var openParameters = "";
                    NativeProcessPolicy.Dispatch(client, OpenProcess, ref openParameters, IClientHelper.GetCurrentView(client));
                    Pump(1500, policy);
                    if (!string.Equals(CurrentKind(client), ViewKind, StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(422, "CONSTRAINT_MANAGER_VIEW_NOT_OPENED", OpenProcess, new { current_kind = CurrentKind(client) });
                    var saveParameters = "";
                    NativeProcessPolicy.Dispatch(client, SaveProcess, ref saveParameters, IClientHelper.GetCurrentView(client));
                    Pump(1500, policy);
                }
                finally { events = policy.Snapshot(); }
                policy.Complete(TimeSpan.FromSeconds(1));
            }
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
                ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            if (!PcbRuleSystem.UsesConstraintManager(board))
                throw new ApiException(422, "CONSTRAINT_MANAGER_SAVE_DID_NOT_MIGRATE", SaveProcess);
            // Save the board, close its Constraint Manager view and the board, then read it back from a fresh open.
            if (IClientHelper.GetDocumentByPath(client, path) is { } doc && doc.GetModified())
                doc.DoSafeFileSave("");
            if (IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true)
                throw new ApiException(422, "PCBDOC_SAVE_FAILED", path);
            CloseConstraintViews(client, path);
            PcbRuleActions.Close(client, path);
            after = Snapshot(OpenBoard(client, path));
            advanced = AdvancedRuleNames(after.Data);
            var problems = new List<string>();
            if (after.RuleSystem != PcbRuleSystem.ConstraintManager) problems.Add("the board still uses classic rules after a fresh open");
            if (after.Data.Length == 0) problems.Add("the board carries no constraint data");
            if (after.RulesSha256 != before.RulesSha256) problems.Add("the board's rules differ from the classic rules it had");
            var unknown = advanced.Except(after.RuleNames, StringComparer.Ordinal).ToArray();
            if (unknown.Length != 0) problems.Add("the constraint data names rules the board does not have");
            if (problems.Count != 0)
                throw new ApiException(422, "CONSTRAINT_BOARD_MIGRATION_READBACK_MISMATCH", string.Join("; ", problems), new
                {
                    before = before.Public(),
                    after = after.Public(),
                    missing = before.RuleNames.Except(after.RuleNames, StringComparer.Ordinal).ToArray(),
                    extra = after.RuleNames.Except(before.RuleNames, StringComparer.Ordinal).ToArray(),
                    constraint_rules_not_on_board = unknown
                });
            // Altium marks the project changed while the board moves; save it through its file-backed server document.
            if (IProjectHelper.DM_ServerDocument(project) is { } projectDoc && projectDoc.GetModified())
            {
                projectDoc.DoSafeFileSave("");
                if (projectDoc.GetModified())
                    throw new ApiException(422, "PROJECT_SAVE_FAILED", projectPath);
            }
        }
        catch (Exception error)
        {
            Restore(client, folder, backup, filesBefore, path, project);
            var api = error as ApiException;
            throw new ApiException(422, "CONSTRAINT_BOARD_MIGRATION_ROLLED_BACK", "Board migration to the Constraint Manager failed; the project folder was restored from the backup.",
                new { error = error.Message, code = api?.Code, details = api?.Details, dialogs = events.Select(Describe).ToArray(), backup });
        }
        var filesAfter = Files(folder);
        return new
        {
            status = "migrated",
            migrated = true,
            path,
            project_path = projectPath,
            before = before.Public(),
            after = after.Public(),
            // Altium keeps the board's rules and records the rules it shows as advanced constraints in the board's
            // constraint data; both are checked against the classic rules the board had.
            rules_equal_classic_rules = after.RulesSha256 == before.RulesSha256,
            advanced_constraint_rules = advanced,
            dialogs = events.Select(Describe).ToArray(),
            files_changed = filesAfter.Where(pair => !filesBefore.TryGetValue(pair.Key, out var hash) || hash != pair.Value).Select(pair => pair.Key).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            files_removed = filesBefore.Keys.Where(key => !filesAfter.ContainsKey(key)).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            backup,
            sha256 = PcbRuleSystem.Sha256(path),
            one_way = true,
            authority = "Altium's registered Constraint Manager commands " + OpenProcess + " and " + SaveProcess + " (IProcessLauncher.SendMessage, no dialog), native save, fresh-open IPCB_BoardEx/IPCB_Rule readback"
        };
    }

    private sealed record BoardSnapshot(string RuleSystem, int RuleCount, string RulesSha256, string[] RuleNames, string Data)
    {
        internal object Public() => new
        {
            rule_system = RuleSystem,
            rule_count = RuleCount,
            rules_sha256 = RulesSha256,
            constraint_data_length = Data.Length,
            constraint_data_sha256 = Data.Length == 0 ? null : Hash(Data)
        };
    }

    private static PCB.IPCB_Board OpenBoard(IClient client, string path)
    {
        WorkspaceActions.OpenShownDocument(client, "PCB", path);
        WorkspaceActions.RequireCurrentView(client, path);
        return PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
            ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
    }

    /// <summary>The classic rules in pcb.rules.apply's shape (plus the kinds it cannot write), hashed.</summary>
    private static BoardSnapshot Snapshot(PCB.IPCB_Board board)
    {
        var (managed, unmanaged) = PcbRuleActions.Specs(board);
        var data = ((RT_PCB.IPCB_BoardEx)(object)board).GetState_ConstraintManagerData() ?? "";
        var names = PcbRuleActions.Rules(board).Select(rule => rule.GetState_Name()).Order(StringComparer.Ordinal).ToArray();
        return new(PcbRuleSystem.Of(board), managed.Length + unmanaged.Length, Hash(JsonSerializer.Serialize(new { managed, unmanaged }, JsonOptions.Default)), names, data);
    }

    /// <summary>Rule names the board's constraint data records (ConstraintDocument .../RuleData Name).</summary>
    internal static string[] AdvancedRuleNames(string data)
    {
        if (data.Length == 0) return [];
        try
        {
            return XDocument.Parse(data.TrimStart('\uFEFF')).Descendants().Where(element => element.Name.LocalName == "RuleData")
                .Select(element => (string?)element.Attribute("Name")).Where(name => !string.IsNullOrEmpty(name)).Select(name => name!)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        catch (System.Xml.XmlException error)
        {
            throw new ApiException(422, "CONSTRAINT_DATA_UNREADABLE", error.Message);
        }
    }

    private static void Pump(int milliseconds, ActionDialogPolicy.Driver policy)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until && policy.Failure is null) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
        if (policy.Failure is not null)
            throw policy.Failure;
    }

    private static string? CurrentKind(IClient client)
    {
        var view = IClientHelper.GetCurrentView(client);
        var owner = view is null ? null : IServerDocumentViewHelper.GetOwnerDocument(view);
        return owner?.GetKind();
    }

    /// <summary>Altium names the board's Constraint Manager document "&lt;board file&gt;.CmPcbDoc".</summary>
    private static void CloseConstraintViews(IClient client, string path)
    {
        var name = Path.GetFileName(path) + "." + ViewKind;
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null) continue;
            for (var index = module.GetDocumentCount() - 1; index >= 0; index--)
                if (module.GetDocuments(index) is { } document && string.Equals(document.GetKind(), ViewKind, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Path.GetFileName(document.GetFileName() ?? ""), name, StringComparison.OrdinalIgnoreCase))
                {
                    document.SetModified(false);
                    IClientHelper.CloseDocument(client, document);
                }
        }
    }

    private static string[] PcbPaths(IProject project) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(document => document is not null && string.Equals(document.DM_DocumentKind(), "PCB", StringComparison.OrdinalIgnoreCase))
            .Select(document => Path.GetFullPath(document!.DM_FullPath())).ToArray();

    private static Dictionary<string, string> Files(string folder) =>
        Directory.GetFiles(folder).ToDictionary(file => Path.GetFileName(file), PcbRuleSystem.Sha256, StringComparer.OrdinalIgnoreCase);

    /// <summary>Discards Altium's in-memory state of the board and its Constraint Manager view and restores every
    /// file of the project folder byte-exact.</summary>
    private static void Restore(IClient client, string folder, string backup, Dictionary<string, string> before, string path, IProject project)
    {
        try { CloseConstraintViews(client, path); } catch (Exception) { }
        if (IClientHelper.GetDocumentByPath(client, path) is { } open) open.SetModified(false);
        PcbRuleActions.Close(client, path);
        if (IProjectHelper.DM_ServerDocument(project) is { } projectDocument && projectDocument.GetModified())
            projectDocument.SetModified(false);
        foreach (var file in Directory.GetFiles(folder))
            if (!before.ContainsKey(Path.GetFileName(file)))
                File.Delete(file);
        foreach (var file in before.Keys)
            File.Copy(Path.Combine(backup, file), Path.Combine(folder, file), true);
    }

    private static object Describe(ActionDialogPolicy.Event value) => new
    {
        status = value.Status,
        dialog_class = value.DialogClass,
        dialog_title = value.DialogTitle,
        action = value.Action,
        structural_identity_sha256 = value.StructuralIdentitySha256
    };

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
