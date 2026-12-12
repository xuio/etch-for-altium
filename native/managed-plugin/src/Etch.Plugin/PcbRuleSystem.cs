using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;
using EDP;
using Etch.ProviderData;
namespace Etch.Plugin;

/// <summary>
/// Classic design rules versus the Constraint Manager. A PcbDoc reports its own rule system through
/// IPCB_BoardEx.GetState_UseConstraintManager and its project through IProjectProperties.DM_ConstraintManagerFlow.
/// etch never switches a board or project between the two on its own: the classic rule writers refuse a
/// Constraint Manager board, and the one-way migration runs only through project.constraint_manager.migrate
/// (scope project, or scope board for one PcbDoc) with an explicit confirm flag.
/// </summary>
internal static class PcbRuleSystem
{
    internal const string Classic = "classic";
    internal const string ConstraintManager = "constraint_manager";
    internal const string RefusalCode = "PCB_RULE_SYSTEM_CONSTRAINT_MANAGER";
    internal const string InspectAction = "pcb.constraints.inspect";
    internal const string MigrateAction = "project.constraint_manager.migrate";
    internal const string SchematicProbeApplyAction = "pcb.constraints.schematic_probe.apply";
    private const int MaxDataChars = 1_000_000;

    internal static bool UsesConstraintManager(PCB.IPCB_Board board) =>
        ((RT_PCB.IPCB_BoardEx)(object)board).GetState_UseConstraintManager();

    internal static string Of(PCB.IPCB_Board board) => UsesConstraintManager(board) ? ConstraintManager : Classic;

    internal static string? ProjectRuleSystem(IProject? project) =>
        project is RT_Workspace.IProjectProperties properties
            ? (properties.DM_ConstraintManagerFlow() ? ConstraintManager : Classic)
            : null;

    /// <summary>Classic rule writers call this before touching any rule: a Constraint Manager board owns its
    /// rules in the constraint data, so a classic write would either be overwritten or diverge from it.</summary>
    internal static void RequireClassic(PCB.IPCB_Board board, string action, string path)
    {
        if (UsesConstraintManager(board))
            throw Refusal(action, path);
    }

