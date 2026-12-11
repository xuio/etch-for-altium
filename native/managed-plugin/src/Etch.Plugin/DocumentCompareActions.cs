using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altium.WorkspaceManager.DataModel;
using Altium.WorkspaceManager.Differences;
using Differences.Interfaces;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// <c>project.documents.compare</c>: Altium's own document comparator (the engine behind Project >
/// Show Physical Differences) between two documents of one kind, SchDoc vs SchDoc or PcbDoc vs
/// PcbDoc, through the public typed <c>IWSM_ProjectHelper.DoCompare(document1, document2, ...)</c>; the
/// modal document chooser is never opened. <c>mode=physical</c> (default) passes null projects and
/// eCompareOnlyPhysical, so Altium runs its document-to-document comparators; <c>mode=logical</c> passes
/// both projects and eCompareOnly, Altium's project-vs-project netlist synchronizer (live: it ignores the
/// two documents, so a floating net label or an overlay text gives 0 differences). <c>identical</c> comes
/// only from the difference count: DoCompare returns true only after edit/ECO steps. Read-only: both
/// projects are compiled (as design.sync.check does), no ECO is created or executed, and every
/// document and project file is hashed before and after (a change fails the call with
/// COMPARE_MUTATED_FILE). Compact by default: one row per difference; <c>detail=true</c> returns the
/// full typed records of <see cref="PcbEcoActions.Describe"/>. Project vs PCB stays design.sync.check.
/// </summary>
internal static class DocumentCompareActions
{
    internal const string Schema = "org.etch.project-documents-compare";
    internal const string Version = "1.3.0";
    private const int DefaultMaxRows = 200;
    private const int MaxRowsCeiling = 5000;

