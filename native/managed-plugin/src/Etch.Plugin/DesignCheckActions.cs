using System.Security.Cryptography;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Hash-bound native design check surface. Altium remains every semantic authority.</summary>
internal static class DesignCheckActions
{
    internal static object Check(IClient client, JsonElement parameters)
    {
        JobProgress.Phase("Compiling and checking the project");
        return CheckCore(client, parameters, null, null, null);
    }

    /// <summary>Complete design check over one caller-owned compiled snapshot. No nested action may compile the project.</summary>
    internal static object CheckCompiled(IClient client, EDP.IProject project, JsonNode compiledSnapshot, JsonElement parameters, string syncArtifactPath)
        => CheckCore(client, parameters, project, compiledSnapshot, syncArtifactPath);

    private static object CheckCore(IClient client, JsonElement parameters, EDP.IProject? compiledProject, JsonNode? compiledSnapshot, string? syncArtifactPath)
    {
        JsonFields.Only(parameters, "design.check params", "project_path", "pcb_path", "pcb_bundle_paths", "mba_path", "mba_bundle_path", "report_path", "drc_report_path", "eco_report_path", "run_drc", "run_eco", "run_mba_validation");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        if (!File.Exists(projectPath) || !File.Exists(pcbPath))
            throw new ApiException(404, "DESIGN_CHECK_SOURCE_MISSING", "Project or PcbDoc is absent.");
        var reportPath = config.RequireAllowedPath(Required(parameters, "report_path"));
        var drcPath = config.RequireAllowedPath(JsonFields.String(parameters, "drc_report_path") ?? Path.ChangeExtension(reportPath, ".drc.txt"));
        var ecoPath = config.RequireAllowedPath(JsonFields.String(parameters, "eco_report_path") ?? Path.ChangeExtension(reportPath, ".eco.txt"));
        using var profCheck = Prof.Span("design_check");
        var totalTimer = Stopwatch.StartNew();
        var phaseTimings = new JsonObject();
        var projectHash = Hash(projectPath);
        var pcbHash = Hash(pcbPath);
        if (compiledProject is not null && !Path.GetFullPath(compiledProject.DM_ProjectFullPath()).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", "Compiled project context does not match design.check project_path.");
        var phaseTimer = Stopwatch.StartNew();
        var profStage = Prof.Span("design_check.project_compile_snapshot");
        var snapshot = compiledProject is null ? Node(ProjectSnapshotActions.Snapshot(client, Args(new
        {
            project_path = projectPath,
            compile = true
        })))! : compiledSnapshot?.DeepClone() ?? throw new ApiException(500, "COMPILED_SNAPSHOT_REQUIRED", "Compiled design check requires the caller-owned project snapshot.");
        phaseTimings["project_compile_snapshot_ms"] = Elapsed(phaseTimer);
        profStage.Dispose();
        profStage = Prof.Span("design_check.pcb_inspection");
        phaseTimer.Restart();
        var pcbInspection = Node(PcbActions.Inspect(client, Args(new
        {
            path = pcbPath
        }))) as JsonObject ?? new JsonObject();
        phaseTimings["pcb_inspection_ms"] = Elapsed(phaseTimer);
        profStage.Dispose();
        profStage = Prof.Span("design_check.eco_sync");
        phaseTimer.Restart();
        JsonNode? eco = null;
        if (JsonFields.Bool(parameters, "run_eco", true))
        {
            if (compiledProject is null)
                eco = Node(PcbEcoActions.Preview(client, Args(new
                {
                    project_path = projectPath,
                    pcb_path = pcbPath,
                    expected_project_sha256 = projectHash,
                    expected_pcb_sha256 = pcbHash,
                    report_path = ecoPath
                })));
            else
            {
                if (string.IsNullOrWhiteSpace(syncArtifactPath))
                    throw new ApiException(500, "SYNC_ARTIFACT_PATH_REQUIRED", "Compiled design check requires a durable synchronization artifact path.");
                _ = PcbEcoActions.SyncCheckCompiled(client, compiledProject, Args(new
                {
                    project_path = projectPath,
                    pcb_path = pcbPath,
                    expected_project_sha256 = projectHash,
                    expected_pcb_sha256 = pcbHash,
                    report_path = ecoPath,
                    artifact_path = syncArtifactPath
                }));
                eco = JsonNode.Parse(File.ReadAllBytes(syncArtifactPath));
            }
        }
        phaseTimings["eco_sync_ms"] = Elapsed(phaseTimer);
        profStage.Dispose();
        profStage = Prof.Span("design_check.pcb_drc");
        phaseTimer.Restart();
        JsonNode? drc = null;
        if (JsonFields.Bool(parameters, "run_drc", true))
            drc = Node(PcbActions.RunDrc(client, Args(new
            {
                path = pcbPath,
                report_path = drcPath
            })));
        phaseTimings["pcb_drc_ms"] = Elapsed(phaseTimer);
        profStage.Dispose();
        profStage = Prof.Span("design_check.cross_document_validation");
        phaseTimer.Restart();
        var pcbBundles = JsonFields.Strings(parameters, "pcb_bundle_paths").Select(config.RequireAllowedPath).ToArray();
        var childManifests = new HashSet<string>(StringComparer.Ordinal);
        var bundleRows = new JsonArray();
        foreach (var root in pcbBundles)
        {
            var manifestPath = Path.Combine(root, "manifest.json");
            var verified = DesignMerkle.VerifyBundle(manifestPath, root);
            var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath)) as JsonObject ?? throw new InvalidDataException("Invalid child PcbDoc manifest.");
            var hash = manifest["content_hash"]!.GetValue<string>();
            childManifests.Add(hash);
            bundleRows.Add(new JsonObject { ["path"] = root, ["manifest_hash"] = hash, ["verified"] = verified });
        }
        JsonNode? mbaValidation = null;
        JsonObject? mbaSync = null;
        if (JsonFields.String(parameters, "mba_path") is string mbaText && JsonFields.String(parameters, "mba_bundle_path") is string mbaBundleText)
        {
            var mbaPath = config.RequireAllowedPath(mbaText);
            var mbaRoot = config.RequireAllowedPath(mbaBundleText);
            var manifestPath = Path.Combine(mbaRoot, "manifest.json");
            var verified = DesignMerkle.VerifyBundle(manifestPath, mbaRoot);
            var collections = DesignMerkle.ReadCollections(manifestPath, mbaRoot);
            var boardRows = (collections["board-instances"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
            var missing = new JsonArray();
            foreach (var row in boardRows)
            {
                var hash = row["spec"]?["board_manifest_hash"]?.GetValue<string>() ?? "";
                if (!childManifests.Contains(hash))
                    missing.Add(new JsonObject { ["board_instance_address"] = row["address"]?.GetValue<string>(), ["board_manifest_hash"] = hash });
            }
            mbaSync = new JsonObject { ["status"] = missing.Count == 0 ? "in-sync" : "out-of-sync", ["mba_bundle_path"] = mbaRoot, ["verified"] = verified, ["board_instance_count"] = boardRows.Length, ["missing_child_manifests"] = missing };
            if (JsonFields.Bool(parameters, "run_mba_validation", true))
                mbaValidation = Node(MultiBoardAssemblyActions.Validate(client, Args(new
                {
                    path = mbaPath
                })));
        }
        phaseTimings["cross_document_validation_ms"] = Elapsed(phaseTimer);
        profStage.Dispose();
        profStage = Prof.Span("design_check.messages_collection");
        phaseTimer.Restart();
        var rawMessages = Node(WorkspaceActions.InspectMessages(Args(new
        {
            page_offset = 0,
            page_limit = 5000
        }))) as JsonObject ?? new JsonObject();
        var relevantPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { projectPath, pcbPath };
        if (JsonFields.String(parameters, "mba_path") is string relevantMba)
            relevantPaths.Add(config.RequireAllowedPath(relevantMba));
        var snapshotDocuments = (snapshot["state"]?["documents"] as JsonArray)?.OfType<JsonObject>() ?? [];
        foreach (var row in snapshotDocuments)
            if (row["path"]?.GetValue<string>() is string path)
                relevantPaths.Add(path);
        var messages = ScopeMessages(rawMessages, relevantPaths);
        phaseTimings["messages_collection_ms"] = Elapsed(phaseTimer);
        profStage.Dispose();
        profStage = Prof.Span("design_check.report_assembly");
        phaseTimer.Restart();
        var snapshotState = snapshot["state"] as JsonObject ?? snapshot;
        var compiled = snapshotState["compiled"]?.GetValue<bool>() == true;
        var ecoCount = eco?["difference_count"]?.GetValue<int>() ?? 0;
        var drcPassed = drc is null || drc["drc_passed"]?.GetValue<bool>() == true;
        var mbaSynced = mbaSync is null || mbaSync["status"]?.GetValue<string>() == "in-sync";
        var mbaPassed = mbaValidation is null || mbaValidation["passed"]?.GetValue<bool>() == true;
        var physical = pcbInspection["physical_plausibility"] as JsonObject;
        var physicalWarnings = (physical?["warnings"] as JsonArray)?.Select(value => value?.GetValue<string>() ?? "").Where(value => value.Length > 0).ToArray() ?? [];
        var dimensions = pcbInspection["board_dimensions"] as JsonObject;
        var contentBounds = pcbInspection["board_content_bounds"] as JsonObject;
        var pcbGeometry = new JsonObject
        {
            ["board_width_internal"] = Int(dimensions, "width_internal"),
            ["board_height_internal"] = Int(dimensions, "height_internal"),
            ["content_x1_internal"] = Int(contentBounds, "x1_internal"),
            ["content_y1_internal"] = Int(contentBounds, "y1_internal"),
            ["content_x2_internal"] = Int(contentBounds, "x2_internal"),
            ["content_y2_internal"] = Int(contentBounds, "y2_internal"),
            ["object_count"] = Int(contentBounds, "object_count"),
            ["plausible"] = physical?["plausible"]?.GetValue<bool>() ?? false,
            ["warnings"] = new JsonArray(physicalWarnings.Select(value => (JsonNode?)value).ToArray()),
            ["authority"] = "typed IPCB board outline/content bounds projected in native integer coordinates"
        };
        var findings = new JsonArray();
        if (!compiled)
            findings.Add(Finding("PROJECT_COMPILE_FAILED", "project", projectPath));
        if (ecoCount > 0)
            findings.Add(Finding("SCHEMATIC_PCB_ECO_DRIFT", "pcb", pcbPath, ecoCount));
        if (!drcPassed)
            findings.Add(Finding("PCB_DRC_FINDINGS", "pcb", pcbPath, drc?["violation_count"]?.GetValue<int>()));
        if (!mbaSynced)
            findings.Add(Finding("PCB_MBA_CHILD_DRIFT", "multiboard", JsonFields.String(parameters, "mba_path") ?? ""));
        if (!mbaPassed)
            findings.Add(Finding("MBA_MECHANICAL_FINDINGS", "multiboard", JsonFields.String(parameters, "mba_path") ?? "", mbaValidation?["unwaived_collision_count"]?.GetValue<int>()));
        foreach (var warning in physicalWarnings)
            findings.Add(Finding(warning, "pcb", pcbPath));
        var messageErrors = messages["messages"]?.AsArray().OfType<JsonObject>().Count(row => row["severity"]?.GetValue<string>() == "error") ?? 0;
        if (messageErrors > 0)
            findings.Add(Finding("NATIVE_MESSAGES_ERRORS", "project", projectPath, messageErrors));
        var captureRequests = new JsonArray(new JsonObject { ["path"] = pcbPath, ["source_sha256"] = "sha256:" + pcbHash, ["views"] = new JsonArray("2d", "top", "front", "back", "bottom", "isometric"), ["selection_authority"] = "document hash; no UI focus identity" });
        // The embedded native results carry floating-point fields (DRC violation bounds_mm, reflected
        // violation getters, collision points, ...). IR v2 hashes integers only, so those numbers are
        // carried as their exact JSON literal strings; native integer coordinates stay integers.
        var report = new JsonObject
        {
            ["schema"] = "org.etch.design-check-report",
            ["version"] = DesignMerkle.Version,
            ["status"] = findings.Count == 0 ? "passed" : "findings",
            ["project_path"] = projectPath,
            ["project_sha256"] = "sha256:" + projectHash,
            ["pcb_path"] = pcbPath,
            ["pcb_sha256"] = "sha256:" + pcbHash,
            ["project_snapshot"] = DesignMerkle.IrNumbers(snapshot),
            ["pcb_inspection"] = pcbGeometry,
            ["eco_sync"] = DesignMerkle.IrNumbers(eco),
            ["pcb_drc"] = DesignMerkle.IrNumbers(drc),
            ["child_pcb_bundles"] = DesignMerkle.IrNumbers(bundleRows),
            ["mba_sync"] = DesignMerkle.IrNumbers(mbaSync),
            ["mba_validation"] = DesignMerkle.IrNumbers(mbaValidation),
            ["messages"] = DesignMerkle.IrNumbers(messages),
            ["findings"] = findings,
            ["capture_requests"] = captureRequests,
            ["phase_timings_ms"] = phaseTimings,
            ["compiled_snapshot_reused"] = compiledProject is not null,
            ["authority"] = compiledProject is null ? "native project compiler + typed PCB geometry/plausibility + Altium ECO comparator + native PCB DRC + typed IMBA collision validation + verified IR-v2 cross-document hashes" : "caller-owned single native compile snapshot + typed PCB geometry/plausibility + compare-only sync artifact + native PCB DRC + typed IMBA collision validation + verified IR-v2 cross-document hashes; no nested compile"
        };
        phaseTimings["report_assembly_ms"] = Elapsed(phaseTimer);
        profStage.Dispose();
        phaseTimings["total_ms"] = Elapsed(totalTimer);
        report["content_hash"] = DesignMerkle.QualifiedHash(report);
        DesignMerkle.WriteBomFree(reportPath, report, true);
        return new
        {
            status = report["status"]?.GetValue<string>(),
            report_path = reportPath,
            report_hash = report["content_hash"]?.GetValue<string>(),
            finding_count = findings.Count,
            capture_request_count = captureRequests.Count,
            authority = report["authority"]?.GetValue<string>()
        };
    }
    private static JsonObject Finding(string code, string scope, string path, int? count = null) => new() { ["id"] = "check-" + Short(code + ":" + path), ["code"] = code, ["scope"] = scope, ["path"] = path, ["count"] = count };
    private static JsonObject ScopeMessages(JsonObject raw, IReadOnlySet<string> paths)
    {
        var full = paths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = full.Select(value => Path.GetFileName(value) ?? value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new JsonArray();
        foreach (var row in (raw["messages"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var document = row["document"]?.GetValue<string>() ?? "";
            var parsed = row["parsed_callback_parameters"] as JsonObject;
            var callbackPath = parsed?["FullDocumentPath"]?.GetValue<string>() ?? "";
            var target = parsed?["TargetFilename"]?.GetValue<string>() ?? "";
            var match = Matches(document, full, names) || Matches(callbackPath, full, names) || (!string.IsNullOrWhiteSpace(target) && names.Contains(Path.GetFileName(target)));
            if (match)
                rows.Add(new JsonObject
                {
                    ["severity"] = row["severity"]?.GetValue<string>(),
                    ["message_class"] = row["message_class"]?.GetValue<string>(),
                    ["text"] = row["text"]?.GetValue<string>(),
                    ["source"] = row["source"]?.GetValue<string>(),
                    ["document"] = document,
                    ["callback_process"] = row["callback_process"]?.GetValue<string>(),
                    ["callback_parameters"] = row["callback_parameters"]?.GetValue<string>()
                });
        }
        var scopePaths = new JsonArray();
        foreach (var path in full.Order(StringComparer.OrdinalIgnoreCase))
            scopePaths.Add(path);
        return new JsonObject
        {
            ["status"] = "succeeded",
            ["raw_total_count"] = raw["total_count"]?.GetValue<int>(),
            ["matched_count"] = rows.Count,
            ["messages"] = rows,
            ["scope_paths"] = scopePaths,
            ["authority"] = "AD26 typed Messages rows filtered to the exact project/PcbDoc/MbaDoc document set"
        };
    }
    private static bool Matches(string value, IReadOnlySet<string> full, IReadOnlySet<string> names)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        try
        {
            if (full.Contains(Path.GetFullPath(value)))
                return true;
        }
        catch { }
        return names.Contains(Path.GetFileName(value));
    }
    private static string Short(string value) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..20];
    private static int? Int(JsonObject? value, string key) => value?[key]?.GetValue<int>();
    // Parse the serialized native result into detached DOM nodes. Nodes created
    // by SerializeToNode retain serializer metadata from the collectible worker
    // context; mixing those nodes into a new report and then calling
    // JsonNode.ToJsonString can make .NET demand a TypeInfoResolver.
    private static JsonNode? Node(object? value) => value is null ? null : JsonNode.Parse(JsonSerializer.Serialize(value, JsonOptions.Default));
    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value, JsonOptions.Default);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    // IR-v2 canonical hashes intentionally reject floating-point numbers. Millisecond
    // attribution is therefore recorded as an integer, just like the native counters.
    private static long Elapsed(Stopwatch value)
    {
        value.Stop();
        return (long)Math.Round(value.Elapsed.TotalMilliseconds, MidpointRounding.AwayFromZero);
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}