    /// <summary>Pre-check for actions that open the board themselves later (the Rules Editor routes): a
    /// document opened only for the check is closed again before the refusal.</summary>
    internal static void RequireClassicAt(IClient client, string path, string action)
    {
        var opened = IClientHelper.GetDocumentByPath(client, path) is null;
        if (opened && IClientHelper.OpenDocument(client, "PCB", path) is null)
            return;   // the action's own open reports the failure as before
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path);
        if (board is null || !UsesConstraintManager(board))
            return;
        if (opened)
            PcbRuleActions.Close(client, path);
        throw Refusal(action, path);
    }

    internal static ApiException Refusal(string action, string path) => new(409, RefusalCode,
        $"{action} works on classic design rules, but this PcbDoc uses the Constraint Manager; etch does not convert it.",
        new
        {
            action,
            path,
            rule_system = ConstraintManager,
            read_with = InspectAction,
            note = "The board is unchanged. Edit its constraints in Altium's Constraint Manager; etch has no public constraint write route yet."
        });

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, InspectAction + " params", "path", "project_path", "include_data", "open_schematic_manager");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", InspectAction + " requires params.path (a PcbDoc)."));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var includeData = JsonFields.Bool(parameters, "include_data", false);
        var openSchematic = JsonFields.Bool(parameters, "open_schematic_manager", false);
        if (openSchematic && string.IsNullOrWhiteSpace(JsonFields.String(parameters, "project_path")))
            throw new ApiException(400, "SCHEMATIC_MANAGER_NEEDS_PROJECT", InspectAction + " open_schematic_manager requires params.project_path (a Constraint Manager project).");
        AutomationModule.LeaseDocumentPaths([path]);
        var sha = Sha256(path);
        var document = IClientHelper.GetDocumentByPath(client, path);
        var modifiedBefore = document?.GetModified();
        if (document is null && IClientHelper.OpenDocument(client, "PCB", path) is null)
            throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
            ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var raw = (RT_PCB.IPCB_BoardEx)(object)board;
        var data = raw.GetState_ConstraintManagerData() ?? "";
        object? project = null;
        object? schematicManager = null;
        string? projectSystem = null;
        var projectPath = JsonFields.String(parameters, "project_path");
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var loaded = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            projectSystem = ProjectRuleSystem(loaded);
            project = ProjectReadback(loaded);
            if (openSchematic)
                schematicManager = SchematicManagerOpen(client, loaded, projectPath);
        }
        var after = IClientHelper.GetDocumentByPath(client, path);
        if (Sha256(path) != sha)
            throw new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", path);
        return new
        {
            schema = "org.etch.pcb-constraints-inspect",
            version = "1.0.0",
            path,
            sha256 = sha,
            rule_system = Of(board),
            // Altium's project migration switches the project only; each board keeps classic rules until it is migrated
            // on its own (project.constraint_manager.migrate with scope=board).
            board_migration_pending = project is not null && projectSystem == ConstraintManager && !UsesConstraintManager(board),
            board_constraint_data = new
            {
                length = data.Length,
                sha256 = data.Length == 0 ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data))).ToLowerInvariant(),
                data = includeData ? (data.Length > MaxDataChars ? data[..MaxDataChars] : data) : null,
                truncated = includeData && data.Length > MaxDataChars
            },
            classic_rule_count = PcbRuleActions.Rules(board).Count(),
            project,
            schematic_manager = schematicManager,
            document_modified_before = modifiedBefore,
            document_modified_after = after?.GetModified(),
            authority = "IPCB_BoardEx.GetState_UseConstraintManager/GetState_ConstraintManagerData, IProjectProperties.DM_ConstraintManagerFlow and IDocument.DM_GetSchConstraintsManager; read-only"
        };
    }

    internal static object ProjectReadback(IProject project)
    {
        var documents = new List<object>();
        object? manager = null;
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, index);
            if (document is null)
                continue;
            var native = (RT_Workspace.IDocument)(object)document;
            var kind = document.DM_DocumentKind();
            RT_SchConstraintsManager.ISchConstraintsManager? constraints = null;
            string? error = null;
            try { constraints = native.DM_GetSchConstraintsManager(); }
            catch (Exception ex) { error = ex.GetType().Name; }
            documents.Add(new
            {
                path = document.DM_FullPath(),
                kind,
                constraint_manager_data_count = SafeCount(native.DM_ConstraintManagerDatasCount),
                has_constraints_manager = constraints is not null,
                error
            });
            if (manager is null && constraints is not null)
                manager = Manager(constraints, document.DM_FullPath());
        }
        return new
        {
            project_path = project.DM_ProjectFullPath(),
            rule_system = ProjectRuleSystem(project),
            documents,
            constraints = manager
        };
    }

    internal const string SchematicManagerOpenProcess = "ConstraintsManager2:OpenSchConstraintsManager";

    /// <summary>Opt-in for pcb.constraints.inspect: IDocument.DM_GetSchConstraintsManager returns null until the
    /// schematic-side Constraint Manager view (ConstraintsManager2 editor kind CstrSCH, "*.CstrSchDoc") is open. This
    /// opens it with Altium's own registered command on the project's first sheet, reads every logical document's
    /// manager again, closes the views it opened and checks that no file in the project folder changed. No dialog is
    /// admitted: any dialog fails the action and is closed without pressing anything.</summary>
    internal static object SchematicManagerOpen(IClient client, IProject project, string projectPath, string? writeProbe = null, PCB.IPCB_Board? board = null, string? action = null, WriteProbeLedger? ledger = null, string? net = null, Func<object>? step = null, bool stepWrites = false)
    {
        if (ProjectRuleSystem(project) != ConstraintManager)
            throw new ApiException(409, "PROJECT_NOT_CONSTRAINT_MANAGER",
                "open_schematic_manager needs a Constraint Manager project; a classic project has no schematic constraint document.", new { project_path = projectPath });
        var sheet = Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .FirstOrDefault(document => document is not null && string.Equals(document.DM_DocumentKind(), "SCH", StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(422, "SCHDOC_NOT_IN_PROJECT", projectPath);
        var sheetPath = Path.GetFullPath(sheet.DM_FullPath());
        var folder = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var filesBefore = PcbBoardConstraintMigration.Files(folder);
        var viewsBefore = SchematicConstraintViews(client).Select(ViewKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        AutomationModule.LeaseDocumentPaths([sheetPath]);
        var sheetDocument = IClientHelper.GetDocumentByPath(client, sheetPath) ?? IClientHelper.OpenDocument(client, "SCH", sheetPath)
            ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", sheetPath);
        var phase = "open";
        string? kindAfterOpen = null;
        object? readback = null;
        object? probe = null;
        object? write = null;
        var modifiedViews = new List<string>();
        var opened = new List<object>();
        var left = new List<string>();
        try
        {
            // A dialog session needs one exact declaration: the board Constraint Manager's 'Advanced' key error is passed
            // disarmed, so it (like any other dialog) fails the action as out of scope and is closed unpressed.
            PcbBoardConstraintMigration.DisarmAdvancedKeyError();
            using var policy = ActionDialogPolicy.Start(action ?? InspectAction, PcbBoardConstraintMigration.AdvancedKeyErrorOnly, TimeSpan.FromSeconds(120));
            ForegroundLease.ShowDocument(client, sheetDocument);
            var openParameters = "";
            NativeProcessPolicy.Dispatch(client, SchematicManagerOpenProcess, ref openParameters, IClientHelper.GetCurrentView(client));
            PcbBoardConstraintMigration.Pump(1500, policy);
            kindAfterOpen = PcbBoardConstraintMigration.CurrentKind(client);
            var views = SchematicConstraintViews(client).Where(view => !viewsBefore.Contains(ViewKey(view))).ToList();
            foreach (var view in views)
                opened.Add(new { kind = view.GetKind(), file_name = view.GetFileName(), modified = view.GetModified() });
            phase = "probe";
            probe = SchematicManagerProbe(client, project, views, policy);
            if (writeProbe is not null && board is not null)
            {
                phase = "write";
                write = SchematicConstraintWriteProbe(client, project, board, writeProbe, ledger, net);
            }
            else if (step is not null)
            {
                phase = stepWrites ? "write" : "plan";
                write = step();
            }
            phase = "read";
            readback = ProjectReadback(project);
            phase = "close";
            foreach (var view in views)
            {
                if (view.GetModified())
                {
                    // A write probe may leave the view modified; it stays open (closing it could ask to save).
                    if (writeProbe is null && !stepWrites)
                        throw new ApiException(422, "SCHEMATIC_CONSTRAINT_VIEW_MODIFIED", view.GetFileName() ?? "");
                    modifiedViews.Add(ViewKey(view));
                    continue;
                }
                ForegroundLease.CloseDocument(client, view);
                PcbBoardConstraintMigration.Pump(1000, policy);
            }
            left = SchematicConstraintViews(client).Where(view => !viewsBefore.Contains(ViewKey(view))).Select(ViewKey).ToList();
        }
        catch (ApiException ex)
        {
            throw new ApiException(ex.HttpStatus, ex.Code, ex.Message, new { phase, kind_after_open = kindAfterOpen, opened, details = ex.Details }, ex);
        }
        var filesAfter = PcbBoardConstraintMigration.Files(folder);
        var changed = filesBefore.Keys.Union(filesAfter.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(name => !filesBefore.TryGetValue(name, out var a) || !filesAfter.TryGetValue(name, out var b) || a != b)
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        if (changed.Length != 0 && writeProbe is null && !stepWrites)
            throw new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", projectPath, new { files_changed = changed, opened });
        return new
        {
            process = SchematicManagerOpenProcess,
            sheet = sheetPath,
            kind_after_open = kindAfterOpen,
            opened_views = opened,
            views_left_open = left,
            manager_probe = probe,
            write_probe = write,
            views_left_modified = modifiedViews,
            readback,
            files_hashed = filesBefore.Count,
            files_changed = changed,
            authority = "ConstraintsManager2:OpenSchConstraintsManager (registered command) then IDocument.DM_GetSchConstraintsManager; read-only, no dialog admitted"
        };
    }

    internal const int SchematicManagerPollMilliseconds = 10000;
    internal const int SchematicManagerPollStepMilliseconds = 250;

    /// <summary>CSTRSCH2 diagnostic (read-only, only on the open_schematic_manager path): with the CstrSCH view open,
    /// (a) polls IDocument.DM_GetSchConstraintsManager on every logical document for up to 10 s, (b) asks each opened
    /// view (its IServerDocument, its views, and the workspace IDocument for the view's file name) for the manager, and
    /// (c) reports which public interop interfaces each of those objects answers to (QueryInterface by managed cast;
    /// reported as data only, never used to pick a kind: whether ISchConstraintsManager answers is in the lists).</summary>
    internal static object SchematicManagerProbe(IClient client, IProject project, IReadOnlyList<IServerDocument> views, ActionDialogPolicy.Driver policy)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        long? firstNonNullMs = null;
        string? firstNonNullDocument = null;
        var polls = 0;
        while (true)
        {
            polls++;
            for (var index = 0; index < project.DM_LogicalDocumentCount() && firstNonNullMs is null; index++)
            {
                if (IProjectHelper.DM_LogicalDocuments(project, index) is not { } document)
                    continue;
                if (TryManager(() => ((RT_Workspace.IDocument)(object)document).DM_GetSchConstraintsManager()).Manager is not null)
                {
                    firstNonNullMs = watch.ElapsedMilliseconds;
                    firstNonNullDocument = document.DM_FullPath();
                }
            }
            if (firstNonNullMs is not null || watch.ElapsedMilliseconds >= SchematicManagerPollMilliseconds)
                break;
            PcbBoardConstraintMigration.Pump(SchematicManagerPollStepMilliseconds, policy);
        }
        var poll = new { polled_ms = watch.ElapsedMilliseconds, polls, first_non_null_ms = firstNonNullMs, first_non_null_document = firstNonNullDocument };
        RT_Workspace.IWorkspace? workspace = null;
        try { workspace = DXP.GlobalVars.DXPWorkSpace is { } dxp ? (RT_Workspace.IWorkspace)(object)dxp : null; } catch (Exception) { }
        var viewReports = new List<object>();
        foreach (var view in views)
        {
            var fileName = view.GetFileName();
            var subViews = new List<object>();
            var count = SafeCount(view.GetCount) ?? 0;
            for (var index = 0; index < count; index++)
            {
                object? subView = null;
                try { subView = IServerDocumentHelper.GetView(view, index); } catch (Exception) { }
                subViews.Add(new { index, present = subView is not null, interfaces = InterfaceNames(subView) });
            }
            RT_Workspace.IDocument? workspaceDocument = null;
            string? workspaceDocumentError = null;
            if (workspace is not null && !string.IsNullOrEmpty(fileName))
            {
                try { workspaceDocument = workspace.DM_GetDocumentFromPath(fileName); }
                catch (Exception ex) { workspaceDocumentError = ex.GetType().Name; }
            }
            var fromWorkspace = workspaceDocument is not null ? TryManager(workspaceDocument.DM_GetSchConstraintsManager) : (null, null);
            viewReports.Add(new
            {
                kind = view.GetKind(),
                file_name = fileName,
                server_document_interfaces = InterfaceNames(view),
                views = subViews,
                workspace_document = new
                {
                    present = workspaceDocument is not null,
                    error = workspaceDocumentError,
                    kind = workspaceDocument is not null ? SafeString(workspaceDocument.DM_DocumentKind) : null,
                    has_constraints_manager = fromWorkspace.Manager is not null,
                    manager_error = fromWorkspace.Error,
                    interfaces = InterfaceNames(workspaceDocument)
                }
            });
        }
        return new
        {
            poll,
            views = viewReports,
            flattened = FlattenedManager(client, project),
            interface_candidates = ProbeInterfaces.Value.Length,
            authority = "IDocument.DM_GetSchConstraintsManager polled; IServerDocument/IServerDocumentHelper.GetView/IWorkspace.DM_GetDocumentFromPath; managed casts to public interop interfaces (QueryInterface), read-only"
        };
    }

    /// <summary>CSTRSCH4 (read-only): the host's schematic constraint exporter takes ISchConstraintsManager from the
    /// project's FLATTENED document (IProject.DM_DocumentFlattened), which exists only after a compile; the logical
    /// documents never carry it. Compiles the project (leased, as bom.inspect does), then reads the flattened document's
    /// manager and its constraint sets. Nothing is written; the caller hashes the project folder before and after.</summary>
    internal static object FlattenedManager(IClient client, IProject project)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        bool? compiled = null;
        string? compileError = null;
        try { compiled = WorkspaceActions.CompileLeased(project, client); }
        catch (ApiException ex) { compileError = ex.Code; }
        catch (Exception ex) { compileError = ex.GetType().Name; }
        var compileMs = watch.ElapsedMilliseconds;
        IDocument? flattened = null;
        string? flattenedError = null;
        try { flattened = IProjectHelper.DM_DocumentFlattened(project); }
        catch (Exception ex) { flattenedError = ex.GetType().Name; }
        RT_Workspace.IDocument? native = flattened is not null ? (RT_Workspace.IDocument)(object)flattened : null;
        var read = native is not null ? TryManager(() => native.DM_GetSchConstraintsManager()) : (null, null);
        var manager = read.Manager;
        object? constraints = null;
        string? constraintsError = null;
        if (manager is not null)
        {
            try { constraints = Manager(manager, "flattened"); }
            catch (Exception ex) { constraintsError = ex.GetType().Name; }
        }
        return new
        {
            compiled,
            compile_error = compileError,
            compile_ms = compileMs,
            violation_count = SafeCount(project.DM_ViolationCount),
            flattened_present = flattened is not null,
            flattened_error = flattenedError,
            kind = flattened is not null ? SafeString(flattened.DM_DocumentKind) : null,
            constraint_manager_data_count = native is not null ? SafeCount(native.DM_ConstraintManagerDatasCount) : null,
            has_constraints_manager = manager is not null,
            manager_error = read.Error,
            manager_interfaces = InterfaceNames(manager),
            constraints,
            constraints_error = constraintsError,
            authority = "WorkspaceActions.CompileLeased then IProject.DM_DocumentFlattened().DM_GetSchConstraintsManager(); read-only"
        };
    }

    private static (RT_SchConstraintsManager.ISchConstraintsManager? Manager, string? Error) TryManager(Func<RT_SchConstraintsManager.ISchConstraintsManager?> read)
    {
        try { return (read(), null); }
        catch (Exception ex) { return (null, ex.GetType().Name); }
    }

    private static string? SafeString(Func<string> read)
    {
        try { return read(); } catch (Exception) { return null; }
    }

    /// <summary>Public interop interfaces probed by managed cast: everything in RT_SchConstraintsManager and
    /// RT_Workspace (Altium.Edp.Interfaces) plus the SDK's server-document/view interfaces.</summary>
    private static readonly Lazy<Type[]> ProbeInterfaces = new(() =>
        typeof(RT_Workspace.IDocument).Assembly.GetExportedTypes()
            .Where(type => type.IsInterface && (type.Namespace == "RT_SchConstraintsManager" || type.Namespace == "RT_Workspace"))
            .Concat(new[] { typeof(IServerDocument) })
            .Concat(typeof(IServerDocument).Assembly.GetExportedTypes().Where(type => type.IsInterface && type.Name.StartsWith("IServerDocument", StringComparison.Ordinal)))
            .Distinct().OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray());

    internal static string[] InterfaceNames(object? target)
    {
        if (target is null)
            return [];
        var names = new List<string>();
        foreach (var type in ProbeInterfaces.Value)
        {
            try { if (type.IsInstanceOfType(target)) names.Add(type.FullName ?? type.Name); }
            catch (Exception) { }
        }
        return names.ToArray();
    }

    private static string ViewKey(IServerDocument view) => (view.GetKind() ?? "") + "|" + (view.GetFileName() ?? "");

    /// <summary>Open schematic-side Constraint Manager documents (ConstraintsManager2 kind CstrSCH, "*.CstrSchDoc").</summary>
    private static List<IServerDocument> SchematicConstraintViews(IClient client)
    {
        var views = new List<IServerDocument>();
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null) continue;
            for (var index = 0; index < module.GetDocumentCount(); index++)
                if (module.GetDocuments(index) is { } document && ((document.GetKind() ?? "").StartsWith("Cstr", StringComparison.OrdinalIgnoreCase)
                    || (document.GetFileName() ?? "").EndsWith(".CstrSchDoc", StringComparison.OrdinalIgnoreCase)))
                    views.Add(document);
        }
        return views;
    }

    private static int? SafeCount(Func<int> read)
    {
        try { return read(); }
        catch (Exception) { return null; }
    }

    private static object Manager(RT_SchConstraintsManager.ISchConstraintsManager manager, string source)
    {
        var sets = new List<object>();
        for (var index = 0; index < manager.GetConstraintSetCount(); index++)
        {
            var set = manager.GetConstraintSet(index);
            if (set is null)
                continue;
            var rows = new List<object>();
            for (var c = 0; c < set.GetConstraintCount(); c++)
                if (set.GetConstraint(c) is { } constraint)
                    rows.Add(Constraint(constraint));
            sets.Add(new
            {
                name = set.GetName(),
                type = set.GetConstraintSetType().ToString(),
                constraints = rows
            });
        }
        return new
        {
            source_document = source,
            constraint_sets = sets,
            net_classes = Names(manager.GetConstraintNetClassCount(), i => manager.GetConstraintNetClass(i)?.GetName()),
            differential_pair_classes = Names(manager.GetConstraintDifferentialPairClassCount(), i => manager.GetConstraintDifferentialPairClass(i)?.GetName()),
            xnet_classes = Names(manager.GetConstraintxNetClassCount(), i => manager.GetConstraintxNetClass(i)?.GetName()),
            xsignal_classes = Names(manager.GetConstraintxSignalClassCount(), i => manager.GetConstraintxSignalClass(i)?.GetName()),
            net_count = manager.GetConstraintNetCount(),
            differential_pair_count = manager.GetConstraintDifferentialPairCount(),
            creepage = Rows(manager.GetCreepageConstraintCount(), manager.GetCreepageConstraint),
            z_axis_clearance = Rows(manager.GetZAxisClearanceConstraintCount(), manager.GetZAxisClearanceConstraint),
            other = Rows(manager.GetOtherConstraintCount(), manager.GetOtherConstraint),
            object_constraints = ObjectConstraints(manager),
        };
    }

    /// <summary>Constraints attached to a constraint object (net, net class, differential pair class, xNet class,
    /// xSignal class): where pcb.constraints.schematic_probe.apply's add_width writes (a net, else the 'All Nets'
    /// class). Only objects with at least one constraint are listed. Read-only.</summary>
    private static object[] ObjectConstraints(RT_SchConstraintsManager.ISchConstraintsManager manager)
    {
        var rows = new List<object>();
        void Add(string kind, int count, Func<int, object?> read)
        {
            for (var index = 0; index < count; index++)
            {
                if (ConstraintObject(read(index)) is not { } owner || owner.GetConstraintCount() <= 0)
                    continue;
                var constraints = new List<object>();
                for (var c = 0; c < owner.GetConstraintCount(); c++)
                    if (owner.GetConstraint(c) is { } constraint)
                        constraints.Add(Constraint(constraint));
                rows.Add(new { owner_kind = kind, owner = owner.GetName(), constraints });
            }
        }
        Add("net", manager.GetConstraintNetCount(), i => manager.GetConstraintNet(i));
        Add("net_class", manager.GetConstraintNetClassCount(), i => manager.GetConstraintNetClass(i));
        Add("differential_pair_class", manager.GetConstraintDifferentialPairClassCount(), i => manager.GetConstraintDifferentialPairClass(i));
        Add("xnet_class", manager.GetConstraintxNetClassCount(), i => manager.GetConstraintxNetClass(i));
        Add("xsignal_class", manager.GetConstraintxSignalClassCount(), i => manager.GetConstraintxSignalClass(i));
        return rows.ToArray();
    }

    /// <summary>The net and class getters return types that implement ISchConstraintObject (the write probe casts the
    /// same way); a null slot stays null.</summary>
    private static RT_SchConstraintsManager.ISchConstraintObject? ConstraintObject(object? value) =>
        (RT_SchConstraintsManager.ISchConstraintObject?)value;

    private static string[] Names(int count, Func<int, string?> name) =>
        Enumerable.Range(0, count).Select(name).Where(value => value is not null).Select(value => value!).OrderBy(value => value, StringComparer.Ordinal).ToArray();

    private static object[] Rows(int count, Func<int, RT_SchConstraintsManager.ISchConstraint?> read) =>
        Enumerable.Range(0, count).Select(read).Where(value => value is not null).Select(value => Constraint(value!)).ToArray();

    private static object Constraint(RT_SchConstraintsManager.ISchConstraint value) => new
    {
        name = value.GetName(),
        kind = value.GetKind(),
        scope1 = value.GetScope1Expression(),
        scope2 = value.GetScope2Expression(),
        attributes = value.GetAttributesString(),
        comment = value.GetComment()
    };

    internal const string WriteProbeAdd = "add_width";
    /// <summary>The file the schematic constraint manager saves into the project folder (document kind SchConstraintsData).</summary>
    internal const string SchematicConstraintsXml = "Constraints.xml";
    internal const string WriteProbeRemove = "remove";
    internal static readonly string[] WriteProbeModes = ["add_width", "remove"];
    internal const string WriteProbeComment = "etch-cstrsch5-write-probe";

    /// <summary>Parameters the host exporter (SchRuleExporterService.NonRequiredParametersNames) strips from a PCB
    /// rule's parameter list before it stores the rest as a schematic constraint's attribute string.</summary>
    internal static readonly string[] NonRequiredParameterNames =
    [
        "Priority", "Enabled", "Comment", "Scope1Expression", "Scope2Expression", "Selection", "Layer", "Locked", "PolygonOutline", "UserRouted",
        "TearDrop", "Tenting", "TestPoint_Top", "TestPoint_Bottom", "Keepout", "DefinedByLogicalDocument", "UniqueId", "Description", "RuleKind", "Name",
        "ClassNames", "PcbType", "UnionIndex", "Unit"
    ];

    /// <summary>CSTRSCH5 write probe (opt-in, scratch copies only, only from pcb.constraints.schematic_probe.apply): mode add_width adds ONE
    /// default Width constraint to the flattened document's ISchConstraintsManager the way the host's exporter does
    /// (rule from IPCB_Board4.CreateRuleObject + ExportToParameters, non-required names removed, AsWideString; then
    /// StartTransaction, ISchConstraintObject.AddOrUpdateConstraint, BeforeConstraintsXmlSave, FinishTransaction,
    /// SaveConstraintsXml). Target: the first constraint net, else the "All Nets" class (reported as a fallback).
    /// Mode remove deletes the target's constraints that carry the probe comment, in a transaction, and saves.</summary>
    internal static object SchematicConstraintWriteProbe(IClient client, IProject project, PCB.IPCB_Board board, string mode, WriteProbeLedger? ledger = null, string? net = null)
    {
        var manager = FlattenedManager(project);
        // CSTRSCH15: count on the SAME loaded manager before and after the transaction (the manager read after the view
        // closes can be unloaded: CSTRSCH14 add read 7, remove read 0 while the 6 Altium-seeded All Nets defaults stayed).
        var keysBefore = ManagerConstraintKeys(manager);
        RT_SchConstraintsManager.ISchConstraintObject? target = null;
        string targetKind = "net", scope = "All";
        if (net is not null)
        {
            // CSTRSCH20: params.net picks a named constraint net, so two probe rows can sit on two nets and remove can
            // take one of them while the other stays.
            var names = new List<string>();
            for (var index = 0; index < manager.GetConstraintNetCount() && target is null; index++)
                if (manager.GetConstraintNet(index) is { } named)
                {
                    var candidate = (RT_SchConstraintsManager.ISchConstraintObject)(object)named;
                    var name = candidate.GetName() ?? "";
                    names.Add(name);
                    if (string.Equals(name, net, StringComparison.OrdinalIgnoreCase))
                        target = candidate;
                }
            if (target is null)
                throw new ApiException(422, "SCHEMATIC_CONSTRAINT_NET_NOT_FOUND", "params.net names no constraint net of the flattened manager.",
                    new { net, available = names.Take(40).ToArray(), net_count = names.Count });
            scope = "InNet('" + target.GetName() + "')";
        }
        else if (manager.GetConstraintNetCount() > 0 && manager.GetConstraintNet(0) is { } firstNet)
        {
            target = (RT_SchConstraintsManager.ISchConstraintObject)(object)firstNet;
            scope = "InNet('" + target.GetName() + "')";
        }
        else
        {
            targetKind = "net_class_fallback";
            for (var index = 0; index < manager.GetConstraintNetClassCount() && target is null; index++)
                if (manager.GetConstraintNetClass(index) is { } netClass)
                {
                    var candidate = (RT_SchConstraintsManager.ISchConstraintObject)(object)netClass;
                    if (string.Equals(candidate.GetName(), "All Nets", StringComparison.OrdinalIgnoreCase))
                        target = candidate;
                }
        }
        if (target is null)
            throw new ApiException(422, "SCHEMATIC_CONSTRAINT_TARGET_MISSING", "No constraint net and no 'All Nets' class in the flattened manager.");
        var countBefore = target.GetConstraintCount();
        object? added = null;
        string? addedId = null;
        int? attributesLength = null;
        var removed = new List<object>();
        if (mode == WriteProbeAdd)
        {
            var pcbServer = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is not running.");
            var serverModule = (PCBInterfaces.IPCBServerModule)(object)pcbServer;
            var kind = (RT_PCB.TRuleKind)(int)AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinWidth");
            var board4 = (PCBInterfaces.IPCB_Board4)(object)board;
            var rule = board4.CreateRuleObject(kind) ?? throw new ApiException(422, "RULE_CREATE_FAILED", "IPCB_Board4.CreateRuleObject returned null.");
            rule.SetState_Board(board4);
            var list = serverModule.CreateParameterList() ?? throw new ApiException(422, "PARAMETER_LIST_UNAVAILABLE", "IPCBServerModule.CreateParameterList returned null.");
            ((RT_PCB.IPCB_PrimitiveSerialize)(object)rule).ExportToParameters(list);
            if (!list.GetState_Parameter("Description", out var description) || description is null)
                description = "";
            foreach (var name in NonRequiredParameterNames)
                list.SetState_RemoveParameter(name);
            var attributes = list.AsWideString() ?? "";
            attributesLength = attributes.Length;
            var constraintName = "Schematic " + RT_PCB.Consts.cRuleStrings[kind];
            manager.StartTransaction(false);
            try
            {
                var constraint = target.AddOrUpdateConstraint("", (int)kind, constraintName, description, scope, "All", WriteProbeComment, attributes, false);
                if (constraint is not null)
                {
                    addedId = constraint.GetUniqueId();
                    added = Constraint(constraint);
                }
                manager.BeforeConstraintsXmlSave();
            }
            finally { manager.FinishTransaction(); }
            manager.SaveConstraintsXml();
        }
        else
        {
            // CSTRSCH18: argInRemovalMode=true drops every row the transaction does not touch (CSTRSCH17 lost the 6
            // persisted All Nets rows); remove the probe rows explicitly in a normal transaction.
            manager.StartTransaction(false);
            try
            {
                for (var index = target.GetConstraintCount() - 1; index >= 0; index--)
                    if (target.GetConstraint(index) is { } constraint && constraint.GetComment() == WriteProbeComment)
                    {
                        removed.Add(Constraint(constraint));
                        target.RemoveConstraint(constraint);
                    }
                manager.BeforeConstraintsXmlSave();
            }
            finally { manager.FinishTransaction(); }
            manager.SaveConstraintsXml();
        }
        var keysAfter = ManagerConstraintKeys(manager);
        if (ledger is not null)
        {
            ledger.KeysBefore = keysBefore;
            ledger.KeysAfter = keysAfter;
            ledger.Removed = removed.Count;
            ledger.Added = addedId is null ? 0 : 1;
            ledger.AddedUniqueId = addedId;
        }
        return new
        {
            mode,
            target = new { kind = targetKind, name = target.GetName(), scope },
            constraint_total_before = keysBefore.Length,
            constraint_total_after = keysAfter.Length,
            constraint_count_before = countBefore,
            constraint_count_after = target.GetConstraintCount(),
            added,
            added_unique_id = addedId,
            attributes_length = attributesLength,
            removed,
            authority = "SchRuleExporterService order: CreateRuleObject/ExportToParameters/AsWideString, StartTransaction, ISchConstraintObject.AddOrUpdateConstraint or RemoveConstraint, BeforeConstraintsXmlSave, FinishTransaction, SaveConstraintsXml (flattened document)"
        };
    }

    /// <summary>The write registers Constraints.xml with the project and marks the PrjPCB modified (CSTRSCH12): save the
    /// project through its file-backed server document, as the migration does, so it closes without UNSAVED_DOCUMENT_CHANGES.</summary>
    internal static RT_SchConstraintsManager.ISchConstraintsManager FlattenedManager(IProject project)
    {
        var flattened = IProjectHelper.DM_DocumentFlattened(project)
            ?? throw new ApiException(422, "SCHEMATIC_FLATTENED_DOCUMENT_MISSING", "The project has no flattened document after the compile.");
        return ((RT_Workspace.IDocument)(object)flattened).DM_GetSchConstraintsManager()
            ?? throw new ApiException(422, "SCHEMATIC_CONSTRAINT_MANAGER_MISSING", "The flattened document has no ISchConstraintsManager.");
    }

    /// <summary>File names of the project's declared (logical) documents, sorted: the semantic PrjPCB comparison of the
    /// write probe (the project save may change PrjPCB bytes without changing what it declares).</summary>
    internal static string[] ProjectDocuments(IProject project) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(document => document is not null)
            .Select(document => Path.GetFileName(document!.DM_FullPath()))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    internal static void SaveProjectAfterWrite(IProject project, string projectPath)
    {
        if (IProjectHelper.DM_ServerDocument(project) is not { } document || !document.GetModified())
            return;
        PcbPreSave.Clear(document);
        { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        if (document.GetModified())
            throw new ApiException(422, "PROJECT_SAVE_FAILED", projectPath);
    }

    /// <summary>Every constraint the schematic manager holds: per-object constraints (nets and classes) plus the creepage,
    /// z-axis clearance and other rows. Zero means Constraints.xml carries nothing but what the probe wrote and removed.</summary>
    internal static int ManagerConstraintTotal(RT_SchConstraintsManager.ISchConstraintsManager manager)
    {
        var total = manager.GetCreepageConstraintCount() + manager.GetZAxisClearanceConstraintCount() + manager.GetOtherConstraintCount();
        void Add(int count, Func<int, object?> read)
        {
            for (var index = 0; index < count; index++)
                if (ConstraintObject(read(index)) is { } owner)
                    total += owner.GetConstraintCount();
        }
        Add(manager.GetConstraintNetCount(), i => manager.GetConstraintNet(i));
        Add(manager.GetConstraintNetClassCount(), i => manager.GetConstraintNetClass(i));
        Add(manager.GetConstraintDifferentialPairClassCount(), i => manager.GetConstraintDifferentialPairClass(i));
        Add(manager.GetConstraintxNetClassCount(), i => manager.GetConstraintxNetClass(i));
        Add(manager.GetConstraintxSignalClassCount(), i => manager.GetConstraintxSignalClass(i));
        return total;
    }

    /// <summary>Counts and identities of the write probe, read on the manager the write used (CSTRSCH15).</summary>
    internal sealed class WriteProbeLedger
    {
        public string[] KeysBefore { get; set; } = [];
        public string[] KeysAfter { get; set; } = [];
        public int Removed { get; set; }
        public int Added { get; set; }
        public string? AddedUniqueId { get; set; }
        /// <summary>The write is trustworthy only when the same manager gained exactly the added and lost exactly the removed rows.</summary>
        public bool Consistent => KeysAfter.Length == KeysBefore.Length + Added - Removed;
    }

    /// <summary>One identity per constraint the manager holds (owner, kind, name, scopes, attributes, comment; plus one
    /// row per creepage, z-axis clearance and other constraint), sorted: the baseline add_width records and remove compares.</summary>
    internal static string[] ManagerConstraintKeys(RT_SchConstraintsManager.ISchConstraintsManager manager)
    {
        var keys = new List<string>();
        void Add(string ownerKind, int count, Func<int, object?> read)
        {
            for (var index = 0; index < count; index++)
                if (ConstraintObject(read(index)) is { } owner)
                    for (var row = 0; row < owner.GetConstraintCount(); row++)
                        if (owner.GetConstraint(row) is { } c)
                            keys.Add(string.Join("|", ownerKind, owner.GetName(), c.GetKind(), c.GetName(), c.GetScope1Expression(), c.GetScope2Expression(), c.GetAttributesString(), c.GetComment()));
        }
        Add("net", manager.GetConstraintNetCount(), i => manager.GetConstraintNet(i));
        Add("net_class", manager.GetConstraintNetClassCount(), i => manager.GetConstraintNetClass(i));
        Add("differential_pair_class", manager.GetConstraintDifferentialPairClassCount(), i => manager.GetConstraintDifferentialPairClass(i));
        Add("xnet_class", manager.GetConstraintxNetClassCount(), i => manager.GetConstraintxNetClass(i));
        Add("xsignal_class", manager.GetConstraintxSignalClassCount(), i => manager.GetConstraintxSignalClass(i));
        for (var index = 0; index < manager.GetCreepageConstraintCount(); index++) keys.Add("creepage|" + index);
        for (var index = 0; index < manager.GetZAxisClearanceConstraintCount(); index++) keys.Add("z_axis_clearance|" + index);
        for (var index = 0; index < manager.GetOtherConstraintCount(); index++) keys.Add("other|" + index);
        return keys.OrderBy(key => key, StringComparer.Ordinal).ToArray();
    }

    /// <summary>add_width's baseline (returned in its result, handed back to remove as params.baseline like
    /// expected_sha256; nothing is written to disk, ruling 03:11 Option A): whether Constraints.xml existed, the declared
    /// project documents and the digest and count of the constraint identities before the write.
    /// CSTRSCH26 (route b, ruling main 05:49): it also names add's own pre-add PrjPCB copy (the backup add takes anyway)
    /// and its hash, which remove restores byte-exact once Altium's save has written Constraints.xml back.</summary>
    internal sealed record WriteProbeBaseline(bool ConstraintsXmlExisted, string[] ProjectDocuments, string ConstraintsSha256, int ConstraintsCount,
        string ProjectSha256, string ProjectSnapshot);

    /// <summary>SHA-256 (lower-case hex) of the sorted constraint identities, one per line.</summary>
    internal static string ConstraintKeysDigest(string[] keys) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", keys)))).ToLowerInvariant();

    /// <summary>Reads params.baseline (null when absent); every field is required.</summary>
    internal static WriteProbeBaseline? ReadBaseline(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("baseline", out var item) || item.ValueKind == JsonValueKind.Null)
            return null;
        if (item.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "BASELINE_INVALID", "params.baseline must be the baseline object add_width returned.");
        JsonFields.Only(item, SchematicProbeApplyAction + " params.baseline", "constraints_xml_existed", "project_documents", "constraints_sha256", "constraints_count", "project_sha256", "project_snapshot");
        JsonFields.Require(item, "constraints_xml_existed", "project_documents", "constraints_sha256", "constraints_count", "project_sha256", "project_snapshot");
        var digest = (JsonFields.String(item, "constraints_sha256") ?? "").Replace("sha256:", "").ToLowerInvariant();
        if (digest.Length != 64 || !digest.All(Uri.IsHexDigit))
            throw new ApiException(400, "BASELINE_INVALID", "params.baseline.constraints_sha256 must be 64 hex digits.");
        var count = JsonFields.Int(item, "constraints_count");
        if (count < 0)
            throw new ApiException(400, "BASELINE_INVALID", "params.baseline.constraints_count must not be negative.");
        var projectSha = (JsonFields.String(item, "project_sha256") ?? "").Replace("sha256:", "").ToLowerInvariant();
        if (projectSha.Length != 64 || !projectSha.All(Uri.IsHexDigit))
            throw new ApiException(400, "BASELINE_INVALID", "params.baseline.project_sha256 must be 64 hex digits.");
        var snapshot = JsonFields.String(item, "project_snapshot");
        if (string.IsNullOrWhiteSpace(snapshot))
            throw new ApiException(400, "BASELINE_INVALID", "params.baseline.project_snapshot must be the path add_width returned.");
        return new WriteProbeBaseline(JsonFields.Bool(item, "constraints_xml_existed", true), JsonFields.Strings(item, "project_documents"), digest, count, projectSha, snapshot);
    }

    /// <summary>remove may delete Constraints.xml only when the supplied baseline says etch created it, the counter is
    /// consistent on the write's manager, and what remains equals the pre-add set (the Altium-seeded defaults the
    /// manager holds with no file on disk) row for row.</summary>
    internal static bool MayDeleteConstraintsXml(WriteProbeBaseline? baseline, WriteProbeLedger ledger) =>
        baseline is { ConstraintsXmlExisted: false } && ledger.Consistent
        && ledger.KeysAfter.Length == baseline.ConstraintsCount && ConstraintKeysDigest(ledger.KeysAfter) == baseline.ConstraintsSha256;

    /// <summary>Why remove kept Constraints.xml (null when it deleted it or the mode is add_width).</summary>
    internal static string? KeepReason(string mode, WriteProbeBaseline? baseline, WriteProbeLedger ledger, bool deleted, bool exists) =>
        mode != WriteProbeRemove || deleted ? null
        : baseline is null ? "BASELINE_NOT_SUPPLIED"
        : baseline.ConstraintsXmlExisted ? "CONSTRAINTS_XML_PREEXISTED"
        : !ledger.Consistent ? "COUNTER_INCONSISTENT"
        : !MayDeleteConstraintsXml(baseline, ledger) ? "REMAINING_DIFFERS_FROM_BASELINE"
        : !exists ? "CONSTRAINTS_XML_ABSENT" : null;

    /// <summary>Takes the documents add_width put into the project (Constraints.xml, ActiveBOM.VirtualBOM) off it with the
    /// native IProject.DM_RemoveSourceDocument while they are still open and on disk; fails when one is not a source
    /// document or the declared list still differs. Nothing is saved here (SaveRestoredProjectDocuments does).</summary>
    internal static string[] RestoreProjectDocuments(IProject project, string projectPath, string[] before)
    {
        var extra = Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(full => full is not null && !before.Contains(Path.GetFileName(full), StringComparer.OrdinalIgnoreCase))
            .Select(full => full!).ToArray();
        // CSTRSCH24 (ffeb8341): a document that is not a source document cannot be removed and would be saved back.
        var notSource = extra.Where(full => project.DM_IndexOfSourceDocument(full) < 0).ToArray();
        if (notSource.Length > 0)
            throw new ApiException(422, "PROJECT_DOCUMENT_NOT_SOURCE", projectPath, new { extra, not_source = notSource });
        foreach (var full in extra)
            project.DM_RemoveSourceDocument(full);
        var after = ProjectDocuments(project);
        if (!after.SequenceEqual(before, StringComparer.OrdinalIgnoreCase))
            throw new ApiException(422, "PROJECT_DOCUMENTS_NOT_RESTORED", projectPath, new { before, after, extra });
        return extra.Select(Path.GetFileName).Select(name => name!).ToArray();
    }

    /// <summary>Saves the project after RestoreProjectDocuments and the Constraints.xml delete: the project's own server
    /// document (DXP.IServerDocument.DoSafeFileSave, no dialog), then returns what the saved file still declares of the
    /// removed documents. CSTRSCH25 (2c35c665): Altium's save writes Constraints.xml back into a migrated PrjPCB, so a
    /// leftover is handed to RestorePreAddProject; a failed or still-modified save fails the write.</summary>
    internal static string[] SaveRestoredProjectDocuments(IProject project, string projectPath, string[] removed)
    {
        if (removed.Length == 0)
            return [];
        var server = IProjectHelper.DM_ServerDocument(project)
            ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
        var shaBefore = Sha256(projectPath);
        var modifiedBefore = server.GetModified();
        server.SetModified(true);
        PcbPreSave.Clear(server);
        var saved = Etch.ProviderData.RestartRollbackCore.Sealed(server.DoSafeFileSave(""));
        var modifiedAfter = server.GetModified();
        var shaAfter = Sha256(projectPath);
        var onDisk = SavedProjectDocuments(projectPath);
        var stale = removed.Where(name => onDisk.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (!saved || modifiedAfter)
            throw new ApiException(422, "PROJECT_DOCUMENTS_NOT_SAVED", projectPath,
                new { saved, modified_before = modifiedBefore, modified_after = modifiedAfter, on_disk = onDisk, stale,
                      project_sha256_before = shaBefore, project_sha256_after = shaAfter, server_file = server.GetFileName() });
        return stale;
    }

    /// <summary>Read-only check of the documents the saved PrjPCB declares (its DocumentPath= lines); the file is only
    /// read, every write goes through Altium's save above.</summary>
    internal static string[] SavedProjectDocuments(string projectPath) =>
        File.ReadLines(projectPath)
            .Where(line => line.StartsWith("DocumentPath=", StringComparison.OrdinalIgnoreCase))
            .Select(line => Path.GetFileName(line.Substring("DocumentPath=".Length).Trim()))
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Remove restores the pre-write state of what etch wrote (ruling CSTRSCH13): add_width's first save created
    /// Constraints.xml, so remove deletes it once the manager holds no constraint. Altium's in-memory document of the
    /// file is discarded unsaved and closed first.</summary>
    internal static void DeleteConstraintsXml(IClient client, string path)
    {
        if (IClientHelper.GetDocumentByPath(client, path) is { } open)
        {
            if (open.GetModified()) open.SetModified(false);
            ForegroundLease.CloseDocument(client, open);
        }
        File.Delete(path);
        if (File.Exists(path))
            throw new ApiException(422, "CONSTRAINTS_XML_DELETE_FAILED", path);
    }

    /// <summary>Route b (ruling main 05:49): when the native save did not reproduce the pre-add PrjPCB, restore add's own
    /// snapshot of it byte-exact the way Draftsman RemoveCreated does (close the project, copy, reload), with
    /// Constraints.xml deleted while the project is closed; then verify the reopened project. Restoring etch's own
    /// pre-change snapshot is rollback, not a hand edit. Returns native_remove or backup_restore and the live project.
    /// CSTRSCH28 (ruling main 06:10): the close drops the operator's open project documents, so the ones open before the
    /// close that were already open at job start are recorded in order and reopened after the reload; documents the job
    /// opened stay closed, and one that stays closed fails the restore with its path.</summary>
    internal static (string Path, IProject Project, string[] Reopened) RestorePreAddProject(IClient client, IProject project, string projectPath, string constraintsXml, WriteProbeBaseline baseline, string[] openAtJobStart)
    {
        if (Sha256(projectPath) == baseline.ProjectSha256 && !File.Exists(constraintsXml))
            return ("native_remove", project, []);
        var projectFiles = Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .OfType<string>().Append(projectPath).ToArray();
        var operatorOpen = ProjectReopenSet.DocumentsToReopen(WorkActions.OpenDocumentPaths(client), openAtJobStart, projectFiles, [constraintsXml]);
        var projectParams = JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default);
        _ = WorkspaceActions.CloseProject(client, projectParams);
        if (File.Exists(constraintsXml))
            File.Delete(constraintsXml);
        if (Sha256(baseline.ProjectSnapshot) != baseline.ProjectSha256)
            throw new ApiException(409, "SCHEMATIC_PROBE_SNAPSHOT_MISMATCH", baseline.ProjectSnapshot);
        File.Copy(baseline.ProjectSnapshot, projectPath, true);
        var reopened = WorkspaceActions.ResolveProject(projectParams);
        var sha = Sha256(projectPath);
        if (sha != baseline.ProjectSha256)
            throw new ApiException(422, "PROJECT_RESTORE_HASH_MISMATCH", projectPath, new { expected = baseline.ProjectSha256, actual = sha });
        var documents = ProjectDocuments(reopened);
        if (!documents.SequenceEqual(baseline.ProjectDocuments, StringComparer.OrdinalIgnoreCase))
            throw new ApiException(422, "PROJECT_RESTORE_DOCUMENTS_DIFFER", projectPath, new { expected = baseline.ProjectDocuments, actual = documents });
        if (File.Exists(constraintsXml))
            throw new ApiException(422, "PROJECT_RESTORE_CONSTRAINTS_XML_RECREATED", constraintsXml);
        // The project file itself comes back with ResolveProject; every other recorded document is opened natively again.
        var reopenedDocuments = new List<string>();
        foreach (var path in operatorOpen.Where(path => !string.Equals(path, projectPath, StringComparison.OrdinalIgnoreCase)))
        {
            if (IClientHelper.GetDocumentByPath(client, path) is not null || !File.Exists(path))
                continue;
            var kind = client.GetDocumentKindFromDocumentPath(path);
            if (!string.IsNullOrWhiteSpace(kind) && IClientHelper.OpenDocument(client, kind, path) is not null)
                reopenedDocuments.Add(path);
        }
        var notReopened = ProjectReopenSet.NotReopened(operatorOpen, WorkActions.OpenDocumentPaths(client));
        if (notReopened.Length > 0)
            throw new ApiException(422, "PROJECT_RESTORE_REOPEN_FAILED", notReopened[0],
                new { not_reopened = notReopened, reopened_documents = reopenedDocuments, operator_open_before_close = operatorOpen });
        return ("backup_restore", reopened, ProjectReopenSet.Reopened(operatorOpen, WorkActions.OpenDocumentPaths(client)));
    }

    /// <summary>pcb.constraints.schematic_probe.apply (mutating; scratch copies): runs the schematic constraint write
    /// probe (mode add_width or remove) on the flattened document of a Constraint Manager project. Needs a matching
    /// project expected_sha256; backs up the project folder first and restores it byte-exact on any failure. The
    /// Constraint Manager view is opened with Altium's own command and no dialog is admitted.</summary>
    internal static object SchematicProbeApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, SchematicProbeApplyAction + " params", "path", "project", "mode", "expected_sha256", "baseline", "net");
        var config = ServerConfig.Load();
        var net = JsonFields.String(parameters, "net");
        if (net is not null && string.IsNullOrWhiteSpace(net))
            throw new ApiException(400, "NET_INVALID", "params.net must name a constraint net (omit it for the first net).");
        var mode = JsonFields.String(parameters, "mode") ?? "";
        if (!WriteProbeModes.Contains(mode))
            throw new ApiException(400, "MODE_INVALID", "mode must be add_width or remove.", new { mode });
        var baseline = ReadBaseline(parameters);
        if (baseline is not null && mode != WriteProbeRemove)
            throw new ApiException(400, "BASELINE_NOT_ALLOWED", "params.baseline is remove's input (add_width returns it).");
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", SchematicProbeApplyAction + " requires params.path (a PcbDoc of the project)."));
        var projectPath = config.RequireAllowedPath(JsonFields.String(parameters, "project")
            ?? throw new ApiException(400, "PROJECT_REQUIRED", SchematicProbeApplyAction + " requires params.project."));
        var expected = JsonFields.String(parameters, "expected_sha256")
            ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!File.Exists(projectPath))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", projectPath);
        // CSTRSCH28: the operator's open documents before this job opens anything (a project restore reopens them).
        var openAtJobStart = WorkActions.OpenDocumentPaths(client);
        var actual = Sha256(projectPath);
        if (!string.Equals(actual, expected.Replace("sha256:", ""), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", projectPath, new { expected, actual });
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        var pcbs = PcbPaths(project);
        var folder = Path.GetDirectoryName(projectPath)!;
        // The write's first save creates <folder>\Constraints.xml, which Altium opens as a project document: declare it,
        // or reconciliation fails a committed write with UNEXPECTED_DOCUMENT_OPENED (CSTRSCH12, live 26.12).
        var constraintsXml = Path.Combine(folder, SchematicConstraintsXml);
        AutomationModule.LeaseDocumentPaths([projectPath, path, constraintsXml, .. pcbs]);
        foreach (var writable in pcbs) DesignPcbStateActions.RequireWritablePcbDoc(client, writable);
        foreach (var pcb in pcbs)
            if (IClientHelper.GetDocumentByPath(client, pcb) is { } open && open.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", pcb);
        if (IClientHelper.GetDocumentByPath(client, path) is null && IClientHelper.OpenDocument(client, "PCB", path) is null)
            throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
            ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var filesBefore = Files(folder);
        var documentsBefore = ProjectDocuments(project);
        // A baseline that does not describe this project's current state is refused before any write (ruling 03:11).
        if (baseline is not null && (baseline.ProjectDocuments.Any(name => !documentsBefore.Contains(name, StringComparer.OrdinalIgnoreCase))
                || (baseline.ConstraintsXmlExisted && !filesBefore.ContainsKey(SchematicConstraintsXml))))
            throw new ApiException(409, "SCHEMATIC_PROBE_BASELINE_MISMATCH", "params.baseline does not match the project's current state; nothing was written.",
                new { baseline_project_documents = baseline.ProjectDocuments, project_documents = documentsBefore, baseline.ConstraintsXmlExisted, constraints_xml_exists = filesBefore.ContainsKey(SchematicConstraintsXml) });
        // Route b: the snapshot must be add's own pre-add PrjPCB copy inside this folder's backups, unchanged.
        if (baseline is not null)
        {
            var backups = Path.GetFullPath(Path.Combine(folder, EtchSidecars.Backups)) + Path.DirectorySeparatorChar;
            var snapshot = Path.GetFullPath(baseline.ProjectSnapshot);
            if (!snapshot.StartsWith(backups, StringComparison.OrdinalIgnoreCase) || !File.Exists(snapshot) || Sha256(snapshot) != baseline.ProjectSha256)
                throw new ApiException(409, "SCHEMATIC_PROBE_SNAPSHOT_MISMATCH", "params.baseline.project_snapshot is not add_width's unchanged pre-add project copy; nothing was written.",
                    new { project_snapshot = baseline.ProjectSnapshot, baseline.ProjectSha256 });
        }
        var backup = Path.Combine(folder, EtchSidecars.Backups, "schematic-probe-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(backup);
        foreach (var file in filesBefore.Keys)
            File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false);
        var ledger = new WriteProbeLedger();
        string[] documentsRemoved = [];
        object result;
        bool projectModifiedAfterWrite;
        int remaining, remainingAfterClose;
        var constraintsXmlDeleted = false;
        string? projectRestore = null;
        string[] staleAfterSave = [];
        string[] reopened = [];
        try
        {
            result = SchematicManagerOpen(client, project, projectPath, mode, board, SchematicProbeApplyAction, ledger, net);
            // CM-REMOVE-DROPS-ROWS (ruling main 03:43): a write that lost or gained other rows is rolled back byte-exact.
            if (!ledger.Consistent)
                throw new ApiException(500, "SCHEMATIC_PROBE_ROW_COUNT_MISMATCH", "The constraint manager row count after the write is not total_before + added - removed.",
                    new { total_before = ledger.KeysBefore.Length, total_after = ledger.KeysAfter.Length, added = ledger.Added, removed = ledger.Removed });
            projectModifiedAfterWrite = PcbBoardConstraintMigration.ProjectModified(project);
            SaveProjectAfterWrite(project, projectPath);
            remaining = ledger.KeysAfter.Length;
            remainingAfterClose = ManagerConstraintTotal(FlattenedManager(project));
            if (mode == WriteProbeRemove && MayDeleteConstraintsXml(baseline, ledger) && File.Exists(constraintsXml))
            {
                // CSTRSCH24: off the project while still open, then close + delete, then save the project.
                documentsRemoved = RestoreProjectDocuments(project, projectPath, baseline!.ProjectDocuments);
                DeleteConstraintsXml(client, constraintsXml);
                constraintsXmlDeleted = true;
                staleAfterSave = SaveRestoredProjectDocuments(project, projectPath, documentsRemoved);
                (projectRestore, project, reopened) = RestorePreAddProject(client, project, projectPath, constraintsXml, baseline!, openAtJobStart);
            }
        }
        catch (Exception error)
        {
            Restore(client, folder, backup, filesBefore, pcbs);
            var api = error as ApiException;
            throw new ApiException(422, "SCHEMATIC_PROBE_ROLLED_BACK", "The schematic constraint write probe failed; the project folder was restored.",
                new { error = error.Message, code = api?.Code, details = api?.Details });
        }
        var filesAfter = Files(folder);
        return new
        {
            schema = "org.etch.pcb-constraints-schematic-probe-apply",
            version = "1.0.0",
            mode,
            path,
            project_path = projectPath,
            project_sha256_before = actual,
            schematic_manager = result,
            project_saved = projectModifiedAfterWrite,
            project_sha256_after = Sha256(projectPath),
            project_documents_before = documentsBefore,
            project_documents_after = ProjectDocuments(project),
            constraints_remaining = remaining,
            constraints_remaining_after_view_close = remainingAfterClose,
            counter_consistent = ledger.Consistent,
            // add_width: hand this block back to remove as params.baseline (nothing is stored on disk).
            baseline = mode == WriteProbeAdd ? new
            {
                constraints_xml_existed = filesBefore.ContainsKey(SchematicConstraintsXml),
                project_documents = documentsBefore,
                constraints_sha256 = ConstraintKeysDigest(ledger.KeysBefore),
                constraints_count = ledger.KeysBefore.Length,
                project_sha256 = actual,
                project_snapshot = Path.Combine(backup, Path.GetFileName(projectPath))
            } : null,
            baseline_supplied = baseline is not null,
            constraints_sha256_after = ConstraintKeysDigest(ledger.KeysAfter),
            remaining_equals_pre_add_baseline = baseline is not null && ledger.KeysAfter.Length == baseline.ConstraintsCount && ConstraintKeysDigest(ledger.KeysAfter) == baseline.ConstraintsSha256,
            project_documents_removed = documentsRemoved,
            project_documents_stale_after_save = staleAfterSave,
            project_restore = projectRestore,
            // CSTRSCH30: the operator documents the restore reopened (empty when no project close happened).
            reopened,
            constraints_xml = new { path = constraintsXml, existed_before = filesBefore.ContainsKey(SchematicConstraintsXml), exists = File.Exists(constraintsXml), deleted = constraintsXmlDeleted,
                reason = KeepReason(mode, baseline, ledger, constraintsXmlDeleted, File.Exists(constraintsXml)) },
            files_changed = filesAfter.Where(pair => !filesBefore.TryGetValue(pair.Key, out var hash) || hash != pair.Value).Select(pair => pair.Key).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            files_removed = filesBefore.Keys.Where(key => !filesAfter.ContainsKey(key)).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            backup,
            authority = "ConstraintsManager2:OpenSchConstraintsManager, flattened IDocument.DM_GetSchConstraintsManager, host exporter order (SchRuleExporterService); folder backup and byte-exact restore on failure"
        };
    }

    internal const string SchematicPlanAction = "pcb.constraints.schematic.plan";
    internal const string SchematicApplyAction = "pcb.constraints.schematic.apply";

    /// <summary>The Width constraint the writer stores (the probe route's host exporter order): the board's default
    /// MaxMinWidth rule exported to parameters, non-required names removed.</summary>
    internal static (RT_PCB.TRuleKind Kind, string Name, string Description, string Attributes) WidthConstraintSpec(PCB.IPCB_Board board)
    {
        var pcbServer = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is not running.");
        var serverModule = (PCBInterfaces.IPCBServerModule)(object)pcbServer;
        var kind = (RT_PCB.TRuleKind)(int)AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinWidth");
        var board4 = (PCBInterfaces.IPCB_Board4)(object)board;
        var rule = board4.CreateRuleObject(kind) ?? throw new ApiException(422, "RULE_CREATE_FAILED", "IPCB_Board4.CreateRuleObject returned null.");
        rule.SetState_Board(board4);
        var list = serverModule.CreateParameterList() ?? throw new ApiException(422, "PARAMETER_LIST_UNAVAILABLE", "IPCBServerModule.CreateParameterList returned null.");
        ((RT_PCB.IPCB_PrimitiveSerialize)(object)rule).ExportToParameters(list);
        if (!list.GetState_Parameter("Description", out var description) || description is null)
            description = "";
        foreach (var name in NonRequiredParameterNames)
            list.SetState_RemoveParameter(name);
        return (kind, "Schematic " + RT_PCB.Consts.cRuleStrings[kind], description, list.AsWideString() ?? "");
    }

    internal sealed record ManagedRow(SchematicConstraintPlan.Row Row, RT_SchConstraintsManager.ISchConstraintObject Owner, RT_SchConstraintsManager.ISchConstraint Constraint);

    /// <summary>The constraint-net rows etch manages (comment SchematicConstraintPlan.ManagedComment).</summary>
    internal static List<ManagedRow> ManagedRows(RT_SchConstraintsManager.ISchConstraintsManager manager, (RT_PCB.TRuleKind Kind, string Name, string Description, string Attributes) spec)
    {
        var rows = new List<ManagedRow>();
        for (var index = 0; index < manager.GetConstraintNetCount(); index++)
        {
            if (manager.GetConstraintNet(index) is not { } named)
                continue;
            var owner = (RT_SchConstraintsManager.ISchConstraintObject)(object)named;
            for (var row = 0; row < owner.GetConstraintCount(); row++)
                if (owner.GetConstraint(row) is { } constraint && constraint.GetComment() == SchematicConstraintPlan.ManagedComment)
                {
                    var kind = Convert.ToInt32(constraint.GetKind()) == (int)spec.Kind ? "width" : "kind-" + constraint.GetKind();
                    var current = kind == "width" && SchematicConstraintPlan.SameAttributes(constraint.GetAttributesString(), spec.Attributes);
                    rows.Add(new ManagedRow(new SchematicConstraintPlan.Row(owner.GetName() ?? "", kind, constraint.GetUniqueId() ?? "", current), owner, constraint));
                }
        }
        return rows;
    }

    private static Dictionary<string, RT_SchConstraintsManager.ISchConstraintObject> ConstraintNets(RT_SchConstraintsManager.ISchConstraintsManager manager)
    {
        var nets = new Dictionary<string, RT_SchConstraintsManager.ISchConstraintObject>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < manager.GetConstraintNetCount(); index++)
            if (manager.GetConstraintNet(index) is { } named && (RT_SchConstraintsManager.ISchConstraintObject)(object)named is var owner)
                nets.TryAdd(owner.GetName() ?? "", owner);
        return nets;
    }

    private static object StepRecord(SchematicConstraintPlan.Step step) => new { op = step.Op, net = step.Net, kind = step.Kind, unique_id = step.UniqueId };

    internal static List<SchematicConstraintPlan.Desired> ReadDesired(JsonElement parameters, string action)
    {
        if (!parameters.TryGetProperty("constraints", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "CONSTRAINTS_REQUIRED", action + " requires params.constraints (the full desired set of etch-managed rows; [] removes them all).");
        var desired = new List<SchematicConstraintPlan.Desired>();
        foreach (var item in items.EnumerateArray())
        {
            JsonFields.Only(item, action + " params.constraints[]", "net", "kind");
            desired.Add(new SchematicConstraintPlan.Desired(JsonFields.String(item, "net") ?? "", JsonFields.String(item, "kind") ?? "width"));
        }
        if (SchematicConstraintPlan.InvalidDesired(desired) is { } invalid)
            throw new ApiException(400, invalid, "Each params.constraints[] row needs a net and kind width (the kinds the schematic write route stores).", new { kinds = SchematicConstraintPlan.Kinds });
        return desired;
    }

    private static string SchematicStateHash(string projectPath, string constraintsXml) =>
        SchematicConstraintPlan.StateHash(Sha256(projectPath), File.Exists(constraintsXml) ? Sha256(constraintsXml) : null);

    private static (string Path, string ProjectPath, IProject Project, PCB.IPCB_Board Board, string ConstraintsXml, string[] Pcbs) OpenSchematicTarget(IClient client, JsonElement parameters, string action, bool lease)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", action + " requires params.path (a PcbDoc of the project)."));
        var projectPath = config.RequireAllowedPath(JsonFields.String(parameters, "project_path")
            ?? throw new ApiException(400, "PROJECT_REQUIRED", action + " requires params.project_path."));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!File.Exists(projectPath))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", projectPath);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        var pcbs = PcbPaths(project);
        var constraintsXml = Path.Combine(Path.GetDirectoryName(projectPath)!, SchematicConstraintsXml);
        if (lease)
            AutomationModule.LeaseDocumentPaths([projectPath, path, constraintsXml, .. pcbs]);
        if (lease) foreach (var writable in pcbs) DesignPcbStateActions.RequireWritablePcbDoc(client, writable);
        foreach (var pcb in pcbs)
            if (IClientHelper.GetDocumentByPath(client, pcb) is { } open && open.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", pcb);
        if (IClientHelper.GetDocumentByPath(client, path) is null && IClientHelper.OpenDocument(client, "PCB", path) is null)
            throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
            ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        return (path, projectPath, project, board, constraintsXml, pcbs);
    }

    /// <summary>pcb.constraints.schematic.plan (read-only): diffs the etch-managed schematic constraint rows of the
    /// flattened manager (opened as in pcb.constraints.schematic_probe.apply) against params.constraints and returns the
    /// steps plus state_hash, the apply's if_hash.</summary>
    internal static object SchematicPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, SchematicPlanAction + " params", "path", "project_path", "constraints");
        var desired = ReadDesired(parameters, SchematicPlanAction);
        var target = OpenSchematicTarget(client, parameters, SchematicPlanAction, lease: false);
        var state = SchematicStateHash(target.ProjectPath, target.ConstraintsXml);
        object? plan = null;
        var manager = SchematicManagerOpen(client, target.Project, target.ProjectPath, step: () =>
        {
            var flattened = FlattenedManager(target.Project);
            var rows = ManagedRows(flattened, WidthConstraintSpec(target.Board));
            var nets = ConstraintNets(flattened);
            var steps = SchematicConstraintPlan.Diff(rows.Select(row => row.Row).ToList(), desired);
            plan = new
            {
                current = rows.Select(row => new { net = row.Row.Net, kind = row.Row.Kind, unique_id = row.Row.UniqueId, attributes_current = row.Row.AttributesCurrent }).ToArray(),
                steps = steps.Select(StepRecord).ToArray(),
                writes = SchematicConstraintPlan.Writes(steps).Length,
                missing_nets = steps.Where(step => step.Op == "add" && !nets.ContainsKey(step.Net)).Select(step => step.Net).ToArray()
            };
            return plan;
        }, stepWrites: false);
        if (SchematicStateHash(target.ProjectPath, target.ConstraintsXml) != state)
            throw new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", target.ProjectPath);
        return new
        {
            schema = "org.etch.pcb-constraints-schematic-plan",
            version = "1.0.0",
            path = target.Path,
            project_path = target.ProjectPath,
            state_hash = state,
            plan,
            managed_comment = SchematicConstraintPlan.ManagedComment,
            schematic_manager = manager,
            authority = "ConstraintsManager2:OpenSchConstraintsManager, flattened IDocument.DM_GetSchConstraintsManager; read-only"
        };
    }

    /// <summary>pcb.constraints.schematic.apply (mutating): applies the plan for params.constraints when params.if_hash
    /// equals the plan's state_hash; backs up the project folder, writes in one manager transaction in the host exporter
    /// order, re-plans on the same manager (must be empty), saves the project, and with a baseline from an earlier apply
    /// restores the pre-add project (Constraints.xml removed) when the managed set returns to empty. Any failure restores
    /// the folder byte-exact.</summary>
    internal static object SchematicApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, SchematicApplyAction + " params", "path", "project_path", "constraints", "if_hash", "baseline");
        var desired = ReadDesired(parameters, SchematicApplyAction);
        var ifHash = JsonFields.String(parameters, "if_hash");
        var openAtJobStart = WorkActions.OpenDocumentPaths(client);
        var projectArgument = JsonFields.String(parameters, "project_path") ?? "";
        var earlyState = File.Exists(projectArgument)
            ? SchematicStateHash(projectArgument, Path.Combine(Path.GetDirectoryName(projectArgument)!, SchematicConstraintsXml)) : "";
        if (SchematicConstraintPlan.IfHashRefusal(ifHash, earlyState) is { } refusal)
            throw new ApiException(refusal == "IF_HASH_REQUIRED" ? 400 : 409, refusal, "params.if_hash must be the state_hash of a pcb.constraints.schematic.plan on the current files; nothing was written.",
                new { if_hash = ifHash, state_hash = earlyState });
        var baseline = ReadBaseline(parameters);
        var target = OpenSchematicTarget(client, parameters, SchematicApplyAction, lease: true);
        var (path, projectPath, project, board, constraintsXml, pcbs) = target;
        var folder = Path.GetDirectoryName(projectPath)!;
        var actual = Sha256(projectPath);
        var filesBefore = Files(folder);
        var documentsBefore = ProjectDocuments(project);
        if (baseline is not null)
        {
            var backups = Path.GetFullPath(Path.Combine(folder, EtchSidecars.Backups)) + Path.DirectorySeparatorChar;
            var snapshot = Path.GetFullPath(baseline.ProjectSnapshot);
            if (baseline.ProjectDocuments.Any(name => !documentsBefore.Contains(name, StringComparer.OrdinalIgnoreCase))
                || !snapshot.StartsWith(backups, StringComparison.OrdinalIgnoreCase) || !File.Exists(snapshot) || Sha256(snapshot) != baseline.ProjectSha256)
                throw new ApiException(409, "SCHEMATIC_PROBE_BASELINE_MISMATCH", "params.baseline is not an earlier apply's unchanged pre-add state of this project; nothing was written.",
                    new { baseline.ProjectSnapshot, baseline.ProjectSha256, baseline_project_documents = baseline.ProjectDocuments, project_documents = documentsBefore });
        }
        var backup = Path.Combine(folder, EtchSidecars.Backups, "schematic-apply-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(backup);
        foreach (var file in filesBefore.Keys)
            File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false);
        var ledger = new WriteProbeLedger();
        object? applied = null;
        object manager;
        string? projectRestore = null;
        string[] reopened = [], documentsRemoved = [];
        var deleted = false;
        try
        {
            manager = SchematicManagerOpen(client, project, projectPath, step: () =>
            {
                var flattened = FlattenedManager(project);
                ledger.KeysBefore = ManagerConstraintKeys(flattened);
                var spec = WidthConstraintSpec(board);
                var rows = ManagedRows(flattened, spec);
                var nets = ConstraintNets(flattened);
                var steps = SchematicConstraintPlan.Diff(rows.Select(row => row.Row).ToList(), desired);
                var writes = SchematicConstraintPlan.Writes(steps);
                var missing = writes.Where(step => step.Op == "add" && !nets.ContainsKey(step.Net)).Select(step => step.Net).ToArray();
                if (missing.Length > 0)
                    throw new ApiException(422, "SCHEMATIC_CONSTRAINT_NET_NOT_FOUND", "params.constraints names nets the flattened manager does not have.", new { missing_nets = missing });
                if (writes.Length > 0)
                {
                    flattened.StartTransaction(false);
                    try
                    {
                        foreach (var step in writes)
                        {
                            if (step.Op is "remove" or "change")
                            {
                                var hit = rows.First(row => row.Row.UniqueId == step.UniqueId);
                                hit.Owner.RemoveConstraint(hit.Constraint);
                                ledger.Removed++;
                            }
                            if (step.Op is "add" or "change")
                            {
                                var owner = nets[step.Net];
                                _ = owner.AddOrUpdateConstraint("", (int)spec.Kind, spec.Name, spec.Description, "InNet('" + owner.GetName() + "')", "All",
                                    SchematicConstraintPlan.ManagedComment, spec.Attributes, false);
                                ledger.Added++;
                            }
                        }
                        flattened.BeforeConstraintsXmlSave();
                    }
                    finally { flattened.FinishTransaction(); }
                    flattened.SaveConstraintsXml();
                }
                ledger.KeysAfter = ManagerConstraintKeys(flattened);
                var after = SchematicConstraintPlan.Diff(ManagedRows(flattened, spec).Select(row => row.Row).ToList(), desired);
                if (SchematicConstraintPlan.Writes(after).Length != 0)
                    throw new ApiException(500, "SCHEMATIC_APPLY_READBACK_MISMATCH", "Re-planning on the written manager is not empty.", new { readback_steps = after.Select(StepRecord).ToArray() });
                applied = new { steps = steps.Select(StepRecord).ToArray(), writes = writes.Length, readback_steps = after.Select(StepRecord).ToArray() };
                return applied;
            }, stepWrites: true);
            if (!ledger.Consistent)
                throw new ApiException(500, "SCHEMATIC_PROBE_ROW_COUNT_MISMATCH", "The constraint manager row count after the write is not total_before + added - removed.",
                    new { total_before = ledger.KeysBefore.Length, total_after = ledger.KeysAfter.Length, added = ledger.Added, removed = ledger.Removed });
            SaveProjectAfterWrite(project, projectPath);
            if (desired.Count == 0 && MayDeleteConstraintsXml(baseline, ledger) && File.Exists(constraintsXml))
            {
                documentsRemoved = RestoreProjectDocuments(project, projectPath, baseline!.ProjectDocuments);
                DeleteConstraintsXml(client, constraintsXml);
                deleted = true;
                _ = SaveRestoredProjectDocuments(project, projectPath, documentsRemoved);
                (projectRestore, project, reopened) = RestorePreAddProject(client, project, projectPath, constraintsXml, baseline!, openAtJobStart);
            }
        }
        catch (Exception error)
        {
            Restore(client, folder, backup, filesBefore, pcbs);
            var api = error as ApiException;
            throw new ApiException(422, "SCHEMATIC_APPLY_ROLLED_BACK", "The schematic constraint apply failed; the project folder was restored.",
                new { error = error.Message, code = api?.Code, details = api?.Details });
        }
        var filesAfter = Files(folder);
        return new
        {
            schema = "org.etch.pcb-constraints-schematic-apply",
            version = "1.0.0",
            path,
            project_path = projectPath,
            project_sha256_before = actual,
            project_sha256_after = Sha256(projectPath),
            state_hash_after = SchematicStateHash(projectPath, constraintsXml),
            applied,
            counter_consistent = ledger.Consistent,
            constraints_sha256_after = ConstraintKeysDigest(ledger.KeysAfter),
            // Hand this back as params.baseline to the apply that empties the managed set (Constraints.xml etch created is removed).
            baseline = !filesBefore.ContainsKey(SchematicConstraintsXml) ? new
            {
                constraints_xml_existed = false,
                project_documents = documentsBefore,
                constraints_sha256 = ConstraintKeysDigest(ledger.KeysBefore),
                constraints_count = ledger.KeysBefore.Length,
                project_sha256 = actual,
                project_snapshot = Path.Combine(backup, Path.GetFileName(projectPath))
            } : null,
            remaining_equals_pre_add_baseline = baseline is not null && ledger.KeysAfter.Length == baseline.ConstraintsCount && ConstraintKeysDigest(ledger.KeysAfter) == baseline.ConstraintsSha256,
            project_restore = projectRestore,
            project_documents_removed = documentsRemoved,
            reopened,
            constraints_xml = new { path = constraintsXml, existed_before = filesBefore.ContainsKey(SchematicConstraintsXml), exists = File.Exists(constraintsXml), deleted },
            files_changed = filesAfter.Where(pair => !filesBefore.TryGetValue(pair.Key, out var hash) || hash != pair.Value).Select(pair => pair.Key).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            files_removed = filesBefore.Keys.Where(key => !filesAfter.ContainsKey(key)).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            backup,
            schematic_manager = manager,
            authority = "ConstraintsManager2:OpenSchConstraintsManager, flattened IDocument.DM_GetSchConstraintsManager, host exporter order (SchRuleExporterService); folder backup and byte-exact restore on failure"
        };
    }

    /// <summary>One-way classic to Constraint Manager migration of a project. Refuses without
    /// confirm_migration=true and a matching project hash; backs up the project folder, runs Altium's own
    /// IDXPProject.DM_MigrateToConstraintManagerFlow, saves, and reads the rule system back from every PcbDoc.</summary>
    internal static object Migrate(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, MigrateAction + " params", "scope", "path", "project_path", "expected_sha256", "confirm_migration");
        var scope = JsonFields.String(parameters, "scope") ?? "project";
        if (scope == "board")
            return PcbBoardConstraintMigration.Migrate(client, parameters);
        if (scope != "project")
            throw new ApiException(400, "SCOPE_INVALID", "scope must be project or board.", new { scope });
        if (parameters.TryGetProperty("path", out _))
            throw new ApiException(400, "SCOPE_INVALID", "path names a board; pass scope=board to migrate one board.");
        if (!parameters.TryGetProperty("confirm_migration", out var confirm) || confirm.ValueKind != JsonValueKind.True)
            throw new ApiException(400, "MIGRATION_CONFIRM_REQUIRED",
                "Migration to the Constraint Manager is one-way in Altium; pass confirm_migration=true to run it.");
        var projectPath = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "project_path")
            ?? throw new ApiException(400, "PROJECT_PATH_REQUIRED", MigrateAction + " requires params.project_path."));
        var expected = JsonFields.String(parameters, "expected_sha256")
            ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256");
        if (!File.Exists(projectPath))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", projectPath);
        var actual = Sha256(projectPath);
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", projectPath, new { expected, actual });
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        var pcbs = PcbPaths(project);
        AutomationModule.LeaseDocumentPaths([projectPath, .. pcbs]);
        foreach (var writable in pcbs) DesignPcbStateActions.RequireWritablePcbDoc(client, writable);
        foreach (var path in pcbs)
            if (IClientHelper.GetDocumentByPath(client, path) is { } open && open.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var before = new { project = ProjectRuleSystem(project), boards = BoardSystems(client, pcbs) };
        if (ProjectRuleSystem(project) == ConstraintManager)
            return new { status = "already_constraint_manager", project_path = projectPath, before, after = before, migrated = false };
        var folder = Path.GetDirectoryName(projectPath)!;
        var filesBefore = Files(folder);
        var backup = Path.Combine(folder, EtchSidecars.Backups, "constraint-migration-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(backup);
        foreach (var file in filesBefore.Keys)
            File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false);
        bool returned;
        try
        {
            returned = ((RT_ClientServerInterface.IDXPProject)(object)project).DM_MigrateToConstraintManagerFlow();
            foreach (var path in pcbs)
                if (IClientHelper.GetDocumentByPath(client, path) is { } doc && doc.GetModified())
                    {
                        PcbPreSave.Clear(doc);
                        doc.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved();
                    }
            if (project is WS_Interfaces.IWSM_Project wsm)
                wsm.Save();
        }
        catch (Exception error)
        {
            Restore(client, folder, backup, filesBefore, pcbs);
            var api = error as ApiException;
            throw new ApiException(422, "CONSTRAINT_MIGRATION_ROLLED_BACK", "Constraint Manager migration failed; the project folder was restored.",
                new { error = error.Message, code = api?.Code, details = api?.Details });
        }
        var after = new { project = ProjectRuleSystem(project), boards = BoardSystems(client, pcbs) };
        var filesAfter = Files(folder);
        return new
        {
            status = after.project == ConstraintManager ? "migrated" : "not_migrated",
            migrated = after.project == ConstraintManager,
            native_returned = returned,
            project_path = projectPath,
            before,
            after,
            boards_pending = after.boards.Count(row => JsonSerializer.SerializeToElement(row, JsonOptions.Default).GetProperty("rule_system").GetString() == Classic),
            note = "Altium's project migration switches the project; each PcbDoc keeps its classic rules until it is migrated with scope=board.",
            files_changed = filesAfter.Where(pair => !filesBefore.TryGetValue(pair.Key, out var hash) || hash != pair.Value).Select(pair => pair.Key).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            files_removed = filesBefore.Keys.Where(key => !filesAfter.ContainsKey(key)).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray(),
            backup,
            one_way = true,
            authority = "IDXPProject.DM_MigrateToConstraintManagerFlow (Altium's own migration), native save, IProjectProperties/IPCB_BoardEx readback"
        };
    }

    private static string[] PcbPaths(IProject project) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(document => document is not null && string.Equals(document.DM_DocumentKind(), "PCB", StringComparison.OrdinalIgnoreCase))
            .Select(document => document!.DM_FullPath()).ToArray();

    private static object[] BoardSystems(IClient client, string[] paths) => paths.Select(path =>
    {
        if (IClientHelper.GetDocumentByPath(client, path) is null)
            IClientHelper.OpenDocument(client, "PCB", path);
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path);
        return (object)new { path, rule_system = board is null ? null : Of(board) };
    }).ToArray();

    private static Dictionary<string, string> Files(string folder) =>
        Directory.GetFiles(folder).ToDictionary(file => Path.GetFileName(file), Sha256, StringComparer.OrdinalIgnoreCase);

    private static void Restore(IClient client, string folder, string backup, Dictionary<string, string> before, string[] pcbs)
    {
        foreach (var path in pcbs)
            PcbRuleActions.Close(client, path);
        foreach (var file in Directory.GetFiles(folder))
            if (!before.ContainsKey(Path.GetFileName(file)))
                File.Delete(file);
        foreach (var file in before.Keys)
            File.Copy(Path.Combine(backup, file), Path.Combine(folder, file), true);
    }

    internal static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