    internal static object Compare(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.documents.compare params", "first_path", "second_path", "first_project_path", "second_project_path", "report_path", "detail", "max_rows", "mode");
        JsonFields.Require(parameters, "first_path", "second_path", "first_project_path");
        var config = ServerConfig.Load();
        var firstPath = config.RequireAllowedPath(JsonFields.String(parameters, "first_path")!);
        var secondPath = config.RequireAllowedPath(JsonFields.String(parameters, "second_path")!);
        var firstProjectPath = config.RequireAllowedPath(JsonFields.String(parameters, "first_project_path")!);
        var secondProjectPath = JsonFields.String(parameters, "second_project_path") is string second ? config.RequireAllowedPath(second) : firstProjectPath;
        var detail = JsonFields.Bool(parameters, "detail", false);
        var maxRows = JsonFields.Int(parameters, "max_rows", DefaultMaxRows);
        var mode = JsonFields.String(parameters, "mode") ?? "physical";
        if (mode is not ("physical" or "logical"))
            throw new ApiException(400, "COMPARE_MODE_INVALID", "mode must be physical (document comparators, default) or logical (project netlist compare).", new { mode });
        var physical = mode == "physical";
        if (maxRows < 1 || maxRows > MaxRowsCeiling)
            throw new ApiException(400, "COMPARE_MAX_ROWS_INVALID", $"max_rows must be 1..{MaxRowsCeiling}.", new { max_rows = maxRows });
        var kind = Kind(firstPath);
        if (kind is null || Kind(secondPath) != kind)
            throw new ApiException(409, "COMPARE_DOCUMENT_KIND_UNSUPPORTED", "project.documents.compare takes two .SchDoc or two .PcbDoc paths; project vs PCB is design.sync.check.",
                new { first_path = firstPath, second_path = secondPath });
        if (Path.GetFullPath(firstPath).Equals(Path.GetFullPath(secondPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "COMPARE_SAME_DOCUMENT", "first_path and second_path are the same document.", new { path = firstPath });
        foreach (var path in new[] { firstPath, secondPath, firstProjectPath, secondProjectPath })
            if (!File.Exists(path))
                throw new ApiException(404, "FILE_NOT_FOUND", path);
        var report = JsonFields.String(parameters, "report_path");
        var reportPath = report is null ? PcbEcoActions.DefaultPreviewReportPath(firstPath) : config.RequireAllowedPath(report);
        OutputFolderCore.RefuseDesignFile(reportPath, "report_path");

        // Compile rewrites <stem>.PrjPcbStructure (RECOVER1, par8: c\B only), which a hash check of the four
        // inputs never saw: the project side files are snapshotted and restored, every other file is guarded.
        var guard = ProjectFileGuard.Capture([firstPath, secondPath, firstProjectPath, secondProjectPath], [firstProjectPath, secondProjectPath]);
        ProjectFileGuard.Outcome? settled = null;
        // RECOVER1C (par8, 00:20): compile leaves a project the compare loaded itself modified; the job lifecycle then
        // closed it through Altium's save prompt ("Confirm", No/Yes) and the project rewrote <stem>.PrjPcbStructure
        // after Settle. Projects this action loads are closed here, unsaved and before Settle, through the API (no prompt
        // can appear); projects registered before the action are never closed or saved by this code.
        var openedByAction = ProjectFileGuard.OpenedByAction([firstProjectPath, secondProjectPath], RegisteredProjects());
        StepBegin();
        var closedProjects = new List<string>();
        var releasedDocuments = new List<string>();
        var closeFailures = new List<object>();
        object result;
        try
        {
        AutomationModule.LeaseDocumentPaths([firstPath, secondPath]);
        Step("resolve_a");
        var projectA = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = firstProjectPath }, JsonOptions.Default));
        Step("resolve_b");
        var projectB = string.Equals(firstProjectPath, secondProjectPath, StringComparison.OrdinalIgnoreCase)
            ? projectA
            : WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = secondProjectPath }, JsonOptions.Default));
        // Live (Altium 26, par5): with both documents in ONE project, DoCompare raises a modal "Error"
        // message box on Altium's main thread and never returns (identical copies and two different
        // PcbDocs alike, size irrelevant); the job cannot be cancelled. Refuse before anything native.
        if (ReferenceEquals(projectA, projectB))
            throw new ApiException(409, "COMPARE_SAME_PROJECT_UNSUPPORTED",
                "Altium's document comparator raises a modal error when both documents belong to one project. Put the second document in another project (copy the project folder) and pass that project as second_project_path.",
                new { first_project_path = firstProjectPath, second_project_path = secondProjectPath, first_path = firstPath, second_path = secondPath });
        // Every logical document of both projects, hashed before anything compiles.
        guard.Guard(LogicalPaths(projectA).Concat(LogicalPaths(projectB)));
        Step("sources_a");
        using (var loadedA = new PcbEcoActions.SchematicSourcesLoaded(client, projectA))
        using (var loadedB = StepThen("sources_b", () => ReferenceEquals(projectA, projectB) ? null : new PcbEcoActions.SchematicSourcesLoaded(client, projectB)))
        {
            // RECOVER1E (par8 cxt3): the save Confirm (TMessageForm "Confirm", No/Yes, content sha256:9c89d78d...85ea5)
            // appears 0.28 s into DoCompare, after both compiles: the compile leaves project documents modified and
            // DoCompare asks to save them. The compare is read-only, so only the flags the compile itself set are
            // cleared before DoCompare (documents modified before the action keep their flag).
            var modifiedBefore = ModifiedOpen(client, projectA, projectB);
            Step("compile_a");
            Compile(projectA, "first_project_path");
            Step("compile_b");
            if (!ReferenceEquals(projectA, projectB))
                Compile(projectB, "second_project_path");
            var compileDirty = ModifiedOpen(client, projectA, projectB).Where(path => !modifiedBefore.Contains(path)).ToArray();
            foreach (var path in compileDirty)
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
            Step("compile_done cleared=" + compileDirty.Length);
            var documentA = Document(projectA, firstPath, "first_path");
            var documentB = Document(projectB, secondPath, "second_path");
            IDifferenceService service = DifferenceServiceFactory.DifferenceService;
            var differences = service.CreateDocumentDifferenceManager();
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            if (File.Exists(reportPath))
                File.Delete(reportPath);
            Step("do_compare");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            // Physical: null projects select Prepare_DocumentToDocument (the documents themselves are
            // compared); with projects Altium replaces both documents by the flattened project netlists.
            var compareMode = physical ? AltiumEnum.Value<TCompareMode>("eCompareOnlyPhysical") : AltiumEnum.Value<TCompareMode>("eCompareOnly");
            var returned = new ProjectHelper().DoCompare((RT_Workspace.IDocument)documentA, (RT_Workspace.IDocument)documentB,
                physical ? null : (RT_Workspace.IProject)projectA, physical ? null : (RT_Workspace.IProject)projectB, compareMode, reportPath, string.Empty, differences);
            var compareMs = timer.Elapsed.TotalMilliseconds;
            Step("compare_returned");
            var items = PcbEcoActions.Describe(differences, service);
            var records = JsonSerializer.SerializeToElement(items, JsonOptions.Default).EnumerateArray().ToArray();
            // The verdict comes only from the differences; the raw return value is not a compare result.
            var differenceCount = records.Length;
            // Altium writes the report only when differences exist; differences without a report = failure.
            if (differenceCount > 0 && !File.Exists(reportPath))
                throw new ApiException(500, "COMPARE_REPORT_MISSING", "Altium reported differences but wrote no compare report.",
                    new { report_path = reportPath, difference_count = differenceCount, compare_mode = mode });
            var byKind = records.GroupBy(item => item.GetProperty("kind").GetString() ?? "")
                .OrderBy(group => group.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count());
            var rows = new List<object?[]>();
            foreach (var item in records)
            {
                if (rows.Count >= maxRows)
                    break;
                var id = item.GetProperty("difference_id").GetString() ?? string.Empty;
                var fields = item.GetProperty("semantic_fields");
                rows.Add([id.Length > 12 ? id.Substring(0, 12) : id, Short(item.GetProperty("kind").GetString()), Name(fields, "object1_"), Name(fields, "object2_"), item.GetProperty("tree_descriptor").GetString()]);
            }
            result = new
            {
                schema = Schema,
                version = Version,
                document_kind = kind,
                first_path = firstPath,
                second_path = secondPath,
                first_project_path = firstProjectPath,
                second_project_path = secondProjectPath,
                first_sha256 = guard.HashBefore(firstPath),
                second_sha256 = guard.HashBefore(secondPath),
                compare_mode = mode,
                identical = differenceCount == 0,
                difference_count = differenceCount,
                by_kind = byKind,
                columns = new[] { "id", "kind", "first", "second", "descriptor" },
                rows = detail ? null : rows,
                truncated = !detail && records.Length > maxRows,
                differences = detail ? items : null,
                comparison_returned = returned,
                report_path = File.Exists(reportPath) ? reportPath : null,
                compare_ms = compareMs,
                authority = physical
                    ? "IWSM_ProjectHelper.DoCompare(document1, document2, null, null, eCompareOnlyPhysical) + typed IDifference descriptors; document comparators, no ECO created"
                    : "IWSM_ProjectHelper.DoCompare(document1, document2, project1, project2, eCompareOnly) + typed IDifference descriptors; project netlist compare, projects compiled, no ECO created",
                read_only = true
            };
        }
        }
        finally
        {
            Step("sources_released");
            // Runs on failure paths too: a failed compile must not leave rewritten side files behind. Close first:
            // closing a project may write its side files, which Settle then restores.
            foreach (var path in openedByAction)
            {
                try
                {
                    if (CloseUnsaved(client, path) is { } released)
                    {
                        closedProjects.Add(path);
                        releasedDocuments.AddRange(released);
                    }
                }
                catch (Exception error)
                {
                    closeFailures.Add(new { project_path = path, code = (error as ApiException)?.Code ?? error.GetType().Name });
                }
            }
            Step("settle");
            settled = guard.Settle();
            Step("settled");
        }
        if (!settled.Clean)
            throw new ApiException(500, "COMPARE_MUTATED_FILE", "Compare-only document comparison changed project file bytes.",
                new { changed = settled.Changed, unrestorable = settled.Unrestorable, restored = settled.Restored, removed = settled.Removed });
        if (closeFailures.Count > 0)
            throw new ApiException(500, "COMPARE_PROJECT_CLOSE_FAILED", "A project the comparison loaded itself did not close unsaved.", new { failures = closeFailures });
        var restoredFiles = settled.Restored.Concat(settled.Removed).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var reply = JsonSerializer.SerializeToNode(result, JsonOptions.Default)!.AsObject();
        reply["restored_project_files"] = JsonSerializer.SerializeToNode(restoredFiles, JsonOptions.Default);
        reply["closed_projects"] = JsonSerializer.SerializeToNode(closedProjects.Order(StringComparer.OrdinalIgnoreCase).ToArray(), JsonOptions.Default);
        // The released documents are an intentional release for the job lifecycle (OPEN-CLOSE-RECON).
        reply["resource_actuals"] = new JsonObject
        {
            ["document_paths"] = JsonSerializer.SerializeToNode(releasedDocuments.Concat(closedProjects).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(), JsonOptions.Default)
        };
        return reply;
    }

    // RECOVER1E: per-step markers (UTC, millisecond), appended and flushed as each step STARTS, so a step that blocks
    // on a modal is still visible when the reply is null. One file per job: <instance root>/step-markers/compare.log,
    // rewritten at the start of every comparison. Marker failures never fail the comparison.
    private static string MarkerPath => Path.Combine(ServerConfig.Root, "step-markers", "compare.log");

    private static void StepBegin()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            File.WriteAllText(MarkerPath, $"{DateTime.UtcNow:HH:mm:ss.fff} begin\n");
        }
        catch (Exception) { }
    }

    private static void Step(string name)
    {
        try { File.AppendAllText(MarkerPath, $"{DateTime.UtcNow:HH:mm:ss.fff} {name}\n"); }
        catch (Exception) { }
    }

    private static T StepThen<T>(string name, Func<T> value)
    {
        Step(name);
        return value();
    }

    private static HashSet<string> ModifiedOpen(IClient client, IProject projectA, IProject projectB) =>
        new[] { projectA, projectB }.Distinct().SelectMany(project => LogicalPaths(project).Append(project.DM_ProjectFullPath()))
            .Where(path => IClientHelper.GetDocumentByPath(client, path) is { } open && open.GetModified())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> RegisteredProjects()
    {
        var workspace = WorkspaceActions.GetWorkspace();
        return Enumerable.Range(0, workspace.DM_ProjectCount()).Select(index => IWorkspaceHelper.DM_Projects(workspace, index)?.DM_ProjectFullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!).ToArray();
    }

    /// <summary>Close a project this action loaded itself without saving: clear the modified flag of the project
    /// document and of its open members (the comparison is read-only, so the flag only reflects this action's
    /// compile), then typed workspace.close_project (which refuses a modified document, so no save prompt can appear).
    /// Returns the released document paths, or null when the project is no longer registered.</summary>
    private static string[]? CloseUnsaved(IClient client, string projectPath)
    {
        var workspace = WorkspaceActions.GetWorkspace();
        var project = Enumerable.Range(0, workspace.DM_ProjectCount()).Select(index => IWorkspaceHelper.DM_Projects(workspace, index))
            .FirstOrDefault(value => value is not null && string.Equals(value.DM_ProjectFullPath(), projectPath, StringComparison.OrdinalIgnoreCase));
        if (project is null)
            return null;
        Step("set_modified " + Path.GetFileName(Path.GetDirectoryName(projectPath)));
        foreach (var path in LogicalPaths(project).Append(projectPath))
            if (IClientHelper.GetDocumentByPath(client, path) is { } open && open.GetModified())
                open.SetModified(false);
        Step("close_project " + Path.GetFileName(Path.GetDirectoryName(projectPath)));
        var closed = JsonSerializer.SerializeToNode(WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default)), JsonOptions.Default);
        return (closed?["resource_actuals"]?["document_paths"] as JsonArray)?.Select(value => value?.GetValue<string>()).Where(value => !string.IsNullOrEmpty(value)).Select(value => value!).ToArray() ?? [];
    }

    private static IEnumerable<string> LogicalPaths(IProject project) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!).ToArray();

    private static string? Short(string? kind) => kind is not null && kind.StartsWith("eDifference_", StringComparison.Ordinal) ? kind.Substring("eDifference_".Length) : kind;

    /// <summary>Compact name of one side of a difference (object1_* = first document, object2_* = second):
    /// designator, net name or name; null when the side has no object.</summary>
    private static string? Name(JsonElement fields, string prefix)
    {
        if (fields.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var key in new[] { "designator", "net_name", "name", "class_name", "pin", "parameter_name" })
            if (fields.TryGetProperty(prefix + key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                return text;
        foreach (var property in fields.EnumerateObject())
            if (property.Name.StartsWith(prefix, StringComparison.Ordinal) && !property.Name.EndsWith("unique_id", StringComparison.Ordinal) && property.Value.ValueKind == JsonValueKind.String)
                return property.Value.GetString();
        return null;
    }

    private static string? Kind(string path) =>
        path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) ? "SCH" : path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) ? "PCB" : null;

    private static void Compile(IProject project, string field)
    {
        project.DM_ClearViolations();
        if (!WorkspaceActions.CompileLeased(project))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", $"The {field} project did not compile before the comparison.", new { field, project_path = project.DM_ProjectFullPath(), violation_count = project.DM_ViolationCount() });
    }

    private static IDocument Document(IProject project, string path, string field) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .FirstOrDefault(value => value is not null && Path.GetFullPath(value.DM_FullPath()).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        ?? throw new ApiException(409, "COMPARE_DOCUMENT_NOT_IN_PROJECT", $"{field} is not a logical document of its project.", new { field, path, project_path = project.DM_ProjectFullPath() });
}
