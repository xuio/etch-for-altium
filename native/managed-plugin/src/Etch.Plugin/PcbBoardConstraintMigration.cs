using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DXP;
using EDP;
using Etch.ProviderData;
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
    internal const string CloseProcess = "WorkspaceManager:CloseObject";
    internal const string ViewKind = "CmPcbDoc";

    /// <summary>Operator-approved registry policy (2026-12-07 [H67]) for Altium's own error after the board's
    /// Constraint Manager document closes ("The given key 'Advanced' was not present in the dictionary.").</summary>
    internal const string AdvancedKeyErrorPolicyId = "altium-constraint-manager-advanced-key-error-close";
    internal const string AdvancedKeyErrorAlias = "sha256:45cf2c943b64c448427e68f22e0cddccfafd5a2ce77bf17c955a2178284464dd";
    /// <summary>Operator-approved registry policy (2026-12-07 [H87]) for the same error in its crash-report form, whose
    /// only button is "Send and Close": etch never presses it; it closes the window with WM_CLOSE (no report is sent).</summary>
    internal const string AdvancedKeyErrorSendVariantPolicyId = "altium-constraint-manager-advanced-key-error-send-variant-close";
    internal const string AdvancedKeyErrorSendVariantAlias = "sha256:5d581130fb5c6782af4123509f41ae7015dc6b5e0a81f90b141747ea403e51e6";

    // Admitted only once etch starts closing the board's Constraint Manager document (and in the rollback after it).
    private static volatile bool _admitAdvancedKeyError;
    private static readonly System.Collections.Concurrent.ConcurrentQueue<object> Absorbed = new();
    private static string _phase = "";

    // The one declared dialog: exact class, title and structure, then the exact registry content fingerprint
    // (class, title, full message text, every control) before etch presses Close. Any other dialog is unknown:
    // closed unpressed, action failed and the folder restored.
    internal static readonly ActionDialogPolicy.Allow[] AdvancedKeyErrorOnly =
        [new(AdvancedKeyErrorAlias, "TShowException", "Error", "TXPSplitButton", "Close", Prepare: new("exact-registry-fingerprint", VerifyAdvancedKeyError)),
         new(AdvancedKeyErrorSendVariantAlias, "TShowException", "Error", "TXPSplitButton", "Send and Close",
             Activation: ActionDialogPolicy.ControlActivation.WindowClose, Prepare: new("exact-registry-fingerprint", VerifyAdvancedKeyErrorSendVariant))];

    /// <summary>Accept the window only inside the approved scope and only when its full content fingerprint equals
    /// the registry policy's recorded fingerprint; anything else throws, so the dialog is closed unpressed.</summary>
    internal static string VerifyAdvancedKeyError(nint window) =>
        VerifyAdmitted(window, AdvancedKeyErrorPolicyId, AdvancedKeyErrorAlias, "Close");

    /// <summary>The crash-report form of the same error: same scope and exact-fingerprint rule; closed with WM_CLOSE,
    /// never through its "Send and Close" button.</summary>
    internal static string VerifyAdvancedKeyErrorSendVariant(nint window) =>
        VerifyAdmitted(window, AdvancedKeyErrorSendVariantPolicyId, AdvancedKeyErrorSendVariantAlias, "WM_CLOSE");

    /// <summary>Shared with pcb.constraints.clearance.apply (approved 2026-12-09): the same box is admitted only
    /// after the Constraint Manager document closes, with the same exact fingerprint check.</summary>
    internal static void ArmAdvancedKeyError(string phase) { _phase = phase; _admitAdvancedKeyError = true; }
    internal static void DisarmAdvancedKeyError() => _admitAdvancedKeyError = false;
    internal static object[] DrainAbsorbed() { var list = new List<object>(); while (Absorbed.TryDequeue(out var item)) list.Add(item); return list.ToArray(); }

    private static string VerifyAdmitted(nint window, string policyId, string alias, string control)
    {
        if (!_admitAdvancedKeyError)
            throw new ApiException(422, "CONSTRAINT_DIALOG_OUT_OF_SCOPE", "Altium's error dialog appeared before the Constraint Manager document closed.", new { phase = _phase });
        var registered = RegistryFingerprint(policyId)
            ?? throw new ApiException(422, "CONSTRAINT_DIALOG_POLICY_MISSING", policyId);
        var observed = ActionDialogPolicy.ContentSha256(window);
        if (!AdvancedKeyErrorMatches(observed, registered, alias))
            throw new ApiException(422, "CONSTRAINT_DIALOG_FINGERPRINT_MISMATCH", "The error dialog's content is not the operator-approved one.", new { observed, registered });
        Absorbed.Enqueue(new { status = "dialog_absorbed", policy_id = policyId, fingerprint_sha256 = observed, phase = _phase, control, observed_utc = DateTimeOffset.UtcNow });
        return "exact:" + observed;
    }

    /// <summary>The recorded content fingerprint of one policy in the installed dialog-policy registry (the file the
    /// dialog monitor loads, next to the host plugin; never the worker's shadow folder or a lane/candidate folder), or
    /// null when the file or the policy is absent.</summary>
    private static string? RegistryFingerprint(string id)
    {
        var file = Etch.ProviderData.DialogRegistryLocator.Resolve(LoadedAssemblies(), File.Exists);
        if (file is null) return null;
        using var document = JsonDocument.Parse(File.ReadAllBytes(file));
        foreach (var policy in document.RootElement.GetProperty("policies").EnumerateArray())
            if (policy.GetProperty("id").GetString() == id) return policy.GetProperty("fingerprint_sha256").GetString();
        return null;
    }

    private static IEnumerable<(string? Name, string? Location)> LoadedAssemblies()
    {
        // A per-instance host build (host pin) is loaded next to the registered build: only the active host counts.
        var hosts = Etch.ProviderData.HostPinCore.ActiveHosts(AppDomain.CurrentDomain.GetAssemblies(), value => value.GetName().Name,
            value => System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(value)?.Name, Etch.ProviderData.HostPinCore.PinnedHostActive);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name == Etch.ProviderData.DialogRegistryLocator.HostAssemblyName && !hosts.Contains(assembly)) continue;
            if (assembly.IsDynamic) continue;
            string? location;
            try { location = assembly.Location; }
            catch (NotSupportedException) { continue; }
            yield return (assembly.GetName().Name, location);
        }
    }

    /// <summary>Exact match only: the observed content hash, the registry policy hash and the recorded alias are one value.</summary>
    internal static bool AdvancedKeyErrorMatches(string observed, string registered) =>
        AdvancedKeyErrorMatches(observed, registered, AdvancedKeyErrorAlias);

    internal static bool AdvancedKeyErrorMatches(string observed, string registered, string alias) =>
        string.Equals(observed, registered, StringComparison.Ordinal) && string.Equals(registered, alias, StringComparison.Ordinal);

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
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new { expected, actual });
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        if (!PcbPaths(project).Contains(Path.GetFullPath(path), StringComparer.OrdinalIgnoreCase))
            throw new ApiException(409, "BOARD_NOT_IN_PROJECT", path, new { project_path = projectPath });
        AutomationModule.LeaseDocumentPaths([projectPath, path]);
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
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
        var priorBoard = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT4
        var backup = Path.Combine(folder, EtchSidecars.Backups, "constraint-board-migration-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(backup);
        foreach (var file in filesBefore.Keys)
            File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false);
        ActionDialogPolicy.Event[] events = [];
        BoardSnapshot after = before;
        string[] advanced = [];
        string advancedRead = "";
        var phase = "start";
        _admitAdvancedKeyError = false;
        while (Absorbed.TryDequeue(out _)) { }
        var trail = new SortedDictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            // One dialog session covers every step through the project save: any dialog (an Altium error included)
            // fails the action and restores the folder.
            using (var policy = ActionDialogPolicy.Start(PcbRuleSystem.MigrateAction, AdvancedKeyErrorOnly, TimeSpan.FromSeconds(300)))
            {
                try
                {
                    phase = "open-constraint-manager";
                    var openParameters = "";
                    NativeProcessPolicy.Dispatch(client, OpenProcess, ref openParameters, IClientHelper.GetCurrentView(client));
                    Pump(1500, policy);
                    if (!string.Equals(CurrentKind(client), ViewKind, StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(422, "CONSTRAINT_MANAGER_VIEW_NOT_OPENED", OpenProcess, new { current_kind = CurrentKind(client) });
                    trail["after_open"] = ProjectModified(project);
                    phase = "save-constraint-manager";
                    var saveParameters = "";
                    NativeProcessPolicy.Dispatch(client, SaveProcess, ref saveParameters, IClientHelper.GetCurrentView(client));
                    Pump(1500, policy);
                    var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
                        ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
                    if (!PcbRuleSystem.UsesConstraintManager(board))
                        throw new ApiException(422, "CONSTRAINT_MANAGER_SAVE_DID_NOT_MIGRATE", SaveProcess);
                    // Save the board, close its Constraint Manager view and the board, then read it back from a fresh open.
                    trail["after_constraint_manager_save"] = ProjectModified(project);
                    phase = "save-board";
                    if (IClientHelper.GetDocumentByPath(client, path) is { } doc && doc.GetModified())
                        {
                            PcbPreSave.Clear(doc);
                            doc.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved();
                        }
                    Pump(500, policy);
                    if (IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true)
                        throw new ApiException(422, "PCBDOC_SAVE_FAILED", path);
                    // Altium marks the project changed while the board moves; save it through its file-backed server
                    // document while the board's Constraint Manager document is still open.
                    phase = "save-project";
                    trail["after_board_save"] = ProjectModified(project);
                    SaveProject(project, projectPath, policy);
                    // Close the Constraint Manager document the way its own File menu does (WorkspaceManager:CloseObject,
                    // ObjectKind=Document on the active Constraint Manager view), then the board.
                    phase = "close-constraint-manager-view";
                    _phase = phase;
                    _admitAdvancedKeyError = true;
                    if (ConstraintViews(client, path).Count != 0 && string.Equals(CurrentKind(client), ViewKind, StringComparison.OrdinalIgnoreCase))
                    {
                        var closeParameters = "ObjectKind=Document";
                        NativeProcessPolicy.Dispatch(client, CloseProcess, ref closeParameters, IClientHelper.GetCurrentView(client));
                        Pump(1500, policy);
                    }
                    phase = "close-board";
                    _phase = phase;
                    CloseBoardWithConstraintViews(client, path);
                    Pump(500, policy);
                    phase = "reopen-board";
                    _phase = phase;
                    after = Snapshot(OpenBoard(client, path));
                    Pump(500, policy);
                    phase = "readback";
                    _phase = phase;
                    (advanced, advancedRead) = AdvancedRuleNames(after.Data);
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
                    // Reopening the board in a Constraint Manager project marks the project changed again; save it once more.
                    phase = "save-project-after-reopen";
                    _phase = phase;
                    trail["after_reopen"] = ProjectModified(project);
                    SaveProject(project, projectPath, policy);
                    phase = "project-check";
                    if (ProjectModified(project))
                        throw new ApiException(422, "PROJECT_CHANGED_AFTER_SAVE", projectPath, new { project_modified = trail });
                }
                finally { events = policy.Snapshot(); }
                phase = "dialog-settle";
                policy.Complete(TimeSpan.FromSeconds(1));
            }
        }
        catch (Exception error)
        {
            // The rollback closes the board (and any Constraint Manager view) again: same single declared dialog.
            _phase = "rollback";
            var restored = (Reloaded: false, Verified: false);   // CLOSEAUDIT6
            try
            {
                using var rollback = ActionDialogPolicy.Start(PcbRuleSystem.MigrateAction, AdvancedKeyErrorOnly, TimeSpan.FromSeconds(120));
                restored = Restore(client, folder, backup, filesBefore, path, project, priorBoard);
                Pump(500, rollback);
                rollback.Complete(TimeSpan.FromSeconds(1));
            }
            finally { _admitAdvancedKeyError = false; }
            var api = error as ApiException;
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(restored.Verified, backup);   // CLOSEAUDIT6D
            throw new ApiException(422, "CONSTRAINT_BOARD_MIGRATION_ROLLED_BACK", "Board migration to the Constraint Manager failed; the project folder was restored from the backup.",
                new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = restored.Verified, reloaded = restored.Reloaded, error = error.Message, code = api?.Code, details = api?.Details, phase, project_modified = trail, dialogs = events.Select(Describe).ToArray(), dialog_absorbed = Absorbed.ToArray(), backup });
        }
        _admitAdvancedKeyError = false;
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
            constraint_data_read = advancedRead,
            project_modified = trail,
            dialogs = events.Select(Describe).ToArray(),
            dialog_absorbed = Absorbed.ToArray(),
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

    internal static PCB.IPCB_Board OpenBoard(IClient client, string path)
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

    /// <summary>Rule names the board's constraint data records (ConstraintDocument .../RuleData Name). The text is
    /// read from its first '&lt;' (Altium prefixes a byte-order mark); when it does not parse as XML the RuleData
    /// Name attributes are read by pattern, and text without any element fails.</summary>
    internal static (string[] Names, string Read) AdvancedRuleNames(string data)
    {
        if (data.Length == 0) return ([], "empty");
        var start = data.IndexOf('<');
        if (start < 0)
            throw new ApiException(422, "CONSTRAINT_DATA_UNREADABLE", "The board's constraint data holds no XML element.", new
            {
                length = data.Length,
                leading_chars = data.Take(8).Select(value => ((int)value).ToString("x4")).ToArray()
            });
        IEnumerable<string?> names;
        var read = "xml";
        try
        {
            names = XDocument.Parse(data[start..]).Descendants().Where(element => element.Name.LocalName == "RuleData")
                .Select(element => (string?)element.Attribute("Name"));
        }
        catch (System.Xml.XmlException error)
        {
            read = "pattern (xml: " + error.Message + ")";
            names = System.Text.RegularExpressions.Regex.Matches(data, "<RuleData\\b[^>]*?\\bName=\"([^\"]*)\"").Select(match => (string?)System.Net.WebUtility.HtmlDecode(match.Groups[1].Value));
        }
        return (names.Where(name => !string.IsNullOrEmpty(name)).Select(name => name!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), read);
    }

    internal static void Pump(int milliseconds, ActionDialogPolicy.Driver policy)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until && policy.Failure is null) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
        if (policy.Failure is not null)
            throw policy.Failure;
    }

    /// <summary>Saves a changed project file through its file-backed server document.</summary>
    internal static void SaveProject(IProject project, string projectPath, ActionDialogPolicy.Driver policy)
    {
        if (IProjectHelper.DM_ServerDocument(project) is not { } document || !document.GetModified())
            return;
        PcbPreSave.Clear(document);
        { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        Pump(500, policy);
        if (document.GetModified())
            throw new ApiException(422, "PROJECT_SAVE_FAILED", projectPath);
    }

    internal static bool ProjectModified(IProject project) => IProjectHelper.DM_ServerDocument(project)?.GetModified() == true;

    internal static string? CurrentKind(IClient client)
    {
        var view = IClientHelper.GetCurrentView(client);
        var owner = view is null ? null : IServerDocumentViewHelper.GetOwnerDocument(view);
        return owner?.GetKind();
    }

    /// <summary>The board's Constraint Manager documents (Altium names them "&lt;board file&gt;.CmPcbDoc").</summary>
    internal static List<IServerDocument> ConstraintViews(IClient client, string path)
    {
        var name = Path.GetFileName(path) + "." + ViewKind;
        var views = new List<IServerDocument>();
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null) continue;
            for (var index = 0; index < module.GetDocumentCount(); index++)
                if (module.GetDocuments(index) is { } document && string.Equals(document.GetKind(), ViewKind, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Path.GetFileName(document.GetFileName() ?? ""), name, StringComparison.OrdinalIgnoreCase))
                    views.Add(document);
        }
        return views;
    }

    /// <summary>Closes the board together with its Constraint Manager document. Closing the Constraint Manager
    /// document on its own (IClient.CloseDocument) made Altium 26.12 raise "The given key 'Advanced' was not present
    /// in the dictionary" in its own error dialog; closing the board closes it without that. Any edit left in the
    /// Constraint Manager document is discarded first so no save prompt appears.</summary>
    internal static void CloseBoardWithConstraintViews(IClient client, string path)
    {
        foreach (var view in ConstraintViews(client, path))
            if (view.GetModified()) view.SetModified(false);
        PcbRuleActions.Close(client, path);
        if (ConstraintViews(client, path).Count != 0)
            throw new ApiException(422, "CONSTRAINT_MANAGER_VIEW_REMAINED_OPEN", path);
    }

    internal static string[] PcbPaths(IProject project) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(document => document is not null && string.Equals(document.DM_DocumentKind(), "PCB", StringComparison.OrdinalIgnoreCase))
            .Select(document => Path.GetFullPath(document!.DM_FullPath())).ToArray();

    internal static Dictionary<string, string> Files(string folder) =>
        Directory.GetFiles(folder).ToDictionary(file => Path.GetFileName(file), PcbRuleSystem.Sha256, StringComparer.OrdinalIgnoreCase);

    /// <summary>Discards Altium's in-memory state of the board and its Constraint Manager view and restores every
    /// file of the project folder byte-exact.</summary>
    internal static (bool Reloaded, bool Verified) Restore(IClient client, string folder, string backup, Dictionary<string, string> before, string path, IProject project, PcbRuleActions.PriorDocumentState? prior = null)
    {
        if (IClientHelper.GetDocumentByPath(client, path) is { } open) open.SetModified(false);
        var viewsClosed = false;
        try { CloseBoardWithConstraintViews(client, path); viewsClosed = true; }
        catch (ApiException) { }   // a view that stays open: plain close below, the board is given back after the restore
        if (!viewsClosed)
            PcbRuleActions.Close(client, path);
        if (IProjectHelper.DM_ServerDocument(project) is { } projectDocument && projectDocument.GetModified())
            projectDocument.SetModified(false);
        foreach (var file in Directory.GetFiles(folder))
            if (!before.ContainsKey(Path.GetFileName(file)))
                File.Delete(file);
        foreach (var file in before.Keys)
            File.Copy(Path.Combine(backup, file), Path.Combine(folder, file), true);
        if (prior is null)
            return (true, false);   // CLOSEAUDIT6: nothing captured = not proven
        var reloaded = prior.ReloadRestored(client);   // CLOSEAUDIT4: give the operator's board back
        prior.Settle(client);
        return (reloaded, prior.RollbackVerified(client, reloaded));   // CLOSEAUDIT6: ROLLBACKVERIFY pattern
    }

    internal static object Describe(ActionDialogPolicy.Event value) => new
    {
        status = value.Status,
        dialog_class = value.DialogClass,
        dialog_title = value.DialogTitle,
        action = value.Action,
        structural_identity_sha256 = value.StructuralIdentitySha256
    };

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
