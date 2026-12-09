using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>One-open, one-compile project review pipeline. All Altium semantics remain delegated to promoted native actions.</summary>
internal static class ProjectReviewActions
{
    internal static object Run(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.review params", "project_path", "pcb_path", "report_path", "design_report_path", "drc_report_path", "sync_report_path", "sync_artifact_path", "visual_directory", "visual_manifest_path", "semantic_artifact_path", "review_queue_path", "review_html_path", "artifact_store_directory", "width", "height", "views", "force", "baseline_ms", "baseline_receipt_hash", "performance_classification", "retain_document_path", "expected_document_count");
        JsonFields.Require(parameters, "project_path", "pcb_path", "report_path", "design_report_path", "drc_report_path", "sync_report_path", "sync_artifact_path", "visual_directory", "visual_manifest_path", "semantic_artifact_path", "review_queue_path", "review_html_path");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var reportPath = JsonPath(config, parameters, "report_path");
        var designReportPath = JsonPath(config, parameters, "design_report_path");
        var drcReportPath = config.RequireAllowedPath(Required(parameters, "drc_report_path"));
        var syncReportPath = config.RequireAllowedPath(Required(parameters, "sync_report_path"));
        var syncArtifactPath = JsonPath(config, parameters, "sync_artifact_path");
        var visualDirectory = config.RequireAllowedPath(Required(parameters, "visual_directory"));
        var visualManifestPath = JsonPath(config, parameters, "visual_manifest_path");
        var semanticArtifactPath = JsonPath(config, parameters, "semantic_artifact_path");
        var reviewQueuePath = JsonPath(config, parameters, "review_queue_path");
        var reviewHtmlPath = config.RequireAllowedPath(Required(parameters, "review_html_path"));
        OutputFolderCore.RefuseDesignFile(reviewHtmlPath, "review_html_path");   // never a design file (native backstop)
        if (!File.Exists(projectPath) || !File.Exists(pcbPath))
            throw new ApiException(404, "PROJECT_REVIEW_SOURCE_MISSING", "Project or PcbDoc is absent.");
        var outputs = new[] { reportPath, designReportPath, drcReportPath, syncReportPath, syncArtifactPath, visualManifestPath, semanticArtifactPath, reviewQueuePath, reviewHtmlPath };
        if (outputs.Distinct(StringComparer.OrdinalIgnoreCase).Count() != outputs.Length || outputs.Any(value => value.Equals(projectPath, StringComparison.OrdinalIgnoreCase) || value.Equals(pcbPath, StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(400, "PROJECT_REVIEW_OUTPUT_COLLISION", "Review outputs must be distinct from each other and native sources.");
        foreach (var path in outputs)
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(visualDirectory);

        var total = Stopwatch.StartNew();
        var phases = new JsonObject();
        var projectBefore = Hash(projectPath);
        var pcbBefore = Hash(pcbPath);
        AutomationModule.ReportActivity("project-review.resolve", "Resolving one native project context");
        var timer = Stopwatch.StartNew();
        var project = WorkspaceActions.ResolveProject(Args(new
        {
            project_path = projectPath
        }));
        phases["resolve_project_ms"] = Elapsed(timer);
        if (!Path.GetFullPath(project.DM_ProjectFullPath()).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", projectPath);
        var schematicBefore = PcbEcoActions.SchematicDocumentHashes(project);
        timer.Restart();
        var pcbDocument = IClientHelper.GetDocumentByPath(client, pcbPath);
        var pcbOpenedByPipeline = false;
        if (pcbDocument is null)
        {
            pcbDocument = IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
            pcbOpenedByPipeline = true;
        }
        phases["open_pcb_ms"] = Elapsed(timer);
        if (pcbDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Project review requires an unmodified PcbDoc.", new
            {
                path = pcbPath
            });

        AutomationModule.ReportActivity("project-review.compile", "Compiling the project exactly once");
        timer.Restart();
        project.DM_ClearViolations();
        if (!WorkspaceActions.CompileLeased(project))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project review compile failed.", new
            {
                violation_count = project.DM_ViolationCount()
            });
        phases["compile_ms"] = Elapsed(timer);
        timer.Restart();
        var snapshot = Node(ProjectSnapshotActions.SnapshotCompiled(client, project)) as JsonObject ?? throw new ApiException(500, "PROJECT_SNAPSHOT_MISSING", "Compiled project snapshot was not returned.");
        phases["snapshot_ms"] = Elapsed(timer);
        var snapshotHash = Required(snapshot, "semantic_hash");
        AssertCompiledSnapshot(project, "snapshot");

        AutomationModule.ReportActivity("project-review.check", "Running native checks against the shared snapshot");
        timer.Restart();
        _ = DesignCheckActions.CheckCompiled(client, project, snapshot, Args(new
        {
            project_path = projectPath,
            pcb_path = pcbPath,
            pcb_bundle_paths = Array.Empty<string>(),
            report_path = designReportPath,
            drc_report_path = drcReportPath,
            eco_report_path = syncReportPath,
            run_drc = true,
            run_eco = true,
            run_mba_validation = false
        }), syncArtifactPath);
        phases["design_check_ms"] = Elapsed(timer);
        AssertCompiledSnapshot(project, "design-check");
        var designReport = Read(designReportPath);
        var syncArtifact = Read(syncArtifactPath);

        AutomationModule.ReportActivity("project-review.capture", "Capturing native views from the unchanged project state");
        timer.Restart();
        var renderFields = new Dictionary<string, object?>
        {
            ["path"] = pcbPath,
            ["output_directory"] = visualDirectory,
            ["manifest_path"] = visualManifestPath,
            ["semantic_artifact_path"] = semanticArtifactPath,
            ["width"] = JsonFields.Int(parameters, "width", 1280),
            ["height"] = JsonFields.Int(parameters, "height", 900),
            ["force"] = JsonFields.Bool(parameters, "force", true),
            ["views"] = parameters.TryGetProperty("views", out var views) ? views.Clone() : JsonSerializer.SerializeToElement(new[] { "2d", "top", "front", "back", "bottom", "isometric" }),
            ["target_label"] = "single-snapshot project review"
        };
        _ = VisualInspectionActions.Inspect(client, JsonSerializer.SerializeToElement(renderFields, JsonOptions.Default));
        phases["captures_ms"] = Elapsed(timer);
        var visualManifest = Read(visualManifestPath);
        AssertCompiledSnapshot(project, "captures");

        AutomationModule.ReportActivity("project-review.queue", "Building the shared-.NET review queue");
        timer.Restart();
        var queue = ProjectReviewCore.BuildQueue(designReport, visualManifest, reviewQueuePath, reviewHtmlPath);
        phases["review_queue_ms"] = Elapsed(timer);
        AssertCompiledSnapshot(project, "review-queue");
        var projectAfter = Hash(projectPath);
        var pcbAfter = Hash(pcbPath);
        var schematicAfter = PcbEcoActions.SchematicDocumentHashes(project);
        var sourceUnchanged = projectBefore == projectAfter && pcbBefore == pcbAfter && schematicBefore.SequenceEqual(schematicAfter, StringComparer.Ordinal);
        if (!sourceUnchanged)
            throw new ApiException(500, "PROJECT_REVIEW_MUTATED_NATIVE_FILES", "Review pipeline changed a native source.", new
            {
                project_before = projectBefore,
                project_after = projectAfter,
                pcb_before = pcbBefore,
                pcb_after = pcbAfter,
                schematic_before = schematicBefore,
                schematic_after = schematicAfter
            });
        if (project.DM_NeedsCompile())
            throw new ApiException(409, "COMPILED_SNAPSHOT_INVALIDATED", "A review phase invalidated the caller-owned compiled project snapshot.");
        var totalMs = Elapsed(total);
        var attributedMs = phases.Select(value => value.Value?.GetValue<long>() ?? 0L).Sum();
        phases["pipeline_overhead_ms"] = Math.Max(0, totalMs - attributedMs);
        phases["total_ms"] = totalMs;

        var messageNode = Object(designReport, "messages");
        var messages = messageNode["messages"] as JsonArray ?? [];
        var drc = Object(designReport, "pcb_drc");
        var render = Object(visualManifest, "render");
        var captures = render["captures"] as JsonArray ?? [];
        var gates = new JsonArray(
            Gate("design-check", designReport["status"]?.GetValue<string>() ?? "unknown", Required(designReport, "content_hash"), designReport["findings"]?.AsArray().Count ?? 0),
            Gate("messages", messages.OfType<JsonObject>().Any(value => value["severity"]?.GetValue<string>() == "error") ? "errors" : "clean", HashNode(messageNode), messages.Count),
            Gate("sync", syncArtifact["difference_count"]?.GetValue<int>() > 0 ? "differences" : "clean", Required(syncArtifact, "content_hash"), syncArtifact["difference_count"]?.GetValue<int>() ?? 0),
            Gate("drc", drc["drc_passed"]?.GetValue<bool>() == true ? "passed" : "violations", Qualified(Required(drc, "report_sha256")), drc["violation_count"]?.GetValue<int>() ?? 0),
            Gate("captures", "captured", Qualified(Hash(visualManifestPath)), captures.Count),
            Gate("review-queue", Required(queue, "status"), Required(queue, "content_hash"), queue["findings"]?.AsArray().Count ?? 0));
        var baseline = JsonFields.Int(parameters, "baseline_ms", 0);
        var performance = new JsonObject
        {
            ["classification"] = JsonFields.String(parameters, "performance_classification") ?? "unclassified",
            ["measured_total_ms"] = totalMs,
            ["baseline_total_ms"] = baseline > 0 ? baseline : null,
            ["delta_ms"] = baseline > 0 ? totalMs - baseline : null,
            ["ratio_basis_points"] = baseline > 0 ? (long)Math.Round(totalMs * 10000.0 / baseline, MidpointRounding.AwayFromZero) : null,
            ["baseline_receipt_hash"] = JsonFields.String(parameters, "baseline_receipt_hash"),
            ["phase_timings_ms"] = phases
        };
        JsonObject? artifactSet = null;
        if (JsonFields.String(parameters, "artifact_store_directory") is string storeDirectory)
        {
            var store = config.RequireAllowedPath(storeDirectory);
            var artifactInputs = new List<(string Path, string MediaType, string LogicalKind)>
            {
                (designReportPath,"application/json","design-check-report"),(drcReportPath,"text/plain","native-drc-report"),(syncReportPath,"text/plain","native-sync-report"),
                (syncArtifactPath,"application/json","sync-artifact"),(visualManifestPath,"application/json","visual-manifest"),(semanticArtifactPath,"application/json","visual-semantics"),
                (reviewQueuePath,"application/json","review-queue"),(reviewHtmlPath,"text/html","review-html")
            };
            foreach (var capture in captures.OfType<JsonObject>())
                if (capture["path"]?.GetValue<string>() is string capturePath)
                    artifactInputs.Add((capturePath, MediaType(capturePath), "native-capture"));
            artifactSet = ArtifactStoreCore.BuildSet(store, artifactInputs);
            ArtifactStoreCore.VerifySet(store, artifactSet);
        }
        var report = new JsonObject
        {
            ["status"] = Required(queue, "status"),
            ["bindings"] = new JsonObject { { "project_sha256", "sha256:" + projectBefore }, { "pcb_sha256", "sha256:" + pcbBefore }, { "schematic_sha256", new JsonArray(schematicBefore.Select(value => (JsonNode?)("sha256:" + value)).ToArray()) }, { "sync_provider_fingerprint", syncArtifact["provider_fingerprint"]?.DeepClone() } },
            ["compiled_snapshot"] = new JsonObject { { "semantic_hash", Qualified(snapshotHash) }, { "needs_compile_after", false }, { "native_violation_count", project.DM_ViolationCount() } },
            ["pipeline"] = new JsonObject { { "project_resolution_count", 1 }, { "compile_count", 1 }, { "pcb_document_open_count", pcbOpenedByPipeline ? 1 : 0 }, { "pcb_document_already_open", !pcbOpenedByPipeline }, { "compiled_snapshot_reused", true }, { "compiled_snapshot_consumers", new JsonArray("messages", "sync", "drc", "captures", "review-queue") }, { "source_unchanged", true }, { "modal_dialog_opened", false }, { "focus_required_for_state_gates", false } },
            ["gates"] = gates,
            ["performance"] = performance,
            ["advisory"] = new JsonObject { { "project_path", projectPath }, { "pcb_path", pcbPath }, { "report_path", reportPath }, { "design_report_path", designReportPath }, { "sync_artifact_path", syncArtifactPath }, { "visual_manifest_path", visualManifestPath }, { "review_queue_path", reviewQueuePath }, { "review_html_path", reviewHtmlPath }, { "completed_utc", DateTimeOffset.UtcNow.ToString("O") } }
        };
        if (artifactSet is not null)
            report["artifact_set"] = artifactSet;
        ProjectReviewCore.StampReport(report);
        ProviderDocuments.Write(reportPath, report);
        if (JsonFields.String(parameters, "retain_document_path") is string retained)
            WorkspaceActions.ShowDocument(client, Args(new
            {
                path = config.RequireAllowedPath(retained),
                kind = "SCH"
            }));
        AutomationModule.ReportActivity("project-review.complete", "Single-snapshot project review complete");
        var documentPaths = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath()).Where(value => !string.IsNullOrWhiteSpace(value)).Append(projectPath).Append(pcbPath).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        return new
        {
            status = report["status"]?.GetValue<string>(),
            report_path = reportPath,
            report_hash = report["content_hash"]?.GetValue<string>(),
            measured_total_ms = totalMs,
            baseline_total_ms = baseline > 0 ? (int?)baseline : null,
            compile_count = 1,
            project_resolution_count = 1,
            source_unchanged = true,
            review_queue_hash = queue["content_hash"]?.GetValue<string>(),
            resource_actuals = new
            {
                render_count = captures.Count,
                native_passes = 6,
                document_paths = documentPaths
            },
            authority = "one EDP project resolution and one DM_Compile; promoted native check/render actions consume the same compiled snapshot; shared .NET queue and portable receipt"
        };
    }

    private static JsonObject Gate(string name, string result, string hash, int count) => new() { { "name", name }, { "execution_status", "succeeded" }, { "result_status", result }, { "artifact_hash", hash }, { "count", count } };
    private static void AssertCompiledSnapshot(IProject project, string stage)
    {
        if (project.DM_NeedsCompile())
            throw new ApiException(409, "COMPILED_SNAPSHOT_INVALIDATED", "A fused review stage invalidated the caller-owned compiled project snapshot.", new
            {
                stage,
                policy = "re-assert DM_NeedsCompile between every fused native stage"
            });
    }
    private static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject ?? throw new ApiException(500, "PROJECT_REVIEW_ARTIFACT_INVALID", path);
    private static JsonObject Object(JsonObject value, string name) => value[name] as JsonObject ?? throw new ApiException(500, "PROJECT_REVIEW_FIELD_MISSING", name);
    private static JsonNode? Node(object value) => JsonNode.Parse(JsonSerializer.Serialize(value, JsonOptions.Default));
    private static string HashNode(JsonNode value) => ProviderDocuments.QualifiedHash(value);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Qualified(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) ? value : "sha256:" + value;
    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch { ".png" => "image/png", ".svg" => "image/svg+xml", ".json" => "application/json", ".html" => "text/html", _ => "application/octet-stream" };
    private static long Elapsed(Stopwatch value)
    {
        value.Stop();
        return (long)Math.Round(value.Elapsed.TotalMilliseconds, MidpointRounding.AwayFromZero);
    }
    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value, JsonOptions.Default);
    private static string JsonPath(ServerConfig config, JsonElement value, string name)
    {
        var path = config.RequireAllowedPath(Required(value, name));
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PROJECT_REVIEW_JSON_EXTENSION_REQUIRED", name);
        return path;
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new ApiException(500, "PROJECT_REVIEW_FIELD_MISSING", name);
}
