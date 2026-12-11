using System.IO;
using System.Text.Json;
using DXP;
using EDP;
using Etch.ProviderData;
using static Etch.Plugin.MultiBoardSystemPlan;

namespace Etch.Plugin;

/// <summary>
/// <c>multiboard.system.plan</c> / <c>.apply</c>: build the system diagram of a multi-board project declaratively.
/// Modules are bound to child projects (Altium's own binding on the module drawing object, path relative to the
/// MbsDoc), filled by Import from child projects (entries = child components with the parameter System=Connector),
/// and joined by connections between module entries. Creating modules and connections on the sheet needs the
/// overlay route (<see cref="IMultiBoardSystemRe"/>); plan is read-only and public.
/// </summary>
internal static partial class MultiBoardActions
{
    internal static object SystemPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.system.plan params", "project_path", "modules", "connections");
        var state = SystemState(client, parameters);
        return SystemPlanView(state, "planned");
    }

    internal static object SystemApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.system.apply params", "project_path", "modules", "connections", "expected_sha256", "expected_plan_hash");
        var expectedSha = JsonFields.String(parameters, "expected_sha256") ?? throw new ApiException(400, "EXPECTED_SHA256_REQUIRED", "multiboard.system.apply requires expected_sha256 (the MbsDoc sha256 from the plan).");
        var expectedPlan = JsonFields.String(parameters, "expected_plan_hash") ?? throw new ApiException(400, "EXPECTED_PLAN_HASH_REQUIRED", "multiboard.system.apply requires expected_plan_hash from multiboard.system.plan.");
        var state = SystemState(client, parameters);
        if (!FileSha256.Matches(expectedSha, state.Sha256))
            throw new ApiException(409, "NATIVE_STATE_STALE", state.MbsPath, new { expected = expectedSha, actual = state.Sha256 });
        if (!FileSha256.Matches(expectedPlan, state.PlanHash))
            throw new ApiException(409, "MULTIBOARD_SYSTEM_PLAN_STALE", "The plan changed since multiboard.system.plan; plan again.", new { expected = expectedPlan, actual = state.PlanHash });
        if (state.Result.Conflicts.Length > 0)
            throw new ApiException(409, "MULTIBOARD_SYSTEM_CONFLICT", "The plan has conflicts; nothing was changed.", new { conflicts = state.Result.Conflicts });
        if (state.Result.Changes.Length == 0)
            return SystemPlanView(state, "unchanged");

        // Creation on the sheet needs the overlay route; its canary resolves every internal member before the first write.
        var route = ReOverlay.Require(o => o.MultiBoard?.SystemRoute, "multiboard.system_route");
        var unresolved = route.Canary(client, state.MbsPath);
        if (unresolved.Count > 0)
            throw new ApiException(422, "MULTIBOARD_SYSTEM_ROUTE_UNAVAILABLE", "This Altium build does not offer everything the system route uses; nothing was changed.", new { unresolved });

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var newModules = state.Desired.Modules.Where(m => state.Result.Changes.Any(c => c.Object == "module" && c.Key == m.Designator)).ToArray();
        var newConnections = state.Desired.Connections.Where(c => state.Result.Changes.Any(x => x.Object == "connection" && x.Key == c.Key)).ToArray();
        var backup = state.MbsPath + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".system.bak";
        { File.Copy(state.MbsPath, backup, false); Etch.ProviderData.RestartRollbackCore.Track(state.MbsPath, backup); }
        var steps = new List<object>();
        try
        {
            if (newModules.Length > 0)
            {
                steps.Add(new { step = "modules", detail = route.CreateModules(client, state.MbsPath, newModules), ms = clock.ElapsedMilliseconds });
                steps.Add(new { step = "bind", detail = BindModules(client, state.MbsPath, newModules), ms = clock.ElapsedMilliseconds });
                // The import ECO edits the open SystemDesigner document: open it in the editor and refresh the project model first.
                Open(client, state.MbsPath);
                state.Project.DM_Compile();
                // Import only what the new modules brought: differences already pending before (existing modules) stay as they are.
                var after = MultiBoardProjectActions.ImportDifferences(client, state.Project, state.MbsPath).Select(d => JsonSerializer.SerializeToElement(d, JsonOptions.Default)).ToArray();
                var (importIds, ambiguous) = ImportSelection(state.PendingImport, after);
                steps.Add(new { step = "import_plan", detail = new { pending_before = state.PendingImport.Length, selected = importIds, ambiguous }, ms = clock.ElapsedMilliseconds });
                if (ambiguous.Length > 0)
                    throw new ApiException(409, "MULTIBOARD_SYSTEM_IMPORT_AMBIGUOUS", "A new module's import difference cannot be told apart from one already pending; run multiboard.project.import first.", new { ambiguous });
                if (importIds.Length > 0)
                    steps.Add(new { step = "import", detail = MultiBoardProjectActions.ImportCore(client, state.Project, state.MbsPath, importIds), ms = clock.ElapsedMilliseconds });
            }
            if (newConnections.Length > 0)
                steps.Add(new { step = "connections", detail = route.CreateConnections(client, state.MbsPath, newConnections), ms = clock.ElapsedMilliseconds });
            Close(client, state.MbsPath);
            var (afterModules, afterConnections, readback) = SystemReadback(client, state.MbsPath);
            var problems = Mismatches(state.Desired, state.Result, state.Modules, state.Connections, afterModules, afterConnections, state.FullPath, state.ChildConnectors);
            if (problems.Length > 0)
                throw new ApiException(422, "MULTIBOARD_SYSTEM_READBACK_MISMATCH", "The system did not read back as planned.", new { problems });
            var replan = Diff(state.Desired, afterModules, afterConnections, state.FullPath, state.ChildConnectors);
            // Compile the PrjMbd on the saved result (Altium's own multi-board checks): reported, the caller judges.
            state.Project.DM_ClearViolations();
            var compiled = state.Project.DM_Compile();
            var violations = Enumerable.Range(0, state.Project.DM_ViolationCount()).Select(index => IProjectHelper.DM_Violations(state.Project, index)).Where(v => v is not null)
                .Select(v => new { level = (int)v!.Internal_DM_ErrorLevel(), kind = ProjectOptionsActions.ErrorKindName((int)v.Internal_DM_ErrorKind()), descriptor = v.DM_DescriptorString() }).ToArray();
            Close(client, state.MbsPath);
            // Everything that can still fail runs before the backup goes.
            var outputSha = Hash(state.MbsPath);
            var rects = route.ModuleRects(client, state.MbsPath);
            File.Delete(backup);
            return new
            {
                status = "applied",
                project_path = state.ProjectPath,
                mbsdoc = state.MbsPath,
                input_sha256 = state.Sha256,
                output_sha256 = outputSha,
                created_modules = newModules.Select(m => m.Designator).ToArray(),
                created_connections = newConnections.Select(c => new { from = c.From, to = c.To, kind = c.Kind }).ToArray(),
                replan_change_count = replan.Changes.Length,
                compile = new { compiled, violation_count = violations.Length, by_level = violations.GroupBy(v => v.level).ToDictionary(g => g.Key.ToString(), g => g.Count()), violations = violations.Take(15).ToArray() },
                modules = afterModules.Select(m => new { designator = m.Designator, title = m.Title, source = m.Source, entries = m.Entries }).ToArray(),
                connections = afterConnections.Select(c => new { designator = c.Designator, endpoints = c.Endpoints, kind = c.Kind }).ToArray(),
                rects,
                steps,
                ms = clock.ElapsedMilliseconds,
                readback_sha256 = readback,
                authority = "SystemDesigner module/connection creation (optional overlay route), IModuleDrawingObject.SetSource/SetBoard binding, Import from child projects ECO, document-owned FileSave, close/reopen readback"
            };
        }
        catch (Exception error)
        {
            try
            {
                Close(client, state.MbsPath);
                File.Copy(backup, state.MbsPath, true);
                if (!Hash(state.MbsPath).Equals(state.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored MbsDoc hash differs from the input");
                File.Delete(backup);
            }
            catch (Exception rollback)
            {
                throw new ApiException(500, "MULTIBOARD_ROLLBACK_FAILED", "System apply and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup });
            }
            throw new ApiException(422, "MULTIBOARD_SYSTEM_ROLLED_BACK", "System apply failed; the MbsDoc was restored byte-identical.", new
            {
                error = error is ApiException api ? api.Code + ": " + api.Message : error.GetType().Name + ": " + error.Message,
                details = (error as ApiException)?.Details,
                at = error is ApiException ? null : error.StackTrace?.Split('\n').Select(line => line.Split(" in ")[0].Trim()).Where(line => line.Length > 0).Take(8).ToArray(),
                steps,
                ms = clock.ElapsedMilliseconds
            });
        }
    }

    /// <summary>
    /// <c>multiboard.erc.check</c>: Altium's own Run ERC of the MbsDoc (Design menu; process WorkspaceManager:RunERC with
    /// ObjectKind=Document on the focused system document), plus the PrjMbd compile violations. Read-only: the MbsDoc and
    /// PrjMbd bytes and the document's modified flag are checked before and after. Any modal fails the job closed
    /// (no dialog policy is opened).
    /// </summary>
    internal static object Erc(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.erc.check params", "project_path", "max_messages");
        var max = parameters.TryGetProperty("max_messages", out var m) && m.ValueKind == JsonValueKind.Number ? Math.Clamp(m.GetInt32(), 0, 500) : 50;
        // SIGNIN-PRE3: both window-free preflights run on the requested PrjMbd file BEFORE any native call (the project load
        // itself may start Altium's server lookup); a focused project is checked right after the lookup, before Run ERC.
        var requested = JsonFields.String(parameters, "project_path");
        if (!string.IsNullOrWhiteSpace(requested))
            ErcPreflight(ServerConfig.Load().RequireAllowedPath(requested));
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        if (!projectPath.EndsWith(".PrjMbd", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PRJMBD_REQUIRED", projectPath);
        if (string.IsNullOrWhiteSpace(requested))
            ErcPreflight(projectPath);
        var mbsPath = MultiBoardProjectActions.SystemDocument(project);
        // Run ERC opens the child PrjPcb projects it checks; lease them (and their files) up front like multiboard.compare does.
        var children = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(value => value is not null && value.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)).Select(value => value!).ToArray();
        AutomationModule.LeaseDocumentPaths([projectPath, mbsPath, .. children, .. MultiBoardProjectActions.ChildFiles(children)]);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sha = Hash(mbsPath);
        var projectSha = Hash(projectPath);
        var wasOpen = IClientHelper.GetDocumentByPath(client, mbsPath) is not null;
        // Run ERC opens the child documents it checks (live 26.12: two); they are closed again when unmodified, else leased.
        var openBefore = new HashSet<string>(WorkActions.OpenDocumentPaths(client), StringComparer.OrdinalIgnoreCase);
        var (_, _, document) = Open(client, mbsPath);
        var wasModified = document.GetModified();
        MessageDelta delta;
        bool modifiedAfter;
        System.Text.Json.Nodes.JsonObject dependencies;
        try
        {
            var before = AltiumMessageCapture.Capture();
            var arguments = "ObjectKind=Document";
            NativeProcessPolicy.Dispatch(client, "WorkspaceManager:RunERC", ref arguments, IClientHelper.GetCurrentView(client));
            SettleOpenDocuments(client);
            delta = AltiumMessageCapture.Diff(before, AltiumMessageCapture.Capture()).Delta;
            modifiedAfter = document.GetModified();
            if (modifiedAfter && !wasModified)
                document.SetModified(false);
        }
        finally
        {
            dependencies = CloseOpenedDependencies(client, mbsPath, openBefore);
        }
        var violations = Enumerable.Range(0, project.DM_ViolationCount()).Select(index => IProjectHelper.DM_Violations(project, index)).Where(v => v is not null)
            .Select(v => new { level = (int)v!.Internal_DM_ErrorLevel(), kind = ProjectOptionsActions.ErrorKindName((int)v.Internal_DM_ErrorKind()), descriptor = v.DM_DescriptorString() }).ToArray();
        if (!wasOpen)
            Close(client, mbsPath);
        if (!Hash(mbsPath).Equals(sha, StringComparison.OrdinalIgnoreCase) || !Hash(projectPath).Equals(projectSha, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", "multiboard.erc.check changed the MbsDoc or PrjMbd bytes.", new { mbsdoc = mbsPath, project_path = projectPath });
        var messages = delta.Added.Select(x => new { severity = x.Severity, text = x.Text, document = x.Document, source = x.Source }).ToArray();
        var errors = messages.Count(x => x.severity is "error" or "fatal");
        var warnings = messages.Count(x => x.severity == "warning");
        return new
        {
            status = errors > 0 || violations.Any(v => v.level >= 2) ? "errors" : warnings > 0 || violations.Length > 0 ? "warnings" : "clean",
            project_path = projectPath,
            mbsdoc = mbsPath,
            sha256 = sha,
            message_count = messages.Length,
            by_severity = delta.AddedBySeverity,
            messages = messages.Take(max).ToArray(),
            messages_truncated = messages.Length > max || delta.AddedTruncated,
            violation_count = violations.Length,
            violations = violations.Take(max).ToArray(),
            modified_flag_restored = modifiedAfter && !wasModified,
            opened_documents = dependencies,
            ms = clock.ElapsedMilliseconds,
            route = "WorkspaceManager:RunERC (ObjectKind=Document) on the focused MbsDoc + Messages panel delta + IProject.DM_Violations",
            authority = "Altium Run ERC of the system document (Design > Run ERC); messages are the rows it added to the Messages panel"
        };
    }

    /// <summary>SIGNIN-PRE3 preflights for Run ERC of a PrjMbd (file reads only, no native call): (a) every child .PrjPcb
    /// listed by the PrjMbd exists (else MULTIBOARD_CHILD_PROJECT_MISSING), (b) OWNER H244: a Workspace-linked PrjMbd or
    /// child runs only when Altium reads signed in (else ALTIUM_SIGN_IN_REQUIRED, subtype preflight). Paths that are not
    /// an existing .PrjMbd are left to the project lookup (PROJECT_FILE_NOT_FOUND / PRJMBD_REQUIRED).</summary>
    private static void ErcPreflight(string prjMbdPath)
    {
        if (!prjMbdPath.EndsWith(".PrjMbd", StringComparison.OrdinalIgnoreCase) || !File.Exists(prjMbdPath))
            return;
        const string action = "multiboard.erc.check";
        var text = File.ReadAllText(prjMbdPath);
        MultiBoardPreflightCore.RequireChildProjects(action, prjMbdPath, text, File.Exists);
        var children = MultiBoardPreflightCore.ChildProjectPaths(text).Select(child => MultiBoardPreflightCore.ResolveWindowsPath(prjMbdPath, child));
        MultiBoardPreflightCore.RequireSignInForLinkedProjects(action, [(prjMbdPath, text), .. children.Select(child => (child, File.ReadAllText(child)))], ReadSignInState);
    }

    /// <summary>The window-free sign-in state read (private overlay, SIGNIN-PRE2B read path); without it the state is
    /// Unavailable and a linked project is refused (fail closed).</summary>
    internal static SignInRead ReadSignInState() =>
        ReOverlay.Current?.SignIn?.ReadServerState() ?? new SignInRead(SignInReadState.Unavailable, false, false, "the sign-in state reader is not in this build");

    // Pump messages until the open-document set is stable for three rounds (max ~3 s): Run ERC may open child projects late.
    private static void SettleOpenDocuments(IClient client)
    {
        var stable = 0;
        var last = -1;
        for (var round = 0; round < 30 && stable < 3; round++)
        {
            System.Windows.Forms.Application.DoEvents();
            System.Threading.Thread.Sleep(100);
            var count = WorkActions.OpenDocumentPaths(client).Length;
            stable = count == last ? stable + 1 : 0;
            last = count;
        }
    }

    private sealed record SystemStateData(IProject Project, string ProjectPath, string MbsPath, string Sha256, Desired Desired,
        IReadOnlyList<ExistingModule> Modules, IReadOnlyList<ExistingConnection> Connections, Dictionary<string, string[]> ChildConnectors,
        Func<string, string> FullPath, Result Result, string PlanHash, string[] Children, JsonElement[] PendingImport);

    private static SystemStateData SystemState(IClient client, JsonElement parameters)
    {
        var desired = Parse(parameters);
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        if (!projectPath.EndsWith(".PrjMbd", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PRJMBD_REQUIRED", projectPath);
        var mbsPath = MultiBoardProjectActions.SystemDocument(project);
        AutomationModule.LeaseDocumentPaths([projectPath, mbsPath]);
        var folder = Path.GetDirectoryName(mbsPath)!;
        string FullPath(string value) => Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(folder, value));
        var children = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(value => value is not null && value.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)).Select(value => Path.GetFullPath(value!)).ToArray();
        foreach (var module in desired.Modules)
        {
            var child = FullPath(module.ChildProject);
            ServerConfig.Load().RequireAllowedPath(child);
            if (!children.Contains(child, StringComparer.OrdinalIgnoreCase))
                throw new ApiException(409, "MULTIBOARD_SYSTEM_CHILD_NOT_IN_PROJECT", $"Module {module.Designator}: {child} is not a child project of the PrjMbd (add it first, e.g. multiboard.project.create).", new { module = module.Designator, child_project = child, children });
            if (module.BoardFile is not null && !File.Exists(FullPath(module.BoardFile)))
                throw new ApiException(404, "MULTIBOARD_SYSTEM_BOARD_NOT_FOUND", FullPath(module.BoardFile), new { module = module.Designator });
        }
        AutomationModule.LeaseDocumentPaths(children);
        var connectors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in desired.Modules.Select(m => FullPath(m.ChildProject)).Distinct(StringComparer.OrdinalIgnoreCase))
            connectors[child] = ChildConnectors(child);
        var sha = Hash(mbsPath);
        var (modules, connections, _) = SystemReadback(client, mbsPath);
        if (!Hash(mbsPath).Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", mbsPath);
        var result = Diff(desired, modules, connections, FullPath, connectors);
        // Import differences already pending (existing modules whose child changed): apply leaves them, the plan reports and hashes them.
        var pending = MultiBoardProjectActions.ImportDifferences(client, project, mbsPath).Select(d => JsonSerializer.SerializeToElement(d, JsonOptions.Default)).ToArray();
        var warnings = result.Warnings.ToList();
        if (pending.Length > 0)
            warnings.Add($"{pending.Length} import difference(s) are pending for modules already on the sheet; apply leaves them (multiboard.project.import applies them).");
        var listed = desired.Modules.Select(m => m.Designator).ToHashSet(StringComparer.Ordinal);
        var unlisted = modules.Where(m => !listed.Contains(m.Designator)).ToArray();
        if (unlisted.Length > 0 && result.Changes.Any(c => c.Object == "module"))
        {
            // The overlap check is advisory: a missing or failing ModuleRects route leaves it "not checked", never fails the plan.
            string? routeFailure = null;
            var rects = ReOverlay.Current?.MultiBoard?.SystemRoute is { } route ? TryModuleRects(() => route.ModuleRects(client, mbsPath), out routeFailure) : null;
            if (rects is null)
                warnings.Add($"New modules are not checked for overlap with modules not listed in the request ({string.Join(", ", unlisted.Select(m => m.Designator))})"
                    + (routeFailure is null ? "." : $": the module-outline read failed ({routeFailure})."));
            else
                warnings.AddRange(OverlapWarnings(desired, result, rects.Where(r => !listed.Contains(r.Designator))));
        }
        result = result with { Warnings = [.. warnings] };
        var pendingIds = pending.Select(d => d.GetProperty("difference_id").GetString() ?? "").ToArray();
        return new SystemStateData(project, projectPath, mbsPath, sha, desired, modules, connections, connectors, FullPath, result,
            MultiBoardSystemPlan.Hash(sha, desired, result, FullPath, connectors, pendingIds), children, pending);
    }

    /// <summary>ModuleRects for the plan's advisory overlap check: null (with the reason) when the route throws.</summary>
    internal static List<(string Designator, double[] Rect)>? TryModuleRects(Func<object> read, out string? failure)
    {
        failure = null;
        try { return RectList(read()); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            failure = ex is ApiException api ? $"{api.Code}: {api.Message}" : ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }

    /// <summary>The overlay's module rectangles as (designator, x, y, width, height); null when the shape is not readable.</summary>
    private static List<(string Designator, double[] Rect)>? RectList(object rects)
    {
        try
        {
            var list = new List<(string, double[])>();
            foreach (var item in JsonSerializer.SerializeToElement(rects, JsonOptions.Default).EnumerateArray())
                list.Add((item.GetProperty("designator").GetString() ?? "", item.GetProperty("rect").EnumerateArray().Select(v => v.GetDouble()).ToArray()));
            return list;
        }
        catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or FormatException) { return null; }
    }

    private static object SystemPlanView(SystemStateData state, string status) => new
    {
        status,
        project_path = state.ProjectPath,
        mbsdoc = state.MbsPath,
        sha256 = state.Sha256,
        plan_hash = state.PlanHash,
        change_count = state.Result.Changes.Length,
        changes = state.Result.Changes,
        conflicts = state.Result.Conflicts,
        kept = state.Result.Kept,
        unmanaged = state.Result.Unmanaged,
        warnings = state.Result.Warnings,
        pending_import = state.PendingImport.Length,
        child_connectors = state.ChildConnectors,
        notes = new[]
        {
            "Positions and sizes apply when a module is created; an existing module is never moved, resized or rebound.",
            "A new module whose child project has no connectors is created without entries (listed under warnings).",
            "Module entries come from the child project's components with the parameter System=Connector (Import from child projects)."
        },
        authority = "multiboard.inspect readback + compiled child projects (System=Connector parts); Altium-free diff (MultiBoardSystemPlan)"
    };

    /// <summary>Closed-document readback through <see cref="Inspect"/>: modules (source as a full path, entry designators)
    /// and connections (endpoints as module.entry, kind without the "sdct" prefix).</summary>
    private static (List<ExistingModule> Modules, List<ExistingConnection> Connections, string Sha256) SystemReadback(IClient client, string mbsPath)
    {
        var wasOpen = IClientHelper.GetDocumentByPath(client, mbsPath) is not null;
        var inspect = JsonSerializer.SerializeToElement(Inspect(client, JsonSerializer.SerializeToElement(new { path = mbsPath }, JsonOptions.Default)), JsonOptions.Default);
        if (!wasOpen)
            Close(client, mbsPath);
        var folder = Path.GetDirectoryName(mbsPath)!;
        var modules = new List<ExistingModule>();
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);   // module entry id -> module.entry
        foreach (var module in inspect.GetProperty("modules").EnumerateArray())
        {
            var designator = module.GetProperty("designator").GetString() ?? "";
            var source = module.TryGetProperty("source", out var s) ? s.GetString() : null;
            var entries = new List<string>();
            if (module.TryGetProperty("entries", out var list))
                foreach (var entry in list.EnumerateArray())
                {
                    var name = entry.GetProperty("designator").GetString() ?? "";
                    entries.Add(name);
                    if (entry.GetProperty("id").GetString() is { Length: > 0 } id)
                        owner[id] = designator + "." + name;
                }
            modules.Add(new ExistingModule(designator, module.TryGetProperty("title", out var t) ? t.GetString() : null,
                string.IsNullOrWhiteSpace(source) ? null : Path.GetFullPath(Path.IsPathRooted(source) ? source : Path.Combine(folder, source)), [.. entries],
                module.TryGetProperty("board_file", out var b) && b.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(b.GetString()) ? Path.GetFullPath(Path.IsPathRooted(b.GetString()!) ? b.GetString()! : Path.Combine(folder, b.GetString()!)) : null));
        }
        var connections = new List<ExistingConnection>();
        foreach (var connection in inspect.GetProperty("connections").EnumerateArray())
        {
            var ends = new List<string>();
            if (connection.TryGetProperty("endpoints", out var endpoints))
                foreach (var end in endpoints.EnumerateArray())
                    if (end.TryGetProperty("id", out var id) && owner.TryGetValue(id.ToString(), out var name) && !ends.Contains(name))
                        ends.Add(name);
            if (connection.TryGetProperty("entry_ends", out var publicEnds))
                foreach (var end in publicEnds.EnumerateArray())
                    foreach (var field in new[] { "mated_id", "id" })
                        if (end.TryGetProperty(field, out var id) && id.GetString() is { } key && owner.TryGetValue(key, out var name) && !ends.Contains(name))
                            ends.Add(name);
            var kind = connection.TryGetProperty("connection_type", out var k) ? k.GetString() : null;
            if (kind is not null && kind.StartsWith("sdct", StringComparison.Ordinal))
                kind = kind[4..].ToLowerInvariant();
            connections.Add(new ExistingConnection(connection.TryGetProperty("designator", out var d) ? d.GetString() : null, [.. ends], kind));
        }
        return (modules, connections, inspect.GetProperty("sha256").GetString() ?? "");
    }

    /// <summary>Connector designators of a child project: its compiled parts with the parameter System=Connector
    /// (physical and logical designators), the components Import from child projects turns into module entries.</summary>
    private static string[] ChildConnectors(string childPath)
    {
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = childPath }, JsonOptions.Default));
        if (!WorkspaceActions.CompileLeased(project))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", childPath);
        var flattened = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", childPath);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < flattened.DM_PartCount(); index++)
        {
            if (flattened.Internal_DM_Parts(index) is not IPart part)
                continue;
            var connector = Enumerable.Range(0, part.DM_ParameterCount()).Select(p => part.DM_Parameters(p))
                .Any(p => p is not null && string.Equals(p.DM_Name(), "System", StringComparison.OrdinalIgnoreCase) && string.Equals((p.DM_Value() ?? p.DM_RawText() ?? "").Trim(), "Connector", StringComparison.OrdinalIgnoreCase));
            if (!connector)
                continue;
            foreach (var name in new[] { part.DM_PhysicalDesignator(), part.DM_LogicalDesignator() })
                if (!string.IsNullOrWhiteSpace(name))
                    names.Add(name);
        }
        return [.. names];
    }

    /// <summary>Bind each new module to its child project with Altium's own binding on the module drawing object
    /// (IModuleDrawingObject.SetSource / SetBoard: source type Local, path relative to the MbsDoc, SourceId), then save.</summary>
    private static object BindModules(IClient client, string mbsPath, IReadOnlyList<Module> modules)
    {
        var context = Open(client, mbsPath);
        if (context.ServerDocument is null)
            throw new ApiException(422, "MULTIBOARD_SERVER_DOCUMENT_UNAVAILABLE", mbsPath);
        var folder = Path.GetDirectoryName(mbsPath)!;
        var drawing = (Call(context.ServerDocument, "GetAllDrawingObjects") as System.Collections.IEnumerable)?.Cast<object>().ToArray()
            ?? throw new ApiException(422, "MULTIBOARD_DRAWING_OBJECTS_UNAVAILABLE", mbsPath);
        var bound = new List<object>();
        foreach (var module in modules)
        {
            var target = drawing.OfType<Rt_SystemDesign.IModuleDrawingObject>().FirstOrDefault(item => string.Equals(item.GetDesignator()?.GetValue(), module.Designator, StringComparison.Ordinal))
                ?? throw new ApiException(422, "MULTIBOARD_DRAWING_MODULE_NOT_FOUND", module.Designator);
            var child = Path.GetFullPath(Path.IsPathRooted(module.ChildProject) ? module.ChildProject : Path.Combine(folder, module.ChildProject));
            target.SetSource(Path.GetRelativePath(folder, child));
            var board = module.BoardFile is null
                ? target.GetBoards()?.FirstOrDefault() ?? throw new ApiException(422, "MULTIBOARD_SYSTEM_CHILD_HAS_NO_BOARD", child, new { module = module.Designator })
                : Path.GetRelativePath(folder, Path.GetFullPath(Path.IsPathRooted(module.BoardFile) ? module.BoardFile : Path.Combine(folder, module.BoardFile)));
            var settable = target.CanSetBoard();
            if (settable)
                target.SetBoard(board);
            else if (module.BoardFile is not null)
                throw new ApiException(422, "MULTIBOARD_SYSTEM_BOARD_NOT_SETTABLE", $"Module {module.Designator}: Altium does not allow setting the requested board_file on this module.", new { module = module.Designator, board_file = module.BoardFile });
            bound.Add(new { module = module.Designator, source = target.GetSource(), board = target.GetBoard(), board_set = settable });
        }
        System.Windows.Forms.Application.DoEvents();
        SaveInPlace(client, mbsPath);
        return bound;
    }
}

/// <summary>The overlay half of multiboard.system.apply: module and connection creation on the system sheet (no public
/// route creates them). Each call opens the MbsDoc, makes its change, saves through the document and closes it; a
/// failure leaves the caller to restore its backup.</summary>
internal interface IMultiBoardSystemRe
{
    /// <summary>Check that the running Altium offers everything the route uses; returns what is missing (empty = ready).
    /// Changes nothing.</summary>
    IReadOnlyList<string> Canary(IClient client, string mbsPath);
    object CreateModules(IClient client, string mbsPath, IReadOnlyList<MultiBoardSystemPlan.Module> modules);
    object CreateConnections(IClient client, string mbsPath, IReadOnlyList<MultiBoardSystemPlan.Connection> connections);
    /// <summary>Module rectangles as a list of { designator, rect: [x, y, width, height] } in sheet units (designators may repeat).</summary>
    object ModuleRects(IClient client, string mbsPath);
}
