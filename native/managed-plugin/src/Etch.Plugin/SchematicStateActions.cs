using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using System.Diagnostics;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Lossless SchDoc observe codec. Index-walk only; unknown kinds fail closed.</summary>
internal static class SchematicStateActions
{
    internal const string BundleSchema = "org.etch.schematic-bundle";
    internal const string IndexSchema = "org.etch.schematic-project-index";
    internal const string PlanSchema = "org.etch.schematic-plan";
    internal const string LossSchema = "org.etch.schematic-loss-report";
    internal const string CheckSchema = "org.etch.check-report";
    internal const string ContractSchema = "org.etch.compiled-contract";
    internal const string Version = "1.0.0";
    private const string ObserveCacheSchema = "org.etch.schematic-observe-cache-binding";
    private const string ObserveGeneratorIdentity = "schematic-observe-index-codec-v2";
    private static readonly Lazy<string> WorkerSha256 = new(() => HashFile(typeof(SchematicStateActions).Assembly.Location));

    internal static object Refresh(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.refresh params", "path", "bundle_path", "require_complete", "artifact_path", "capture_directory", "capture", "force_refresh");
        var path = SchDocPath(parameters, "path");
        var bundlePath = OptionalPath(parameters, "bundle_path") ?? Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".observed.json");
        var force = JsonFields.Bool(parameters, "force_refresh", false);
        var observation = ObserveSheetCached(client, path, bundlePath, force, out _, out _);
        if (JsonFields.Bool(parameters, "require_complete", false) && !observation.Complete)
            throw new ApiException(422, "SCHEMATIC_EXPORT_INCOMPLETE", "Native SchDoc contains state not covered by the managed codecs.", new
            {
                path,
                bundle_path = bundlePath,
                loss_report = observation.Bundle["loss_report"]
            });
        IReadOnlyList<RenderActions.SchDocCapture> captures = [];
        if (JsonFields.Bool(parameters, "capture", true))
        {
            var captureDirectory = OptionalPath(parameters, "capture_directory") ?? Path.Combine(Path.GetDirectoryName(bundlePath)!, "captures");
            captures = RenderActions.CaptureSchDocSheets(client, [(path, Path.GetFileNameWithoutExtension(path), observation.NativeSha256)], captureDirectory, force: force);
        }
        return Result(path, bundlePath, observation, captures);
    }

    internal static object RefreshProject(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.project.refresh params", "path", "bundle_directory", "index_path", "require_complete", "artifact_path", "capture_directory", "retain_documents_through_capture", "force_refresh");
        var totalTimer = Stopwatch.StartNew();
        var projectPath = RequiredPath(parameters, "path");
        if (!projectPath.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "UNSUPPORTED_PROJECT_KIND", projectPath);
        var bundleDirectory = OptionalPath(parameters, "bundle_directory") ?? Path.Combine(Path.GetDirectoryName(projectPath)!, Path.GetFileNameWithoutExtension(projectPath) + ".bundles");
        var indexPath = OptionalPath(parameters, "index_path") ?? Path.Combine(bundleDirectory, "project.index.json");
        Directory.CreateDirectory(bundleDirectory);
        // Sheets the observe opened stay open until their captures are bound (one open per sheet instead of two),
        // up to half the lifecycle open-document budget and below memory pressure; later sheets close at once.
        var retainDocuments = JsonFields.Bool(parameters, "retain_documents_through_capture", true);
        var retainLimit = ServerConfig.Load().LifecycleMaximumOpenDocuments / 2;
        var forceRefresh = JsonFields.Bool(parameters, "force_refresh", false);
        var resolveTimer = Stopwatch.StartNew();
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        resolveTimer.Stop();
        var sheets = new JsonArray();
        var sheetProfiles = new JsonArray();
        var openedForRefresh = new List<string>();
        var allComplete = true;
        var captureMs = 0L;
        var captureDirectory = OptionalPath(parameters, "capture_directory") ?? Path.Combine(bundleDirectory, "captures");
        try
        {
            for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
            {
                var document = IProjectHelper.DM_LogicalDocuments(project, index);
                if (document is null)
                    continue;
                var sheetPath = document.DM_FullPath();
                if (string.IsNullOrWhiteSpace(sheetPath) || !sheetPath.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
                    continue;
                sheetPath = ServerConfig.Load().RequireAllowedPath(sheetPath);
                if (!File.Exists(sheetPath))
                    throw new ApiException(404, "SCHDOC_NOT_FOUND", sheetPath);
                // Project discovery reveals the real SchDoc set only after the
                // lifecycle preflight. Lease each path before observation or
                // painter capture is allowed to open it.
                AutomationModule.LeaseDocumentPaths([sheetPath]);
                var alreadyOpen = IClientHelper.GetDocumentByPath(client, sheetPath) is not null;
                var bundlePath = Path.Combine(bundleDirectory, Path.GetFileNameWithoutExtension(sheetPath) + ".observed.json");
                var sheetTimer = Stopwatch.StartNew();
                var profSheet = Prof.Span("schematic.observe_sheet");
                var observation = ObserveSheetCached(client, sheetPath, bundlePath, forceRefresh, out var observeCacheHit, out var observeCacheReason);
                profSheet.Dispose();
                var observeMs = sheetTimer.ElapsedMilliseconds;
                var writeTimer = Stopwatch.StartNew();
                writeTimer.Stop();
                var closeMs = 0L;
                if (!observeCacheHit && retainDocuments && (alreadyOpen || (openedForRefresh.Count < retainLimit &&
                    !LibraryActions.UnderMemoryPressure())))
                {
                    if (!alreadyOpen)
                        openedForRefresh.Add(sheetPath);
                }
                else if (!observeCacheHit)
                {
                    var closeTimer = Stopwatch.StartNew();
                    using (Prof.Span("schematic.close_sheet"))
                        CloseSheet(client, sheetPath);
                    closeTimer.Stop();
                    closeMs = closeTimer.ElapsedMilliseconds;
                }
                sheetTimer.Stop();
                allComplete &= observation.Complete;
                sheets.Add(new JsonObject
                {
                    ["name"] = Path.GetFileNameWithoutExtension(sheetPath),
                    ["path"] = sheetPath,
                    ["bundle_path"] = bundlePath,
                    ["bundle_hash"] = observation.Bundle["content_hash"]!.GetValue<string>(),
                    ["native_sha256"] = observation.NativeSha256,
                    ["complete"] = observation.Complete,
                    ["resource_count"] = observation.ResourceCount,
                    ["observe_cache"] = observeCacheHit ? "hit" : "miss",
                    ["observe_cache_reason"] = observeCacheReason,
                    ["read_only_unchanged"] = observation.ReadOnlyUnchanged?.DeepClone()
                });
                sheetProfiles.Add(new JsonObject
                {
                    ["name"] = Path.GetFileNameWithoutExtension(sheetPath),
                    ["already_open"] = alreadyOpen,
                    ["observe_cache"] = observeCacheHit ? "hit" : "miss",
                    ["observe_cache_reason"] = observeCacheReason,
                    ["observe_ms"] = observeMs,
                    ["write_ms"] = writeTimer.ElapsedMilliseconds,
                    ["immediate_close_ms"] = closeMs,
                    ["total_ms"] = sheetTimer.ElapsedMilliseconds,
                    ["primitives"] = observation.Bundle["primitive_count"]!.GetValue<int>()
                });
            }
            if (sheets.Count == 0)
                throw new ApiException(422, "PROJECT_HAS_NO_SCHDOCS", projectPath);
            var captureTimer = Stopwatch.StartNew();
            using (Prof.SpanN("schematic.captures", sheets.Count))
                BindSheetCaptures(client, sheets, captureDirectory, forceRefresh);
            captureTimer.Stop();
            captureMs = captureTimer.ElapsedMilliseconds;
        }
        finally
        {
            foreach (var sheetPath in openedForRefresh)
                using (Prof.Span("schematic.close_sheet"))
                    CloseSheet(client, sheetPath);
        }
        var indexDocument = new JsonObject
        {
            ["schema"] = IndexSchema,
            ["version"] = Version,
            ["project_name"] = Path.GetFileNameWithoutExtension(projectPath),
            ["native_sha256"] = HashFile(projectPath),
            ["sheet_count"] = sheets.Count,
            ["sheets"] = sheets,
            ["capture_directory"] = captureDirectory,
            ["complete"] = allComplete,
            ["authority"] = "project-level SchDoc observe; one bundle per sheet plus this index; native painter captures cached by source-sheet hash"
        };
        ProviderDocuments.StampAndWrite(indexPath, indexDocument);
        if (JsonFields.Bool(parameters, "require_complete", false) && !allComplete)
            throw new ApiException(422, "SCHEMATIC_EXPORT_INCOMPLETE", "One or more project sheets have loss blockers.", new
            {
                path = projectPath,
                index_path = indexPath
            });
        return new
        {
            status = allComplete ? "refreshed" : "blocked",
            path = projectPath,
            index_path = indexPath,
            index_hash = indexDocument["content_hash"]!.GetValue<string>(),
            native_sha256 = indexDocument["native_sha256"]!.GetValue<string>(),
            complete = allComplete,
            sheet_count = sheets.Count,
            sheets,
            refresh_profile = new
            {
                total_ms = totalTimer.ElapsedMilliseconds,
                resolve_project_ms = resolveTimer.ElapsedMilliseconds,
                capture_ms = captureMs,
                capture_hits = sheets.Count(value => value!["capture_cache"]?.GetValue<string>() == "hit"),
                capture_misses = sheets.Count(value => value!["capture_cache"]?.GetValue<string>() == "miss"),
                observe_hits = sheets.Count(value => value!["observe_cache"]?.GetValue<string>() == "hit"),
                observe_misses = sheets.Count(value => value!["observe_cache"]?.GetValue<string>() == "miss"),
                force_refresh = forceRefresh,
                retain_documents_through_capture = retainDocuments,
                sheets = sheetProfiles
            },
            authority = "etch pull of a project emits one schematic-bundle per sheet plus a project index"
        };
    }

    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.state.plan params", "path", "desired_bundle_path", "observed_bundle_path", "plan_path", "artifact_path");
        var desiredPath = RequiredPath(parameters, "desired_bundle_path");
        var observedPath = OptionalPath(parameters, "observed_bundle_path") ?? desiredPath;
        var desired = ReadCanonical(desiredPath, BundleSchema);
        var observed = ReadCanonical(observedPath, BundleSchema);
        var plan = CreatePlan(desired, observed);
        var planPath = OptionalPath(parameters, "plan_path");
        if (planPath is not null)
            ProviderDocuments.StampAndWrite(planPath, plan);
        else
            plan["content_hash"] = "sha256:" + ProviderDocuments.Hash(plan);
        return new
        {
            status = plan["blockers"]!.AsArray().Count == 0 ? "planned" : "blocked",
            path = JsonFields.String(parameters, "path"),
            desired_hash = plan["desired_hash"]!.GetValue<string>(),
            observed_hash = plan["observed_hash"]!.GetValue<string>(),
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            plan_path = planPath,
            change_count = plan["summary"]!["change_count"]!.GetValue<int>(),
            blocker_count = plan["blockers"]!.AsArray().Count,
            operations = plan["operations"],
            blockers = plan["blockers"],
            side_effect_free = true,
            altium_object_model_access = false,
            authority = "host-side observe-ownership plan; no Altium object-model access"
        };
    }

    internal static object Check(IClient client, JsonElement parameters)
    {
        JobProgress.Phase("Compiling and running the electrical rule check");
        var totalTimer = Stopwatch.StartNew();
        var preflightTimer = Stopwatch.StartNew();
        JsonFields.Only(parameters, "schematic.check params", "path", "index_path", "report_path", "contract_path", "artifact_path", "capture_directory", "close_project_after", "retain_documents_after");
        var projectPath = RequiredPath(parameters, "path");
        if (!projectPath.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "UNSUPPORTED_PROJECT_KIND", projectPath);
        var indexPath = RequiredPath(parameters, "index_path");
        var reportPath = OptionalPath(parameters, "report_path") ?? Path.Combine(Path.GetDirectoryName(indexPath)!, "check-report.json");
        _ = OptionalPath(parameters, "contract_path");
        var index = ReadCanonical(indexPath, IndexSchema);
        var projectHash = HashFile(projectPath);
        if (!string.Equals(index["native_sha256"]?.GetValue<string>(), projectHash, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_HASH_STALE", "Project file no longer matches the pulled index.", new
            {
                expected = index["native_sha256"]?.GetValue<string>(),
                actual = projectHash
            });

        var sheets = new List<BoundSheet>();
        var uniqueMap = new Dictionary<string, BoundResource>(StringComparer.OrdinalIgnoreCase);
        var bundleHashes = new JsonArray();
        foreach (var sheetNode in index["sheets"]!.AsArray())
        {
            var sheet = sheetNode!.AsObject();
            var sheetPath = ServerConfig.Load().RequireAllowedPath(sheet["path"]!.GetValue<string>());
            var bundlePath = ServerConfig.Load().RequireAllowedPath(sheet["bundle_path"]!.GetValue<string>());
            if (!File.Exists(sheetPath))
                throw new ApiException(404, "SCHDOC_NOT_FOUND", sheetPath);
            var native = HashFile(sheetPath);
            if (!string.Equals(sheet["native_sha256"]?.GetValue<string>(), native, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(409, "SHEET_HASH_STALE", sheetPath, new
                {
                    expected = sheet["native_sha256"]?.GetValue<string>(),
                    actual = native
                });
            var bundle = ReadCanonical(bundlePath, BundleSchema);
            var bundleHash = bundle["content_hash"]!.GetValue<string>();
            if (!string.Equals(sheet["bundle_hash"]?.GetValue<string>(), bundleHash, StringComparison.Ordinal))
                throw new ApiException(409, "BUNDLE_HASH_STALE", bundlePath, new
                {
                    expected = sheet["bundle_hash"]?.GetValue<string>(),
                    actual = bundleHash
                });
            bundleHashes.Add(bundleHash);
            var bound = new BoundSheet(Path.GetFullPath(sheetPath), sheet["name"]!.GetValue<string>(), bundleHash, bundle);
            sheets.Add(bound);
            foreach (var resource in bundle["resources"]!.AsArray())
            {
                var address = resource!["address"]!.GetValue<string>();
                IndexUnique(uniqueMap, bound, resource["spec"]?["unique_id"]?.GetValue<string>() ?? resource["name"]?.GetValue<string>(), address);
                if (resource["spec"]?["entries"] is not JsonArray entries)
                    continue;
                foreach (var entry in entries)
                {
                    var nested = entry?["unique_id"]?.GetValue<string>() ?? entry?["stable_id"]?.GetValue<string>();
                    IndexUnique(uniqueMap, bound, nested, address);
                }
            }
        }
        preflightTimer.Stop();

        // Native compile may open every indexed sheet. Bind those resources to
        // this job before entering Altium's compile engine.
        AutomationModule.LeaseDocumentPaths(sheets.Select(value => value.Path).ToArray());
        var compileTimer = Stopwatch.StartNew();
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        project.DM_ClearViolations();
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available."));
        IWorkspaceHelper.DM_MessagesManager(workspace)?.ClearMessages();
        var compileSuccess = project.DM_Compile();
        var snapshot = AltiumMessageCapture.Capture();
        compileTimer.Stop();
        var resolveTimer = Stopwatch.StartNew();
        var rows = new JsonArray();
        var addressed = 0;
        var unresolved = 0;
        var ambiguous = 0;
        var resolutions = DiagnosticActions.ResolveMany(client, snapshot.Messages);
        foreach (var resolution in resolutions)
        {
            var boundSheet = sheets.FirstOrDefault(value => PathsEqual(value.Path, resolution.document_path));
            var matches = new List<BoundResource>();
            foreach (var candidate in resolution.candidates)
            {
                if (boundSheet is not null && uniqueMap.TryGetValue(JoinKey(boundSheet.Path, candidate.unique_id), out var hit))
                    matches.Add(hit);
            }
            matches = matches.DistinctBy(value => value.Address, StringComparer.Ordinal).ToList();
            string status;
            string? reason = resolution.reason;
            if (resolution.resolution_status == "unresolved" || matches.Count == 0)
            {
                status = "unresolved";
                unresolved++;
                reason ??= resolution.resolution_status == "unresolved"
                    ? "native callback did not resolve to a live object"
                    : "resolved UniqueID is not in the pulled sheet bundle";
            }
            else if (matches.Count > 1 || resolution.resolution_status == "ambiguous")
            {
                status = "ambiguous";
                ambiguous++;
                reason ??= "more than one IR address matched the native callback";
            }
            else
            {
                status = "addressed";
                addressed++;
            }
            var primary = matches.Count == 1 ? matches[0] : null;
            var nativeId = primary?.UniqueId ?? resolution.candidates.FirstOrDefault()?.unique_id;
            rows.Add(new JsonObject
            {
                ["identity"] = new JsonObject
                {
                    ["sheet_bundle_hash"] = primary?.Sheet.BundleHash ?? boundSheet?.BundleHash,
                    ["ir_address"] = primary?.Address,
                    ["native_unique_id"] = nativeId,
                    ["callback"] = new JsonObject
                    {
                        ["process"] = resolution.callback_process,
                        ["parameters"] = DictionaryNode(resolution.callback_parameters)
                    }
                },
                ["status"] = status,
                ["severity"] = resolution.severity,
                ["requires_attention"] = resolution.severity == "error",
                ["message_index"] = resolution.message_index,
                ["message_class"] = resolution.message_class,
                ["text"] = resolution.text,
                ["source"] = resolution.source,
                ["document_path"] = resolution.document_path,
                ["reason"] = reason
            });
        }
        var requiresAttention = snapshot.MaxErrorLevel > 0 || snapshot.Messages.Any(value => value.Severity == "error");
        var duplicateNetTimer = Stopwatch.StartNew();
        AppendDuplicateNetNameRows(rows, sheets, projectPath, ref addressed, ref unresolved, ref requiresAttention);
        duplicateNetTimer.Stop();
        resolveTimer.Stop();

        string? contractHash = null;
        string? contractError = "deferred: compiled contract is a follow-up schematic.connectivity.inspect after compile";
        var report = new JsonObject
        {
            ["schema"] = CheckSchema,
            ["version"] = Version,
            ["project_path"] = projectPath,
            ["project_native_sha256"] = projectHash,
            ["index_hash"] = index["content_hash"]!.DeepClone(),
            ["bundle_hashes"] = bundleHashes,
            ["compiled_contract_path"] = (string?)null,
            ["compiled_contract_hash"] = contractHash,
            ["compiled_contract_error"] = contractError,
            ["native_message_count"] = snapshot.TotalCount,
            ["addressed"] = addressed,
            ["unresolved"] = unresolved,
            ["ambiguous"] = ambiguous,
            ["requires_attention"] = requiresAttention,
            ["max_error_level"] = snapshot.MaxErrorLevel,
            ["compile_success"] = compileSuccess,
            ["rows"] = rows,
            ["authority"] = "hash-bound project+sheets; native DM_Compile; Messages; diagnostic.resolve; UniqueID join to IR; unresolved rows kept"
        };
        var reportTimer = Stopwatch.StartNew();
        string reportHash;
        try
        {
            ProviderDocuments.StampAndWrite(reportPath, report);
            reportHash = report["content_hash"]!.GetValue<string>();
        }
        catch (Exception error)
        {
            throw new ApiException(500, "CHECK_REPORT_WRITE_FAILED", error.GetType().Name + ": " + error.Message);
        }
        reportTimer.Stop();
        var captureDirectory = OptionalPath(parameters, "capture_directory")
            ?? index["capture_directory"]?.GetValue<string>()
            ?? Path.Combine(Path.GetDirectoryName(indexPath)!, "captures");
        var captureRequests = sheets.Select(value => (value.Path, value.Name, HashFile(value.Path))).ToArray();
        var captureTimer = Stopwatch.StartNew();
        var captures = RenderActions.CaptureSchDocSheets(client, captureRequests, captureDirectory);
        captureTimer.Stop();
        var closeProjectAfter = JsonFields.Bool(parameters, "close_project_after", false);
        var retainDocumentsAfter = JsonFields.Bool(parameters, "retain_documents_after", false);
        if (closeProjectAfter && retainDocumentsAfter)
            throw new ApiException(400, "CHECK_LIFECYCLE_OPTIONS_CONFLICT", "close_project_after and retain_documents_after are mutually exclusive.");
        if (retainDocumentsAfter)
            AutomationModule.RetainNativeDependencyPaths(sheets.Select(value => value.Path).ToArray());
        var projectCloseTimer = Stopwatch.StartNew();
        if (closeProjectAfter)
            _ = WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
        projectCloseTimer.Stop();
        return new
        {
            status = "checked",
            path = projectPath,
            report_path = reportPath,
            report_hash = reportHash,
            index_hash = report["index_hash"]!.GetValue<string>(),
            compiled_contract_path = (string?)null,
            compiled_contract_hash = contractHash,
            native_message_count = snapshot.TotalCount,
            addressed,
            unresolved,
            ambiguous,
            requires_attention = requiresAttention,
            max_error_level = snapshot.MaxErrorLevel,
            compile_success = compileSuccess,
            capture_directory = captureDirectory,
            captures,
            check_profile = new
            {
                total_ms = totalTimer.ElapsedMilliseconds,
                preflight_ms = preflightTimer.ElapsedMilliseconds,
                compile_and_message_snapshot_ms = compileTimer.ElapsedMilliseconds,
                diagnostic_resolution_ms = resolveTimer.ElapsedMilliseconds,
                duplicate_net_inspection_ms = duplicateNetTimer.ElapsedMilliseconds,
                report_write_ms = reportTimer.ElapsedMilliseconds,
                capture_cache_ms = captureTimer.ElapsedMilliseconds,
                capture_hits = captures.Count(value => value.cache == "hit"),
                capture_misses = captures.Count(value => value.cache == "miss"),
                project_close_ms = projectCloseTimer.ElapsedMilliseconds
            },
            project_closed_after = closeProjectAfter,
            documents_retained_after = retainDocumentsAfter,
            altium_required = true,
            authority = report["authority"]!.GetValue<string>()
        };
    }

    private static Observation ObserveSheetCached(IClient client, string path, string bundlePath, bool force, out bool cacheHit, out string cacheReason)
    {
        var sourceSha256 = HashFile(path);
        cacheReason = force ? "force-refresh" : "binding-missing";
        if (!force && TryCachedObservation(bundlePath, sourceSha256, out var cached, out cacheReason))
        {
            cacheHit = true;
            return cached;
        }
        Observation observation;
        using (Prof.Span("schematic.observe_native"))
            observation = ObserveSheet(client, path);
        using var profWrite = Prof.Span("schematic.observe_write");
        ProviderDocuments.StampAndWrite(bundlePath, observation.Bundle);
        var binding = new JsonObject
        {
            ["schema"] = ObserveCacheSchema,
            ["version"] = Version,
            ["source_sha256"] = sourceSha256,
            ["bundle_content_hash"] = observation.Bundle["content_hash"]!.DeepClone(),
            ["worker_sha256"] = WorkerSha256.Value,
            ["generator_identity"] = ObserveGeneratorIdentity
        };
        ProviderDocuments.StampAndWrite(bundlePath + ".cache.json", binding);
        cacheHit = false;
        return observation;
    }

    private static bool TryCachedObservation(string bundlePath, string sourceSha256, out Observation observation, out string reason)
    {
        observation = null!;
        reason = "binding-missing";
        var bindingPath = bundlePath + ".cache.json";
        if (!File.Exists(bundlePath) || !File.Exists(bindingPath))
            return false;
        try
        {
            var bundle = ReadCanonical(bundlePath, BundleSchema);
            var binding = JsonNode.Parse(File.ReadAllText(bindingPath, Encoding.UTF8))?.AsObject() ?? throw new InvalidDataException("cache binding is not an object");
            if (binding["schema"]?.GetValue<string>() != ObserveCacheSchema || binding["version"]?.GetValue<string>() != Version)
            {
                reason = "binding-schema";
                return false;
            }
            var supplied = binding["content_hash"]?.GetValue<string>();
            if (supplied != "sha256:" + ProviderDocuments.Hash(binding))
            {
                reason = "binding-hash";
                return false;
            }
            if (binding["source_sha256"]?.GetValue<string>() != sourceSha256 || bundle["native_sha256"]?.GetValue<string>() != sourceSha256)
            {
                reason = "source-hash";
                return false;
            }
            if (binding["worker_sha256"]?.GetValue<string>() != WorkerSha256.Value)
            {
                reason = "worker-identity";
                return false;
            }
            if (binding["generator_identity"]?.GetValue<string>() != ObserveGeneratorIdentity)
            {
                reason = "generator-identity";
                return false;
            }
            if (binding["bundle_content_hash"]?.GetValue<string>() != bundle["content_hash"]?.GetValue<string>())
            {
                reason = "bundle-hash";
                return false;
            }
            var loss = bundle["loss_report"]?.AsObject() ?? throw new InvalidDataException("cached bundle loss report missing");
            var complete = loss["complete"]?.GetValue<bool>() ?? false;
            var resources = bundle["resources"]?.AsArray() ?? throw new InvalidDataException("cached bundle resources missing");
            observation = new Observation(bundle, sourceSha256, complete, resources.Count, 0, "hit");
            reason = "exact-binding";
            return true;
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidDataException or ApiException)
        {
            reason = "invalid:" + error.GetType().Name;
            return false;
        }
    }

    private static Observation ObserveSheet(IClient client, string path)
    {
        var timer = Stopwatch.StartNew();
        var nativeSha = HashFile(path);
        var document = OpenedModifiedDocuments.Open(client, "SCH", path)
            ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        // Read-only guard (ReadOnlyDocumentGuard): a detected change (bytes or modified flag) fails the observation; the flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic observation", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var pinOwners = PinOwners(schematic);
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
            var resources = new JsonArray();
            var blockers = new JsonArray();
            var warnings = new List<object>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var primitiveIndex = 0;
            try
            {
                // Index walk only. Per-name lookups are the campaign anti-pattern.
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator), primitiveIndex++)
                {
                    var objectId = value.Internal_GetState_ObjectId();
                    // The document iterator flattens several child records into
                    // its top-level walk. They are already encoded losslessly by
                    // their owning component or harness connector and must not
                    // become duplicate resources or false loss blockers.
                    if (IsOwnedStructural(objectId))
                        continue;
                    var encoded = EncodePrimitive(value, objectId, warnings, Path.GetFileNameWithoutExtension(path), primitiveIndex);
                    // AD materializes an eight-character runtime UniqueID for
                    // some top-level parameters whose native record has no
                    // persisted ID. It changes after a fresh load and cannot
                    // participate in canonical observed state. Bind those
                    // resources to their complete semantic payload instead;
                    // the ordinary duplicate suffix below handles identical
                    // parameter records deterministically by walk order.
                    if (encoded is not null && objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eParameter"))
                    {
                        encoded["unique_id"] = SchTextIdentity.ParameterUniqueId(encoded);
                    }
                    if (encoded is not null && encoded["kind"]?.GetValue<string>() == "pin")
                    {
                        var pinId = encoded["unique_id"]?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(pinId) && pinOwners.TryGetValue(pinId, out var owner))
                            encoded["owner_unique_id"] = owner;
                    }
                    if (encoded is null)
                    {
                        AddBlocker(blockers, path, primitiveIndex, objectId, "unsupported-sch-primitive", "Native schematic primitive kind has no lossless codec.", value);
                        continue;
                    }
                    var uniqueId = encoded["unique_id"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(uniqueId))
                        uniqueId = $"index:{primitiveIndex:D6}";
                    if (!seen.Add(uniqueId))
                        uniqueId = uniqueId + "-" + primitiveIndex.ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
                    var kind = encoded["kind"]!.GetValue<string>();
                    var address = "schematic/" + Slug(Path.GetFileNameWithoutExtension(path)) + "/" + kind + "/" + Slug(uniqueId);
                    resources.Add(new JsonObject
                    {
                        ["address"] = address,
                        ["name"] = uniqueId,
                        ["kind"] = kind,
                        ["ownership"] = "observe",
                        ["object_id"] = objectId,
                        ["object_kind"] = AltiumKinds.SchObject(objectId),
                        ["spec"] = encoded
                    });
                }
            }
            finally
            {
                var owned = iterator;
                SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned);
            }
            var loss = new JsonObject
            {
                ["schema"] = LossSchema,
                ["version"] = Version,
                ["complete"] = blockers.Count == 0,
                ["blockers"] = blockers
            };
            var bundle = new JsonObject
            {
                ["schema"] = BundleSchema,
                ["version"] = Version,
                ["sheet_name"] = Path.GetFileNameWithoutExtension(path),
                ["native_unique_id"] = schematic.GetState_UniqueId(),
                ["native_sha256"] = nativeSha,
                ["coordinate_system"] = new JsonObject
                {
                    ["linear_unit"] = "pm",
                    ["angle_encoding"] = "round-trip-decimal-string",
                    ["native_tcoord_pm"] = 2540,
                    ["native_envelope_unit"] = "tcoord"
                },
                ["resources"] = resources,
                ["loss_report"] = loss,
                ["walk"] = "index",
                ["primitive_count"] = primitiveIndex,
                ["authority"] = "single-pass ISch_Document iterator; ownership=observe on first pull"
            };
            var unchanged = guard.Verify();
            return new Observation(bundle, nativeSha, loss["complete"]!.GetValue<bool>(), resources.Count, timer.ElapsedMilliseconds, "miss") { ReadOnlyUnchanged = unchanged };
        }
    }

    private static JsonObject? EncodePrimitive(SCH.ISch_BasicContainer value, int objectId, List<object> warnings, string context, int itemIndex)
    {
        var document = EncodeDocumentKind(value, objectId);
        if (document is not null)
            return MergeCommon(value, objectId, document, warnings, context, itemIndex);
        var specific = LibraryActions.CodecSchSpecific(value, objectId, warnings, context, itemIndex);
        if (specific["kind"]?.GetValue<string>() is not string kind || kind == "other")
            return null;
        return MergeCommon(value, objectId, specific, warnings, context, itemIndex);
    }

    private static JsonObject? EncodeDocumentKind(SCH.ISch_BasicContainer value, int objectId)
    {
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eWire"))
            return Polyline((SCH.ISch_Polygon)value, "wire");
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eBus"))
            return Polyline((SCH.ISch_Polygon)value, "bus");
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eBlanket"))
            return Polyline((SCH.ISch_Polygon)value, "blanket");
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSignalHarness"))
        {
            if (value is not SCHInterfaces.ISchSignalHarness signal)
                throw new ApiException(409, "SIGNAL_HARNESS_INTERFACE_UNAVAILABLE", "Native signal harness does not implement the typed SCHInterfaces interface.");
            // Guarded getters (SCH-HARNESS-READ1): a failing one is named in read_errors, not thrown.
            var readErrors = new List<string>();
            var encoded = new JsonObject
            {
                ["kind"] = "signal-harness",
                ["vertices"] = new JsonArray(SchematicActions.SignalHarnessVertices(signal, readErrors)
                    .Select(vertex => (JsonNode?)LibraryActions.CodecPoint(new DXP.Point { X = vertex.X, Y = vertex.Y })).ToArray()),
                ["line_width"] = SchematicActions.SignalHarnessRead(readErrors, "GetState_LineWidth", () => (int?)signal.GetState_LineWidth()),
            };
            var harnessType = SchematicActions.SignalHarnessType((SCH.ISch_BasicContainer)value);
            encoded["harness_type"] = harnessType.Type;
            // Only a type that no native route reads adds a field, so healthy state addresses do not move.
            if (harnessType.Absent is not null)
                encoded["harness_type_absent"] = harnessType.Absent;
            // read_errors joins the state only when a getter failed, so healthy state addresses do not move.
            if (readErrors.Count > 0)
                encoded["read_errors"] = new JsonArray(readErrors.Select(error => (JsonNode?)error).ToArray());
            return encoded;
        }
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eBusEntry"))
        {
            var line = (SCH.ISch_Line)value;
            return new JsonObject
            {
                ["kind"] = "bus-entry",
                ["corner"] = LibraryActions.CodecPoint(SCH.ISch_LineHelper.GetState_Corner(line)),
                ["line_width"] = (int)SCH.ISch_LineHelper.GetState_LineWidth(line)
            };
        }
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eJunction"))
            return new JsonObject { ["kind"] = "junction", ["size"] = (int)SCH.ISch_JunctionHelper.GetState_Size((SCH.ISch_Junction)value) };
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eNetLabel"))
            return new JsonObject { ["kind"] = "net-label", ["text"] = value.GetState_Text() };
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePowerObject"))
            return new JsonObject { ["kind"] = "power-port", ["name"] = value.GetState_Text() };
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePort"))
        {
            var port = (SCH.ISch_Port)value;
            return new JsonObject
            {
                ["kind"] = "port",
                ["name"] = port.GetState_Name(),
                ["width_internal"] = port.GetState_Width(),
                ["height_internal"] = port.GetState_Height(),
                ["auto_size"] = port.GetState_AutoSize()
            };
        }
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eNoERC"))
            return new JsonObject { ["kind"] = "no-connect" };
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eImage"))
        {
            var image = (SCH.ISch_Image)value;
            var rectangle = (SCH.ISch_Rectangle)value;
            return new JsonObject
            {
                ["kind"] = "image",
                ["file_name"] = image.GetState_FileName(),
                ["embedded"] = image.GetState_EmbedImage(),
                ["keep_aspect"] = image.GetState_KeepAspect(),
                ["corner"] = LibraryActions.CodecPoint(SCH.ISch_RectangleHelper.GetState_Corner(rectangle)),
                ["line_width"] = (int)SCH.ISch_RectangleHelper.GetState_LineWidth(rectangle),
                ["solid"] = rectangle.GetState_IsSolid(),
                ["transparent"] = rectangle.GetState_Transparent()
            };
        }
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eParameterSet"))
            return ParameterSet((SCH.ISch_ParameterSet)value);
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eHarnessConnector"))
            return Harness((SCH.ISch_HarnessConnector)value);
        if (AltiumEnum.NameOf((SCH.TObjectId)objectId) is "eSheetSymbol" or "eReuseSheetSymbol")
            return EncodeSheetSymbol((SCH.ISch_SheetSymbol)value);
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"))
        {
            var entry = (SCH.ISch_SheetEntry)value;
            return new JsonObject
            {
                ["kind"] = "sheet-entry",
                ["name"] = entry.GetState_Name(),
                ["side"] = (int)SCH.ISch_SheetEntryHelper.GetState_Side(entry),
                ["io_type"] = (int)SCH.ISch_SheetEntryHelper.GetState_IOType(entry)
            };
        }
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetName"))
            return new JsonObject { ["kind"] = "sheet-name", ["text"] = value.GetState_Text() };
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetFileName"))
            return new JsonObject { ["kind"] = "sheet-file-name", ["text"] = value.GetState_Text() };
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
        {
            var component = (SCH.ISch_Component)value;
            return new JsonObject
            {
                ["kind"] = "component",
                ["designator"] = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text(),
                ["lib_reference"] = Optional(component.GetState_LibReference),
                ["library_path"] = Optional(component.GetState_LibraryPath),
                ["source_library_name"] = Optional(component.GetState_SourceLibraryName),
                ["part_id"] = OptionalInt(component.GetState_CurrentPartID),
                ["implementations"] = LibraryActions.ImplementationsCodec(component)
            };
        }
        return null;
    }

    private static JsonObject MergeCommon(SCH.ISch_BasicContainer value, int objectId, JsonObject specific, List<object> warnings, string context, int itemIndex)
    {
        specific["unique_id"] = value.GetState_UniqueId();
        specific["object_id"] = objectId;
        if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSignalHarness"))
        {
            if (value is not SCHInterfaces.IGraphicalObject signalGraphical)
                throw new ApiException(409, "SIGNAL_HARNESS_GRAPHICAL_INTERFACE_UNAVAILABLE", "Native signal harness lacks the typed SCHInterfaces graphical interface.");
            var readErrors = new List<string>();
            var point = SchematicActions.SignalHarnessRead(readErrors, "GetState_Location", () => { var location = signalGraphical.GetState_Location(); return ((int X, int Y)?)(location.X, location.Y); });
            specific["identifier"] = SchematicActions.SignalHarnessRead(readErrors, "GetState_IdentifierString", value.GetState_IdentifierString);
            specific["description"] = SchematicActions.SignalHarnessRead(readErrors, "GetState_DescriptionString", value.GetState_DescriptionString);
            specific["x_internal"] = point?.X;
            specific["y_internal"] = point?.Y;
            specific["color"] = SchematicActions.SignalHarnessRead(readErrors, "GetState_Color", () => (int?)unchecked((int)signalGraphical.GetState_Color()));
            specific["area_color"] = SchematicActions.SignalHarnessRead(readErrors, "GetState_AreaColor", () => (int?)unchecked((int)signalGraphical.GetState_AreaColor()));
            if (readErrors.Count > 0)
            {
                if (specific["read_errors"] is not JsonArray all)
                    specific["read_errors"] = all = new JsonArray();
                foreach (var error in readErrors)
                    all.Add(error);
            }
            return specific;
        }
        if (value is SCH.ISch_GraphicalObject graphical)
        {
            var common = LibraryActions.CodecSchCommon(value, graphical, objectId, warnings, context, itemIndex);
            foreach (var pair in common)
            {
                if (!specific.ContainsKey(pair.Key))
                    specific[pair.Key] = pair.Value?.DeepClone();
            }
            // Evaluated identifier/description text (=CurrentTime ...) is not state: text-bearing records store and
            // hash their raw text (SCHIR-LIVE2 flag 1: two refreshes of an unchanged sheet gave two addresses).
            if (SchTextIdentity.IsTextKind(AltiumKinds.SchObject(objectId)))
                SchTextIdentity.Stabilize(specific, graphical.GetState_Text());
        }
        return specific;
    }

    private static JsonObject Polyline(SCH.ISch_Polygon polygon, string kind)
    {
        var vertices = new JsonArray();
        var count = polygon.GetState_VerticesCount();
        for (var index = 1; index <= count; index++)
            vertices.Add(LibraryActions.CodecPoint(SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index)));
        return new JsonObject
        {
            ["kind"] = kind,
            ["vertices"] = vertices,
            ["line_width"] = (int)SCH.ISch_PolygonHelper.GetState_LineWidth(polygon)
        };
    }

    private static JsonObject ParameterSet(SCH.ISch_ParameterSet value)
    {
        var parameters = new JsonObject();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(value) ?? throw new ApiException(422, "PARAMETER_SET_ITERATOR_UNAVAILABLE", value.GetState_UniqueId());
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eParameter"))
                    continue;
                var parameter = (SCH.ISch_Parameter)child;
                parameters[parameter.GetState_Name()] = parameter.GetState_Text();
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(value, ref owned);
        }
        return new JsonObject
        {
            ["kind"] = "parameter-set",
            ["name"] = value.GetState_Name(),
            ["orientation"] = value.Internal_GetState_Orientation(),
            ["style"] = value.Internal_GetState_Style(),
            ["parameters"] = parameters
        };
    }

    private static JsonObject Harness(SCH.ISch_HarnessConnector value)
    {
        var entries = new JsonArray();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(value) ?? throw new ApiException(422, "HARNESS_ITERATOR_UNAVAILABLE", value.GetState_UniqueId());
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eHarnessEntry"))
                    continue;
                var entry = (SCH.ISch_HarnessEntry)child;
                var location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)entry);
                entries.Add(new JsonObject
                {
                    ["stable_id"] = entry.GetState_UniqueId(),
                    ["name"] = entry.GetState_Name(),
                    ["x_internal"] = location.X,
                    ["y_internal"] = location.Y,
                    ["side"] = (int)SCH.ISch_HarnessEntryHelper.GetState_Side(entry),
                    ["distance_from_top_internal"] = entry.GetState_DistanceFromTop()
                });
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(value, ref owned);
        }
        var group = (SCH.ISch_RectangularGroup)value;
        var typed = (SCHInterfaces.ISchHarnessConnector)value;
        return new JsonObject
        {
            ["kind"] = "harness-connector",
            ["name"] = SCH.ISch_HarnessConnectorHelper.GetState_SchHarnessConnectorType(value).GetState_Text(),
            ["harness_type"] = typed.GetState_HarnessType(),
            ["width_internal"] = group.GetState_XSize(),
            ["height_internal"] = group.GetState_YSize(),
            ["primary_connection_position_internal"] = typed.GetState_PrimaryConnectionPosition(),
            ["line_width"] = (int)SCH.ISch_HarnessConnectorHelper.GetState_LineWidth(value),
            ["entries"] = entries
        };
    }

    private static JsonObject EncodeSheetSymbol(SCH.ISch_SheetSymbol symbol)
    {
        var entries = new JsonArray();
        string? name = null;
        string? fileName = null;
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(symbol) ?? throw new ApiException(422, "SHEET_SYMBOL_ITERATOR_UNAVAILABLE", symbol.GetState_UniqueId());
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var childId = child.Internal_GetState_ObjectId();
                if (childId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetName"))
                    name = child.GetState_Text();
                else if (childId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetFileName"))
                    fileName = child.GetState_Text();
                else if (childId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"))
                {
                    var entry = (SCH.ISch_SheetEntry)child;
                    entries.Add(new JsonObject
                    {
                        ["unique_id"] = entry.GetState_UniqueId(),
                        ["name"] = entry.GetState_Name(),
                        ["side"] = (int)SCH.ISch_SheetEntryHelper.GetState_Side(entry),
                        ["io_type"] = (int)SCH.ISch_SheetEntryHelper.GetState_IOType(entry)
                    });
                }
            }
        }
        finally
        {
            var owned = iterator;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(symbol, ref owned);
        }
        var group = (SCH.ISch_RectangularGroup)symbol;
        var kind = symbol.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eReuseSheetSymbol") ? "reusable-sheet" : "hierarchical-sheet";
        return new JsonObject
        {
            ["kind"] = "sheet-symbol",
            ["mode"] = kind,
            ["name"] = name,
            ["file_name"] = fileName,
            ["width_internal"] = group.GetState_XSize(),
            ["height_internal"] = group.GetState_YSize(),
            ["entries"] = entries
        };
    }

    private static Dictionary<string, string> PinOwners(SCH.ISch_Document schematic)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var roots = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", schematic.GetState_UniqueId());
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(roots); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(roots))
            {
                if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                var owner = value.GetState_UniqueId();
                if (string.IsNullOrWhiteSpace(owner))
                    continue;
                var children = SCH.ISch_BasicContainerHelper.SchIterator_Create(value);
                if (children is null)
                    continue;
                try
                {
                    for (var child = SCH.ISch_IteratorHelper.FirstSchObject(children); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(children))
                    {
                        if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                            continue;
                        var pinId = child.GetState_UniqueId();
                        if (!string.IsNullOrWhiteSpace(pinId))
                            owners[pinId] = owner;
                    }
                }
                finally
                {
                    var owned = children;
                    SCH.ISch_BasicContainerHelper.SchIterator_Destroy(value, ref owned);
                }
            }
        }
        finally
        {
            var owned = roots;
            SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned);
        }
        return owners;
    }

    internal static JsonObject CreatePlan(JsonObject desired, JsonObject observed)
    {
        var wanted = Resources(desired);
        var actual = Resources(observed);
        var operations = new JsonArray();
        var blockers = new JsonArray();
        foreach (var address in wanted.Keys.Union(actual.Keys).OrderBy(value => value, StringComparer.Ordinal))
        {
            wanted.TryGetValue(address, out var want);
            actual.TryGetValue(address, out var have);
            var ownership = (want ?? have)!["ownership"]?.GetValue<string>() ?? "observe";
            string action;
            string reason;
            if (want is null)
            {
                action = "preserve";
                reason = "unmanaged native resource";
            }
            else if (have is null)
            {
                action = ownership == "managed" ? "create" : "blocked";
                reason = ownership == "managed" ? "missing from native sheet" : "ownership mode " + ownership + " requires an existing native resource";
            }
            else if (ownership is "observe" or "imported")
            {
                action = "preserve";
                reason = "ownership mode " + ownership;
            }
            else
            {
                var before = ProviderDocuments.Hash(have["spec"]!);
                var after = ProviderDocuments.Hash(want["spec"]!);
                action = before == after ? "no-op" : "update";
                reason = action == "no-op" ? "desired matches observed" : "managed spec differs";
            }
            var row = new JsonObject
            {
                ["address"] = address,
                ["name"] = (want ?? have)!["name"]!.GetValue<string>(),
                ["action"] = action,
                ["reason"] = reason
            };
            operations.Add(row);
            if (action is "blocked" or "conflict")
                blockers.Add(row.DeepClone());
        }
        var changeCount = operations.Count(value => value!["action"]!.GetValue<string>() is "create" or "update" or "move" or "delete" or "state-update");
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = Version,
            ["desired_hash"] = desired["content_hash"]!.DeepClone(),
            ["observed_hash"] = observed["content_hash"]!.DeepClone(),
            ["operations"] = operations,
            ["blockers"] = blockers,
            ["summary"] = new JsonObject
            {
                ["change_count"] = changeCount,
                ["blocker_count"] = blockers.Count,
                ["preserve_count"] = operations.Count(value => value!["action"]!.GetValue<string>() is "preserve" or "no-op")
            }
        };
        plan["content_hash"] = "sha256:" + ProviderDocuments.Hash(plan);
        return plan;
    }

    private static Dictionary<string, JsonObject> Resources(JsonObject bundle) =>
        bundle["resources"]!.AsArray().ToDictionary(item => item!["address"]!.GetValue<string>(), item => item!.AsObject(), StringComparer.Ordinal);

    private static void AddBlocker(JsonArray blockers, string path, int index, int objectId, string code, string message, SCH.ISch_BasicContainer value)
    {
        blockers.Add(new JsonObject
        {
            ["id"] = Slug(path) + "-" + code + "-" + index.ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
            ["code"] = code,
            ["resource"] = path,
            ["object_id"] = objectId,
            ["object_kind"] = AltiumKinds.SchObject(objectId),
            ["unique_id"] = value.GetState_UniqueId(),
            ["description"] = value.GetState_DescriptionString(),
            ["message"] = message
        });
    }

    private static bool IsOwnedStructural(int objectId) =>
        AltiumEnum.NameOf((SCH.TObjectId)objectId) is "eImplementation" or "eImplementationMap"
            or "eImplementationsList" or "eMapDefiner"
            or "eHarnessEntry" or "eHarnessConnectorType";

    private static void BindSheetCaptures(IClient client, JsonArray sheets, string captureDirectory, bool force = false)
    {
        var requests = new List<(string Path, string Name, string SourceSha256)>();
        foreach (var node in sheets)
        {
            var sheet = node!.AsObject();
            requests.Add((sheet["path"]!.GetValue<string>(), sheet["name"]!.GetValue<string>(), sheet["native_sha256"]!.GetValue<string>()));
        }
        var captures = RenderActions.CaptureSchDocSheets(client, requests, captureDirectory, force: force);
        var byName = captures.ToDictionary(value => value.name, StringComparer.OrdinalIgnoreCase);
        foreach (var node in sheets)
        {
            var sheet = node!.AsObject();
            if (!byName.TryGetValue(sheet["name"]!.GetValue<string>(), out var capture))
                throw new ApiException(422, "SCHDOC_CAPTURE_MISSING", sheet["name"]!.GetValue<string>());
            sheet["capture_hash"] = "sha256:" + capture.capture_hash;
            sheet["capture_path"] = capture.capture_path;
            sheet["capture_format"] = capture.format;
            sheet["capture_backend"] = capture.backend;
            sheet["capture_cache"] = capture.cache;
            if (capture.vector_path is not null)
                sheet["capture_vector_path"] = capture.vector_path;
            if (capture.vector_sha256 is not null)
                sheet["capture_vector_sha256"] = capture.vector_sha256;
        }
    }

    private static object Result(string path, string bundlePath, Observation observation, IReadOnlyList<RenderActions.SchDocCapture> captures) => new
    {
        status = observation.Complete ? "refreshed" : "blocked",
        path,
        bundle_path = bundlePath,
        bundle_hash = observation.Bundle["content_hash"]!.GetValue<string>(),
        native_sha256 = observation.NativeSha256,
        complete = observation.Complete,
        resource_count = observation.ResourceCount,
        primitive_count = observation.Bundle["primitive_count"]!.GetValue<int>(),
        loss_report = observation.Bundle["loss_report"],
        observe_profile = new
        {
            total_ms = observation.ObserveMs,
            primitives = observation.Bundle["primitive_count"]!.GetValue<int>(),
            cache = observation.Cache
        },
        captures,
        read_only_unchanged = observation.ReadOnlyUnchanged,
        authority = "single-pass SchDoc index walk to org.etch.schematic-bundle; native painter capture cached by source-sheet hash"
    };

    private static JsonObject ReadCanonical(string path, string schema)
    {
        var value = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject() ?? throw new ApiException(400, "SCHEMATIC_BUNDLE_INVALID", path);
        if (!IrNamespace.Matches(value["schema"]?.GetValue<string>(), schema) || value["version"]?.GetValue<string>() != Version)
            throw new ApiException(400, "SCHEMATIC_BUNDLE_SCHEMA_UNSUPPORTED", path);
        var supplied = value["content_hash"]?.GetValue<string>();
        var actual = "sha256:" + ProviderDocuments.Hash(value);
        if (supplied != actual)
            throw new ApiException(409, "SCHEMATIC_BUNDLE_HASH_STALE", path, new
            {
                supplied,
                actual
            });
        return value;
    }

    private static string SchDocPath(JsonElement value, string name)
    {
        var path = RequiredPath(value, name);
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        return path;
    }

    private static string RequiredPath(JsonElement value, string name)
    {
        var supplied = JsonFields.String(value, name);
        if (string.IsNullOrWhiteSpace(supplied))
            throw new ApiException(400, "PATH_REQUIRED", name);
        return ServerConfig.Load().RequireAllowedPath(supplied);
    }

    private static string? OptionalPath(JsonElement value, string name)
    {
        var supplied = JsonFields.String(value, name);
        return string.IsNullOrWhiteSpace(supplied) ? null : ServerConfig.Load().RequireAllowedPath(supplied);
    }

    private static void CloseSheet(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is null)
                return;
            if (open.GetModified())
                return;
            IClientHelper.CloseDocument(client, open);
            System.Threading.Thread.Sleep(50);
        }
    }

    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);

    private static string Slug(string value)
    {
        var text = new string(value.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '-').ToArray()).Trim('-', '.', '_');
        if (text.Length == 0 || !char.IsLetter(text[0]))
            text = "item-" + text;
        return text;
    }

    private static string? Optional(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (Exception) { return null; }
    }

    private static int? OptionalInt(Func<int> read)
    {
        try
        {
            return read();
        }
        catch (Exception) { return null; }
    }

    private static void WriteJson(string path, JsonNode value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = File.Create(temporary))
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, SkipValidation = true }))
            WriteNode(writer, value);
        File.Move(temporary, path, true);
    }

    private static void WriteNode(Utf8JsonWriter writer, JsonNode? node)
    {
        if (node is null || node.GetValueKind() == JsonValueKind.Null)
        {
            writer.WriteNullValue();
            return;
        }
        if (node is JsonObject obj)
        {
            writer.WriteStartObject();
            foreach (var pair in obj)
            {
                writer.WritePropertyName(pair.Key);
                WriteNode(writer, pair.Value);
            }
            writer.WriteEndObject();
            return;
        }
        if (node is JsonArray array)
        {
            writer.WriteStartArray();
            foreach (var item in array)
                WriteNode(writer, item);
            writer.WriteEndArray();
            return;
        }
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text))
            {
                writer.WriteStringValue(text);
                return;
            }
            if (value.TryGetValue<bool>(out var flag))
            {
                writer.WriteBooleanValue(flag);
                return;
            }
            if (value.TryGetValue<int>(out var number))
            {
                writer.WriteNumberValue(number);
                return;
            }
            if (value.TryGetValue<long>(out var wide))
            {
                writer.WriteNumberValue(wide);
                return;
            }
            if (value.TryGetValue<double>(out var real))
            {
                writer.WriteNumberValue(real);
                return;
            }
        }
        writer.WriteNullValue();
    }

    private static JsonObject DictionaryNode(IReadOnlyDictionary<string, string> values)
    {
        var node = new JsonObject();
        foreach (var pair in values.OrderBy(item => item.Key, StringComparer.Ordinal))
            node[pair.Key] = pair.Value;
        return node;
    }

    private static string JoinKey(string path, string uniqueId) => Path.GetFullPath(path) + "\n" + uniqueId;

    private static void IndexUnique(Dictionary<string, BoundResource> uniqueMap, BoundSheet sheet, string? uniqueId, string address)
    {
        if (string.IsNullOrWhiteSpace(uniqueId))
            return;
        uniqueMap.TryAdd(JoinKey(sheet.Path, uniqueId), new BoundResource(sheet, address, uniqueId));
    }

    private static void AppendDuplicateNetNameRows(JsonArray rows, List<BoundSheet> sheets, string projectPath, ref int addressed, ref int unresolved, ref bool requiresAttention)
    {
        var inspect = ConnectivityActions.InspectSchematic(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            compile = false
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        if (!document.RootElement.TryGetProperty("nets", out var nets) || nets.ValueKind != JsonValueKind.Array)
            return;
        var groups = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var net in nets.EnumerateArray())
        {
            var raw = net.TryGetProperty("full_name", out var full) ? full.GetString() : net.TryGetProperty("name", out var name) ? name.GetString() : "";
            var key = NetNameKey(raw);
            if (string.IsNullOrWhiteSpace(key))
                continue;
            groups[key] = groups.GetValueOrDefault(key) + 1;
            display.TryAdd(key, raw ?? key);
        }
        var offenders = NameResources(sheets);
        foreach (var pair in groups.Where(value => value.Value > 1).OrderBy(value => value.Key, StringComparer.Ordinal))
        {
            var text = $"Duplicate net name {display[pair.Key]} appears as {pair.Value} disjoint compiled nets";
            var matches = offenders.Where(value => NetNameKey(value.Name) == pair.Key).ToList();
            if (matches.Count == 0)
            {
                rows.Add(DuplicateRow(null, text, "unresolved", display[pair.Key], null, null));
                unresolved++;
                requiresAttention = true;
                continue;
            }
            foreach (var match in matches)
            {
                rows.Add(DuplicateRow(match, text, "addressed", display[pair.Key], match.Kind, match.Sheet.Name));
                addressed++;
                requiresAttention = true;
            }
        }
    }

    private static string NetNameKey(string? value)
    {
        var text = value ?? "";
        if (text.Contains('.') && !text.StartsWith('.'))
        {
            var tail = text.Split('.')[^1];
            if (tail.Length > 0 && tail.Replace("_", "").All(char.IsLetterOrDigit))
                text = tail;
        }
        return text.ToLowerInvariant();
    }

    private static List<NamedResource> NameResources(List<BoundSheet> sheets)
    {
        var rows = new List<NamedResource>();
        foreach (var sheet in sheets)
        {
            if (sheet.Bundle["resources"] is not JsonArray resources)
                continue;
            foreach (var resource in resources)
            {
                if (resource is not JsonObject node)
                    continue;
                var spec = node["spec"] as JsonObject;
                var kind = node["kind"]?.GetValue<string>() ?? spec?["kind"]?.GetValue<string>();
                var address = node["address"]?.GetValue<string>();
                var unique = spec?["unique_id"]?.GetValue<string>() ?? node["name"]?.GetValue<string>();
                if (kind == "port" && spec?["name"]?.GetValue<string>() is { } portName)
                    rows.Add(new NamedResource(sheet, address ?? "", unique ?? "", "port", portName));
                else if (kind == "net-label" && spec?["text"]?.GetValue<string>() is { } label)
                    rows.Add(new NamedResource(sheet, address ?? "", unique ?? "", "net-label", label));
                else if (kind == "sheet-symbol" && spec?["entries"] is JsonArray entries)
                {
                    foreach (var entry in entries)
                    {
                        var name = entry?["name"]?.GetValue<string>();
                        if (string.IsNullOrWhiteSpace(name))
                            continue;
                        rows.Add(new NamedResource(sheet, address ?? "", entry?["unique_id"]?.GetValue<string>() ?? entry?["stable_id"]?.GetValue<string>() ?? unique ?? "", "sheet-entry", name));
                    }
                }
            }
        }
        return rows;
    }

    private static JsonObject DuplicateRow(NamedResource? match, string text, string status, string net, string? kind, string? sheet) => new()
    {
        ["identity"] = new JsonObject
        {
            ["sheet_bundle_hash"] = match?.Sheet.BundleHash,
            ["ir_address"] = match?.Address,
            ["native_unique_id"] = match?.UniqueId,
            ["callback"] = new JsonObject
            {
                ["process"] = "etch:duplicate-net-name",
                ["parameters"] = new JsonObject { ["net"] = net, ["kind"] = kind, ["sheet"] = sheet }
            }
        },
        ["status"] = status,
        ["severity"] = "error",
        ["requires_attention"] = true,
        ["code"] = "duplicate-net-name",
        ["text"] = text,
        ["reason"] = "same name compiled as disjoint INets; hierarchical continuation or unique names required"
    };

    private static bool PathsEqual(string left, string? right)
    {
        if (string.IsNullOrWhiteSpace(right))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private sealed record Observation(JsonObject Bundle, string NativeSha256, bool Complete, int ResourceCount, long ObserveMs, string Cache)
    {
        /// <summary>Read-only guard verdict of a native observation (null on a cache hit: no document was read).</summary>
        public JsonNode? ReadOnlyUnchanged { get; init; }
    }
    private sealed record BoundSheet(string Path, string Name, string BundleHash, JsonObject Bundle);
    private sealed record BoundResource(BoundSheet Sheet, string Address, string UniqueId);
    private sealed record NamedResource(BoundSheet Sheet, string Address, string UniqueId, string Kind, string Name);
}
