using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Altium.WorkspaceManager.Changes;
using Altium.WorkspaceManager.DataModel;
using Altium.WorkspaceManager.Differences;
using Changes.Interfaces;
using Differences.Interfaces;
using DXP;
using EDP;
using RT_Workspace;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Hash-bound, rollback-protected wrapper around Altium's native schematic-to-PCB ECO pipeline.</summary>
internal static partial class PcbEcoActions
{
    private const string Transport = "ProjectHelper.DoCompare + native Difference.CreateECO/ChangeManager.ExecuteChanges via DifferenceManager.Action_PerformECOs(true)";

    internal static object SyncCheck(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.sync.check params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "report_path", "artifact_path", "cache_directory", "force_cold_compare");
        JsonFields.Require(parameters, "project_path", "pcb_path", "report_path", "artifact_path", "expected_project_sha256", "expected_pcb_sha256");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(RequiredString(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(RequiredString(parameters, "pcb_path"));
        var reportPath = config.RequireAllowedPath(RequiredString(parameters, "report_path"));
        OutputFolderCore.RefuseDesignFile(reportPath, "report_path");   // never a design file (native backstop)
        var artifactPath = config.RequireAllowedPath(RequiredString(parameters, "artifact_path"));
        ValidateSyncPaths(projectPath, pcbPath, reportPath, artifactPath);
        RequireHash(projectPath, RequiredString(parameters, "expected_project_sha256"));
        RequireHash(pcbPath, RequiredString(parameters, "expected_pcb_sha256"));
        if (File.Exists(reportPath))
            File.Delete(reportPath);
        var cacheDirectory = JsonFields.String(parameters, "cache_directory") is string supplied ? config.RequireAllowedPath(supplied) : null;
        JsonObject? coldExpected = null;
        if (cacheDirectory is not null)
        {
            Directory.CreateDirectory(cacheDirectory);
            var cached = SyncResultCache.TryReplay(cacheDirectory, projectPath, pcbPath, RequiredString(parameters, "expected_project_sha256"), RequiredString(parameters, "expected_pcb_sha256"), reportPath);
            if (cached is not null)
            {
                var force = JsonFields.Bool(parameters, "force_cold_compare", false);
                var due = force || SyncResultCache.ColdCompareDue(cacheDirectory, SyncResultCache.InputKey(cached));
                if (!due)
                    return InspectionArtifacts.Complete(parameters, cached);
                coldExpected = cached;
            }
        }
        var project = WorkspaceActions.ResolveProject(parameters);
        return SyncCheckCore(client, project, parameters, true, cacheDirectory, coldExpected);
    }

    /// <summary>Compare-only synchronization over a caller-owned compiled project. It never resolves or compiles the project.</summary>
    internal static object SyncCheckCompiled(IClient client, EDP.IProject project, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.sync.check compiled params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "report_path", "artifact_path");
        return SyncCheckCore(client, project, parameters, false, null, null);
    }

