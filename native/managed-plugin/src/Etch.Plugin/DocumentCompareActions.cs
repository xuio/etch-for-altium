using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    internal const string Version = "1.1.0";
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

        var guarded = new[] { firstPath, secondPath, firstProjectPath, secondProjectPath }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var before = guarded.ToDictionary(path => path, PcbEcoActions.Hash, StringComparer.OrdinalIgnoreCase);
        AutomationModule.LeaseDocumentPaths([firstPath, secondPath]);
        var projectA = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = firstProjectPath }, JsonOptions.Default));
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
        object result;
        using (var loadedA = new PcbEcoActions.SchematicSourcesLoaded(client, projectA))
        using (var loadedB = ReferenceEquals(projectA, projectB) ? null : new PcbEcoActions.SchematicSourcesLoaded(client, projectB))
        {
            Compile(projectA, "first_project_path");
            if (!ReferenceEquals(projectA, projectB))
                Compile(projectB, "second_project_path");
            var documentA = Document(projectA, firstPath, "first_path");
            var documentB = Document(projectB, secondPath, "second_path");
            // Live (Altium 26, par7, F25B/F25C): in physical mode DoCompare opens a modal "Confirm" when the
            // two documents share no object unique id (TOP vs MCU; a TOP.SchDoc holding MCU content), and two
            // copies of one sheet compare without it. Refuse that case here so the modal never opens.
            // F25D: the outcome (id counts or the skip reason) goes to the job progress line and the result.
            DocumentCompareCore.CompareIdCheck? precheck = null;
            if (physical)
            {
                var firstIds = UniqueIds(kind, firstPath, "first", out var firstSkip, out var firstDocumentId);
                var secondIds = UniqueIds(kind, secondPath, "second", out var secondSkip, out var secondDocumentId);
                precheck = DocumentCompareCore.Check(kind, firstIds, secondIds, firstSkip, secondSkip, firstPath, secondPath, firstDocumentId, secondDocumentId);
                JobProgress.Phase(DocumentCompareCore.ProgressText(precheck));
            }
            IDifferenceService service = DifferenceServiceFactory.DifferenceService;
            var differences = service.CreateDocumentDifferenceManager();
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            if (File.Exists(reportPath))
                File.Delete(reportPath);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            // Physical: null projects select Prepare_DocumentToDocument (the documents themselves are
            // compared); with projects Altium replaces both documents by the flattened project netlists.
            var compareMode = physical ? AltiumEnum.Value<TCompareMode>("eCompareOnlyPhysical") : AltiumEnum.Value<TCompareMode>("eCompareOnly");
            var returned = new ProjectHelper().DoCompare((RT_Workspace.IDocument)documentA, (RT_Workspace.IDocument)documentB,
                physical ? null : (RT_Workspace.IProject)projectA, physical ? null : (RT_Workspace.IProject)projectB, compareMode, reportPath, string.Empty, differences);
            var compareMs = timer.Elapsed.TotalMilliseconds;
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
                first_sha256 = before[firstPath],
                second_sha256 = before[secondPath],
                precheck = precheck is null ? null : new { first_unique_ids = precheck.FirstIds, second_unique_ids = precheck.SecondIds, shared_unique_ids = precheck.Shared, skipped = precheck.Skipped, first_document_unique_id = precheck.FirstDocumentId, second_document_unique_id = precheck.SecondDocumentId },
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
        var changed = guarded.Where(path => PcbEcoActions.Hash(path) != before[path]).ToArray();
        if (changed.Length > 0)
            throw new ApiException(500, "COMPARE_MUTATED_FILE", "Compare-only document comparison changed native source bytes.", new { changed });
        return result;
    }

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

    /// <summary>Top-level object unique ids of a loaded document; null when the native document is not
    /// available (the precheck is then skipped, never guessed).</summary>
    private static List<string>? UniqueIds(string kind, string path, string side, out string? skip, out string? documentId)
    {
        skip = null;
        documentId = null;
        var ids = new List<string>();
        if (kind == "SCH")
        {
            var document = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer!, path);
            if (document is null)
            {
                skip = side + "_doc_not_loaded";
                return null;
            }
            // F25E diagnostic: the sheet's own unique id (ISch_Document inherits ISch_BasicObject.GetState_UniqueId).
            documentId = document.GetState_UniqueId();
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(document);
            if (iterator is null)
            {
                skip = side + "_iterator_null";
                return null;
            }
            try
            {
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                    ids.Add(value.GetState_UniqueId() ?? "");
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(document, ref owned); }
            return ids;
        }
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path);
        if (board is null)
        {
            skip = side + "_board_not_loaded";
            return null;
        }
        var boardIterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board);
        if (boardIterator is null)
        {
            skip = side + "_iterator_null";
            return null;
        }
        try
        {
            boardIterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(boardIterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(boardIterator))
                ids.Add(value.GetState_UniqueId() ?? "");
        }
        finally { var owned = boardIterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return ids;
    }

    private static IDocument Document(IProject project, string path, string field) =>
        Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .FirstOrDefault(value => value is not null && Path.GetFullPath(value.DM_FullPath()).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
        ?? throw new ApiException(409, "COMPARE_DOCUMENT_NOT_IN_PROJECT", $"{field} is not a logical document of its project.", new { field, path, project_path = project.DM_ProjectFullPath() });
}