    /// <summary>
    /// Apply the complete target-side native difference set for a caller-owned,
    /// already-compiled project. Callers must prove a zero-difference preflight
    /// before their own transaction; this method refuses partial or unsupported
    /// target mappings and never selects semantics itself.
    /// </summary>
    internal static NativeSyncApplyResult ApplyCompiledAll(IClient client, EDP.IProject project, string projectPath, string pcbPath)
    {
        var target = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).FirstOrDefault(value => value is not null && Path.GetFullPath(value.DM_FullPath()).Equals(Path.GetFullPath(pcbPath), StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(409, "PCBDOC_NOT_IN_PROJECT", pcbPath);
        var source = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document for native synchronization.");
        var targetEco = ((RT_Workspace.IDocument)target).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)target;
        var sourceEco = ((RT_Workspace.IDocument)source).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)source;
        IDifferenceService differenceService = DifferenceServiceFactory.DifferenceService;
        IChangeService changeService = ChangeServiceFactory.ChangeService;
        differenceService.SetChangeService(changeService);
        if (differenceService.GetChangeService() is null)
            throw new ApiException(503, "NATIVE_CHANGE_SERVICE_UNAVAILABLE", "Altium's DifferenceService did not retain its native ChangeService.");
        var differences = differenceService.CreateDocumentDifferenceManager();
        var reportRoot = Path.Combine(ServerConfig.Root, "eco-reports");
        Directory.CreateDirectory(reportRoot);
        var reportPath = Path.Combine(reportRoot, $"{Path.GetFileNameWithoutExtension(pcbPath)}-declared-{Guid.NewGuid():N}.txt");
        _ = new ProjectHelper().DoCompare(targetEco, null, null, (RT_Workspace.IProject)project, AltiumEnum.Value<TCompareMode>("eCompareOnly"), reportPath, string.Empty, differences);
        differences.SetProject1((RT_Workspace.IProject)project);
        differences.SetProject2((RT_Workspace.IProject)project);
        differences.SetConnective1((RT_Workspace.IDMObject)sourceEco);
        differences.SetConnective2((RT_Workspace.IDMObject)targetEco);
        _ = ((IDifferenceManager2)differences).CheckSupportForActions();
        var described = Describe(differences, differenceService);
        var count = differences.GetDifferenceCount();
        var unsupported = Enumerable.Range(0, count).Where(index => differences.GetDifference(index) is not IDifference2 typed || !typed.IsActionValid(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument2"))).ToArray();
        if (unsupported.Length > 0)
            throw new ApiException(422, "NATIVE_SYNC_MAPPING_UNSUPPORTED", "Altium did not advertise a target-side action for every post-declaration difference.", new
            {
                unsupported,
                differences = described
            });
        differences.SetActionTo(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument2"));
        var actionCount = differences.GetActionCount();
        if (actionCount != count)
            throw new ApiException(422, "NATIVE_SYNC_ACTION_SET_INCOMPLETE", "Altium's complete target-side action set differs from the native difference set.", new
            {
                difference_count = count,
                action_count = actionCount,
                differences = described
            });
        if (actionCount == 0)
            return new(0, 0, described, reportPath);
        AutomationModule.ReportActivity("native-declared-sync", "Creating and executing Altium's complete post-declaration target-side ECO set", 0, actionCount);
        _ = ExecuteSelected(project, differences, actionCount, AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument2"));
        Application.DoEvents();
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? throw new ApiException(422, "PCBDOC_NOT_OPEN_AFTER_ECO", pcbPath);
        document.SetModified(true);
        PcbPreSave.Clear(document);
        if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
            throw new ApiException(422, "PCBDOC_SAVE_REJECTED", pcbPath);
        Close(client, pcbPath);
        _ = IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_REOPEN_FAILED", pcbPath);
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "POST_ECO_COMPILE_FAILED", "Project did not compile after the native post-declaration synchronization.", new
            {
                violation_count = project.DM_ViolationCount()
            });
        return new(count, actionCount, described, reportPath);
    }

    /// <summary>
    /// Apply the complete source-side native difference set after a PCB-origin
    /// operation. This is Altium's Update Schematics direction: the comparator
    /// and each Difference.CreateECO implementation remain the sole semantic
    /// authority; Etch only selects every advertised source-side action.
    /// </summary>
    internal static NativeSyncApplyResult ApplyCompiledAllToSchematic(IClient client, EDP.IProject project, string projectPath, string pcbPath, IReadOnlySet<string>? keptDifferenceIds = null, IReadOnlySet<string>? preexistingTargetOnlyIds = null, bool normalizePinSwaps = false)
    {
        var target = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).FirstOrDefault(value => value is not null && Path.GetFullPath(value.DM_FullPath()).Equals(Path.GetFullPath(pcbPath), StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(409, "PCBDOC_NOT_IN_PROJECT", pcbPath);
        var source = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document for native synchronization.");
        var targetEco = ((RT_Workspace.IDocument)target).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)target;
        var sourceEco = ((RT_Workspace.IDocument)source).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)source;
        IDifferenceService differenceService = DifferenceServiceFactory.DifferenceService;
        IChangeService changeService = ChangeServiceFactory.ChangeService;
        differenceService.SetChangeService(changeService);
        if (differenceService.GetChangeService() is null)
            throw new ApiException(503, "NATIVE_CHANGE_SERVICE_UNAVAILABLE", "Altium's DifferenceService did not retain its native ChangeService.");
        var differences = differenceService.CreateDocumentDifferenceManager();
        var reportRoot = Path.Combine(ServerConfig.Root, "eco-reports");
        Directory.CreateDirectory(reportRoot);
        var reportPath = Path.Combine(reportRoot, $"{Path.GetFileNameWithoutExtension(pcbPath)}-update-schematic-{Guid.NewGuid():N}.txt");
        _ = new ProjectHelper().DoCompare(targetEco, null, null, (RT_Workspace.IProject)project, AltiumEnum.Value<TCompareMode>("eCompareOnly"), reportPath, string.Empty, differences);
        differences.SetProject1((RT_Workspace.IProject)project);
        differences.SetProject2((RT_Workspace.IProject)project);
        differences.SetConnective1((RT_Workspace.IDMObject)sourceEco);
        differences.SetConnective2((RT_Workspace.IDMObject)targetEco);
        _ = ((IDifferenceManager2)differences).CheckSupportForActions();
        var described = Describe(differences, differenceService);
        var count = differences.GetDifferenceCount();
        var describedJson = described.Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)).ToArray();
        var unsupported = Enumerable.Range(0, count).Where(index => differences.GetDifference(index) is not IDifference2 typed || !typed.IsActionValid(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument1"))).ToArray();
        // A connectivity difference without a schematic action refuses unless the caller's preflight already held it
        // (keep-unrelated: a pre-existing board-only pad, e.g. a mounting hole on GND, is not part of this update).
        var blockingUnsupported = ReverseSyncKeepCore.Blocking(Enumerable.Range(0, count).Select(index => new ReverseSyncKeepCore.Row(describedJson[index].GetProperty("difference_id").GetString() ?? "", unsupported.Contains(index), describedJson[index].TryGetProperty("impact", out var impact) && impact.TryGetProperty("domains", out var domains) && domains.EnumerateArray().Any(value => value.GetString()?.Equals("connectivity", StringComparison.OrdinalIgnoreCase) == true))).ToArray(), preexistingTargetOnlyIds);
        if (blockingUnsupported.Length > 0)
            throw new ApiException(422, "NATIVE_REVERSE_SYNC_MAPPING_UNSUPPORTED", "Altium did not advertise a schematic-side action for a connectivity-affecting post-PCB difference.", new
            {
                unsupported = blockingUnsupported,
                ignored_non_schematic = unsupported.Except(blockingUnsupported).ToArray(),
                differences = described
            });
        // Pre-existing differences the caller keeps (stable IDs from its preflight) are not part of this update.
        var kept = keptDifferenceIds is null || keptDifferenceIds.Count == 0 ? System.Array.Empty<int>() : Enumerable.Range(0, count).Where(index => !unsupported.Contains(index) && keptDifferenceIds.Contains(describedJson[index].GetProperty("difference_id").GetString() ?? "")).ToArray();
        differences.SetActionTo(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument1"));
        foreach (var index in unsupported.Concat(kept))
            differences.GetDifference(index).SetSynchronizeDecision(AltiumEnum.Value<TSynchronizeDecision>("eUpdateNone"));
        var expectedActionCount = count - unsupported.Length - kept.Length;
        var actionCount = differences.GetActionCount();
        if (actionCount != expectedActionCount)
            throw new ApiException(422, "NATIVE_REVERSE_SYNC_ACTION_SET_INCOMPLETE", "Altium's complete schematic-side action set differs from its advertised source-side mappings.", new
            {
                difference_count = count,
                expected_action_count = expectedActionCount,
                action_count = actionCount,
                ignored_non_schematic = unsupported,
                differences = described
            });
        if (actionCount == 0)
            return new(count, 0, described, reportPath);
        AutomationModule.ReportActivity("native-update-schematics", "Creating and executing Altium's complete source-side ECO set", 0, actionCount);
        _ = ExecuteSelected(project, differences, actionCount, AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument1"), normalizePinSwaps);
        Application.DoEvents();
        foreach (var sourceDocument in SchematicDocumentSources(project))
        {
            var document = IClientHelper.GetDocumentByPath(client, sourceDocument.Path);
            PcbPreSave.Clear(document);
            if (document?.GetModified() == true && !Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "SCHDOC_SAVE_REJECTED", sourceDocument.Path);
        }
        var projectDocument = IProjectHelper.DM_ServerDocument(project);
        PcbPreSave.Clear(projectDocument);
        if (projectDocument?.GetModified() == true && !Etch.ProviderData.RestartRollbackCore.Sealed(projectDocument.DoSafeFileSave("")))
            throw new ApiException(422, "PROJECT_SAVE_REJECTED", projectPath);
        foreach (var sourceDocument in SchematicDocumentSources(project))
        {
            Close(client, sourceDocument.Path);
            _ = IClientHelper.OpenDocument(client, "SCH", sourceDocument.Path) ?? throw new ApiException(422, "SCHDOC_REOPEN_FAILED", sourceDocument.Path);
        }
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "POST_REVERSE_ECO_COMPILE_FAILED", "Project did not compile after native Update Schematics.", new
            {
                violation_count = project.DM_ViolationCount()
            });
        return new(count, actionCount, described, reportPath);
    }

    private static object SyncCheckCore(IClient client, EDP.IProject project, JsonElement parameters, bool compile, string? cacheDirectory, JsonObject? coldExpected)
    {
        var projectPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "project_path"));
        var pcbPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "pcb_path"));
        if (!Path.GetFullPath(project.DM_ProjectFullPath()).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", "Compiled project context does not match project_path.", new
            {
                compiled_project_path = project.DM_ProjectFullPath(),
                project_path = projectPath
            });
        var projectBefore = Hash(projectPath);
        var pcbBefore = Hash(pcbPath);
        var schematicSources = SchematicDocumentSources(project);
        AutomationModule.LeaseDocumentPaths(schematicSources.Select(value => value.Path).ToArray());
        var schematicBefore = schematicSources.Select(value => value.Hash).Order(StringComparer.Ordinal).ToArray();
        RequireHash(projectPath, RequiredString(parameters, "expected_project_sha256"));
        RequireHash(pcbPath, RequiredString(parameters, "expected_pcb_sha256"));
        var reportPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "report_path"));
        OutputFolderCore.RefuseDesignFile(reportPath, "report_path");   // never a design file (native backstop)
        var artifactPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "artifact_path"));
        ValidateSyncPaths(projectPath, pcbPath, reportPath, artifactPath);
        if (File.Exists(reportPath))
            File.Delete(reportPath);
        var previewParameters = JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            pcb_path = pcbPath,
            expected_project_sha256 = projectBefore,
            expected_pcb_sha256 = pcbBefore,
            report_path = reportPath
        }, JsonOptions.Default);
        var preview = PreviewCore(client, project, previewParameters, compile);
        var readback = JsonSerializer.SerializeToElement(preview, JsonOptions.Default);
        var projectAfter = Hash(projectPath);
        var pcbAfter = Hash(pcbPath);
        var schematicAfterSources = SchematicDocumentSources(project);
        var schematicAfter = schematicAfterSources.Select(value => value.Hash).Order(StringComparer.Ordinal).ToArray();
        if (projectAfter != projectBefore || pcbAfter != pcbBefore || !schematicBefore.SequenceEqual(schematicAfter, StringComparer.Ordinal))
            throw new ApiException(500, "SYNC_CHECK_MUTATED_NATIVE_FILES", "Compare-only schematic-to-PCB inspection changed native source bytes.", new
            {
                project_before = projectBefore,
                project_after = projectAfter,
                pcb_before = pcbBefore,
                pcb_after = pcbAfter,
                schematic_before = schematicBefore,
                schematic_after = schematicAfter
            });
        var differenceCount = readback.GetProperty("difference_count").GetInt32();
        var reportExists = File.Exists(reportPath);
        if (differenceCount > 0 && !reportExists)
            throw new ApiException(422, "NATIVE_SYNC_REPORT_MISSING", "Altium returned synchronization differences without writing its native comparator report.", new
            {
                difference_count = differenceCount,
                report_path = reportPath
            });
        var nativeDifferences = JsonNode.Parse(readback.GetProperty("differences").GetRawText())?.AsArray() ?? throw new ApiException(500, "SYNC_DIFFERENCE_PROJECTION_INVALID", "Native sync difference projection was not an array.");
        var advisory = new JsonObject
        {
            ["project_path"] = projectPath,
            ["pcb_path"] = pcbPath,
            ["legacy_preview_hash"] = "sha256:" + readback.GetProperty("preview_hash").GetString(),
            ["native_differences"] = nativeDifferences.DeepClone(),
            ["comparison_returned"] = readback.GetProperty("comparison_returned").GetBoolean(),
            ["support_initialized"] = readback.GetProperty("support_initialized").GetBoolean(),
            ["schematic_documents"] = new JsonArray(schematicSources.Select(value => (JsonNode?)new JsonObject { { "path", value.Path }, { "sha256", "sha256:" + value.Hash } }).ToArray()),
            ["native_report"] = JsonSerializer.SerializeToNode(new { path = reportPath, exists = reportExists, bytes = reportExists ? new FileInfo(reportPath).Length : 0, sha256 = reportExists ? "sha256:" + Hash(reportPath) : null, zero_difference_absence_allowed = differenceCount == 0 }, JsonOptions.Default),
            ["source_unchanged"] = true,
            ["modal_dialog_opened"] = false,
            ["focus_required"] = false,
            ["eco_created"] = false,
            ["eco_performed"] = false,
            ["authority"] = compile ? "native compile plus ProjectHelper.DoCompare(eCompareOnly) and typed IDifference/IDifference2 descriptors; no ECO action creation or execution" : "caller-owned compiled snapshot plus ProjectHelper.DoCompare(eCompareOnly) and typed IDifference/IDifference2 descriptors; no recompile, ECO action creation or execution"
        };
        var projectOptionsHash = ProjectOptionsActions.CurrentSemanticHash(projectPath);
        advisory["project_options_hash"] = projectOptionsHash;
        var artifact = SyncResultCore.Build(projectAfter, pcbAfter, schematicAfter, projectOptionsHash, nativeDifferences, advisory);
        if (coldExpected is not null)
        {
            var expected = SyncResultCore.Verify(coldExpected);
            var actual = SyncResultCore.Verify(artifact);
            if (!JsonNode.DeepEquals(expected["canonical"], actual["canonical"]))
                throw new ApiException(422, "SYNC_CACHE_COLD_MISMATCH", "A periodic cold native comparison disagreed with the exact cached semantic verdict.", new
                {
                    expected_hash = expected["content_hash"]?.GetValue<string>(),
                    actual_hash = actual["content_hash"]?.GetValue<string>(),
                    interval = SyncResultCache.ColdCompareInterval
                });
            artifact["advisory"]!["cold_cache_verification"] = new JsonObject { { "status", "passed" }, { "expected_hash", expected["content_hash"]!.DeepClone() }, { "interval", SyncResultCache.ColdCompareInterval }, { "native_compare_executed", true } };
        }
        if (cacheDirectory is not null)
        {
            artifact["advisory"]!["cache"] = new JsonObject { { "hit", false }, { "input_key", SyncResultCache.InputKey(artifact) }, { "altium_process_required", true }, { "altium_object_model_access", true }, { "invalidation", "input-hash-only" } };
            SyncResultCore.Verify(artifact);
            SyncResultCache.Store(cacheDirectory, projectPath, pcbPath, reportPath, artifact);
        }
        return InspectionArtifacts.Complete(parameters, artifact);
    }

    internal static string[] SchematicDocumentHashes(EDP.IProject project)
        => SchematicDocumentSources(project).Select(value => value.Hash).Order(StringComparer.Ordinal).ToArray();

    internal static (string Path, string Hash)[] SchematicDocumentSources(EDP.IProject project)
    {
        var sources = new List<(string Path, string Hash)>();
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, index);
            if (document is null)
                continue;
            var path = document.DM_FullPath();
            if (!Path.GetExtension(path).Equals(".SchDoc", StringComparison.OrdinalIgnoreCase))
                continue;
            path = ServerConfig.Load().RequireAllowedPath(path);
            if (!File.Exists(path))
                throw new ApiException(404, "SYNC_SOURCE_DOCUMENT_NOT_FOUND", path);
            sources.Add((path, Hash(path)));
        }
        if (sources.Count == 0)
            throw new ApiException(422, "SYNC_SOURCE_DOCUMENTS_EMPTY", "Native project exposes no schematic source documents for synchronization.");
        return sources.OrderBy(value => value.Hash, StringComparer.Ordinal).ThenBy(value => value.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.eco.plan params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256");
        // ECO-DIRTY1C: job-start state before the project open (live par4: a plan job left its load-modified sheets open
        // and the next apply job refused them as open before it).
        var openAtJobStart = SchematicSourcesLoaded.OpenAtJobStart(client, JsonFields.String(parameters, "project_path"));
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        var pcbPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "pcb_path"));
        if (!File.Exists(pcbPath) || !pcbPath.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", pcbPath);
        RequireHash(projectPath, RequiredString(parameters, "expected_project_sha256"));
        RequireHash(pcbPath, RequiredString(parameters, "expected_pcb_sha256"));
        using var sheets = new SchematicSourcesLoaded(client, project, openAtJobStart);
        project.DM_ClearViolations();
        var compiled = project.DM_Compile();
        var documents = new List<object>();
        var targetFound = false;
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, index);
            if (document is null)
                continue;
            var path = document.DM_FullPath();
            if (path.Equals(pcbPath, StringComparison.OrdinalIgnoreCase))
                targetFound = true;
            documents.Add(new
            {
                path,
                kind = document.DM_DocumentKind(),
                primary_implementation = document.DM_IsPrimaryImplementationDocument(),
                component_count = document.DM_ComponentCount(),
                net_count = document.DM_NetCount(),
                port_count = document.DM_PortCount(),
                harness_connector_count = document.DM_HarnessConnectorCount()
            });
        }
        if (!targetFound)
            throw new ApiException(409, "PCBDOC_NOT_IN_PROJECT", pcbPath);
        if (!compiled)
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "The project did not compile before ECO planning.", new
            {
                project = projectPath,
                violation_count = project.DM_ViolationCount()
            });
        var workspaceManager = IClientHelper.GetServerRecordByName(client, "WorkspaceManager");
        var synchronizeRegistered = false;
        if (workspaceManager is not null)
            for (var index = 0; index < workspaceManager.GetCommandCount(); index++)
            {
                var command = IServerRecordHelper.GetCommand(workspaceManager, index);
                if (command?.GetOriginalId() is "Synchronize" or "Compare")
                {
                    synchronizeRegistered = true;
                    break;
                }
            }
        var plan = new
        {
            schema = "org.etch.pcb-eco-plan",
            version = "1.1.0",
            project_path = projectPath,
            project_sha256 = Hash(projectPath),
            pcb_path = pcbPath,
            pcb_sha256 = Hash(pcbPath),
            compiled,
            violation_count = project.DM_ViolationCount(),
            documents,
            synchronize_command_registered = synchronizeRegistered,
            applicable = true,
            transport = new
            {
                api = Transport,
                compare_mode = "native-update-target-pcb",
                headless = true
            },
            transaction = new[] { "verify exact project and PCB hashes", "backup PCB", "compile project", "wire Altium DifferenceService to Altium ChangeService", "generate native differences", "bind native project and connective context", "select the native target direction", "create native ECOs", "perform native ECOs quietly", "safe-save the native target", "close and reopen", "compile and verify", "rollback on failure" }
        };
        var identity = new
        {
            plan.schema,
            plan.version,
            project_path = projectPath,
            plan.project_sha256,
            pcb_path = pcbPath,
            plan.pcb_sha256,
            transport = Transport
        };
        return new
        {
            plan,
            plan_hash = HashJson(JsonSerializer.SerializeToElement(identity, JsonOptions.Default)),
            authority = "AD26 compiled IProject scope plus native WorkspaceManager comparator and difference manager"
        };
    }

    internal static object Preview(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.eco.preview params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "report_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        return PreviewCore(client, project, parameters, true);
    }

    internal static object PreviewCompiled(IClient client, EDP.IProject project, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.eco.preview compiled params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "report_path");
        return PreviewCore(client, project, parameters, false);
    }

    internal const string PreviewReportFolder = "_eco-reports";

    internal static DateTime? ReportStamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;

    internal static bool ReportWritten(string path, DateTime? before) =>
        File.Exists(path) && (before is null || File.GetLastWriteTimeUtc(path) != before.Value);

    internal static string DefaultPreviewReportPath(string pcbPath) =>
        Path.Combine(ServerConfig.DailyWorkRoot, PreviewReportFolder, $"{Path.GetFileNameWithoutExtension(pcbPath)}-{Guid.NewGuid():N}.txt");

    private static object PreviewCore(IClient client, EDP.IProject project, JsonElement parameters, bool compile)
    {
        var projectPath = project.DM_ProjectFullPath();
        var suppliedProject = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "project_path"));
        var pcbPath = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "pcb_path"));
        AutomationModule.LeaseDocumentPaths(SchematicDocumentSources(project).Select(value => value.Path).ToArray());
        if (!Path.GetFullPath(projectPath).Equals(Path.GetFullPath(suppliedProject), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", "Compiled project context does not match project_path.", new
            {
                compiled_project_path = projectPath,
                project_path = suppliedProject
            });
        RequireHash(projectPath, RequiredString(parameters, "expected_project_sha256"));
        RequireHash(pcbPath, RequiredString(parameters, "expected_pcb_sha256"));
        using var sheets = compile ? new SchematicSourcesLoaded(client, project) : null;
        if (compile)
        {
            project.DM_ClearViolations();
            if (!project.DM_Compile())
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", "The project did not compile before ECO preview.", new
                {
                    violation_count = project.DM_ViolationCount()
                });
        }
        var target = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).FirstOrDefault(value => value is not null && Path.GetFullPath(value.DM_FullPath()).Equals(Path.GetFullPath(pcbPath), StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(409, "PCBDOC_NOT_IN_PROJECT", pcbPath);
        var source = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document.");
        var targetEco = ((RT_Workspace.IDocument)target).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)target;
        var sourceEco = ((RT_Workspace.IDocument)source).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)source;
        IDifferenceService differenceService = DifferenceServiceFactory.DifferenceService;
        IChangeService changeService = ChangeServiceFactory.ChangeService;
        differenceService.SetChangeService(changeService);
        var differences = differenceService.CreateDocumentDifferenceManager();
        var report = JsonFields.String(parameters, "report_path");
        // Default report: etch's own work root (WorkRoot\_eco-reports), never the plugin config folder, so preview and
        // describe stay read actions (they were write-host while the default was the old ServerConfig.Root).
        var reportPath = report is null ? DefaultPreviewReportPath(pcbPath) : ServerConfig.Load().RequireAllowedPath(report);
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        // Altium writes the comparator report only when there are differences (F36): name report_path only for a
        // file this call wrote; a stale file at a caller-supplied path does not count.
        var reportStamp = ReportStamp(reportPath);
        var comparisonReturned = new ProjectHelper().DoCompare(targetEco, null, null, (RT_Workspace.IProject)project, AltiumEnum.Value<TCompareMode>("eCompareOnly"), reportPath, string.Empty, differences);
        var reportWritten = ReportWritten(reportPath, reportStamp);
        differences.SetProject1((RT_Workspace.IProject)project);
        differences.SetProject2((RT_Workspace.IProject)project);
        differences.SetConnective1((RT_Workspace.IDMObject)sourceEco);
        differences.SetConnective2((RT_Workspace.IDMObject)targetEco);
        var supported = ((IDifferenceManager2)differences).CheckSupportForActions();
        var items = Describe(differences, differenceService);
        var previewHash = PreviewHash(projectPath, pcbPath, items);
        return new
        {
            status = "previewed",
            project_path = projectPath,
            pcb_path = pcbPath,
            project_sha256 = Hash(projectPath),
            pcb_sha256 = Hash(pcbPath),
            preview_hash = previewHash,
            difference_count = items.Length,
            differences = items,
            support_initialized = supported,
            comparison_returned = comparisonReturned,
            report_path = reportWritten ? reportPath : null,
            compile_performed = compile,
            authority = compile ? "AD26 compiled project plus ProjectHelper.DoCompare and typed IDifference descriptors; no ECO action was created or performed" : "caller-owned compiled snapshot plus AD26 ProjectHelper.DoCompare and typed IDifference descriptors; no recompile or ECO action was created or performed"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.eco_from_schematic params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "expected_plan_hash", "expected_preview_hash", "selected_difference_indices", "selected_difference_ids", "denied_difference_kinds", "policy");
        var projectPath = RequiredString(parameters, "project_path");
        var pcbPath = RequiredString(parameters, "pcb_path");
        // Every sheet stays loaded from the plan through the post-ECO compile; etch closes only the sheets it loaded.
        using var sheets = new SchematicSourcesLoaded(client, WorkspaceActions.ResolveProject(parameters));
        using var planned = JsonDocument.Parse(JsonSerializer.Serialize(Plan(client, JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            pcb_path = pcbPath,
            expected_project_sha256 = RequiredString(parameters, "expected_project_sha256"),
            expected_pcb_sha256 = RequiredString(parameters, "expected_pcb_sha256")
        }, JsonOptions.Default)), JsonOptions.Default));
        var actual = planned.RootElement.GetProperty("plan_hash").GetString()!;
        var expected = RequiredString(parameters, "expected_plan_hash");
        if (FileSha256.Bare(expected).Length != 64 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(FileSha256.Bare(expected)), Encoding.ASCII.GetBytes(FileSha256.Bare(actual))))
            throw new ApiException(409, "ECO_PLAN_STALE", "ECO plan no longer matches native state.", new
            {
                expected,
                actual
            });
        var project = WorkspaceActions.ResolveProject(parameters);
        pcbPath = ServerConfig.Load().RequireAllowedPath(pcbPath);
        var open = IClientHelper.GetDocumentByPath(client, pcbPath);
        if (open is not null && open.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to synchronize an already-modified PcbDoc.", new
            {
                path = pcbPath
            });
        var beforeHash = Hash(pcbPath);
        string? backup = null; // BATCH-FIX4B: taken only once the plan holds an action (no write, no backup)
        var phase = "open";
        object? nativeContext = null;
        void SetPhase(string value, string? message = null, double? completed = null, double? total = null)
        {
            phase = value;
            AutomationModule.ReportActivity(value, message, completed, total);
        }
        SetPhase("open", "Opening native ECO target");
        try
        {
            if (open is null && IClientHelper.OpenDocument(client, "PCB", pcbPath) is null)
                throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
            var target = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).FirstOrDefault(value => value is not null && Path.GetFullPath(value.DM_FullPath()).Equals(Path.GetFullPath(pcbPath), StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(409, "PCBDOC_NOT_IN_PROJECT", pcbPath);
            var source = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document for native ECO synchronization.");
            var targetEco = ((RT_Workspace.IDocument)target).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)target;
            var sourceEco = ((RT_Workspace.IDocument)source).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)source;

            SetPhase("native-services", "Binding Altium DifferenceService and ChangeService");
            IDifferenceService differenceService = DifferenceServiceFactory.DifferenceService;
            IChangeService changeService = ChangeServiceFactory.ChangeService;
            differenceService.SetChangeService(changeService);
            if (differenceService.GetChangeService() is null)
                throw new ApiException(503, "NATIVE_CHANGE_SERVICE_UNAVAILABLE", "Altium's DifferenceService did not retain its native ChangeService.");
            var differences = differenceService.CreateDocumentDifferenceManager();

            SetPhase("native-compare", "Generating differences with Altium ProjectHelper");
            var reportRoot = Path.Combine(ServerConfig.Root, "eco-reports");
            Directory.CreateDirectory(reportRoot);
            var reportPath = Path.Combine(reportRoot, $"{Path.GetFileNameWithoutExtension(pcbPath)}-{Guid.NewGuid():N}.txt");
            var comparisonReturned = new ProjectHelper().DoCompare(targetEco, null, null, (RT_Workspace.IProject)project, AltiumEnum.Value<TCompareMode>("eCompareOnly"), reportPath, string.Empty, differences);
            var differenceCount = differences.GetDifferenceCount();

            // ProjectHelper populates the native difference objects, but AD26 leaves the caller-owned
            // manager detached. Bind the same native project/documents the interactive synchronizer uses.
            // AD26 normalizes synchronizer sides as logical source (1) and physical target
            // (2), independently of DoCompare's asymmetric document/project arguments.
            differences.SetProject1((RT_Workspace.IProject)project);
            differences.SetProject2((RT_Workspace.IProject)project);
            differences.SetConnective1((RT_Workspace.IDMObject)sourceEco);
            differences.SetConnective2((RT_Workspace.IDMObject)targetEco);
            nativeContext = new
            {
                project1_present = differences.GetProject1() is not null,
                project2_present = differences.GetProject2() is not null,
                connective1_present = differences.GetConnective1() is not null,
                connective2_present = differences.GetConnective2() is not null,
                project1_path = differences.GetProject1()?.DM_ProjectFullPath(),
                project2_path = differences.GetProject2()?.DM_ProjectFullPath(),
                connective1_kind = differences.GetConnective1()?.DM_ObjectKindString(),
                connective2_kind = differences.GetConnective2()?.DM_ObjectKindString(),
                difference_count = differenceCount
            };
            AutomationModule.WriteDiagnostic("eco-native-context", JsonSerializer.Serialize(nativeContext, JsonOptions.Indented));

            SetPhase("native-select", "Selecting Altium's target-document direction", 0, differenceCount);
            var supportInitialized = ((IDifferenceManager2)differences).CheckSupportForActions();
            var described = Describe(differences, differenceService);
            var previewHash = PreviewHash(projectPath, pcbPath, described);
            var expectedPreview = JsonFields.String(parameters, "expected_preview_hash");
            if (expectedPreview is not null && !FileSha256.Matches(expectedPreview, previewHash))
                throw new ApiException(409, "ECO_PREVIEW_STALE", "Native ECO differences changed since review.", new
                {
                    expected = expectedPreview,
                    actual = previewHash
                });
            var validSourceActions = Enumerable.Range(0, differenceCount).Count(index => differences.GetDifference(index) is IDifference2 item && item.IsActionValid(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument1")));
            var validTargetActions = Enumerable.Range(0, differenceCount).Count(index => differences.GetDifference(index) is IDifference2 item && item.IsActionValid(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument2")));
            differences.SetActionTo(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument2"));
            var selectedIndices = OptionalIndices(parameters, "selected_difference_indices", differenceCount);
            var selectedIds = parameters.TryGetProperty("selected_difference_ids", out _) ? JsonFields.Strings(parameters, "selected_difference_ids") : null;
            var deniedKinds = parameters.TryGetProperty("denied_difference_kinds", out var denied) ? JsonFields.Strings(parameters, "denied_difference_kinds") : [];
            var policy = Policy(parameters);
            var describedJson = described.Select(v => JsonSerializer.SerializeToElement(v, JsonOptions.Default)).ToArray();
            if (selectedIds is not null)
            {
                var available = describedJson.Select(v => v.GetProperty("difference_id").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var missing = selectedIds.Where(id => !available.Contains(id)).ToArray();
                if (missing.Length > 0)
                    throw new ApiException(409, "ECO_DIFFERENCE_ID_STALE", "Selected stable difference IDs are no longer present.", new
                    {
                        missing,
                        available
                    });
            }
            for (var index = 0; index < differenceCount; index++)
            {
                var item = differences.GetDifference(index);
                var kind = item.GetDifferenceKind().ToString();
                var id = describedJson[index].GetProperty("difference_id").GetString()!;
                var selected = (selectedIndices is null || selectedIndices.Contains(index)) && (selectedIds is null || selectedIds.Contains(id, StringComparer.OrdinalIgnoreCase));
                var allowed = policy.AllowKinds.Length == 0 || policy.AllowKinds.Contains(kind, StringComparer.OrdinalIgnoreCase);
                var deniedKind = deniedKinds.Contains(kind, StringComparer.OrdinalIgnoreCase) || policy.DenyKinds.Contains(kind, StringComparer.OrdinalIgnoreCase);
                if (!selected || !allowed || deniedKind || policy.DefaultAction == "none" && selectedIndices is null && selectedIds is null)
                    item.SetSynchronizeDecision(AltiumEnum.Value<TSynchronizeDecision>("eUpdateNone"));
            }
            var actionCount = differences.GetActionCount();
            if (actionCount > policy.MaxActions)
                throw new ApiException(409, "ECO_ACTION_LIMIT_EXCEEDED", "Native ECO selection exceeds policy max_actions.", new
                {
                    action_count = actionCount,
                    max_actions = policy.MaxActions
                });
            if (policy.RequireAllActionable && actionCount < describedJson.Count(v => v.GetProperty("valid_update_target").GetBoolean()))
                throw new ApiException(409, "ECO_POLICY_REJECTED_PARTIAL_SELECTION", "Policy requires every actionable target difference to be selected.", new
                {
                    action_count = actionCount,
                    actionable_count = describedJson.Count(v => v.GetProperty("valid_update_target").GetBoolean())
                });
            if (actionCount == 0)
                return new
                {
                    status = "no-op",
                    project = project.DM_ProjectFullPath(),
                    pcb_path = pcbPath,
                    backup,
                    before_sha256 = beforeHash,
                    after_sha256 = beforeHash,
                    changed = false,
                    compiled = true,
                    violation_count = project.DM_ViolationCount(),
                    comparison_returned = comparisonReturned,
                    preview_hash = previewHash,
                    differences = described,
                    difference_count = differenceCount,
                    action_count = 0,
                    support_initialized = supportInitialized,
                    valid_target_actions = validTargetActions,
                    valid_source_actions = validSourceActions,
                    report_path = reportPath,
                    transport = Transport,
                    authority = "AD26 native comparator; reviewed selection contained no executable physical-target ECO actions"
                };
            backup = Backup(pcbPath);
            SetPhase("native-perform-ecos", "Translating and performing native Altium ECO actions without a dialog", 0, actionCount);
            var performed = differences.Action_PerformECOs(true);
            if (!performed)
                throw new ApiException(422, "NATIVE_ECO_EXECUTION_REJECTED", "Altium's DifferenceManager rejected quiet native ECO execution.", new
                {
                    difference_count = differenceCount,
                    action_count = actionCount
                });
            Application.DoEvents();
            SetPhase("save", "Saving native ECO target", actionCount, actionCount);
            var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? throw new ApiException(422, "PCBDOC_NOT_OPEN_AFTER_ECO", pcbPath);
            var modified = document.GetModified();
            if (modified)
                {
                    PcbPreSave.Clear(document);
                    document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved();
                }
            SetPhase("close", "Closing native ECO target");
            Close(client, pcbPath);
            SetPhase("reopen", "Reopening native ECO target for readback");
            if (IClientHelper.OpenDocument(client, "PCB", pcbPath) is null)
                throw new ApiException(422, "PCBDOC_REOPEN_FAILED", pcbPath);
            SetPhase("compile", "Compiling the post-ECO project");
            project.DM_ClearViolations();
            var compiled = project.DM_Compile();
            if (!compiled)
                throw new ApiException(422, "POST_ECO_COMPILE_FAILED", "Project did not compile after native synchronization.", new
                {
                    violation_count = project.DM_ViolationCount()
                });
            var afterHash = Hash(pcbPath);
            return new
            {
                status = "applied",
                project = project.DM_ProjectFullPath(),
                pcb_path = pcbPath,
                backup,
                before_sha256 = beforeHash,
                after_sha256 = afterHash,
                changed = !beforeHash.Equals(afterHash, StringComparison.OrdinalIgnoreCase),
                document_was_modified = modified,
                compiled,
                violation_count = project.DM_ViolationCount(),
                comparison_returned = comparisonReturned,
                preview_hash = previewHash,
                differences = described,
                difference_count = differenceCount,
                action_count = actionCount,
                support_initialized = supportInitialized,
                valid_target_actions = validTargetActions,
                valid_source_actions = validSourceActions,
                native_perform_returned = performed,
                ui_automation_used = false,
                report_path = reportPath,
                transport = Transport,
                authority = "AD26 native ProjectHelper, DifferenceService, ChangeService and DifferenceManager silent perform pipeline, safe-save, close/reopen and post-ECO compile"
            };
        }
        catch (Exception error)
        {
            try
            {
                Close(client, pcbPath);
                if (backup is null)
                {
                    // Nothing was written yet: closing drops the unsaved state; the disk must still be the input.
                    if (!Hash(pcbPath).Equals(beforeHash, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("PcbDoc changed on disk before any ECO write");
                }
                else
                {
                    File.Copy(backup, pcbPath, true);
                    if (!Hash(pcbPath).Equals(Hash(backup), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("restored hash mismatch");
                }
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "ECO apply failed and rollback could not be verified.", new { phase, backup, apply_error = error.Message, rollback_error = rollback.Message }); }
            throw new ApiException(422, "PCB_ECO_APPLY_ROLLED_BACK", "Native ECO apply failed; the original PCB was restored.", new
            {
                phase,
                backup,
                error = error.Message,
                apply_code = (error as ApiException)?.Code,
                apply_details = (error as ApiException)?.Details,
                native_context = nativeContext
            });
        }
    }

    internal static object[] Describe(IDifferenceManager differences, IDifferenceService service)
    {
        var result = new List<object>();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < differences.GetDifferenceCount(); index++)
        {
            var item = differences.GetDifference(index);
            var typed = item as IDifference2;
            var kind = item.GetDifferenceKind();
            var descriptor = item.GetState_TreeDescriptorString();
            var objectKind = item.GetObjectKind().ToString();
            var address = item.ObjectAdress().ToString();
            var fields = DescriptorFields(descriptor);
            AddNativeIdentity(fields, "object1", item.GetObject1());
            AddNativeIdentity(fields, "object2", item.GetObject2());
            // ObjectAdress is an AD26 process-local pointer-like value and changes on every
            // comparison. Stable review identity is the semantic tuple plus its deterministic
            // occurrence among identical native descriptors; the address remains diagnostic only.
            var semantic = kind + "\n" + objectKind + "\n" + descriptor + "\n" + string.Join("\n", fields.Select(pair => pair.Key + "=" + pair.Value));
            var occurrence = occurrences.GetValueOrDefault(semantic);
            occurrences[semantic] = occurrence + 1;
            var stable = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(semantic + "\n" + occurrence))).ToLowerInvariant();
            var impact = Impact(kind.ToString(), objectKind, descriptor);
            var runtimeType = item.GetType();
            result.Add(new
            {
                index,
                difference_id = stable,
                kind = kind.ToString(),
                kind_description = service.GetDifferenceTypeDescription(kind),
                object_kind = objectKind,
                tree_descriptor = descriptor,
                semantic_fields = fields,
                impact,
                opaque = fields.Count == 0,
                object_address = address,
                runtime_type = runtimeType.FullName,
                semantic_occurrence = occurrence,
                valid_update_source = typed?.IsActionValid(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument1")) ?? false,
                valid_update_target = typed?.IsActionValid(AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument2")) ?? false
            });
        }
        return [.. result];
    }
    private static SortedDictionary<string, string> DescriptorFields(string descriptor)
    {
        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(descriptor ?? string.Empty, @"(?<key>[A-Za-z][A-Za-z0-9 _-]{1,40})\s*[:=]\s*(?<value>[^,;|\]\)]+)"))
        {
            var key = Regex.Replace(match.Groups["key"].Value.Trim(), @"\s+", "_").ToLowerInvariant();
            var value = match.Groups["value"].Value.Trim();
            if (key.Length > 0 && value.Length > 0 && !result.ContainsKey(key))
                result[key] = value;
        }
        return result;
    }
    [AltiumSurface("*", "DM_UniqueId"), AltiumSurface("*", "DM_FullUniqueId"), AltiumSurface("*", "DM_SourceUniqueId"), AltiumSurface("*", "DM_FullPhysicalPartDesignator"), AltiumSurface("*", "DM_PhysicalDesignator"), AltiumSurface("*", "DM_SourceDesignator"), AltiumSurface("*", "DM_PinNumber"), AltiumSurface("*", "DM_NetName"), AltiumSurface("*", "DM_FullNetName")]
    private static void AddNativeIdentity(SortedDictionary<string, string> fields, string prefix, RT_Workspace.IDMObject? value)
    {
        if (value is null)
            return;
        void Put(string name, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                fields[prefix + "_" + name] = text.Trim();
        }
        // Type tests on Altium objects always succeed, so each typed read runs into a staging map and only a read
        // that Altium accepted (no "Interface not supported") is kept.
        var staged = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Stage(string name, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                staged[name] = text;
        }
        bool Typed(Action read)
        {
            staged.Clear();
            if (!AltiumCast.TryTyped(read))
                return false;
            foreach (var pair in staged)
                Put(pair.Key, pair.Value);
            return true;
        }
        var raw = (object)value;
        if (Typed(() =>
        {
            var pin = (EDP.INetItem)raw;
            Stage("unique_id", pin.DM_FullUniqueId());
            Stage("designator", pin.DM_FullPhysicalPartDesignator());
            Stage("terminal", pin.DM_PinNumber());
            if (pin.Internal_DM_OwnerNetLogical() is { } net)
                Stage("net_name", ((EDP.INet)(object)net).DM_NetName());
        }))
            return;
        if (Typed(() =>
        {
            var part = (EDP.IPart)raw;
            Stage("unique_id", part.DM_UniqueId());
            Stage("source_unique_id", part.DM_SourceUniqueId());
            Stage("designator", part.DM_FullPhysicalDesignator() ?? part.DM_PhysicalDesignator());
        }))
            return;
        if (Typed(() => Stage("net_name", ((EDP.INet)raw).DM_NetName())))
            return;
        foreach (var pair in new[] { ("DM_UniqueId", "unique_id"), ("DM_FullUniqueId", "unique_id"), ("DM_SourceUniqueId", "source_unique_id"), ("DM_FullPhysicalPartDesignator", "designator"), ("DM_PhysicalDesignator", "designator"), ("DM_SourceDesignator", "designator"), ("DM_PinNumber", "terminal"), ("DM_NetName", "net_name"), ("DM_FullNetName", "net_name") })
        {
            try
            {
                var method = value.GetType().GetMethod(pair.Item1, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public, null, Type.EmptyTypes, null);
                if (method?.Invoke(value, null) is string text)
                    Put(pair.Item2, text);
            }
            catch { }
        }
    }
    private static object Impact(string kind, string objectKind, string descriptor)
    {
        var text = (kind + " " + objectKind + " " + descriptor).ToLowerInvariant();
        var domains = new List<string>();
        if (text.Contains("net"))
            domains.Add("connectivity");
        if (text.Contains("component") || text.Contains("part"))
            domains.Add("component-membership");
        if (text.Contains("class"))
            domains.Add("class-membership");
        if (text.Contains("footprint") || text.Contains("model"))
            domains.Add("library-link");
        if (text.Contains("parameter"))
            domains.Add("parameter");
        if (text.Contains("room"))
            domains.Add("placement-room");
        var risk = domains.Contains("connectivity") || domains.Contains("component-membership") ? "high" : domains.Count > 0 ? "medium" : "unknown";
        return new
        {
            domains = domains.Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToArray(),
            risk,
            requires_compile = true,
            requires_drc = domains.Any(v => v is "connectivity" or "component-membership" or "library-link")
        };
    }
    private static string PreviewHash(string projectPath, string pcbPath, object[] items)
    {
        var stable = items.Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)).Select(value => new { index = value.GetProperty("index").GetInt32(), difference_id = value.GetProperty("difference_id").GetString(), kind = value.GetProperty("kind").GetString(), kind_description = value.GetProperty("kind_description").GetString(), object_kind = value.GetProperty("object_kind").GetString(), tree_descriptor = value.GetProperty("tree_descriptor").GetString(), valid_update_source = value.GetProperty("valid_update_source").GetBoolean(), valid_update_target = value.GetProperty("valid_update_target").GetBoolean() }).ToArray();
        return HashJson(JsonSerializer.SerializeToElement(new
        {
            project_sha256 = Hash(projectPath),
            pcb_sha256 = Hash(pcbPath),
            differences = stable
        }, JsonOptions.Default));
    }
    private static HashSet<int>? OptionalIndices(JsonElement parameters, string name, int count)
    {
        if (!parameters.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_FIELD_TYPE", name);
        var result = new HashSet<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var index) || index < 0 || index >= count)
                throw new ApiException(400, "ECO_DIFFERENCE_INDEX_INVALID", item.ToString());
            if (!result.Add(index))
                throw new ApiException(400, "ECO_DIFFERENCE_INDEX_DUPLICATE", index.ToString());
        }
        return result;
    }
    private static EcoPolicy Policy(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("policy", out var value))
            return new("update-target", [], [], 10000, false);
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_FIELD_TYPE", "policy must be an object.");
        JsonFields.Only(value, "eco policy", "default_action", "allow_kinds", "deny_kinds", "max_actions", "require_all_actionable");
        var action = JsonFields.String(value, "default_action") ?? "update-target";
        if (action is not ("update-target" or "none"))
            throw new ApiException(400, "ECO_DEFAULT_ACTION_INVALID", action);
        var allow = value.TryGetProperty("allow_kinds", out _) ? JsonFields.Strings(value, "allow_kinds") : [];
        var deny = value.TryGetProperty("deny_kinds", out _) ? JsonFields.Strings(value, "deny_kinds") : [];
        if (allow.Intersect(deny, StringComparer.OrdinalIgnoreCase).Any())
            throw new ApiException(400, "ECO_POLICY_KIND_CONFLICT", "A kind cannot be both allowed and denied.");
        var max = JsonFields.Int(value, "max_actions", 10000);
        if (max < 0 || max > 100000)
            throw new ApiException(400, "ECO_MAX_ACTIONS_INVALID", max.ToString());
        return new(action, allow, deny, max, JsonFields.Bool(value, "require_all_actionable", false));
    }

    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static void ValidateSyncPaths(string projectPath, string pcbPath, string reportPath, string artifactPath)
    {
        if (!artifactPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INSPECTION_ARTIFACT_EXTENSION_INVALID", "Inspection artifacts must use a .json extension.");
        var outputs = new[] { reportPath, artifactPath };
        if (outputs.Any(path => path.Equals(projectPath, StringComparison.OrdinalIgnoreCase) || path.Equals(pcbPath, StringComparison.OrdinalIgnoreCase)) || reportPath.Equals(artifactPath, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SYNC_CHECK_OUTPUT_PATH_COLLISION", "Report and artifact paths must be distinct from each other and from both native source files.", new
            {
                project_path = projectPath,
                pcb_path = pcbPath,
                report_path = reportPath,
                artifact_path = artifactPath
            });
    }
    /// <summary>
    /// Loads every schematic logical document of the project before the ECO compile and closes again, on dispose,
    /// only the sheets this call loaded. A project that is resolved hidden (not open) compiles against Altium's view
    /// of its sheets; for a sheet that is not loaded that view can be stale (seen live: the second of two child
    /// sheets added from the same template in one sheet apply shows 0 parts and the compile reports "Missing child
    /// sheet"), and the ECO would then plan to remove its parts. A loaded sheet always compiles from its real content.
    /// Sheets the person already had open, or that were already loaded, are left alone, except sheets marked stale
    /// (MarkStale): an ECO rollback restores their bytes on disk while Altium's data model can keep the rolled-back
    /// content loaded (seen live: the next plan saw the rolled-back designators and the apply refused with
    /// ECO_PLAN_STALE). A stale sheet is reloaded from disk (DoFileLoad) and the project's compile time stamps are
    /// reset, so the compile reads the restored sheets.
    /// </summary>
    internal sealed class SchematicSourcesLoaded : IDisposable
    {
        private static readonly object StaleGate = new();
        private static readonly HashSet<string> Stale = new(StringComparer.OrdinalIgnoreCase);
        private readonly IClient _client;
        private readonly List<string> _loaded = new();
        private readonly Dictionary<string, (string? Hash, string? Fingerprint)> _loadRecords = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<object> _routes = new();

        /// <summary>Marks sheets whose bytes a rollback restored; the next load of their project reloads them.</summary>
        internal static void MarkStale(IEnumerable<string> paths)
        {
            lock (StaleGate)
                foreach (var path in paths)
                    if (Path.GetExtension(path).Equals(".SchDoc", StringComparison.OrdinalIgnoreCase))
                        Stale.Add(Path.GetFullPath(path));
        }

        private static bool TakeStale(string path)
        {
            lock (StaleGate)
                return Stale.Remove(Path.GetFullPath(path));
        }

        /// <param name="client">The Altium client.</param>
        /// <param name="project">The resolved project whose schematic sheets are loaded.</param>
        /// <param name="openAtJobStart">ECO-DIRTY1C (main 04:50): the documents open at job start, given only when the
        /// project was NOT open at job start (so this job's own project open loaded its sheets). A sheet that open
        /// already loaded, and that was not open at job start, is recorded (disk hash + in-memory fingerprint) right
        /// after that open, so ClearLoadTransient applies the same rule to it. Null = project open before the job:
        /// its already-loaded sheets are never recorded (never cleared).</param>
        internal SchematicSourcesLoaded(IClient client, EDP.IProject project, IReadOnlyCollection<string>? openAtJobStart = null)
        {
            _client = client;
            ProjectOpenAtJobStart = openAtJobStart is null;
            var openBeforeJob = new HashSet<string>((openAtJobStart ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            var refreshed = false;
            for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
            {
                var source = IProjectHelper.DM_LogicalDocuments(project, index);
                if (source is null || !source.DM_DocumentKind().Equals("SCH", StringComparison.OrdinalIgnoreCase))
                    continue;
                var path = source.DM_FullPath();
                AutomationModule.LeaseDocumentPaths([path]);
                if (TakeStale(path))
                {
                    refreshed = true;
                    var openBeforeRefresh = IClientHelper.GetDocumentByPath(client, path);
                    if (openBeforeRefresh?.GetModified() == true)
                    {
                        MarkStale([path]);
                        Dispose();
                        throw new ApiException(409, "PROJECT_SOURCE_MODIFIED", path);
                    }
                    var sheet = openBeforeRefresh ?? IClientHelper.OpenDocument(client, "SCH", path);
                    if (sheet is null || !sheet.DoFileLoad())
                    {
                        MarkStale([path]);
                        Dispose();
                        throw new ApiException(422, "PROJECT_SOURCE_LOAD_FAILED", path);
                    }
                    if (openBeforeRefresh is null)
                        _loaded.Add(path);
                    _routes.Add(new { path = Path.GetFileName(path), route = openBeforeRefresh is null ? "stale-refresh" : "stale-refresh-open-before" });
                    continue;
                }
                if (source.DM_DocumentIsLoaded())
                {
                    var byJobOpen = openAtJobStart is not null && !openBeforeJob.Contains(Path.GetFullPath(path));
                    if (byJobOpen)
                    {
                        _loaded.Add(path);
                        _loadRecords[Path.GetFullPath(path)] = (DocumentLifecycleCore.TryFileSha256(path), OpenedModifiedDocuments.InMemoryFingerprint(path));
                    }
                    _routes.Add(new { path = Path.GetFileName(path), route = byJobOpen ? "loaded-by-job-project-open" : "already-loaded" });
                    continue;
                }
                var openBefore = IClientHelper.GetDocumentByPath(client, path) is not null;
                var hashBeforeLoad = openBefore ? null : DocumentLifecycleCore.TryFileSha256(path);
                if (!source.DM_LoadDocument())
                {
                    Dispose();
                    throw new ApiException(422, "PROJECT_SOURCE_LOAD_FAILED", path);
                }
                if (!openBefore)
                {
                    _loaded.Add(path);
                    _loadRecords[Path.GetFullPath(path)] = (hashBeforeLoad, OpenedModifiedDocuments.InMemoryFingerprint(path));
                }
                _routes.Add(new { path = Path.GetFileName(path), route = openBefore ? "loaded-open-before" : "loaded" });
            }
            if (refreshed)
                ((RT_Workspace.IProject)project).DM_ResetLastCompileTimeForAllDocuments();
        }

        /// <summary>ECO-DIRTY1C: the documents open at job start when the project at <paramref name="projectPath"/> is not
        /// registered yet (this job will open it); null when it is registered or no path is given. Call before ResolveProject.</summary>
        internal static IReadOnlyCollection<string>? OpenAtJobStart(IClient client, string? projectPath) =>
            string.IsNullOrWhiteSpace(projectPath) || WorkspaceActions.ProjectRegistered(ServerConfig.Load().RequireAllowedPath(projectPath))
                ? null
                : WorkActions.OpenDocumentPaths(client);

        /// <summary>Sheets this call loaded (the ones it closes again).</summary>
        internal IReadOnlyList<string> Loaded => _loaded;

        /// <summary>True when the project was registered before the job (its already-loaded sheets are never cleared).</summary>
        internal bool ProjectOpenAtJobStart { get; }

        /// <summary>ECO-DIRTY1C: the path the loader took per sheet (stale-refresh, stale-refresh-open-before,
        /// already-loaded, loaded-by-job-project-open, loaded, loaded-open-before), for the reply and the 409 details.</summary>
        internal object[] Routes => [.. _routes];

        /// <summary>ECO-DIRTY1 (SCH-REFRESH-TITLE rule): loading a sheet can set Altium's modified flag without any edit
        /// (live par4 2026-12-11: every sheet of a project whose footprint links a component-links apply had saved).
        /// Clears that flag WITHOUT saving on a sheet this call loaded itself, only when
        /// DocumentLifecycleCore.OpenedModifiedRefusal allows it (disk hash taken before the load and in-memory
        /// fingerprint taken right after it both unchanged). Any other modified sheet is reported and left modified,
        /// so the caller's clean check still refuses it. Call before any edit of the sheets.</summary>
        internal object[] ClearLoadTransient()
        {
            var report = new List<object>();
            foreach (var (path, record) in _loadRecords)
            {
                if (IClientHelper.GetDocumentByPath(_client, path) is not { } document)
                {
                    report.Add(new { path = Path.GetFileName(path), action = "not-open", reason = (string?)null, disk_sha256_at_load = record.Hash, disk_sha256_now = (string?)null, fingerprint_at_load = record.Fingerprint, fingerprint_now = (string?)null });
                    continue;
                }
                // Evidence for each loaded sheet: disk hash before the load vs now, in-memory fingerprint right after
                // the load vs now. The flag is cleared only when all four agree (OpenedModifiedRefusal is null).
                var hashNow = DocumentLifecycleCore.TryFileSha256(path);
                var fingerprintNow = OpenedModifiedDocuments.InMemoryFingerprint(path);
                if (!document.GetModified())
                {
                    report.Add(new { path = Path.GetFileName(path), action = "not-modified", reason = (string?)null, disk_sha256_at_load = record.Hash, disk_sha256_now = hashNow, fingerprint_at_load = record.Fingerprint, fingerprint_now = fingerprintNow });
                    continue;
                }
                var refusal = DocumentLifecycleCore.OpenedModifiedRefusal(false, false, record.Hash, hashNow, record.Fingerprint, fingerprintNow);
                if (refusal is null)
                    document.SetModified(false);
                var cleared = refusal is null && !document.GetModified();
                report.Add(new { path = Path.GetFileName(path), action = cleared ? "load-transient-cleared" : "kept-modified", reason = cleared ? null : refusal ?? "flag-not-cleared", disk_sha256_at_load = record.Hash, disk_sha256_now = hashNow, fingerprint_at_load = record.Fingerprint, fingerprint_now = fingerprintNow });
            }
            return [.. report];
        }

        public void Dispose()
        {
            // ECO-DIRTY1C: a load-only modified flag (same rule as before the ECO clean check) is cleared first, so a
            // plan or compile job closes the sheets it loaded instead of leaving them modified for the next job.
            ClearLoadTransient();
            foreach (var path in _loaded)
            {
                // A sheet the load left modified is not discarded here: the job lifecycle reports and handles it.
                var document = IClientHelper.GetDocumentByPath(_client, path);
                if (document is null || document.GetModified())
                    continue;
                try { IClientHelper.CloseDocument(_client, document); }
                catch { /* the job lifecycle closes or reports what is still open */ }
            }
            _loaded.Clear();
        }
    }

    internal static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "PCBDOC_CLOSE_FAILED", path);
    }
    private static void RequireHash(string path, string expected)
    {
        var actual = Hash(path);
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
    }
    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string HashJson(JsonElement value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions.Default)))).ToLowerInvariant();
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private sealed record EcoPolicy(string DefaultAction, string[] AllowKinds, string[] DenyKinds, int MaxActions, bool RequireAllActionable);
    internal sealed record NativeEcoExecutionResult(int CreatedDifferenceCount, int ModificationCount, bool NativeReturn);

    /// <summary>The selected-difference ECO execution: the overlay route by default, or the typed public
    /// <see cref="IDifference.DoEcoAction"/> route when <see cref="PublicRoutes.EcoDifferences"/> is selected.</summary>
    /// <remarks>normalizePinSwaps (swap apply only): the overlay runs Altium's NormalizePinSwaps on the created change set
    /// and refuses any leftover modification that is not a native pin/part swap; the typed route cannot normalize and refuses.</remarks>
    internal static NativeEcoExecutionResult ExecuteSelected(EDP.IProject project, IDifferenceManager differences, int expectedActionCount, TSynchronizeDecision decision, bool normalizePinSwaps = false) =>
        PublicRoutes.Use(PublicRoutes.EcoDifferences)
            ? normalizePinSwaps
                ? throw new ApiException(422, "NATIVE_SWAP_NORMALIZATION_UNAVAILABLE", "The typed public ECO route cannot normalize pin swaps; the swap's Update Schematics needs the overlay route.", new { expected_action_count = expectedActionCount, route = "typed" })
                : ExecuteSelectedDifferencesTyped(differences, expectedActionCount, decision)
            : ReOverlay.Require(o => o.Eco, "eco.execute").ExecuteSelectedDifferences(project, differences, expectedActionCount, decision, normalizePinSwaps);

    /// <summary>Each selected difference performs its own ECO through the public <c>IDifference.DoEcoAction</c>: every
    /// one is validated first (nothing runs if one is refused), then performed in Altium's order. Altium owns each
    /// change; there is no etch-side interpretation. ModificationCount is the number of performed differences.</summary>
    internal static NativeEcoExecutionResult ExecuteSelectedDifferencesTyped(IDifferenceManager differences, int expectedActionCount, TSynchronizeDecision decision)
    {
        var selected = new List<(int Index, IDifference Item)>();
        for (var index = 0; index < differences.GetDifferenceCount(); index++)
            if (differences.GetDifference(index) is { } item && item.GetSynchronizeDecision() == decision)
                selected.Add((index, item));
        if (selected.Count != expectedActionCount)
            throw new ApiException(409, "ECO_NATIVE_ACTION_SET_MISMATCH", "Altium's selected Difference set changed before native ECO creation.", new { expected = expectedActionCount, created = selected.Count });
        var validate = AltiumEnum.Value<RT_Workspace.TECO_Mode>("eECO_ValidateAction");
        var perform = AltiumEnum.Value<RT_Workspace.TECO_Mode>("eECO_PerformAction");
        var refused = selected.Where(value => !value.Item.DoEcoAction(validate)).Select(value => value.Index).ToArray();
        if (refused.Length > 0)
            throw new ApiException(422, "NATIVE_ECO_EXECUTION_REJECTED", "Altium refused to validate the selected differences; nothing was performed.", new { expected_action_count = expectedActionCount, refused_indexes = refused, route = "typed" });
        var performed = 0;
        foreach (var (index, item) in selected)
        {
            bool returned;
            try { returned = item.DoEcoAction(perform); }
            catch (Exception error) { throw new ApiException(422, "NATIVE_ECO_EXECUTION_EXCEPTION", error.ToString(), new { expected_action_count = expectedActionCount, performed, index, route = "typed" }); }
            if (!returned)
                throw new ApiException(422, "NATIVE_ECO_EXECUTION_REJECTED", "Altium rejected a selected difference's ECO.", new { expected_action_count = expectedActionCount, performed, index, native_return = false, route = "typed" });
            performed++;
        }
        return new(performed, performed, true);
    }

    /// <summary>At most this many refused rows are listed per rejection; the rest are only counted.</summary>
    internal const int FailedModificationRowCap = 20;

    internal sealed record FailedModificationRowsReport(JsonArray Rows, int Count, int Omitted, string Summary);

    /// <summary>The rows Altium refused after ChangeManager.ExecuteChanges returned false, each with Altium's own
    /// message (public SDK <c>IModification2.GetErrorMessage</c>, e.g. "Add component: Footprint Not Found &lt;name&gt;"),
    /// verb, affected object, kind and status. A row failed when its status names a failure (eStatusFailed...) or it
    /// carries a message. At most <see cref="FailedModificationRowCap"/> rows are listed; Count counts all, Omitted the
    /// rest; Summary (" N failed rows; first: &lt;message&gt;") extends the rejection message. Read-only; every field is
    /// read independently.</summary>
    internal static FailedModificationRowsReport FailedModificationRows(RT_Workspace.IChangeManager manager)
    {
        var rows = new JsonArray();
        var count = 0;
        string? first = null;
        var total = ReadRowField(() => manager.GetModificationCount());
        for (var index = 0; index < total; index++)
        {
            var item = ReadRowField(() => manager.GetModification(index));
            if (item is null)
                continue;
            var status = ReadRowField(() => item.GetStatus().ToString());
            var detail = item as global::Changes.Interfaces.IModification2;
            var message = detail is null ? null : ReadRowField(() => detail.GetErrorMessage());
            var failed = (status ?? "").Contains("Failed", StringComparison.Ordinal) || !string.IsNullOrEmpty(message);
            if (!failed)
                continue;
            count++;
            first ??= string.IsNullOrEmpty(message) ? null : message;
            if (rows.Count < FailedModificationRowCap)
                rows.Add(new JsonObject
                {
                    { "index", index },
                    { "kind", ReadRowField(() => item.GetModificationKind().ToString()) },
                    { "object", detail is null ? null : ReadRowField(() => detail.GetAffectedObjectDescriptorString()) },
                    { "verb", detail is null ? null : ReadRowField(() => detail.GetVerbString()) },
                    { "status", status },
                    { "message", message }
                });
        }
        var summary = count == 0 ? "" : $" {count} failed row{(count == 1 ? "" : "s")}" + (first is null ? "." : $"; first: {first}");
        return new FailedModificationRowsReport(rows, count, count - rows.Count, summary);
    }

    private static T? ReadRowField<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception) { return default; }
    }

    internal sealed record NativeSyncApplyResult(int DifferenceCount, int ActionCount, object[] Differences, string ReportPath);
}

internal interface IEcoRe
{
    PcbEcoActions.NativeEcoExecutionResult ExecuteSelectedDifferences(EDP.IProject project, IDifferenceManager differences, int expectedActionCount, TSynchronizeDecision decision, bool normalizePinSwaps);
}
