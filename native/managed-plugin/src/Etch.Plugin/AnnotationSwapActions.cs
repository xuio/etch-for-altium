using System.Security.Cryptography;
using System.IO;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using Altium.WorkspaceManager.Core;
using Altium.WorkspaceManager.Changes;
using Altium.WorkspaceManager.DataModel;
using Etch.ProviderData;
using Changes.Interfaces;
using DXP;
using EDP;
using RT = RT_Workspace;
using RTP = RT_PCB;

namespace Etch.Plugin;

/// <summary>
/// Annotation and swap mirror/plan/apply surface. Etch records exact declared moves; Altium's
/// physical annotator and pin-swap normalizer remain the only semantic writers.
/// </summary>
internal static partial class AnnotationSwapActions
{
    private const string Schema = SavedPlanInputs.AnnotationSwapSchema;
    private const string Version = SavedPlanInputs.AnnotationSwapVersion;
    private const string Authority = "Altium native logical/physical annotation ECOs, declared PinSwapper execution routes with transaction-scoped PCB:PinSwap plus PCB-specific component/pad swap metadata, complete native comparator ECOs, and board-wide pad/net verification";
    private static string PhysicalDialogMarker => Path.Combine(ServerConfig.Root, "physical-annotation-dialog.active");
    private static readonly ConcurrentDictionary<string, JsonArray> PadStateCache = new(StringComparer.Ordinal);

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.annotation_swap.inspect params", "project_path", "pcb_path", "artifact_path");
        var context = Context(client, parameters, true);
        return InspectionArtifacts.Complete(parameters, context.Mirror);
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.annotation_swap.plan params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "schematic_update_method", "operations", "expected_netlist_delta", "plan_path", "artifact_path");
        JsonFields.Require(parameters, "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "plan_path");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        RequireHash(projectPath, Required(parameters, "expected_project_sha256"));
        RequireHash(pcbPath, Required(parameters, "expected_pcb_sha256"));
        var operations = Array(parameters, "operations");
        var expectedDelta = Array(parameters, "expected_netlist_delta");
        var updateMethod = JsonFields.String(parameters, "schematic_update_method");
        var context = Context(client, parameters, true);
        var plan = BuildPlan(client, context, operations, expectedDelta, updateMethod);
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        Write(planPath, plan);
        return new
        {
            status = "planned",
            plan_path = planPath,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            operation_count = operations.Length,
            blocker_count = plan["blockers"]!.AsArray().Count,
            required_tier = "elevated",
            authority = Authority
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.annotation_swap.apply params", "project_path", "pcb_path", "plan_path", "expected_plan_hash", "approval_path", "attribution_ledger_path", "journal_path", "receipt_path", "sync_report_path", "sync_artifact_path", "drc_report_path", "fault_after", "save_route", "artifact_path", "test_operator");
        // TEST-ONLY host channel: refused (403 TEST_APPROVAL_NOT_PERMITTED) before any config, path, lock, open, backup or UI.
        var testOnly = TestHostApproval.Requested(parameters);
        if (testOnly)
            TestHostApproval.Gate(parameters);
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var saveRoute = JsonFields.String(parameters, "save_route") ?? "safe-file-save";
        if (saveRoute is not ("safe-file-save" or "native-save-prompt"))
            throw new ApiException(400, "SAVE_ROUTE_INVALID", "safe-file-save|native-save-prompt");
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var expected = Required(parameters, "expected_plan_hash");
        if (testOnly)
            TestHostApproval.Preflight(parameters);
        else
            ApprovalAttributionActions.Preflight(parameters);
        var saved = ApprovalInputGuard.Plan(() => SavedPlanInputs.AnnotationSwap(planPath, expected));
        // Output folders (and the DRC report extension) are settled before any native work, lock or backup.
        OutputFolders.Prepare(parameters, config, "attribution_ledger_path", "journal_path", "receipt_path", "sync_report_path", "sync_artifact_path", "drc_report_path", "artifact_path");
        var operations = saved["operations"]!.AsArray().OfType<JsonObject>().Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)).ToArray();
        var expectedDelta = saved["expected_netlist_delta"]!.AsArray().OfType<JsonObject>().Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)).ToArray();
        var updateMethod = saved["schematic_update_method"]?.GetValue<string>();
        var executionRoute = SwapExecutionRoute(operations);
        var pcbOriginRoute = executionRoute.Route is "native-pin-pairs" or "selection-command" or "computed-coordinate" or "full-interactive";
        var initial = Context(client, JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            pcb_path = pcbPath
        }, JsonOptions.Default), true);
        var fresh = BuildPlan(client, initial, operations, expectedDelta, updateMethod);
        if (fresh["content_hash"]?.GetValue<string>() != expected || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "ANNOTATION_SWAP_PLAN_STALE", "Saved annotation/swap plan no longer reproduces from native state.", new
            {
                expected,
                fresh = fresh["content_hash"]?.GetValue<string>()
            });
        if (saved["blockers"]!.AsArray().Count != 0)
            throw new ApiException(409, "ANNOTATION_SWAP_PLAN_BLOCKED", "Blocked annotation/swap plan cannot be applied.", saved["blockers"]!.DeepClone());
        // Single-use holds for a zero-change plan too: a supplied approval is checked and consumed.
        if (operations.Length == 0)
            return NoOp(saved, parameters, parameters.TryGetProperty("approval_path", out _)
                ? (testOnly ? TestHostApproval.Require(parameters, saved) : ApprovalAttributionActions.Require(parameters, saved)) : null);
        var syncReport = config.RequireAllowedPath(Required(parameters, "sync_report_path"));
        var syncArtifact = config.RequireAllowedPath(Required(parameters, "sync_artifact_path"));
        var preflightArtifact = syncArtifact + ".preflight.json";
        // Native comparator reports (DoCompare): Altium writes them only when it finds differences, so a converged
        // preflight/post-sync leaves no .txt (PcbEcoActions zero_difference_absence_allowed). The typed difference set
        // always lands in the sync artifacts, so a converged apply writes only the artifacts (intended).
        var preflightReport = syncReport + ".preflight.txt";
        _ = PcbEcoActions.SyncCheckCompiled(client, initial.Project, JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            pcb_path = pcbPath,
            expected_project_sha256 = Hash(projectPath),
            expected_pcb_sha256 = Hash(pcbPath),
            report_path = preflightReport,
            artifact_path = preflightArtifact
        }, JsonOptions.Default));
        var preflightSummary = SyncDifferences(preflightArtifact);
        var preflightDifferences = pcbOriginRoute ? preflightSummary.SourceActionable : preflightSummary.Total;
        if (preflightDifferences != 0)
            throw new ApiException(409, "ANNOTATION_SWAP_PREFLIGHT_SYNC_DIRTY", "Native state must be clean in the declared transaction's update direction before annotation/swap apply.", new
            {
                direction = pcbOriginRoute ? "update-schematic" : "update-pcb",
                difference_count = preflightDifferences,
                total_native_difference_count = preflightSummary.Total,
                source_actionable_difference_count = preflightSummary.SourceActionable,
                target_only_difference_count = preflightSummary.TargetOnly,
                artifact_path = preflightArtifact
            });
        var attribution = testOnly ? TestHostApproval.Require(parameters, saved) : ApprovalAttributionActions.Require(parameters, saved);
        var physicalRequested = operations.Any(IsPhysicalAnnotation);
        var resources = Resources(initial.Project, projectPath, pcbPath, physicalRequested);
        if (testOnly)
            TestHostApproval.RequireCanaryResources(resources);
        RequireClean(client, resources);
        var backups = Backup(resources);
        var beforeNet = NetState(initial.Flattened);
        var beforePadState = PcbPadStateMap(saved["board_pad_state"]!.AsArray());
        var beforeLinks = LinkState(initial);
        RequireCompleteLinks(beforeLinks);
        var logsBefore = ProjectLogSnapshot(projectPath);
        JsonObject? fixtureHealth = null;
        var phase = "prepared";
        var fault = JsonFields.String(parameters, "fault_after");
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var drcReport = config.RequireAllowedPath(JsonFields.String(parameters, "drc_report_path") ?? Path.ChangeExtension(receiptPath, ".drc.txt"));
        var preflightDrcReport = drcReport + ".preflight.txt";
        var preflightDrc = JsonSerializer.SerializeToNode(PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new
        {
            path = pcbPath,
            report_path = preflightDrcReport
        }, JsonOptions.Default)), JsonOptions.Default) as JsonObject ?? throw new ApiException(500, "DRC_RECEIPT_INVALID", "Native preflight DRC returned an invalid receipt.");
        var nativeSyncActionCount = 0;
        var journal = new JsonObject { { "schema", "org.etch.annotation-swap-transaction-journal" }, { "version", Version }, { "status", "prepared" }, { "plan_hash", expected }, { "execution_route", executionRoute.Route }, { "execution_command", executionRoute.Command }, { "preflight_sync_summary", new JsonObject { { "direction", pcbOriginRoute ? "update-schematic" : "update-pcb" }, { "difference_count", preflightDifferences }, { "total_native_difference_count", preflightSummary.Total }, { "source_actionable_difference_count", preflightSummary.SourceActionable }, { "target_only_difference_count", preflightSummary.TargetOnly }, { "artifact_path", preflightArtifact } } }, { "resources", new JsonArray(backups.Select(entry => (JsonNode?)new JsonObject { { "path", entry.Path }, { "existed", entry.Existed }, { "backup", entry.BackupPath }, { "sha256", entry.Sha256 is null ? null : "sha256:" + entry.Sha256 } }).ToArray()) }, { "started_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        if (attribution.TestOnly)
        {
            journal["test_only"] = true;
            journal["test_instance_id"] = attribution.TestInstanceId;
        }
        Write(journalPath, journal);
        try
        {
            Fault(fault, "prepared");
            phase = "configure-pcb-swap-metadata";
            var metadataChanges = ConfigurePcbSwapMetadata(client, initial, operations, saved);
            if (metadataChanges.Count > 0)
            {
                Reopen(client, resources);
                initial = Context(client, JsonSerializer.SerializeToElement(new
                {
                    project_path = projectPath,
                    pcb_path = pcbPath
                }, JsonOptions.Default), true);
            }
            fixtureHealth = SwapFixtureHealth(initial, operations, updateMethod, saved);
            journal["pcb_swap_metadata_changes"] = metadataChanges;
            Write(journalPath, journal);
            phase = "configure-schematic-update";
            ConfigureSwapUpdateMethod(initial.Project, updateMethod, operations);
            if (pcbOriginRoute)
            {
                phase = "save-native-swap-preconditions";
                SaveModified(client, initial.Project, resources, true);
                journal["native_swap_precondition_save"] = new JsonObject { { "status", "saved" }, { "project_sha256", "sha256:" + Hash(projectPath) }, { "pcb_sha256", "sha256:" + Hash(pcbPath) }, { "reason", "Altium's native PinSwapper requires the candidate project and PCB swap metadata/update method to be persisted before command entry" } };
                Write(journalPath, journal);
            }
            var modificationCount = 0;
            var nativeExecuteReturn = false;
            JsonObject routeEvidence;
            if (executionRoute.Route is "native-pin-pairs" or "selection-command" or "computed-coordinate" or "full-interactive")
            {
                PinSwapCommandScope? optionScope = null;
                Exception? executionFailure = null;
                try
                {
                    // PCB:PinSwap is the interactive-routing mode command.  The typed
                    // board PinPairsManager consumes the PCB-specific component flag
                    // and registered pin-pair topology directly and must not be gated
                    // by editor-mode state.  Only interactive routes enter that mode.
                    if (executionRoute.Route is "selection-command" or "computed-coordinate")
                    {
                        phase = "enable-interactive-pin-swap-mode";
                        optionScope = BeginPinSwapCommandScope(client, initial.PcbPath);
                        journal["native_pin_swap_option"] = optionScope.Evidence.DeepClone();
                        Write(journalPath, journal);
                    }
                    phase = executionRoute.Route switch
                    {
                        "native-pin-pairs" => "native-pin-pairs-manager",
                        "selection-command" => "native-selection-command",
                        "full-interactive" => "native-full-interactive",
                        _ => "native-computed-coordinate"
                    };
                    routeEvidence = executionRoute.Route switch
                    {
                        "native-pin-pairs" => ExecuteNativePinPairs(client, initial, operations, saved),
                        "selection-command" => ExecuteSelectedCommand(client, initial, saved, executionRoute.Command!),
                        "full-interactive" => ExecuteComputedCoordinate(client, initial, saved, executionRoute.Command!, journal, journalPath, true),
                        _ => ExecuteComputedCoordinate(client, initial, saved, executionRoute.Command!, journal, journalPath, false)
                    };
                    nativeExecuteReturn = routeEvidence["native_command_returned"]!.GetValue<bool>();
                    modificationCount = routeEvidence["selected_pad_count"]!.GetValue<int>();
                    journal["execution_evidence"] = routeEvidence.DeepClone();
                    Write(journalPath, journal);
                    Fault(fault, "executed");
                }
                catch (Exception error) { executionFailure = error; throw; }
                finally
                {
                    if (optionScope is not null)
                        try
                        {
                            EndPinSwapCommandScope(client, initial.PcbPath, optionScope);
                            journal["native_pin_swap_option"] = optionScope.Evidence.DeepClone();
                            Write(journalPath, journal);
                        }
                        catch (Exception restoreError) { journal["native_pin_swap_option_restore_error"] = restoreError.ToString(); Write(journalPath, journal); if (executionFailure is null) throw; }
                }
                fixtureHealth["interactive_pin_swap_mode"] = optionScope is null
                    ? new JsonObject { { "required", executionRoute.Route == "full-interactive" }, { "reason", executionRoute.Route == "full-interactive" ? "operator-approved full interactive route owns routing-option enablement and exact native-coordinate input" : "typed IPCB_PinPairsManager route uses PCB-specific component enablement and registered board pin-pair topology" }, { "observed_command_state", JsonSerializer.SerializeToNode(PcbPinSwapCommandState(client), JsonOptions.Default) } }
                    : optionScope.Evidence.DeepClone();
            }
            else
            {
                phase = "native-build";
                var manager = ChangeServiceFactory.ChangeService.CreateChangeManager((RT.IProject)initial.Project, (RT.IProject)initial.Project, null!, true);
                manager.SetSilentMode(true);
                manager.SetIsApply(true);
                ApplyAnnotations(initial, manager, operations);
                ApplySwaps(initial, manager, operations);
                Fault(fault, "native-built");
                phase = "native-execute";
                modificationCount = manager.GetModificationCount();
                if (modificationCount == 0)
                    throw new ApiException(422, "NATIVE_CHANGESET_EMPTY", "Altium produced no native annotation/swap changes for a non-empty declared plan.");
                AutomationModule.ReportActivity(phase, "Altium is applying declared native annotation/swap changes", 0, modificationCount);
                try
                {
                    nativeExecuteReturn = manager.ExecuteChanges(true);
                    journal["native_execute_return"] = nativeExecuteReturn;
                    Write(journalPath, journal);
                }
                catch (Exception nativeError) { journal["native_execute_error_verbatim"] = nativeError.ToString(); Write(journalPath, journal); throw; }
                if (!nativeExecuteReturn)
                    throw new ApiException(422, "NATIVE_ANNOTATION_SWAP_REJECTED", "Altium rejected the native annotation/swap change set.", new
                    {
                        modification_count = modificationCount,
                        native_return = false
                    });
                routeEvidence = new JsonObject { { "route", "native-normalize" }, { "native_command_returned", true } };
                Fault(fault, "executed");
            }
            fixtureHealth["execution_route"] = executionRoute.Route;
            fixtureHealth["execution_evidence"] = routeEvidence.DeepClone();
            phase = "save";
            if (saveRoute == "native-save-prompt")
            {
                // Altium's own close prompt commits the exact modified roster (Save All -> OK after
                // the per-row check; one document: Save after the exact-path check).
                var modifiedRoster = resources.Where(path => path.Equals(projectPath, StringComparison.OrdinalIgnoreCase)
                    ? IProjectHelper.DM_ServerDocument(initial.Project)?.GetModified() == true
                    : IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true).ToArray();
                journal["native_save_prompt"] = NativeSavePrompt.Close(client, "design.annotation_swap.apply", initial.Project, modifiedRoster, true);
                Write(journalPath, journal);
                CloseProject(projectPath);
                _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            }
            else
                SaveModified(client, initial.Project, resources, physicalRequested || updateMethod is not null);
            phase = "reopen";
            Reopen(client, resources);
            phase = "compile";
            var afterContext = Context(client, JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                pcb_path = pcbPath
            }, JsonOptions.Default), true);
            Fault(fault, "compiled");
            if (updateMethod is not null && (afterContext.Mirror["project_swap_settings"]!["by_netlabel"]!.GetValue<bool>() != true || afterContext.Mirror["project_swap_settings"]!["by_pin"]!.GetValue<bool>() != false))
                throw new ApiException(422, "SCHEMATIC_UPDATE_METHOD_READBACK_MISMATCH", updateMethod);
            phase = pcbOriginRoute ? "native-schematic-sync" : "native-pcb-sync";
            var syncApply = pcbOriginRoute ? PcbEcoActions.ApplyCompiledAllToSchematic(client, afterContext.Project, projectPath, pcbPath) : PcbEcoActions.ApplyCompiledAll(client, afterContext.Project, projectPath, pcbPath);
            nativeSyncActionCount = syncApply.ActionCount;
            phase = "final-compile";
            afterContext = Context(client, JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                pcb_path = pcbPath
            }, JsonOptions.Default), true);
            phase = "netlist-delta";
            var actualDelta = Delta(beforeNet, NetState(afterContext.Flattened));
            var expectedCanonical = CanonicalDelta(expectedDelta);
            if (fault == "netlist-mismatch")
                actualDelta = new JsonArray(new JsonObject { { "member", "forced-canary/member" }, { "from_net", "forced-before" }, { "to_net", "forced-after" } });
            if (!JsonNode.DeepEquals(actualDelta, expectedCanonical))
                throw new ApiException(422, "NETLIST_MISMATCH", "Compiled post-apply netlist delta differs from the exact declared contract.", new
                {
                    expected = expectedCanonical,
                    actual = actualDelta,
                    forced_canary = fault == "netlist-mismatch"
                });
            phase = "links";
            VerifyLinks(beforeLinks, LinkState(afterContext), operations);
            phase = "swap-pad-readback";
            var swapDelta = VerifySwapPadNetGuard(beforePadState, PcbPadStateMap(pcbPath), saved);
            phase = "sync";
            _ = PcbEcoActions.SyncCheckCompiled(client, afterContext.Project, JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                pcb_path = pcbPath,
                expected_project_sha256 = Hash(projectPath),
                expected_pcb_sha256 = Hash(pcbPath),
                report_path = syncReport,
                artifact_path = syncArtifact
            }, JsonOptions.Default));
            var syncSummary = SyncDifferences(syncArtifact);
            var syncDifferences = pcbOriginRoute ? syncSummary.SourceActionable : syncSummary.Total;
            if (syncDifferences != 0)
                throw new ApiException(422, "POST_ANNOTATION_SYNC_MISMATCH", "Native post-annotation synchronization check is not empty in the transaction's update direction.", new
                {
                    direction = pcbOriginRoute ? "update-schematic" : "update-pcb",
                    difference_count = syncDifferences,
                    total_native_difference_count = syncSummary.Total,
                    source_actionable_difference_count = syncSummary.SourceActionable,
                    target_only_difference_count = syncSummary.TargetOnly
                });
            journal["post_sync_summary"] = new JsonObject { { "direction", pcbOriginRoute ? "update-schematic" : "update-pcb" }, { "difference_count", syncDifferences }, { "total_native_difference_count", syncSummary.Total }, { "source_actionable_difference_count", syncSummary.SourceActionable }, { "target_only_difference_count", syncSummary.TargetOnly }, { "artifact_path", syncArtifact } };
            Write(journalPath, journal);
            phase = "drc";
            var drc = PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new
            {
                path = pcbPath,
                report_path = drcReport
            }, JsonOptions.Default));
            var drcJson = JsonSerializer.SerializeToNode(drc, JsonOptions.Default) as JsonObject ?? throw new ApiException(500, "DRC_RECEIPT_INVALID", "");
            var drcGate = VerifyDrcNonRegression(preflightDrc, drcJson);
            journal["native_drc_gate"] = drcGate.DeepClone();
            Write(journalPath, journal);
            if (physicalRequested)
                AutomationModule.RetainNativeDependencyPaths(resources.Where(path => path.EndsWith(".Annotation", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)).ToArray());
            var after = resources.Where(File.Exists).ToDictionary(path => path, Hash, StringComparer.OrdinalIgnoreCase);
            var receipt = new JsonObject { { "schema", "org.etch.annotation-swap-apply-receipt" }, { "version", Version }, { "status", "converged" }, { "plan_hash", expected }, { "schematic_update_method", updateMethod }, { "fixture_health", fixtureHealth.DeepClone() }, { "verification_level", saved["verification_level"]!.DeepClone() }, { "native_execute_return", true }, { "native_modification_count", modificationCount }, { "native_pcb_sync_action_count", nativeSyncActionCount }, { "preflight_sync_difference_count", preflightDifferences }, { "preflight_sync_total_native_difference_count", preflightSummary.Total }, { "preflight_sync_source_actionable_difference_count", preflightSummary.SourceActionable }, { "preflight_sync_target_only_difference_count", preflightSummary.TargetOnly }, { "expected_netlist_delta", expectedCanonical.DeepClone() }, { "actual_netlist_delta", actualDelta.DeepClone() }, { "swap_pcb_pad_net_delta", swapDelta.DeepClone() }, { "link_verification", "passed" }, { "post_annotation_sync_direction", pcbOriginRoute ? "update-schematic" : "update-pcb" }, { "post_annotation_sync_difference_count", syncDifferences }, { "post_annotation_sync_total_native_difference_count", syncSummary.Total }, { "post_annotation_sync_source_actionable_difference_count", syncSummary.SourceActionable }, { "post_annotation_sync_target_only_difference_count", syncSummary.TargetOnly }, { "native_drc_preflight", preflightDrc.DeepClone() }, { "native_drc", drcJson }, { "native_drc_gate", drcGate.DeepClone() }, { "physical_annotation_requested", physicalRequested }, { "governed_modal_allowed", physicalRequested }, { "native_authority", Authority }, { "resources_after", new JsonArray(after.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => (JsonNode?)new JsonObject { { "path", pair.Key }, { "sha256", "sha256:" + pair.Value } }).ToArray()) }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
            ApprovalAttributionActions.Attach(receipt, attribution);
            Write(receiptPath, receipt);
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["receipt_hash"] = receipt["content_hash"]!.DeepClone();
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Write(journalPath, journal);
            ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "converged",
                plan_hash = expected,
                receipt_path = receiptPath,
                receipt_hash = receipt["content_hash"]!.GetValue<string>(),
                journal_path = journalPath,
                native_execute_return = true,
                native_modification_count = modificationCount,
                native_pcb_sync_action_count = nativeSyncActionCount,
                netlist_delta = actualDelta,
                swap_pcb_pad_net_delta = swapDelta,
                link_verification = "passed",
                post_annotation_sync_direction = pcbOriginRoute ? "update-schematic" : "update-pcb",
                post_annotation_sync_difference_count = syncDifferences,
                post_annotation_sync_total_native_difference_count = syncSummary.Total,
                post_annotation_sync_source_actionable_difference_count = syncSummary.SourceActionable,
                post_annotation_sync_target_only_difference_count = syncSummary.TargetOnly,
                native_drc_passed = drcJson["drc_passed"]?.GetValue<bool>() == true,
                native_drc_gate_status = drcGate["status"]?.GetValue<string>(),
                authority = Authority
            };
        }
        catch (Exception error)
        {
            JsonObject? oracle = null;
            try
            {
                Rollback(client, backups);
                var restored = VerifyRestored(backups);
                oracle = ColdReplan(client, projectPath, pcbPath, operations, expectedDelta, updateMethod, expected, beforeNet);
                journal["in_memory_oracle"] = oracle.DeepClone();
                journal["project_logs"] = MoveAsideProjectLogs(projectPath, logsBefore, backups);
                journal["status"] = oracle["plan_hash_equal"]?.GetValue<bool>() == true && oracle["netlist_equal"]?.GetValue<bool>() == true ? "rolled-back" : "rollback-in-memory-dirty";
                journal["failed_phase"] = phase;
                journal["error_code"] = (error as ApiException)?.Code ?? error.GetType().Name;
                journal["error_message"] = error.Message;
                journal["error_detail"] = error.ToString();
                journal["rollback"] = new JsonObject { { "byte_exact", true }, { "resources", restored } };
                journal["approval_consumed"] = false;
                journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Write(journalPath, journal);
            }
            catch (Exception rollback) { throw new ApiException(500, "ANNOTATION_SWAP_ROLLBACK_FAILED", "Native annotation/swap apply and rollback both failed.", new { phase, failure = "rollback-exception", apply_error = error.ToString(), rollback_error = rollback.ToString(), journal_path = journalPath }); }
            if (journal["status"]?.GetValue<string>() != "rolled-back")
                throw new ApiException(500, "ANNOTATION_SWAP_ROLLBACK_FAILED", "Apply failed and the bytes were restored, but Altium still holds the executed change in memory.", new { phase, failure = "in-memory-oracle", apply_error = error.Message, apply_code = (error as ApiException)?.Code, in_memory_oracle = oracle, journal_path = journalPath });
            if (error is ApiException api && api.Code == "NETLIST_MISMATCH")
                throw new ApiException(422, "NETLIST_MISMATCH", "Compiled netlist delta mismatched the declared contract; the complete candidate transaction was rolled back.", new
                {
                    phase,
                    details = api.Details,
                    journal_path = journalPath
                });
            throw new ApiException(422, "ANNOTATION_SWAP_APPLY_ROLLED_BACK", "Native annotation/swap apply failed; every candidate resource was restored.", new
            {
                phase,
                error = error.Message,
                apply_code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                journal_path = journalPath
            });
        }
    }

    /// <summary>
    /// <c>design.annotation_swap.trial</c>: run an approved-shape (hash-bound, unblocked) native-normalize
    /// pin-swap plan in memory and never persist it. Altium normalizes and executes the declared swap
    /// (eModification_SwapPin), the project is recompiled without saving and the compiled delta must equal
    /// the plan exactly; then every modified document is discarded through Altium's own save prompt
    /// (Don’t Save / Save None → OK), the project is reopened and its bytes and compiled netlist must
    /// equal the baseline. Any failure restores the backed-up bytes. No approval is consumed because
    /// nothing is written.
    /// </summary>
    internal static object Trial(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.annotation_swap.trial params", "project_path", "pcb_path", "plan_path", "expected_plan_hash", "fault_after", "artifact_path");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var expected = Required(parameters, "expected_plan_hash");
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var saved = ApprovalInputGuard.Plan(() => SavedPlanInputs.AnnotationSwap(planPath, expected));
        var fault = JsonFields.String(parameters, "fault_after");
        if (fault is not null && fault is not ("executed" or "compiled" or "discard-prompt" or "discarded"))
            throw new ApiException(400, "FAULT_AFTER_INVALID", "executed|compiled|discard-prompt|discarded");
        var operations = saved["operations"]!.AsArray().OfType<JsonObject>().Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)).ToArray();
        var expectedDelta = saved["expected_netlist_delta"]!.AsArray().OfType<JsonObject>().Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)).ToArray();
        var updateMethod = saved["schematic_update_method"]?.GetValue<string>();
        if (operations.Length == 0 || operations.Any(op => Required(op, "kind") != "swap" || (JsonFields.String(op, "execution_route") ?? "native-normalize") != "native-normalize"))
            throw new ApiException(409, "SWAP_TRIAL_ROUTE_UNSUPPORTED", "The trial runs only native-normalize pin swaps.");
        if (saved["pcb_swap_metadata_changes"]?.AsArray().Count is not 0)
            throw new ApiException(409, "SWAP_TRIAL_METADATA_CHANGES_UNSUPPORTED", "PCB swap metadata changes need a persisted PCB write; run them through apply.");
        OutputFolders.Prepare(parameters, config, "artifact_path");
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        _ = workspace.DM_OpenProject(projectPath, true) ?? throw new ApiException(422, "PROJECT_OPEN_FAILED", projectPath);
        var initial = Context(client, JsonSerializer.SerializeToElement(new { project_path = projectPath, pcb_path = pcbPath }, JsonOptions.Default), true);
        var fresh = BuildPlan(client, initial, operations, expectedDelta, updateMethod);
        if (fresh["content_hash"]?.GetValue<string>() != expected || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "ANNOTATION_SWAP_PLAN_STALE", "Saved annotation/swap plan no longer reproduces from native state.", new { expected, fresh = fresh["content_hash"]?.GetValue<string>() });
        if (saved["blockers"]!.AsArray().Count != 0)
            throw new ApiException(409, "ANNOTATION_SWAP_PLAN_BLOCKED", "Blocked annotation/swap plan cannot be tried.", saved["blockers"]!.DeepClone());
        var resources = Resources(initial.Project, projectPath, pcbPath, false);
        RequireClean(client, resources);
        var backups = Backup(resources);
        var beforeNet = NetState(initial.Flattened);
        var logsBefore = ProjectLogSnapshot(projectPath);
        var updateMethodBefore = new JsonObject { { "by_pin", initial.Project.DM_GetPinSwapBy_Pin() }, { "by_netlabel", initial.Project.DM_GetPinSwapBy_Netlabel() } };
        JsonArray? normalizedKinds = null;
        var phase = "configure-schematic-update";
        try
        {
            ConfigureSwapUpdateMethod(initial.Project, updateMethod, operations);
            phase = "native-build";
            var manager = ChangeServiceFactory.ChangeService.CreateChangeManager((RT.IProject)initial.Project, (RT.IProject)initial.Project, null!, true);
            manager.SetSilentMode(true);
            manager.SetIsApply(true);
            var kinds = ApplySwaps(initial, manager, operations);
            normalizedKinds = kinds;
            var modificationCount = manager.GetModificationCount();
            if (modificationCount == 0)
                throw new ApiException(422, "NATIVE_CHANGESET_EMPTY", "Altium produced no native swap changes for a non-empty declared plan.");
            phase = "native-execute";
            if (!manager.ExecuteChanges(true))
                throw new ApiException(422, "NATIVE_ANNOTATION_SWAP_REJECTED", "Altium rejected the native swap change set.", new { modification_count = modificationCount });
            Fault(fault, "executed");
            phase = "in-memory-compile";
            // Altium finishes applying an executed change set through its message loop; then force a
            // full recompile of the unsaved state (a timestamp-based compile may skip it). Bounded and
            // receipted: at most three settle/compile attempts.
            var expectedCanonical = CanonicalDelta(expectedDelta);
            var attempts = new JsonArray();
            JsonArray actualDelta = new();
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                System.Windows.Forms.Application.DoEvents();
                ((RT.IProject)initial.Project).DM_ResetLastCompileTimeForAllDocuments();
                if (!initial.Project.DM_Compile())
                    throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project did not compile after the in-memory swap.");
                var flattened = IProjectHelper.DM_DocumentFlattened(initial.Project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", projectPath);
                actualDelta = Delta(beforeNet, NetState(flattened));
                attempts.Add(new JsonObject { { "attempt", attempt }, { "delta_count", actualDelta.Count }, { "modified", new JsonArray(resources.Where(path => IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true).Select(path => (JsonNode?)Path.GetFileName(path)).ToArray()) } });
                if (JsonNode.DeepEquals(actualDelta, expectedCanonical))
                    break;
                Thread.Sleep(250);
            }
            if (!JsonNode.DeepEquals(actualDelta, expectedCanonical))
                throw new ApiException(422, "NETLIST_MISMATCH", "In-memory compiled delta differs from the exact declared contract.", new { expected = expectedCanonical, actual = actualDelta, native_normalization = normalizedKinds, update_method_before = updateMethodBefore, compile_attempts = attempts });
            Fault(fault, "compiled");
            phase = "discard";
            var modified = resources.Where(path => path.Equals(projectPath, StringComparison.OrdinalIgnoreCase)
                ? IProjectHelper.DM_ServerDocument(initial.Project)?.GetModified() == true
                : IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true).ToArray();
            // The save prompt is the one step that depends on shared desktop state (FOREGROUND_BUSY when
            // another instance holds the foreground lease); `discard-prompt` fails exactly there, with the
            // change executed in memory and the prompt never raised.
            Fault(fault, "discard-prompt");
            var discard = NativeSavePrompt.Close(client, "design.annotation_swap.trial", initial.Project, modified, false);
            CloseProject(projectPath);
            var afterDiscard = VerifyRestored(backups);
            Fault(fault, "discarded");
            phase = "cold-readback";
            var cold = ColdReplan(client, projectPath, pcbPath, operations, expectedDelta, updateMethod, expected, beforeNet);
            if (cold["netlist_equal"]?.GetValue<bool>() != true)
                throw new ApiException(422, "SWAP_TRIAL_COLD_NETLIST_MISMATCH", "Reopened compiled netlist differs from the baseline after discard.", cold);
            if (cold["plan_hash_equal"]?.GetValue<bool>() != true)
                throw new ApiException(422, "SWAP_TRIAL_COLD_PLAN_MISMATCH", "A cold re-plan of the same paths does not reproduce the tried plan after discard.", cold);
            var unchanged = VerifyRestored(backups);
            phase = "project-logs";
            var logs = MoveAsideProjectLogs(projectPath, logsBefore, backups);
            return InspectionArtifacts.Complete(parameters, new
            {
                status = "discarded",
                plan_hash = expected,
                native_normalization = kinds,
                native_modification_count = modificationCount,
                native_execute_return = true,
                in_memory_netlist_delta = actualDelta,
                in_memory_compile_attempts = attempts,
                discard,
                resources_after_discard = afterDiscard,
                resources_after_cold_reopen = unchanged,
                cold_netlist_equal = true,
                in_memory_oracle = cold,
                project_logs = logs,
                persisted = false,
                authority = "native NormalizePinSwaps/ExecuteChanges in memory, compile without save, Altium save prompt discard (declared Don’t Save / Save None → OK), cold reopen byte equality plus same-path cold re-plan (plan content hash and compiled netlist) equality"
            });
        }
        catch (Exception error)
        {
            JsonArray restored;
            JsonObject oracle;
            JsonObject logs;
            try
            {
                Rollback(client, backups);
                restored = VerifyRestored(backups);
                oracle = ColdReplan(client, projectPath, pcbPath, operations, expectedDelta, updateMethod, expected, beforeNet);
                logs = MoveAsideProjectLogs(projectPath, logsBefore, backups);
            }
            catch (Exception rollback) { throw new ApiException(500, "SWAP_TRIAL_ROLLBACK_FAILED", "Swap trial and its rollback both failed.", new { phase, failure = "rollback-exception", trial_error = error.ToString(), rollback_error = rollback.ToString() }); }
            // Byte equality alone cannot see Altium's in-memory project state: only a same-path cold
            // re-plan reproducing the tried plan proves the executed change is gone.
            if (oracle["plan_hash_equal"]?.GetValue<bool>() != true || oracle["netlist_equal"]?.GetValue<bool>() != true)
                throw new ApiException(500, "SWAP_TRIAL_ROLLBACK_FAILED", "Swap trial failed and the bytes were restored, but Altium still holds the executed change in memory.", new { phase, failure = "in-memory-oracle", trial_error = error.Message, trial_code = (error as ApiException)?.Code, rollback = restored, in_memory_oracle = oracle, project_logs = logs });
            throw new ApiException(422, "SWAP_TRIAL_ROLLED_BACK", "Swap trial failed; every resource was restored byte-exactly and a same-path cold re-plan reproduces the tried plan.", new
            {
                phase,
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                rollback = restored,
                in_memory_oracle = oracle,
                project_logs = logs
            });
        }
    }

    private static void CloseProject(string path) => _ = WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new { project_path = path }, JsonOptions.Default));

    /// <summary>
    /// In-memory oracle after a discard or rollback: open the same project path cold, compile, and rebuild
    /// the plan. The executed change is gone only if the re-plan reproduces the tried plan's content hash
    /// and the baseline compiled netlist; restored bytes alone do not prove that (seen live).
    /// </summary>
    private static JsonObject ColdReplan(IClient client, string projectPath, string pcbPath, JsonElement[] operations, JsonElement[] expectedDelta, string? updateMethod, string expectedPlanHash, JsonArray beforeNet)
    {
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        _ = workspace.DM_OpenProject(projectPath, true) ?? throw new ApiException(422, "PROJECT_OPEN_FAILED", projectPath);
        var cold = Context(client, JsonSerializer.SerializeToElement(new { project_path = projectPath, pcb_path = pcbPath }, JsonOptions.Default), true);
        var coldNet = NetState(cold.Flattened);
        var replan = BuildPlan(client, cold, operations, expectedDelta, updateMethod);
        var hash = replan["content_hash"]?.GetValue<string>();
        return new JsonObject
        {
            { "plan_hash", hash },
            { "plan_hash_equal", hash == expectedPlanHash },
            { "netlist_equal", JsonNode.DeepEquals(coldNet, beforeNet) },
            { "netlist_delta", Delta(beforeNet, coldNet) },
            { "blockers", replan["blockers"]?.DeepClone() },
            { "authority", "same-path native reopen, full compile and plan rebuild (content hash + compiled netlist)" }
        };
    }

    private static string ProjectLogsPath(string projectPath) => Path.Combine(Path.GetDirectoryName(projectPath)!, "Project Logs for " + Path.GetFileNameWithoutExtension(projectPath));
    private static HashSet<string>? ProjectLogSnapshot(string projectPath) => Directory.Exists(ProjectLogsPath(projectPath)) ? Directory.GetFiles(ProjectLogsPath(projectPath), "*", SearchOption.AllDirectories).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;

    /// <summary>
    /// Altium writes an ECO log (<c>Project Logs for &lt;project&gt;</c>) when it executes the change set. A change
    /// that never persisted (trial discard, any rollback) must not leave that log beside the project: like
    /// other sidecars it is never deleted, but moved into this transaction's backup folder. A folder that
    /// did not exist before moves whole; otherwise only the files created during the transaction move.
    /// </summary>
    private static JsonObject MoveAsideProjectLogs(string projectPath, HashSet<string>? before, BackupEntry[] backups)
    {
        var folder = ProjectLogsPath(projectPath);
        var moved = new JsonArray();
        if (!Directory.Exists(folder))
            return new JsonObject { { "folder", folder }, { "moved", moved } };
        var root = Path.GetDirectoryName(backups.First(entry => entry.BackupPath is not null).BackupPath!)!;
        var target = Path.Combine(root, Path.GetFileName(folder));
        if (before is null)
        {
            Directory.Move(folder, target);
            moved.Add(target);
        }
        else
            foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(file => !before.Contains(file)))
            {
                var destination = Path.Combine(target, Path.GetRelativePath(folder, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(file, destination);
                moved.Add(destination);
            }
        return new JsonObject { { "folder", folder }, { "created_by_transaction", before is null }, { "moved", moved } };
    }

    private static NativeContext Context(IClient client, JsonElement parameters, bool compile)
    {
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var annotationPath = Path.ChangeExtension(projectPath, ".Annotation");
        var annotationExists = compile && File.Exists(annotationPath);
        if (annotationExists)
        {
            AutomationModule.RetainNativeDependencyPaths([projectPath, annotationPath]);
            Directory.CreateDirectory(Path.GetDirectoryName(PhysicalDialogMarker)!);
            File.WriteAllText(PhysicalDialogMarker, "annotation/swap resolve+compile\n");
        }
        IProject project;
        try
        {
            project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            if (compile)
            {
                project.DM_ClearViolations();
                if (!project.DM_Compile())
                    throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project did not compile before annotation/swap inspection.", new
                    {
                        violation_count = project.DM_ViolationCount()
                    });
            }
        }
        finally { if (annotationExists && File.Exists(PhysicalDialogMarker)) File.Delete(PhysicalDialogMarker); }
        var flat = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document.");
        var pcbDoc = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).FirstOrDefault(doc => doc is not null && Path.GetFullPath(doc.DM_FullPath()).Equals(Path.GetFullPath(pcbPath), StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(409, "PCBDOC_NOT_IN_PROJECT", pcbPath);
        var parts = new JsonArray();
        for (var i = 0; i < flat.DM_PartCount(); i++)
            if (flat.Internal_DM_Parts(i) is IPart part)
            {
                var pins = new JsonArray();
                for (var p = 0; p < part.DM_PinCount(); p++)
                    if (part.Internal_DM_Pins(p) is INetItem pin)
                        pins.Add(Pin(pin));
                parts.Add(new JsonObject { { "source_unique_id", PartStableId(part) }, { "native_source_unique_id", part.DM_SourceUniqueId() ?? "" }, { "unique_id", part.DM_UniqueId() ?? "" }, { "designator", part.DM_FullPhysicalDesignator() ?? part.DM_PhysicalDesignator() ?? "" }, { "logical_designator", part.DM_FullLogicalDesignator() ?? part.DM_LogicalDesignator() ?? "" }, { "part_id", part.DM_PartID() }, { "max_part_count", part.DM_MaxPartCount() }, { "designator_locked", part.DM_DesignatorLocked() }, { "part_id_locked", part.DM_PartIdLocked() }, { "source_document", part.DM_OwnerDocumentFullPath() ?? "" }, { "pins", pins } });
            }
        var projectRt = (RT.IProject)project;
        var annotation = projectRt.DM_GetAnnotationOptions();
        var documents = new JsonArray();
        var sheetOrdinal = 0;
        for (var i = 0; i < project.DM_LogicalDocumentCount(); i++)
        {
            var doc = IProjectHelper.DM_LogicalDocuments(project, i);
            if (doc is null || !doc.DM_FullPath().EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
                continue;
            var options = ((RT.IDocument)doc).DM_AnnotationOptions();
            var nativeOrder = options.GetAnnotationOrder();
            documents.Add(new JsonObject { { "path", doc.DM_FullPath() }, { "enabled", options.GetAnnotationEnabled() }, { "scope", options.GetAnnotationScope().ToString() }, { "start", options.GetAnnotationStartValue() }, { "suffix", options.GetAnnotationSuffix() }, { "order", nativeOrder < 0 ? sheetOrdinal : nativeOrder }, { "index_control", options.GetAnnotationIndexControlEnabled() } });
            sheetOrdinal++;
        }
        var sourceParts = new JsonArray();
        foreach (var sourceDocument in ReOverlay.Require(o => o.Annotation, "annotation_swap.sheet_list").AnnotationDocuments(project))
            for (var index = 0; index < sourceDocument.DM_PartCount(); index++)
            {
                var sourcePart = sourceDocument.DM_Parts(index);
                if (sourcePart is null || sourcePart.DM_IsInferredObject())
                    continue;
                sourceParts.Add(new JsonObject { { "source_unique_id", PartStableId(sourcePart) }, { "native_source_unique_id", sourcePart.DM_SourceUniqueId() ?? "" }, { "unique_id", sourcePart.DM_UniqueId() ?? "" }, { "unique_id_name", sourcePart.DM_UniqueIdName() ?? "" }, { "designator", sourcePart.DM_LogicalDesignator() ?? "" }, { "part_id", sourcePart.DM_PartID() }, { "source_document", sourceDocument.DM_FullPath() ?? "" } });
            }
        var orderedParts = new JsonArray(parts.OfType<JsonObject>().OrderBy(value => value["source_unique_id"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(value => value["part_id"]!.GetValue<int>()).ThenBy(value => value["unique_id"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => { var clone = (JsonObject)value.DeepClone(); clone["pins"] = new JsonArray(value["pins"]!.AsArray().OfType<JsonObject>().OrderBy(pin => pin["part_id"]!.GetValue<int>()).ThenBy(pin => pin["number"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(pin => pin["full_unique_id"]!.GetValue<string>(), StringComparer.Ordinal).Select(pin => (JsonNode?)pin.DeepClone()).ToArray()); return (JsonNode?)clone; }).ToArray());
        var orderedDocuments = new JsonArray(documents.OfType<JsonObject>().OrderBy(value => value["path"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase).Select(value => (JsonNode?)value.DeepClone()).ToArray());
        var orderedSourceParts = new JsonArray(sourceParts.OfType<JsonObject>().OrderBy(value => value["source_unique_id"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(value => value["part_id"]!.GetValue<int>()).ThenBy(value => value["unique_id"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value.DeepClone()).ToArray());
        _ = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        var pcbFlags = PcbFlags(pcbPath);
        var pcbSha = "sha256:" + Hash(pcbPath);
        var exactProvider = UpgradeGateState.Fingerprint()["content_hash"]!.GetValue<string>();
        var padRows = CachedPcbPadRows(pcbPath, pcbSha, exactProvider);
        var mirror = new JsonObject { { "schema", "org.etch.annotation-swap-state" }, { "version", "1.1.0" }, { "project_path", projectPath }, { "project_sha256", "sha256:" + Hash(projectPath) }, { "pcb_path", pcbPath }, { "pcb_sha256", pcbSha }, { "exact_provider_fingerprint", exactProvider }, { "compiled", true }, { "project_swap_settings", new JsonObject { { "by_pin", project.DM_GetPinSwapBy_Pin() }, { "by_netlabel", project.DM_GetPinSwapBy_Netlabel() } } }, { "annotation_settings", new JsonObject { { "sort_order", annotation.GetSortOrder().ToString() }, { "sort_location", annotation.GetSortLocation().ToString() }, { "package_completion", annotation.GetPackageCompletion().ToString() }, { "replace_subparts", annotation.GetReplaceSubparts().ToString() }, { "physical_naming_format", annotation.GetPhysicalNamingFormat() }, { "documents", orderedDocuments } } }, { "parts", orderedParts }, { "annotation_source_parts", orderedSourceParts }, { "pcb_component_swap_settings", pcbFlags }, { "pcb_pad_owner_readback", padRows }, { "netlist", NetState(flat) }, { "authority", "compiled EDP pin/net authority plus hash/provider-keyed board-wide native pad identity/net state; typed pad ownership is optional strengthening evidence only; inspect-only and non-UI" } };
        mirror["content_hash"] = ProviderDocuments.QualifiedHash(mirror);
        return new(project, flat, pcbDoc, projectPath, pcbPath, mirror);
    }

    private static JsonObject Pin(INetItem pin) => new() { { "number", pin.DM_PinNumber() ?? "" }, { "name", pin.DM_PinName() ?? "" }, { "full_unique_id", pin.DM_FullUniqueId() ?? "" }, { "part_id", pin.DM_PartID() }, { "net", pin.DM_NetName() ?? "" }, { "pin_swap_id", pin.DM_PinSwapId() ?? "" }, { "part_swap_id", pin.DM_PartSwapId() ?? "" }, { "pair_swap_id", pin.DM_PairSwapId() ?? "" }, { "part_pin_swap_id", pin.DM_PartPinSwapId() ?? "" } };

    private static JsonObject BuildPlan(IClient client, NativeContext context, JsonElement[] operations, JsonElement[] expectedDelta, string? updateMethod)
    {
        var blockers = new JsonArray();
        var normalized = new JsonArray();
        var derivedDelta = new JsonArray();
        var authorizedSwaps = new JsonArray();
        var differentialPairContracts = new JsonArray();
        var swapMetadataChanges = new JsonArray();
        var authorizedPads = new SortedDictionary<string, PcbPadState>(StringComparer.Ordinal);
        var authorizedOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        var parts = context.Mirror["parts"]!.AsArray().OfType<JsonObject>().ToArray();
        var boardPads = BoardPadStates(context.Mirror["pcb_pad_owner_readback"]!.AsArray());
        var boardPadState = new JsonArray(boardPads.Select(value => (JsonNode?)PadNode(value)).ToArray());
        var linkState = LinkState(context);
        foreach (var issue in linkState.Issues)
            blockers.Add(Blocker("COMPONENT_LINK_INCOMPLETE", issue));
        var annotationOperations = operations.Where(op => op.ValueKind == JsonValueKind.Object && JsonFields.String(op, "kind") == "annotate").ToArray();
        var annotationSources = annotationOperations.Select(op => JsonFields.String(op, "source_unique_id") ?? "").Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var annotationDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var occupied = parts.GroupBy(part => part["designator"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Select(part => part["source_unique_id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var consumedEndpoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasSwap = operations.Any(op => op.ValueKind == JsonValueKind.Object && JsonFields.String(op, "kind") == "swap");
        var commandRegistry = hasSwap ? SwapOptimizerActions.PinSwapperRegistry(client) : new JsonArray();
        if (hasSwap && updateMethod != "net-label")
            blockers.Add(Blocker("SCHEMATIC_UPDATE_METHOD_INVALID", updateMethod ?? "missing"));
        if (!hasSwap && updateMethod is not null)
            blockers.Add(Blocker("SCHEMATIC_UPDATE_METHOD_WITHOUT_SWAP", updateMethod));
        var pcbFlags = context.Mirror["pcb_component_swap_settings"]!.AsArray().OfType<JsonObject>().ToArray();
        foreach (var op in operations)
        {
            if (op.ValueKind != JsonValueKind.Object)
            {
                blockers.Add(Blocker("OPERATION_INVALID", "operation must be an object"));
                continue;
            }
            var kind = Required(op, "kind");
            if (kind == "annotate")
            {
                JsonFields.Only(op, "annotation operation", "kind", "mode", "source_unique_id", "physical_unique_id", "part_id", "from", "to");
                var mode = JsonFields.String(op, "mode") ?? "logical";
                var uid = Required(op, "source_unique_id");
                var from = Required(op, "from");
                var to = Required(op, "to");
                JsonObject[] matches;
                if (mode == "logical")
                    matches = parts.Where(p => p["source_unique_id"]!.GetValue<string>().Equals(uid, StringComparison.OrdinalIgnoreCase)).ToArray();
                else if (mode == "physical")
                {
                    var physicalUniqueId = Required(op, "physical_unique_id");
                    var partId = RequiredInt(op, "part_id");
                    matches = parts.Where(p => p["source_unique_id"]!.GetValue<string>().Equals(uid, StringComparison.OrdinalIgnoreCase) && p["unique_id"]!.GetValue<string>().Equals(physicalUniqueId, StringComparison.Ordinal) && p["part_id"]!.GetValue<int>() == partId).ToArray();
                    if (matches.Length != 1)
                        blockers.Add(Blocker("PHYSICAL_ANNOTATION_IDENTITY_AMBIGUOUS", $"{uid}/{physicalUniqueId}/part/{partId}"));
                }
                else
                {
                    matches = [];
                    blockers.Add(Blocker("ANNOTATION_MODE_INVALID", mode));
                }
                var designatorField = mode == "logical" ? "logical_designator" : "designator";
                if (matches.Length == 0)
                    blockers.Add(Blocker("ANNOTATION_TARGET_MISSING", uid));
                else if (matches.Any(p => !p[designatorField]!.GetValue<string>().Equals(from, StringComparison.OrdinalIgnoreCase)))
                    blockers.Add(Blocker("ANNOTATION_FROM_MISMATCH", uid));
                if (!annotationDestinations.Add(to))
                    blockers.Add(Blocker("ANNOTATION_DESIGNATOR_COLLISION", to));
                if (occupied.TryGetValue(to, out var owners) && owners.Any(owner => !owner.Equals(uid, StringComparison.OrdinalIgnoreCase) && !annotationSources.Contains(owner)))
                    blockers.Add(Blocker("ANNOTATION_DESIGNATOR_COLLISION", to));
                foreach (var part in matches)
                    foreach (var pin in part["pins"]!.AsArray().OfType<JsonObject>())
                    {
                        var net = pin["net"]!.GetValue<string>();
                        var prefix = "Net" + from + "_";
                        if (net.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            derivedDelta.Add(new JsonObject { { "member", MemberKey(uid, pin) }, { "from_net", net }, { "to_net", "Net" + to + "_" + pin["number"]!.GetValue<string>() } });
                    }
                var normalizedAnnotation = new JsonObject { { "kind", "annotate" }, { "mode", mode }, { "source_unique_id", uid }, { "from", from }, { "to", to } };
                if (mode == "physical")
                {
                    normalizedAnnotation["physical_unique_id"] = Required(op, "physical_unique_id");
                    normalizedAnnotation["part_id"] = RequiredInt(op, "part_id");
                }
                normalized.Add(normalizedAnnotation);
                continue;
            }
            if (kind == "swap")
            {
                JsonFields.Only(op, "swap operation", "kind", "source_unique_id", "mode", "pin_pairs", "execution_route", "command", "pin_swap_command_registry_hash");
                var uid = Required(op, "source_unique_id");
                var mode = Required(op, "mode");
                if (mode is not ("pin" or "part" or "pair"))
                    blockers.Add(Blocker("SWAP_MODE_INVALID", mode));
                var executionRoute = JsonFields.String(op, "execution_route") ?? "native-normalize";
                var executionCommand = JsonFields.String(op, "command");
                if (executionRoute is not ("native-normalize" or "native-pin-pairs" or "selection-command" or "computed-coordinate" or "full-interactive"))
                    blockers.Add(Blocker("SWAP_EXECUTION_ROUTE_UNSUPPORTED", executionRoute));
                if (executionRoute == "native-pin-pairs" && mode != "pin")
                    blockers.Add(Blocker("PIN_PAIRS_MANAGER_MODE_UNSUPPORTED", mode));
                JsonNode commandSurface = commandRegistry.DeepClone();
                if (executionRoute is "selection-command" or "computed-coordinate" or "full-interactive")
                {
                    if (mode == "pair")
                    {
                        if (executionCommand != "RunManualDifferentialPairSwapper")
                            blockers.Add(Blocker("DIFFERENTIAL_PAIR_SWAPPER_COMMAND_INVALID", executionCommand ?? "missing"));
                        try
                        {
                            commandSurface = SwapOptimizerActions.RequireDifferentialPairLauncherBinding();
                        }
                        catch (ApiException error) { blockers.Add(Blocker(error.Code, error.Message)); }
                    }
                    else
                    {
                        var allowed = new[] { "RunManualPinSwapper", "RunManualPinSwapperForPcad", "RunTASKINGPinSwapper" };
                        if (executionCommand is null || !allowed.Contains(executionCommand, StringComparer.Ordinal))
                            blockers.Add(Blocker("PIN_SWAPPER_COMMAND_NOT_INTERACTIVE", executionCommand ?? "missing"));
                        var registered = commandRegistry.OfType<JsonObject>().SingleOrDefault(value => value["name"]?.GetValue<string>() == executionCommand);
                        if (registered is null)
                            blockers.Add(Blocker("PIN_SWAPPER_COMMAND_NOT_REGISTERED", executionCommand ?? "missing"));
                        else if (registered["parameter_count"]?.GetValue<int>() != 0)
                            blockers.Add(Blocker("PIN_SWAPPER_COMMAND_PARAMETERS_UNSUPPORTED", executionCommand!));
                    }
                }
                else if (executionCommand is not null)
                    blockers.Add(Blocker("PIN_SWAPPER_COMMAND_WITH_NATIVE_ROUTE", executionCommand));
                var componentFlags = pcbFlags.Where(value => value["source_unique_id"]!.GetValue<string>().Equals(uid, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (componentFlags.Length != 1)
                    blockers.Add(Blocker("PCB_SWAP_TARGET_LINK_INVALID", uid));
                else if ((mode is "pin" or "pair") && !componentFlags[0]["enable_pin_swapping"]!.GetValue<bool>())
                    blockers.Add(Blocker("PCB_PIN_SWAP_DISABLED", uid));
                else if (mode == "part" && !componentFlags[0]["enable_part_swapping"]!.GetValue<bool>())
                    blockers.Add(Blocker("PCB_PART_SWAP_DISABLED", uid));
                var target = parts.Where(p => p["source_unique_id"]!.GetValue<string>().Equals(uid, StringComparison.OrdinalIgnoreCase)).ToArray();
                var pins = target.SelectMany(p => p["pins"]!.AsArray().OfType<JsonObject>()).ToArray();
                var pairs = Array(op, "pin_pairs");
                if (pairs.Length == 0)
                    blockers.Add(Blocker("SWAP_PIN_PAIRS_EMPTY", uid));
                foreach (var pair in pairs)
                {
                    JsonFields.Only(pair, "swap pin pair", "left", "right");
                    var left = PinByEndpoint(pins, Endpoint(pair, "left"));
                    var right = PinByEndpoint(pins, Endpoint(pair, "right"));
                    if (left is null || right is null)
                    {
                        blockers.Add(Blocker("SWAP_PIN_MISSING", pair.GetRawText()));
                        continue;
                    }
                    var leftKey = MemberKey(uid, left);
                    var rightKey = MemberKey(uid, right);
                    if (leftKey.Equals(rightKey, StringComparison.OrdinalIgnoreCase) || !consumedEndpoints.Add(leftKey) || !consumedEndpoints.Add(rightKey))
                        blockers.Add(Blocker("SWAP_ENDPOINT_REUSED", pair.GetRawText()));
                    if (mode == "pin")
                    {
                        var a = left["pin_swap_id"]!.GetValue<string>();
                        var b = right["pin_swap_id"]!.GetValue<string>();
                        if (left["part_id"]!.GetValue<int>() != right["part_id"]!.GetValue<int>() || a.Length == 0 || !a.Equals(b, StringComparison.Ordinal))
                            blockers.Add(Blocker("PIN_SWAP_INELIGIBLE", pair.GetRawText()));
                    }
                    else if (mode == "part")
                    {
                        var partA = left["part_swap_id"]!.GetValue<string>();
                        var partB = right["part_swap_id"]!.GetValue<string>();
                        var pinA = left["part_pin_swap_id"]!.GetValue<string>();
                        var pinB = right["part_pin_swap_id"]!.GetValue<string>();
                        if (left["part_id"]!.GetValue<int>() == right["part_id"]!.GetValue<int>() || partA.Length == 0 || !partA.Equals(partB, StringComparison.Ordinal) || pinA.Length == 0 || !pinA.Equals(pinB, StringComparison.Ordinal))
                            blockers.Add(Blocker("PART_SWAP_INELIGIBLE", pair.GetRawText()));
                    }
                    else
                    {
                        var a = left["pair_swap_id"]!.GetValue<string>();
                        var b = right["pair_swap_id"]!.GetValue<string>();
                        if (left["part_id"]!.GetValue<int>() != right["part_id"]!.GetValue<int>() || a.Length == 0 || !a.Equals(b, StringComparison.Ordinal))
                            blockers.Add(Blocker("DIFFERENTIAL_PAIR_SWAP_INELIGIBLE", pair.GetRawText()));
                    }
                    var leftNet = left["net"]!.GetValue<string>();
                    var rightNet = right["net"]!.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(leftNet) || string.IsNullOrWhiteSpace(rightNet))
                        blockers.Add(Blocker("SWAP_PIN_NET_MISSING", pair.GetRawText()));
                    else if (leftNet == rightNet)
                        blockers.Add(Blocker("SWAP_NETS_IDENTICAL", pair.GetRawText()));
                    else
                    {
                        if (!CompiledNetHasExplicitLabel(context.Flattened, leftNet) || !CompiledNetHasExplicitLabel(context.Flattened, rightNet))
                            blockers.Add(Blocker("SWAP_PIN_NET_LABEL_MISSING", $"{pair.GetRawText()}: both endpoint nets require explicit schematic net labels"));
                        derivedDelta.Add(new JsonObject { { "member", leftKey }, { "from_net", leftNet }, { "to_net", rightNet } });
                        derivedDelta.Add(new JsonObject { { "member", rightKey }, { "from_net", rightNet }, { "to_net", leftNet } });
                        var pairKey = $"{uid}/{leftKey}<->{rightKey}";
                        var candidates = boardPads.Where(value => value.Net.Equals(leftNet, StringComparison.OrdinalIgnoreCase) || value.Net.Equals(rightNet, StringComparison.OrdinalIgnoreCase)).OrderBy(value => value.UniqueId, StringComparer.Ordinal).ToArray();
                        if (!candidates.Any(value => value.Net.Equals(leftNet, StringComparison.OrdinalIgnoreCase)))
                            blockers.Add(Blocker("PCB_SWAP_AUTHORIZED_SET_INCOMPLETE", $"{pairKey}: no pad on {leftNet}"));
                        if (!candidates.Any(value => value.Net.Equals(rightNet, StringComparison.OrdinalIgnoreCase)))
                            blockers.Add(Blocker("PCB_SWAP_AUTHORIZED_SET_INCOMPLETE", $"{pairKey}: no pad on {rightNet}"));
                        foreach (var pad in candidates)
                        {
                            if (string.IsNullOrWhiteSpace(pad.UniqueId))
                            {
                                blockers.Add(Blocker("PCB_SWAP_PAD_IDENTITY_MISSING", $"{pairKey}/{pad.Name}"));
                                continue;
                            }
                            var owner = context.Mirror["pcb_pad_owner_readback"]!.AsArray().OfType<JsonObject>().SingleOrDefault(value => value["kind"]?.GetValue<string>() == "pad" && string.Equals(value["pad_unique_id"]?.GetValue<string>(), pad.UniqueId, StringComparison.OrdinalIgnoreCase));
                            if (owner is null || string.IsNullOrWhiteSpace(owner["owner_unique_id"]?.GetValue<string>()) || string.IsNullOrWhiteSpace(owner["owner_source_unique_id"]?.GetValue<string>()))
                                blockers.Add(Blocker("PCB_SWAP_PAD_OWNERSHIP_MISSING", $"{pairKey}/{pad.UniqueId}/{pad.Net}"));
                            else if (StableUid(owner["owner_source_unique_id"]?.GetValue<string>()).Equals(uid, StringComparison.OrdinalIgnoreCase))
                            {
                                // A locked (non-moveable) pad of the swapped component must
                                // block the plan; the swap rewrites exactly these pads' nets.
                                if (owner["locked"]?.GetValue<bool>() != false)
                                    blockers.Add(Blocker("PCB_SWAP_PAD_LOCKED", $"{pairKey}/{pad.UniqueId}/{pad.Name}"));
                                var mappedPin = pins.SingleOrDefault(value => value["number"]!.GetValue<string>().Equals(pad.Name, StringComparison.OrdinalIgnoreCase));
                                if (mappedPin is null)
                                    blockers.Add(Blocker("PCB_SWAP_PIN_PAD_MAP_AMBIGUOUS", $"{uid}/{pad.Name}"));
                                else
                                {
                                    if (mode == "pin" && !string.Equals(owner["swap_id_pad"]?.GetValue<string>(), mappedPin["pin_swap_id"]!.GetValue<string>(), StringComparison.Ordinal))
                                        swapMetadataChanges.Add(new JsonObject { { "pad_unique_id", pad.UniqueId }, { "pad_name", pad.Name }, { "field", "swap_id_pad" }, { "from", owner["swap_id_pad"]?.GetValue<string>() ?? "" }, { "to", mappedPin["pin_swap_id"]!.GetValue<string>() }, { "authority", "compiled schematic pin swap group projected to its exact component-owned PCB pad" } });
                                    if (mode == "part" && !string.Equals(owner["swap_id_part"]?.GetValue<string>(), mappedPin["part_swap_id"]!.GetValue<string>(), StringComparison.Ordinal))
                                        swapMetadataChanges.Add(new JsonObject { { "pad_unique_id", pad.UniqueId }, { "pad_name", pad.Name }, { "field", "swap_id_part" }, { "from", owner["swap_id_part"]?.GetValue<string>() ?? "" }, { "to", mappedPin["part_swap_id"]!.GetValue<string>() }, { "authority", "compiled schematic part swap group projected to its exact component-owned PCB pad" } });
                                    var pcbOwnerPartId = PcbOwnerPartId(mappedPin["part_id"]!.GetValue<int>());
                                    if (owner["owner_part_id"]?.GetValue<int>() != pcbOwnerPartId)
                                        swapMetadataChanges.Add(new JsonObject { { "pad_unique_id", pad.UniqueId }, { "pad_name", pad.Name }, { "field", "owner_part_id" }, { "from", owner["owner_part_id"]?.GetValue<int>() ?? 0 }, { "to", pcbOwnerPartId }, { "authority", "Altium PCB pad owner-part identity is zero-based; compiled schematic part identity is one-based" } });
                                }
                            }
                            if (pad.RoutedOrPlaneConnected)
                                blockers.Add(Blocker("PCB_SWAP_PAD_ROUTED", $"{pairKey}/{pad.UniqueId}/{pad.Net}"));
                            if (authorizedOwners.TryGetValue(pad.UniqueId, out var prior) && !prior.Equals(pairKey, StringComparison.Ordinal))
                                blockers.Add(Blocker("PCB_SWAP_AUTHORIZATION_OVERLAP", $"{pad.UniqueId}: {prior} and {pairKey}"));
                            else
                            {
                                authorizedOwners[pad.UniqueId] = pairKey;
                                authorizedPads[pad.UniqueId] = pad;
                            }
                        }
                        authorizedSwaps.Add(new JsonObject { { "pair_key", pairKey }, { "source_unique_id", uid }, { "mode", mode }, { "left_member", leftKey }, { "right_member", rightKey }, { "left_net", leftNet }, { "right_net", rightNet }, { "authorized_pads", new JsonArray(candidates.Select(value => (JsonNode?)PadNode(value)).ToArray()) } });
                    }
                }
                if (mode == "pair")
                    ValidateDifferentialPairSwap(context, pins, pairs, uid, blockers, differentialPairContracts);
                var normalizedSwap = JsonNode.Parse(op.GetRawText())!.AsObject();
                normalizedSwap["execution_route"] = executionRoute;
                if (executionCommand is null)
                    normalizedSwap.Remove("command");
                normalizedSwap["pin_swap_command_registry_hash"] = ProviderDocuments.QualifiedHash(new JsonObject { { "surface", commandSurface.DeepClone() } });
                normalized.Add(normalizedSwap);
                continue;
            }
            blockers.Add(Blocker("OPERATION_NOT_PROMOTED", kind));
        }
        var executionRoutes = normalized.OfType<JsonObject>().Where(value => value["kind"]?.GetValue<string>() == "swap").Select(value => value["execution_route"]?.GetValue<string>() ?? "native-normalize").Distinct(StringComparer.Ordinal).ToArray();
        if (executionRoutes.Length > 1)
            blockers.Add(Blocker("SWAP_EXECUTION_ROUTE_MIXED", string.Join(",", executionRoutes)));
        var expectedCanonical = CanonicalDelta(expectedDelta);
        var derivedCanonical = CanonicalDelta(derivedDelta.OfType<JsonObject>().Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)));
        if (!JsonNode.DeepEquals(expectedCanonical, derivedCanonical))
            blockers.Add(Blocker("EXPECTED_NETLIST_DELTA_NOT_DERIVED", $"expected={expectedCanonical.ToJsonString()} derived={derivedCanonical.ToJsonString()}"));
        var nativeNormalization = NativeNormalizationPreflight(context, operations, blockers);
        var exactProvider = context.Mirror["exact_provider_fingerprint"]!.GetValue<string>();
        var pcbSha = "sha256:" + Hash(context.PcbPath);
        var cacheKey = ProviderDocuments.QualifiedHash(new JsonObject { { "pcb_sha256", pcbSha }, { "provider_fingerprint", exactProvider } });
        var plan = new JsonObject { { "schema", Schema }, { "version", Version }, { "project_resource", new JsonObject { { "path", context.ProjectPath }, { "sha256", "sha256:" + Hash(context.ProjectPath) } } }, { "pcb_resource", new JsonObject { { "path", context.PcbPath }, { "sha256", pcbSha } } }, { "state_hash", context.Mirror["content_hash"]!.DeepClone() }, { "schematic_update_method", updateMethod }, { "operations", normalized }, { "expected_netlist_delta", expectedCanonical }, { "derived_netlist_delta", derivedCanonical }, { "pcb_swap_metadata_changes", swapMetadataChanges }, { "differential_pair_contracts", differentialPairContracts }, { "board_pad_state", boardPadState }, { "board_pad_state_hash", ProviderDocuments.QualifiedHash(new JsonObject { { "pads", boardPadState.DeepClone() } }) }, { "pad_state_cache_key", cacheKey }, { "authorized_swaps", authorizedSwaps }, { "native_normalization_preflight", nativeNormalization }, { "authorized_pad_net_set", new JsonArray(authorizedPads.Values.Select(value => (JsonNode?)PadNode(value)).ToArray()) }, { "verification_level", "board-wide-pad-net-guard; explicit-net-label-gate; typed-component-pad-ownership; native-pad-swap-id-readback; compiled-differential-pair-membership-and-polarity" }, { "exact_provider_fingerprint", exactProvider }, { "blockers", blockers }, { "required_tier", "elevated" }, { "policy_hash", PolicyHash() }, { "provider_fingerprint", ProviderFingerprint() }, { "native_authority", Authority }, { "contract", new JsonArray("mirror native eligibility and annotation state before planning", "caller declares every annotation and exact multipart pin endpoint; etch never chooses", "both endpoint nets carry explicit schematic net labels and propagate to component-owned PCB pads", "pair mode requires exactly two native compiled differential pairs, one shared Pair Group across four pins, and positive-to-positive plus negative-to-negative mapping", "project declared schematic swap groups onto exact component-owned PCB pads through native PCB setters and prove save/reopen readback before invoking PinSwapper", "expected compiled logical netlist delta must derive exactly; declared swaps exchange the two pin nets", "capture every board pad on either declared net as the immutable authorized set", "cache pad resolution only by PcbDoc hash plus exact provider fingerprint and never re-resolve during apply", "preflight native schematic-to-PCB comparison must be empty", "logical annotation uses native annotation ECO; physical annotation uses Altium PhysicalAnnotator with one governed exact-dialog acknowledgement", "Altium NormalizePinSwaps validates and translates raw membership changes", "exactly two authorized pad identities exchange nets per declared pair and no other board pad changes net", "exact compiled netlist delta or NETLIST_MISMATCH rollback", "PCB-schematic link verification", "empty native sync check", "native PCB DRC clean", "forced failure restores the complete project pair byte-exactly and leaves approval unconsumed") } };
        plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);
        return plan;
    }

    private static void ValidateDifferentialPairSwap(NativeContext context, JsonObject[] pins, JsonElement[] mappings, string uid, JsonArray blockers, JsonArray contracts)
    {
        if (mappings.Length != 2)
        {
            blockers.Add(Blocker("DIFFERENTIAL_PAIR_SWAP_REQUIRES_TWO_PIN_MAPPINGS", $"{uid}: {mappings.Length}"));
            return;
        }
        var rows = new List<(JsonObject Left, JsonObject Right)>();
        foreach (var mapping in mappings)
        {
            var left = PinByEndpoint(pins, Endpoint(mapping, "left"));
            var right = PinByEndpoint(pins, Endpoint(mapping, "right"));
            if (left is null || right is null)
                return;
            rows.Add((left, right));
        }
        var groups = rows.SelectMany(value => new[] { value.Left["pair_swap_id"]?.GetValue<string>() ?? "", value.Right["pair_swap_id"]?.GetValue<string>() ?? "" }).ToArray();
        if (groups.Any(string.IsNullOrWhiteSpace) || groups.Distinct(StringComparer.Ordinal).Count() != 1)
        {
            blockers.Add(Blocker("DIFFERENTIAL_PAIR_GROUP_MISMATCH", $"{uid}: {string.Join(",", groups)}"));
            return;
        }
        var leftNets = rows.Select(value => value.Left["net"]!.GetValue<string>()).ToArray();
        var rightNets = rows.Select(value => value.Right["net"]!.GetValue<string>()).ToArray();
        var compiled = CompiledDifferentialPairs(context.Flattened);
        var leftPair = compiled.Where(value => PairNets(value).SetEquals(leftNets)).ToArray();
        var rightPair = compiled.Where(value => PairNets(value).SetEquals(rightNets)).ToArray();
        if (leftPair.Length != 1)
        {
            blockers.Add(Blocker("SOURCE_DIFFERENTIAL_PAIR_NOT_UNIQUE", $"{uid}: {string.Join(",", leftNets)} matched {leftPair.Length}"));
            return;
        }
        if (rightPair.Length != 1)
        {
            blockers.Add(Blocker("TARGET_DIFFERENTIAL_PAIR_NOT_UNIQUE", $"{uid}: {string.Join(",", rightNets)} matched {rightPair.Length}"));
            return;
        }
        if (JsonNode.DeepEquals(leftPair[0], rightPair[0]))
        {
            blockers.Add(Blocker("DIFFERENTIAL_PAIR_SWAP_SAME_PAIR", uid));
            return;
        }
        for (var index = 0; index < rows.Count; index++)
        {
            var leftPolarity = PairPolarity(leftPair[0], leftNets[index]);
            var rightPolarity = PairPolarity(rightPair[0], rightNets[index]);
            if (leftPolarity != rightPolarity)
                blockers.Add(Blocker("DIFFERENTIAL_PAIR_POLARITY_MISMATCH", $"{leftNets[index]}({leftPolarity}) -> {rightNets[index]}({rightPolarity})"));
        }
        contracts.Add(new JsonObject { { "source_unique_id", uid }, { "pair_group", groups[0] }, { "source_pair", leftPair[0].DeepClone() }, { "target_pair", rightPair[0].DeepClone() }, { "mapping", new JsonArray(rows.Select((value, index) => (JsonNode?)new JsonObject { { "source_net", leftNets[index] }, { "target_net", rightNets[index] }, { "polarity", PairPolarity(leftPair[0], leftNets[index]) } }).ToArray()) }, { "authority", "compiled EDP.IDifferentialPair positive/negative native net identities" } });
    }

    private static JsonObject[] CompiledDifferentialPairs(IDocument document)
    {
        var rows = new List<JsonObject>();
        for (var index = 0; index < document.DM_DifferentialPairCount(); index++)
            if (document.Internal_DM_DifferentialPairs(index) is IDifferentialPair pair)
            {
                var positive = (pair.Internal_DM_PositiveNet() as INet)?.DM_NetName() ?? "";
                var negative = (pair.Internal_DM_NegativeNet() as INet)?.DM_NetName() ?? "";
                if (positive.Length > 0 && negative.Length > 0)
                    rows.Add(new JsonObject { { "positive_net", positive }, { "negative_net", negative } });
            }
        return rows.OrderBy(value => value["positive_net"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(value => value["negative_net"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
    }

    private static HashSet<string> PairNets(JsonObject pair) => new(new[] { pair["positive_net"]!.GetValue<string>(), pair["negative_net"]!.GetValue<string>() }, StringComparer.OrdinalIgnoreCase);
    private static string PairPolarity(JsonObject pair, string net) => net.Equals(pair["positive_net"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase) ? "positive" : net.Equals(pair["negative_net"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase) ? "negative" : "missing";

    private static void ApplyAnnotations(NativeContext context, RT.IChangeManager manager, JsonElement[] operations)
    {
        var annotations = operations.Where(op => Required(op, "kind") == "annotate").ToArray();
        if (annotations.Length == 0)
            return;
        var logical = annotations.Where(op => (JsonFields.String(op, "mode") ?? "logical") == "logical").ToArray();
        var physical = annotations.Where(IsPhysicalAnnotation).ToArray();
        var helper = DMObjectHelper.DmObjectHelper;
        var documents = ReOverlay.Require(o => o.Annotation, "annotation_swap.sheet_list").AnnotationDocuments(context.Project);
        foreach (var op in logical)
        {
            var uid = Required(op, "source_unique_id");
            var from = Required(op, "from");
            var to = Required(op, "to");
            var matched = 0;
            foreach (var document in documents)
                for (var p = 0; p < document.DM_PartCount(); p++)
                {
                    var part = document.DM_Parts(p);
                    if (part is null || part.DM_IsInferredObject() || !PartStableId(part).Equals(uid, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!part.DM_LogicalDesignator().Equals(from, StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(409, "ANNOTATION_FROM_MISMATCH", uid, new
                        {
                            expected = from,
                            actual = part.DM_LogicalDesignator()
                        });
                    helper.Part_SetOldDesignator(part, part.DM_LogicalDesignator());
                    part.DM_SetOldPartId(part.DM_PartID());
                    helper.Part_SetNewDesignator(part, to);
                    part.DM_SetNewPartId(part.DM_PartID());
                    manager.CreateECO_ChangeObject(document, AltiumEnum.Value<RT.TModificationKind>("eModification_AnnotateComponent"), part, part);
                    matched++;
                }
            if (matched == 0)
                throw new ApiException(422, "NATIVE_ANNOTATION_TARGET_MISSING", uid);
        }
        if (physical.Length > 0)
            ReOverlay.Require(o => o.Annotation, "annotation_swap.physical").ApplyPhysicalAnnotations(context, manager, physical);
    }

    private static JsonArray ApplySwaps(NativeContext context, RT.IChangeManager manager, JsonElement[] operations)
    {
        var swaps = operations.Where(op => Required(op, "kind") == "swap").ToArray();
        if (swaps.Length == 0)
            return new JsonArray();
        var parts = Enumerable.Range(0, context.Flattened.DM_PartCount()).Select(i => context.Flattened.Internal_DM_Parts(i)).OfType<IPart>().ToArray();
        foreach (var op in swaps)
        {
            var uid = Required(op, "source_unique_id");
            var allPins = parts.Where(part => string.Equals(PartStableId(part), uid, StringComparison.OrdinalIgnoreCase)).SelectMany(part => Enumerable.Range(0, part.DM_PinCount()).Select(i => part.Internal_DM_Pins(i)).OfType<INetItem>()).ToArray();
            foreach (var pair in Array(op, "pin_pairs"))
            {
                var leftEndpoint = Endpoint(pair, "left");
                var rightEndpoint = Endpoint(pair, "right");
                var left = NativePin(allPins, leftEndpoint);
                var right = NativePin(allPins, rightEndpoint);
                var leftNet = left.Internal_DM_OwnerNetLogical() as INet ?? throw new ApiException(422, "SWAP_PIN_NET_MISSING", left.DM_FullUniqueId());
                var rightNet = right.Internal_DM_OwnerNetLogical() as INet ?? throw new ApiException(422, "SWAP_PIN_NET_MISSING", right.DM_FullUniqueId());
                var target = (RT.IDocument)((RT.IDMObject)left).DM_OwnerDocument();
                manager.CreateECO_RemoveMember(target, (RT.IDMObject)left, (RT.IDMObject)leftNet);
                manager.CreateECO_AddMember(target, (RT.IDMObject)left, (RT.IDMObject)rightNet, (RT.IDMObject)rightNet);
                manager.CreateECO_RemoveMember(target, (RT.IDMObject)right, (RT.IDMObject)rightNet);
                manager.CreateECO_AddMember(target, (RT.IDMObject)right, (RT.IDMObject)leftNet, (RT.IDMObject)leftNet);
            }
        }
        manager.NormalizePinSwaps((RT.IProject)context.Project, (RT.IProject)context.Project);
        var kinds = new JsonArray();
        for (var i = 0; i < manager.GetModificationCount(); i++)
        {
            var kind = manager.GetModification(i).GetModificationKind();
            // Same-group pin pairs normalize to eModification_SwapPin (native 52).
            if (AltiumEnum.NameOf(kind) is not ("eModification_SwapPin" or "eModification_ChangePinName" or "eModification_ChangeSubPartID"))
                throw new ApiException(422, "NATIVE_SWAP_NORMALIZATION_FAILED", "Altium did not normalize every declared swap into native pin/part swap operations.", new
                {
                    index = i,
                    kind = kind.ToString(),
                    kind_value = (int)kind
                });
            kinds.Add(new JsonObject { { "index", i }, { "kind", kind.ToString() }, { "kind_value", (int)kind } });
        }
        return kinds;
    }

    /// <summary>Plan-time native normalization of the declared native-normalize swaps without
    /// executing the change set (the compiled map stays unchanged). Apply builds the
    /// same records and executes them; a kind the type guard rejects becomes a plan blocker.</summary>
    private static JsonNode? NativeNormalizationPreflight(NativeContext context, JsonElement[] operations, JsonArray blockers)
    {
        if (blockers.Count != 0 || !operations.Any(op => op.ValueKind == JsonValueKind.Object && JsonFields.String(op, "kind") == "swap" && (JsonFields.String(op, "execution_route") ?? "native-normalize") == "native-normalize"))
            return null;
        try
        {
            var manager = ChangeServiceFactory.ChangeService.CreateChangeManager((RT.IProject)context.Project, (RT.IProject)context.Project, null!, true);
            manager.SetSilentMode(true);
            manager.SetIsApply(true);
            return new JsonObject { { "executed", false }, { "modifications", ApplySwaps(context, manager, operations) } };
        }
        catch (ApiException error)
        {
            blockers.Add(Blocker(error.Code, error.Details is null ? error.Message : JsonSerializer.Serialize(error.Details, JsonOptions.Default)));
            return new JsonObject { { "executed", false }, { "error", error.Code } };
        }
    }

    private static SwapExecution SwapExecutionRoute(JsonElement[] operations)
    {
        var swaps = operations.Where(value => Required(value, "kind") == "swap").ToArray();
        if (swaps.Length == 0)
            return new("native-normalize", null);
        var routes = swaps.Select(value => JsonFields.String(value, "execution_route") ?? "native-normalize").Distinct(StringComparer.Ordinal).ToArray();
        if (routes.Length != 1)
            throw new ApiException(422, "SWAP_EXECUTION_ROUTE_MIXED", string.Join(",", routes));
        var commands = swaps.Select(value => JsonFields.String(value, "command")).Where(value => value is not null).Distinct(StringComparer.Ordinal).ToArray();
        if ((routes[0] is "selection-command" or "computed-coordinate" or "full-interactive") && commands.Length != 1)
            throw new ApiException(422, "PIN_SWAPPER_COMMAND_AMBIGUOUS", "Interactive execution requires exactly one registered command.", new
            {
                commands
            });
        return new(routes[0], commands.SingleOrDefault());
    }

    private static JsonObject ExecuteNativePinPairs(IClient client, NativeContext context, JsonElement[] operations, JsonObject plan)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
        var nativeManager = PCB.IPCB_BoardHelper.GetState_PinPairsManager(board) ?? throw new ApiException(501, "NATIVE_PIN_PAIRS_MANAGER_UNAVAILABLE", "Altium did not expose the board's native pin-pairs manager.");
        RTP.IPCB_PinPairsManager manager;
        try
        {
            manager = (RTP.IPCB_PinPairsManager)(object)nativeManager;
        }
        catch (Exception error) { throw new ApiException(501, "NATIVE_PIN_PAIRS_MANAGER_CAST_UNAVAILABLE", error.Message); }
        var evidence = new JsonArray();
        var padCount = 0;
        server.PreProcess();
        try
        {
            foreach (var operation in operations.Where(value => Required(value, "kind") == "swap"))
            {
                var uid = Required(operation, "source_unique_id");
                var components = PcbComponents(board, context.PcbPath).Where(value => StableUid(value.GetState_SourceUniqueId()).Equals(uid, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (components.Length != 1)
                    throw new ApiException(422, "PCB_SWAP_TARGET_LINK_INVALID", uid, new
                    {
                        component_count = components.Length
                    });
                var component = components[0];
                foreach (var pair in Array(operation, "pin_pairs"))
                {
                    var leftEndpoint = Endpoint(pair, "left");
                    var rightEndpoint = Endpoint(pair, "right");
                    var left = component.Internal_Getstate_PadByName(leftEndpoint.Pin) as PCB.IPCB_Pad ?? throw new ApiException(422, "PCB_SWAP_PAD_MISSING", $"{uid}/{leftEndpoint.Pin}");
                    var right = component.Internal_Getstate_PadByName(rightEndpoint.Pin) as PCB.IPCB_Pad ?? throw new ApiException(422, "PCB_SWAP_PAD_MISSING", $"{uid}/{rightEndpoint.Pin}");
                    var leftNet = left.GetState_Net() ?? throw new ApiException(422, "PCB_SWAP_PAD_NET_MISSING", left.GetState_UniqueId() ?? leftEndpoint.Pin);
                    var rightNet = right.GetState_Net() ?? throw new ApiException(422, "PCB_SWAP_PAD_NET_MISSING", right.GetState_UniqueId() ?? rightEndpoint.Pin);
                    var leftBefore = leftNet.GetState_Name() ?? "";
                    var rightBefore = rightNet.GetState_Name() ?? "";
                    if (leftBefore.Length == 0 || rightBefore.Length == 0 || leftBefore.Equals(rightBefore, StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(422, "PCB_SWAP_PAD_NET_INVALID", $"{leftBefore}<->{rightBefore}");
                    var nativePair = RequireExactNativePinPair(nativeManager, left, right, uid, plan);
                    var pairBefore = NativePinPairEvidence(nativePair);
                    rt_basic.IInterfaceList? changes;
                    try
                    {
                        changes = manager.SwapPins((RTP.IPCB_Primitive)(object)left, (RTP.IPCB_Primitive)(object)right, (RTP.IPCB_Net)(object)leftNet, (RTP.IPCB_Net)(object)rightNet);
                    }
                    catch (Exception error) { throw new ApiException(422, "NATIVE_PIN_PAIRS_SWAP_REJECTED", error.ToString(), new { source_unique_id = uid, left_pad = leftEndpoint.Pin, right_pad = rightEndpoint.Pin, left_net = leftBefore, right_net = rightBefore }); }
                    var leftAfter = left.GetState_Net()?.GetState_Name() ?? "";
                    var rightAfter = right.GetState_Net()?.GetState_Name() ?? "";
                    if (!leftAfter.Equals(rightBefore, StringComparison.OrdinalIgnoreCase) || !rightAfter.Equals(leftBefore, StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(422, "NATIVE_PIN_PAIRS_SWAP_NO_MUTATION", "Altium's native pin-pairs manager returned without the exact requested pad-net exchange.", new
                        {
                            source_unique_id = uid,
                            left_pad = leftEndpoint.Pin,
                            right_pad = rightEndpoint.Pin,
                            left_before = leftBefore,
                            right_before = rightBefore,
                            left_after = leftAfter,
                            right_after = rightAfter,
                            change_list = ReOverlay.Current?.Annotation?.DescribeNativeChangeList(changes)
                        });
                    evidence.Add(new JsonObject { { "source_unique_id", uid }, { "left_pad_unique_id", left.GetState_UniqueId() ?? "" }, { "left_pad_name", left.GetState_Name() ?? "" }, { "right_pad_unique_id", right.GetState_UniqueId() ?? "" }, { "right_pad_name", right.GetState_Name() ?? "" }, { "left_net_before", leftBefore }, { "right_net_before", rightBefore }, { "left_net_after", leftAfter }, { "right_net_after", rightAfter }, { "native_pin_pair", pairBefore }, { "native_change_list_null", changes is null } });
                    padCount += 2;
                }
            }
        }
        finally { server.PostProcess(); }
        var document = IClientHelper.GetDocumentByPath(client, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.PcbPath);
        document.SetModified(true);
        return new JsonObject { { "route", "native-pin-pairs" }, { "native_api", "IPCB_Board.GetState_PinPairsManager + RT_PCB.IPCB_PinPairsManager.SwapPins" }, { "native_command_returned", true }, { "selected_pad_count", padCount }, { "focus_required", false }, { "visibility_required", false }, { "pairs", evidence }, { "authority", "Altium native board pin-pairs manager over exact component-owned pads and their live PCB net objects" } };
    }

    private static PinSwapCommandScope BeginPinSwapCommandScope(IClient client, string pcbPath)
    {
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        ForegroundLease.ShowDocument(client, document);
        var before = PcbPinSwapCommandState(client);
        if (!before.Enabled)
            throw new ApiException(422, "PCB_PIN_SWAP_OPTION_UNAVAILABLE", "Altium's documented PCB:PinSwap option is not enabled in the candidate PCB editor context.", before);
        var toggled = false;
        PcbPinSwapState after;
        try
        {
            if (!before.Checked)
            {
                var parameters = "";
                NativeProcessPolicy.Dispatch(client, "PCB:PinSwap", ref parameters, IClientHelper.GetCurrentView(client));
                toggled = true;
            }
            after = PcbPinSwapCommandState(client);
            if (!after.Enabled || !after.Checked)
                throw new ApiException(422, "PCB_PIN_SWAP_OPTION_ENABLE_FAILED", "The native PCB:PinSwap command did not enter the checked state.", new
                {
                    before,
                    after,
                    toggled
                });
        }
        catch (Exception enableError)
        {
            var current = PcbPinSwapCommandState(client);
            Exception? restoreError = null;
            try
            {
                if (current.Checked != before.Checked)
                {
                    var restoreParameters = "";
                    NativeProcessPolicy.Dispatch(client, "PCB:PinSwap", ref restoreParameters, IClientHelper.GetCurrentView(client));
                }
            }
            catch (Exception error) { restoreError = error; }
            var restored = PcbPinSwapCommandState(client);
            if (restored.Checked != before.Checked || restoreError is not null)
                throw new ApiException(500, "PCB_PIN_SWAP_OPTION_ENABLE_ROLLBACK_FAILED", "The native PCB:PinSwap option failed to enable and its original state could not be restored.", new
                {
                    before,
                    current,
                    restored,
                    enable_error = enableError.ToString(),
                    restore_error = restoreError?.ToString()
                });
            throw;
        }
        var evidence = new JsonObject { { "native_command", "PCB:PinSwap" }, { "documented_precondition", "Interactive Routing Pin Swapping enabled in addition to the PCB component EnablePinSwapping flag" }, { "documentation", "https://www.altium.com/documentation/altium-designer/sch-pcb/swapping-pins-pairs-parts" }, { "before", JsonSerializer.SerializeToNode(before, JsonOptions.Default) }, { "after_enable", JsonSerializer.SerializeToNode(after, JsonOptions.Default) }, { "toggled", toggled }, { "restored", false }, { "focus_required", false }, { "synthesized_input", false }, { "authority", "IProcessLauncher.GetCommandState + native SendMessage(PCB:PinSwap), scoped to the exact open candidate PCB view" } };
        return new(before.Checked, toggled, evidence);
    }

    private static void EndPinSwapCommandScope(IClient client, string pcbPath, PinSwapCommandScope scope)
    {
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        ForegroundLease.ShowDocument(client, document);
        var current = PcbPinSwapCommandState(client);
        if (current.Checked != scope.InitiallyChecked)
        {
            var parameters = "";
            NativeProcessPolicy.Dispatch(client, "PCB:PinSwap", ref parameters, IClientHelper.GetCurrentView(client));
        }
        var restored = PcbPinSwapCommandState(client);
        scope.Evidence["before_restore"] = JsonSerializer.SerializeToNode(current, JsonOptions.Default);
        scope.Evidence["after_restore"] = JsonSerializer.SerializeToNode(restored, JsonOptions.Default);
        scope.Evidence["restored"] = restored.Checked == scope.InitiallyChecked;
        if (!restored.Enabled || restored.Checked != scope.InitiallyChecked)
            throw new ApiException(422, "PCB_PIN_SWAP_OPTION_RESTORE_FAILED", "The transaction-scoped native PCB:PinSwap option did not restore exactly.", scope.Evidence.DeepClone());
    }

    private static PcbPinSwapState PcbPinSwapCommandState(IClient client)
    {
        var launcher = (IProcessLauncher)client;
        var parameters = "";
        var enabled = false;
        var checkedState = false;
        var visible = false;
        var caption = "";
        var image = "";
        IProcessLauncherHelper.GetCommandState(launcher, "PCB:PinSwap", ref parameters, IClientHelper.GetCurrentView(client), ref enabled, ref checkedState, ref visible, ref caption, ref image);
        return new(enabled, checkedState, visible, caption, image);
    }

    private static JsonObject ExecuteSelectedCommand(IClient client, NativeContext context, JsonObject plan, string command)
    {
        var pairMode = IsPairPlan(plan);
        var registered = pairMode ? SwapOptimizerActions.RequireDifferentialPairLauncherBinding() : SwapOptimizerActions.PinSwapperRegistry(client).OfType<JsonObject>().SingleOrDefault(value => value["name"]?.GetValue<string>() == command) ?? throw new ApiException(409, "PIN_SWAPPER_COMMAND_NOT_REGISTERED", command);
        if (registered["parameter_count"]?.GetValue<int>() != 0)
            throw new ApiException(409, "PIN_SWAPPER_COMMAND_PARAMETERS_UNSUPPORTED", command);
        var ids = TargetInteractionPadIds(context, plan);
        if (ids.Count != 2)
            throw new ApiException(422, "PIN_SWAPPER_SELECTION_REQUIRES_TWO_PADS", "Native interactive swapping requires exactly one representative pad from each declared pin or differential pair.", new
            {
                target_pad_count = ids.Count,
                authorized_board_pad_count = plan["authorized_pad_net_set"]!.AsArray().Count,
                pair_mode = pairMode
            });
        var document = IClientHelper.GetDocumentByPath(client, context.PcbPath) ?? IClientHelper.OpenDocument(client, "PCB", context.PcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.PcbPath);
        ForegroundLease.ShowDocument(client, document);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
        var restored = new List<(PCB.IPCB_Primitive Primitive, bool Selected)>();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", context.PcbPath);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                restored.Add((value, value.GetState_Selected()));
                var selected = ids.Contains(value.GetState_UniqueId() ?? "");
                value.SetState_Selected(selected);
                if (selected)
                    found.Add(value.GetState_UniqueId() ?? "");
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        if (!found.SetEquals(ids))
        {
            foreach (var entry in restored)
                entry.Primitive.SetState_Selected(entry.Selected);
            throw new ApiException(404, "PIN_SWAPPER_PAD_SELECTION_INCOMPLETE", "The native selected set did not match the plan-authorized pads.", new
            {
                expected = ids.Order(StringComparer.Ordinal).ToArray(),
                found = found.Order(StringComparer.Ordinal).ToArray()
            });
        }
        var before = PcbPadStateMap(context.PcbPath);
        var processControl = IClientHelper.GetProcessControl(client);
        var depthBefore = processControl?.GetProcessDepth() ?? 0;
        var started = DateTimeOffset.UtcNow;
        Exception? failure = null;
        var returned = false;
        try
        {
            var process = "PinSwapper:" + command;
            var processParameters = "";
            NativeProcessPolicy.DispatchGovernedCandidate(client, process, ref processParameters, IClientHelper.GetCurrentView(client), context.PcbPath, "goal:standing-autonomy-2026-08-26");
            returned = true;
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(250);
            System.Windows.Forms.Application.DoEvents();
        }
        catch (Exception error) { failure = error; }
        finally { foreach (var entry in restored) try { entry.Primitive.SetState_Selected(entry.Selected); } catch { } }
        var after = PcbPadStateMap(context.PcbPath);
        var changed = before.Keys.Where(id => after.TryGetValue(id, out var state) && !before[id].Net.Equals(state.Net, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToArray();
        var depthAfter = processControl?.GetProcessDepth() ?? 0;
        var evidence = new JsonObject { { "route", "selection-command" }, { "command", command }, { "registered_command", registered.DeepClone() }, { "selected_pad_count", found.Count }, { "selected_pad_ids", new JsonArray(found.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()) }, { "focus_required", false }, { "visibility_required", true }, { "native_command_returned", returned }, { "document_modified", document.GetModified() }, { "process_depth_before", depthBefore }, { "process_depth_after", depthAfter }, { "changed_pad_ids_immediate", new JsonArray(changed.Select(value => (JsonNode?)value).ToArray()) }, { "elapsed_ms", Math.Round((DateTimeOffset.UtcNow - started).TotalMilliseconds, 3) } };
        if (failure is not null)
            throw new ApiException(422, "PIN_SWAPPER_SELECTION_COMMAND_EXCEPTION", failure.ToString(), evidence);
        if (changed.Length == 0 && !document.GetModified())
            throw new ApiException(422, "PIN_SWAPPER_SELECTION_COMMAND_NO_MUTATION", "The registered interactive command returned without consuming the native two-pad selection or changing the board.", evidence);
        return evidence;
    }

    private static JsonObject ExecuteComputedCoordinate(IClient client, NativeContext context, JsonObject plan, string command, JsonObject journal, string journalPath, bool synthesizedInput)
    {
        var pairMode = IsPairPlan(plan);
        var registered = pairMode ? SwapOptimizerActions.RequireDifferentialPairLauncherBinding() : SwapOptimizerActions.PinSwapperRegistry(client).OfType<JsonObject>().SingleOrDefault(value => value["name"]?.GetValue<string>() == command) ?? throw new ApiException(409, "PIN_SWAPPER_COMMAND_NOT_REGISTERED", command);
        if (registered["parameter_count"]?.GetValue<int>() != 0)
            throw new ApiException(409, "PIN_SWAPPER_COMMAND_PARAMETERS_UNSUPPORTED", command);
        var ids = TargetInteractionPadIds(context, plan);
        if (ids.Count != 2)
            throw new ApiException(422, "PIN_SWAPPER_COORDINATE_REQUIRES_TWO_PADS", "Computed-coordinate execution requires exactly one representative pad from each declared pin or differential pair.", new
            {
                target_pad_count = ids.Count,
                authorized_board_pad_count = plan["authorized_pad_net_set"]!.AsArray().Count,
                pair_mode = pairMode
            });
        var document = IClientHelper.GetDocumentByPath(client, context.PcbPath) ?? IClientHelper.OpenDocument(client, "PCB", context.PcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.PcbPath);
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        System.Windows.Forms.Application.DoEvents();
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
        var pads = new List<PCB.IPCB_Pad>();
        var restored = new List<(PCB.IPCB_Primitive Primitive, bool Selected)>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", context.PcbPath);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                restored.Add((value, value.GetState_Selected()));
                value.SetState_Selected(false);
                if (value is PCB.IPCB_Pad pad && ids.Contains(value.GetState_UniqueId() ?? ""))
                    pads.Add(pad);
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        if (pads.Count != 2)
        {
            foreach (var entry in restored)
                entry.Primitive.SetState_Selected(entry.Selected);
            throw new ApiException(404, "PIN_SWAPPER_PAD_COORDINATE_INCOMPLETE", "The native board did not resolve exactly two plan-authorized pads.", new
            {
                expected = ids.Order(StringComparer.Ordinal).ToArray(),
                found = pads.Select(value => value.GetState_UniqueId()).Order(StringComparer.Ordinal).ToArray()
            });
        }
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
        graphical.SetIs3D(false);
        GraphicalInterface.IPCBGraphicalViewInterface native;
        try
        {
            native = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        }
        catch (Exception error) { foreach (var entry in restored) entry.Primitive.SetState_Selected(entry.Selected); throw new ApiException(422, "PCB_NATIVE_VIEW_TRANSFORM_UNAVAILABLE", error.Message); }
        var lx = pads.Min(value => value.GetState_XLocation());
        var hx = pads.Max(value => value.GetState_XLocation());
        var ly = pads.Min(value => value.GetState_YLocation());
        var hy = pads.Max(value => value.GetState_YLocation());
        var span = Math.Max(Math.Max(hx - lx, hy - ly), 100000);
        var margin = Math.Max(50000, span);
        native.ZoomOnRect(lx - margin, ly - margin, hx + margin, hy + margin, false, true);
        System.Windows.Forms.Application.DoEvents();
        var points = pads.OrderBy(value => value.GetState_Name(), StringComparer.Ordinal).Select(value => { native.PCBLocationToClient(value.GetState_XLocation(), value.GetState_YLocation(), out var x, out var y); return new PadClick(value.GetState_UniqueId() ?? "", value.GetState_Name() ?? "", value.GetState_XLocation(), value.GetState_YLocation(), x, y, x, y); }).ToArray();
        var width = native.GraphicalViewForm_ClientWidth();
        var height = native.GraphicalViewForm_ClientHeight();
        if (points.Any(value => value.NativeClientX < 0 || value.NativeClientY < 0 || value.NativeClientX >= width || value.NativeClientY >= height))
        {
            foreach (var entry in restored)
                entry.Primitive.SetState_Selected(entry.Selected);
            throw new ApiException(422, "PIN_SWAPPER_COMPUTED_POINT_OUTSIDE_VIEW", "A native PCBLocationToClient result lies outside the native graphical viewport.", new
            {
                width,
                height,
                points
            });
        }
        var main = new IntPtr(unchecked((long)client.GetMainWindowHandle()));
        var canvas = ResolveCanvasWindow(main, width, height);
        points = points.Select(value => value with { ClientX = (int)Math.Round(value.NativeClientX * canvas.Width / (double)width), ClientY = (int)Math.Round(value.NativeClientY * canvas.Height / (double)height) }).ToArray();
        if (points.Any(value => value.ClientX < 0 || value.ClientY < 0 || value.ClientX >= canvas.Width || value.ClientY >= canvas.Height))
        {
            foreach (var entry in restored)
                entry.Primitive.SetState_Selected(entry.Selected);
            throw new ApiException(422, "PIN_SWAPPER_SCALED_POINT_OUTSIDE_CANVAS", "A DPI-scaled native point lies outside the exact PCB canvas HWND.", new
            {
                native_width = width,
                native_height = height,
                canvas_width = canvas.Width,
                canvas_height = canvas.Height,
                points
            });
        }
        var eventArtifact = journalPath + ".canvas-events.json";
        var coordinatePreflight = new JsonObject { { "native_view", new JsonObject { { "width", width }, { "height", height } } }, { "canvas", new JsonObject { { "hwnd", canvas.Handle.ToInt64().ToString("x") }, { "class", canvas.ClassName }, { "title", canvas.Title }, { "width", canvas.Width }, { "height", canvas.Height }, { "scale_x", canvas.Width / (double)width }, { "scale_y", canvas.Height / (double)height } } }, { "pad_points", JsonSerializer.SerializeToNode(points, JsonOptions.Default) }, { "event_artifact_path", eventArtifact }, { "input_transport", synthesizedInput ? "SendInput" : "process-owned PostMessage" }, { "authority", "native PCB object coordinates, IPCBGraphicalViewInterface transform, and exact process-owned TPCBView_GraphicalForm" } };
        journal["coordinate_preflight"] = coordinatePreflight;
        JsonObject? routingPreference = null;
        var restoreRoutingPreference = false;
        if (synthesizedInput)
        {
            routingPreference = SetPinSwapPreferenceViaRouting(client, main, canvas, points[0], context.PcbPath, true, "enable");
            restoreRoutingPreference = true;
            journal["routing_preference_setup"] = routingPreference.DeepClone();
            Write(journalPath, journal);
        }
        else
            Write(journalPath, journal);
        var before = PcbPadStateMap(context.PcbPath);
        var processControl = IClientHelper.GetProcessControl(client);
        var depthBefore = processControl?.GetProcessDepth() ?? 0;
        var started = DateTimeOffset.UtcNow;
        var eventRows = new ConcurrentQueue<WindowEvent>();
        using var gestureDone = new ManualResetEventSlim(false);
        const int terminationEscapeCount = 5;
        _ = Task.Run(() => { try { Thread.Sleep(250); if (synthesizedInput) { RequireForeground(main); foreach (var point in points) { SendNativePadClick(canvas.Handle, point, eventRows); Thread.Sleep(700); } Thread.Sleep(750); for (var index = 0; index < terminationEscapeCount; index++) { SendKey(0x1b, eventRows, $"sendinput-escape-{index + 1}"); Thread.Sleep(400); } } else foreach (var point in points) { PostCanvas(canvas.Handle, 0x0200, IntPtr.Zero, point.ClientX, point.ClientY, eventRows, point, "move"); PostCanvas(canvas.Handle, 0x0201, new IntPtr(1), point.ClientX, point.ClientY, eventRows, point, "left-down"); Thread.Sleep(35); PostCanvas(canvas.Handle, 0x0202, IntPtr.Zero, point.ClientX, point.ClientY, eventRows, point, "left-up"); Thread.Sleep(700); } } finally { var eventDocument = new JsonObject { { "schema", "org.etch.pin-swapper-canvas-events" }, { "version", Version }, { "plan_hash", plan["content_hash"]!.DeepClone() }, { "coordinate_preflight", coordinatePreflight.DeepClone() }, { "events", JsonSerializer.SerializeToNode(eventRows.ToArray(), JsonOptions.Default) }, { "command_termination", synthesizedInput ? $"SendInput(VK_ESCAPE) {terminationEscapeCount} times, delayed until Altium returns to the recurring sub-net selection loop" : "native command return" }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } }; try { Write(eventArtifact, eventDocument); } catch { } gestureDone.Set(); } });
        Exception? failure = null;
        var returned = false;
        try
        {
            var process = "PinSwapper:" + command;
            var processParameters = "";
            NativeProcessPolicy.DispatchGovernedCandidate(client, process, ref processParameters, IClientHelper.GetCurrentView(client), context.PcbPath, "goal:standing-autonomy-2026-08-26");
            returned = true;
            System.Windows.Forms.Application.DoEvents();
        }
        catch (Exception error) { failure = error; }
        finally { if (!gestureDone.Wait(TimeSpan.FromSeconds(7))) failure = failure is null ? new ApiException(422, "PIN_SWAPPER_TERMINATION_INPUT_TIMEOUT", "The bounded input worker did not finish its receipted command-termination sequence.") : new AggregateException(failure, new ApiException(422, "PIN_SWAPPER_TERMINATION_INPUT_TIMEOUT", "The bounded input worker did not finish its receipted command-termination sequence.")); foreach (var entry in restored) try { entry.Primitive.SetState_Selected(entry.Selected); } catch { } if (synthesizedInput && restoreRoutingPreference) try { var restoration = SetPinSwapPreferenceViaRouting(client, main, canvas, points[0], context.PcbPath, false, "restore", true); routingPreference!["restoration"] = restoration; journal["routing_preference_setup"] = routingPreference.DeepClone(); Write(journalPath, journal); } catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); } }
        var after = PcbPadStateMap(context.PcbPath);
        var changed = before.Keys.Where(id => after.TryGetValue(id, out var state) && !before[id].Net.Equals(state.Net, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToArray();
        var evidence = new JsonObject { { "route", synthesizedInput ? "full-interactive" : "computed-coordinate" }, { "command", command }, { "registered_command", registered.DeepClone() }, { "selected_pad_count", pads.Count }, { "selected_pad_ids", new JsonArray(ids.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()) }, { "focus_required", true }, { "visibility_required", true }, { "coordinate_authority", "IPCB_Pad X/Y + IPCBGraphicalViewInterface.ZoomOnRect + PCBLocationToClient; exact TPCBView_GraphicalForm HWND; explicit native-viewport to HWND-client scaling" }, { "canvas", new JsonObject { { "hwnd", canvas.Handle.ToInt64().ToString("x") }, { "class", canvas.ClassName }, { "title", canvas.Title }, { "client_width", canvas.Width }, { "client_height", canvas.Height }, { "native_view_width", width }, { "native_view_height", height }, { "scale_x", canvas.Width / (double)width }, { "scale_y", canvas.Height / (double)height }, { "main_hwnd", main.ToInt64().ToString("x") } } }, { "pad_points", JsonSerializer.SerializeToNode(points, JsonOptions.Default) }, { "events", JsonSerializer.SerializeToNode(eventRows.ToArray(), JsonOptions.Default) }, { "native_command_returned", returned }, { "document_modified", document.GetModified() }, { "process_depth_before", depthBefore }, { "process_depth_after", processControl?.GetProcessDepth() ?? 0 }, { "changed_pad_ids_immediate", new JsonArray(changed.Select(value => (JsonNode?)value).ToArray()) }, { "elapsed_ms", Math.Round((DateTimeOffset.UtcNow - started).TotalMilliseconds, 3) }, { "interaction_exception", synthesizedInput ? "operator-approved M-W6 Tier-3 exact native-coordinate SendInput; candidate-only; foreground verified; no pixels/search/clipboard" : "operator-approved M-W5 computed-coordinate PCB canvas only; native-derived transform; in-process HWND messages; no SendInput, screen coordinates, pixels, clipboard, or search" } };
        var expectedEventCount = synthesizedInput ? points.Length + terminationEscapeCount : points.Length * 3;
        if (eventRows.Count != expectedEventCount || eventRows.Any(value => !value.Posted))
            throw new ApiException(422, "PIN_SWAPPER_COMPUTED_EVENTS_INCOMPLETE", "Not every bounded native-derived canvas event was accepted by the declared input transport.", evidence);
        if (failure is not null)
            throw new ApiException(422, "PIN_SWAPPER_COMPUTED_COMMAND_EXCEPTION", failure.ToString(), evidence);
        if (changed.Length == 0 && !document.GetModified())
            throw new ApiException(422, "PIN_SWAPPER_COMPUTED_COMMAND_NO_MUTATION", "The registered command and exact computed pad clicks completed without changing the board.", evidence);
        return evidence;
    }

    internal static CanvasWindow ResolveCanvasWindow(IntPtr main, int width, int height)
    {
        if (main == IntPtr.Zero || !IsWindow(main))
            throw new ApiException(422, "ALTIUM_MAIN_WINDOW_UNAVAILABLE", "The native IClient main HWND is unavailable.");
        var all = new List<CanvasWindow>();
        void Add(IntPtr handle)
        {
            GetWindowThreadProcessId(handle, out var pid);
            if (pid != Environment.ProcessId || !IsWindowVisible(handle))
                return;
            GetClientRect(handle, out var rect);
            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (w < 100 || h < 100)
                return;
            all.Add(new(handle, WindowClass(handle), WindowText(handle), w, h));
        }
        EnumWindows((root, value) => { GetWindowThreadProcessId(root, out var pid); if (pid != Environment.ProcessId) return true; Add(root); EnumChildWindows(root, (handle, _) => { Add(handle); return true; }, IntPtr.Zero); return true; }, IntPtr.Zero);
        var pcb = all.GroupBy(value => value.Handle).Select(value => value.First()).Where(value => value.ClassName.Equals("TPCBView_GraphicalForm", StringComparison.OrdinalIgnoreCase)).OrderByDescending(value => value.Width * value.Height).ToArray();
        if (pcb.Length == 0)
            throw new ApiException(422, "PCB_CANVAS_WINDOW_NOT_FOUND", "No visible process-owned TPCBView_GraphicalForm belongs to this Altium process.", new
            {
                native_view = new
                {
                    width,
                    height
                },
                main_hwnd = main.ToInt64().ToString("x"),
                candidates = all.OrderByDescending(value => value.Width * value.Height).Take(30).Select(value => new { hwnd = value.Handle.ToInt64().ToString("x"), @class = value.ClassName, title = DialogPrivacy.PublicText(value.Title), width = value.Width, height = value.Height }).ToArray()
            });
        var largestArea = pcb[0].Width * pcb[0].Height;
        var largest = pcb.Where(value => value.Width * value.Height == largestArea).ToArray();
        if (largest.Length != 1)
            throw new ApiException(422, "PCB_CANVAS_WINDOW_AMBIGUOUS", "More than one visible process-owned PCB graphical form has the largest client area.", new
            {
                native_view = new
                {
                    width,
                    height
                },
                candidates = pcb.Select(value => new { hwnd = value.Handle.ToInt64().ToString("x"), @class = value.ClassName, title = DialogPrivacy.PublicText(value.Title), width = value.Width, height = value.Height }).ToArray()
            });
        return largest[0];
    }

    private static bool IsPairPlan(JsonObject plan) => plan["operations"]!.AsArray().OfType<JsonObject>().Where(value => value["kind"]?.GetValue<string>() == "swap").Any(value => value["mode"]?.GetValue<string>() == "pair");

    private static HashSet<string> TargetInteractionPadIds(NativeContext context, JsonObject plan)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in plan["operations"]!.AsArray().OfType<JsonObject>().Where(value => value["kind"]?.GetValue<string>() == "swap"))
        {
            var uid = operation["source_unique_id"]!.GetValue<string>();
            var matches = PcbComponents(board, context.PcbPath).Where(value => StableUid(value.GetState_SourceUniqueId()).Equals(uid, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new ApiException(422, "PCB_SWAP_TARGET_LINK_INVALID", uid, new
                {
                    resolved_component_count = matches.Length
                });
            var component = matches[0];
            var pairs = operation["pin_pairs"]!.AsArray().OfType<JsonObject>();
            if (operation["mode"]?.GetValue<string>() == "pair")
                pairs = pairs.Take(1);
            foreach (var pair in pairs)
                foreach (var side in new[] { "left", "right" })
                {
                    var endpoint = Endpoint(JsonSerializer.SerializeToElement(pair, JsonOptions.Default), side);
                    var pad = component.Internal_Getstate_PadByName(endpoint.Pin) as PCB.IPCB_Pad ?? throw new ApiException(422, "PCB_SWAP_PAD_MISSING", $"{uid}/{endpoint.Pin}");
                    var id = pad.GetState_UniqueId() ?? "";
                    if (id.Length == 0 || !ids.Add(id))
                        throw new ApiException(422, "PCB_SWAP_TARGET_PAD_IDENTITY_INVALID", $"{uid}/{endpoint.Pin}");
                }
        }
        return ids;
    }

    private static void PostCanvas(IntPtr handle, uint message, IntPtr wParam, int x, int y, ConcurrentQueue<WindowEvent> events, PadClick pad, string kind)
    {
        var lParam = new IntPtr((y << 16) | (x & 0xffff));
        var posted = PostMessage(handle, message, wParam, lParam);
        events.Enqueue(new(kind, pad.UniqueId, pad.Name, pad.BoardX, pad.BoardY, x, y, message, posted, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    private static JsonObject SetPinSwapPreferenceViaRouting(IClient client, IntPtr main, CanvasWindow canvas, PadClick startPad, string pcbPath, bool desired, string phase, bool forceToggle = false)
    {
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        System.Windows.Forms.Application.DoEvents();
        var before = PcbPinSwapCommandState(client);
        if (before.Checked == desired && !forceToggle)
            return new JsonObject { { "status", "already-in-desired-state" }, { "phase", phase }, { "desired", desired }, { "before", JsonSerializer.SerializeToNode(before, JsonOptions.Default) }, { "after", JsonSerializer.SerializeToNode(before, JsonOptions.Default) }, { "toggled", false }, { "candidate_only", true }, { "directive_ref", "goal:standing-autonomy-2026-08-26" } };
        Exception? workerFailure = null;
        JsonObject? workerEvidence = null;
        using var finished = new ManualResetEventSlim(false);
        _ = Task.Run(() =>
        {
            try
            {
                Thread.Sleep(500);
                RequireForeground(main);
                var setupEvents = new ConcurrentQueue<WindowEvent>();
                SendNativePadClick(canvas.Handle, startPad, setupEvents);
                Thread.Sleep(500);
                SendChord(0x10, 0x43, setupEvents, "sendinput-shift-c");
                Thread.Sleep(250);
                workerEvidence = new JsonObject { { "status", "shortcut-sent" }, { "phase", phase }, { "desired", desired }, { "routing_command", "PCB:ManualRoute" }, { "routing_start", JsonSerializer.SerializeToNode(setupEvents.ToArray(), JsonOptions.Default) }, { "temporary_route_cancelled", true }, { "toggle_input", "SendInput(VK_SHIFT+VK_C)" }, { "shortcut", "Shift+C" }, { "foreground_hwnd", main.ToInt64().ToString("x") }, { "foreground_verified", true }, { "candidate_only", true }, { "directive_ref", "goal:standing-autonomy-2026-08-26" }, { "authority", "official documented Interactive Routing shortcut Shift+C (Enable subnet swapping), after exact native-coordinate routing start; typed PCB:PinSwap command-state readback after native command return; every synthesized event receipted; no pixels, search, or clipboard" } };
            }
            catch (Exception error) { workerFailure = error; }
            finally { try { var terminationEvents = new ConcurrentQueue<WindowEvent>(); Thread.Sleep(350); SendKey(0x1b, terminationEvents, "sendinput-routing-escape-1"); Thread.Sleep(350); SendKey(0x1b, terminationEvents, "sendinput-routing-escape-2"); if (workerEvidence is not null) workerEvidence["termination_events"] = JsonSerializer.SerializeToNode(terminationEvents.ToArray(), JsonOptions.Default); } catch (Exception error) { workerFailure ??= error; } finished.Set(); }
        });
        Exception? routeFailure = null;
        try
        {
            var parameters = "";
            NativeProcessPolicy.DispatchGovernedCandidate(client, "PCB:ManualRoute", ref parameters, IClientHelper.GetCurrentView(client), pcbPath, "goal:standing-autonomy-2026-08-26");
        }
        catch (Exception error) { routeFailure = error; }
        finally { finished.Wait(TimeSpan.FromSeconds(9)); System.Windows.Forms.Application.DoEvents(); }
        if (!finished.IsSet)
            throw new ApiException(422, "PIN_SWAP_ROUTING_OPTION_TIMEOUT", "The bounded routing-option worker did not complete; recovery is required.");
        if (routeFailure is not null)
            throw new ApiException(422, "PIN_SWAP_ROUTING_COMMAND_FAILED", routeFailure.ToString(), workerEvidence?.DeepClone());
        if (workerFailure is ApiException api)
            throw new ApiException(422, "PIN_SWAP_ROUTING_OPTION_FAILED", api.Message, api.Details);
        if (workerFailure is not null)
            throw new ApiException(422, "PIN_SWAP_ROUTING_OPTION_FAILED", workerFailure.ToString(), workerEvidence?.DeepClone());
        var after = PcbPinSwapCommandState(client);
        workerEvidence ??= new JsonObject();
        workerEvidence["before"] = JsonSerializer.SerializeToNode(before, JsonOptions.Default);
        workerEvidence["after"] = JsonSerializer.SerializeToNode(after, JsonOptions.Default);
        workerEvidence["toggled_in_post_route_command_state"] = before.Checked != after.Checked;
        workerEvidence["post_route_readback_authoritative"] = false;
        workerEvidence["post_route_readback_reason"] = "PCB:PinSwap is context-gated and returns unchecked after the temporary route exits; the exact pad-net exchange is the effect-level acceptance authority.";
        workerEvidence["status"] = "shortcut-completed";
        return workerEvidence;
    }

    internal static void RequireForeground(IntPtr main)
    {
        ForegroundLease.Acquire();
        if (main == IntPtr.Zero || !IsWindow(main))
            throw new ApiException(422, "ALTIUM_MAIN_WINDOW_UNAVAILABLE", "");
        var foregroundBefore = GetForegroundWindow();
        var foregroundThread = foregroundBefore == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foregroundBefore, out _);
        var targetThread = GetWindowThreadProcessId(main, out _);
        var currentThread = GetCurrentThreadId();
        var attachedForeground = false;
        var attachedTarget = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
                attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
            if (targetThread != 0 && targetThread != currentThread)
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);
            _ = ShowWindow(main, 9);
            _ = BringWindowToTop(main);
            _ = SetActiveWindow(main);
            _ = SetFocus(main);
            _ = SetForegroundWindow(main);
        }
        finally
        {
            if (attachedTarget)
                _ = AttachThreadInput(currentThread, targetThread, false);
            if (attachedForeground)
                _ = AttachThreadInput(currentThread, foregroundThread, false);
        }
        Thread.Sleep(150);
        var foreground = GetForegroundWindow();
        GetWindowThreadProcessId(foreground, out var pid);
        if (pid != Environment.ProcessId)
            throw new ApiException(422, "ALTIUM_FOREGROUND_REQUIRED", "The synthesized-input exception requires the exact Altium process to own the foreground.", new
            {
                expected_process_id = Environment.ProcessId,
                foreground_process_id = pid,
                main_hwnd = main.ToInt64().ToString("x"),
                foreground_hwnd = foreground.ToInt64().ToString("x"),
                foreground_before_hwnd = foregroundBefore.ToInt64().ToString("x"),
                current_thread_id = currentThread,
                target_thread_id = targetThread,
                foreground_thread_id = foregroundThread,
                attached_foreground = attachedForeground,
                attached_target = attachedTarget
            });
    }

    internal static void SendKey(ushort key, ConcurrentQueue<WindowEvent>? events = null, string kind = "sendinput-key")
    {
        var inputs = new[] { NativeInput.Keyboard(key, false), NativeInput.Keyboard(key, true) };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        var accepted = sent == (uint)inputs.Length;
        events?.Enqueue(new(kind, "", "", 0, 0, 0, 0, key, accepted, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (!accepted)
            throw new ApiException(422, "SYNTHESIZED_KEY_INPUT_REJECTED", $"VK 0x{key:x2}");
    }

    internal static void SendChord(ushort modifier, ushort key, ConcurrentQueue<WindowEvent>? events = null, string kind = "sendinput-chord")
    {
        var inputs = new[] { NativeInput.Keyboard(modifier, false), NativeInput.Keyboard(key, false), NativeInput.Keyboard(key, true), NativeInput.Keyboard(modifier, true) };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        var accepted = sent == (uint)inputs.Length;
        events?.Enqueue(new(kind, "", "", 0, 0, 0, 0, (uint)((modifier << 16) | key), accepted, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (!accepted)
            throw new ApiException(422, "SYNTHESIZED_KEY_CHORD_REJECTED", $"VK 0x{modifier:x2}+0x{key:x2}");
    }

    /// <summary>Move the cursor to an exact canvas client point (no button), so an interactive command can
    /// update its preview before the click; shares the virtual-screen normalisation of <see cref="SendNativePadClick"/>.</summary>
    internal static void SendCanvasMove(IntPtr canvas, PadClick point, ConcurrentQueue<WindowEvent> events)
    {
        var screen = new NativePoint { X = point.ClientX, Y = point.ClientY };
        if (!ClientToScreen(canvas, ref screen))
            throw new ApiException(422, "CANVAS_CLIENT_TO_SCREEN_FAILED", point.UniqueId);
        var vx = GetSystemMetrics(76);
        var vy = GetSystemMetrics(77);
        var vw = GetSystemMetrics(78);
        var vh = GetSystemMetrics(79);
        if (vw < 2 || vh < 2)
            throw new ApiException(422, "VIRTUAL_SCREEN_BOUNDS_INVALID", $"{vx},{vy},{vw},{vh}");
        var dx = (int)Math.Round((screen.X - vx) * 65535d / (vw - 1));
        var dy = (int)Math.Round((screen.Y - vy) * 65535d / (vh - 1));
        var inputs = new[] { NativeInput.Mouse(dx, dy, 0x8000 | 0x4000 | 0x0001) };
        var accepted = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>()) == (uint)inputs.Length;
        events.Enqueue(new("sendinput-move", point.UniqueId, point.Name, point.BoardX, point.BoardY, point.ClientX, point.ClientY, 0, accepted, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (!accepted)
            throw new ApiException(422, "CANVAS_SENDINPUT_REJECTED", point.UniqueId);
    }

    /// <summary>The foreground top-level window is the exact Altium main window (no dialog, panel float or other process).</summary>
    internal static bool MainWindowOwnsForeground(IntPtr main) => main != IntPtr.Zero && GetForegroundWindow() == main;

    internal static void SendNativePadClick(IntPtr canvas, PadClick pad, ConcurrentQueue<WindowEvent> events)
    {
        var screen = new NativePoint { X = pad.ClientX, Y = pad.ClientY };
        if (!ClientToScreen(canvas, ref screen))
            throw new ApiException(422, "PIN_SWAPPER_CLIENT_TO_SCREEN_FAILED", pad.UniqueId);
        var vx = GetSystemMetrics(76);
        var vy = GetSystemMetrics(77);
        var vw = GetSystemMetrics(78);
        var vh = GetSystemMetrics(79);
        if (vw < 2 || vh < 2)
            throw new ApiException(422, "VIRTUAL_SCREEN_BOUNDS_INVALID", $"{vx},{vy},{vw},{vh}");
        var dx = (int)Math.Round((screen.X - vx) * 65535d / (vw - 1));
        var dy = (int)Math.Round((screen.Y - vy) * 65535d / (vh - 1));
        var inputs = new[] { NativeInput.Mouse(dx, dy, 0x8000 | 0x4000 | 0x0001), NativeInput.Mouse(dx, dy, 0x0002), NativeInput.Mouse(dx, dy, 0x0004) };
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        var accepted = sent == (uint)inputs.Length;
        events.Enqueue(new("sendinput-move-left-click", pad.UniqueId, pad.Name, pad.BoardX, pad.BoardY, pad.ClientX, pad.ClientY, 0, accepted, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        if (!accepted)
            throw new ApiException(422, "PIN_SWAPPER_SENDINPUT_REJECTED", pad.UniqueId, new
            {
                sent,
                expected = inputs.Length,
                screen_x = screen.X,
                screen_y = screen.Y,
                virtual_left = vx,
                virtual_top = vy,
                virtual_width = vw,
                virtual_height = vh,
                normalized_x = dx,
                normalized_y = dy
            });
    }
    private static string WindowClass(IntPtr handle)
    {
        var text = new StringBuilder(256);
        _ = GetClassName(handle, text, text.Capacity);
        return text.ToString();
    }
    private static string WindowText(IntPtr handle)
    {
        var text = new StringBuilder(256);
        _ = GetWindowText(handle, text, text.Capacity);
        return text.ToString();
    }

    private static JsonArray ConfigurePcbSwapMetadata(IClient client, NativeContext context, JsonElement[] operations, JsonObject plan)
    {
        var targetUids = operations.Where(value => Required(value, "kind") == "swap").Select(value => Required(value, "source_unique_id")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targetUids.Count == 0)
            return [];
        var pairEndpointKeys = operations.Where(value => Required(value, "kind") == "swap" && Required(value, "mode") == "pair").SelectMany(value => Array(value, "pin_pairs").SelectMany(pair => new[] { Endpoint(pair, "left"), Endpoint(pair, "right") }.Select(endpoint => $"{Required(value, "source_unique_id")}/{endpoint.PartId}/{endpoint.Pin}"))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var document = IClientHelper.GetDocumentByPath(client, context.PcbPath) ?? IClientHelper.OpenDocument(client, "PCB", context.PcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.PcbPath);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
        var changes = new JsonArray();
        var components = PcbComponents(board, context.PcbPath).Where(value => targetUids.Contains(StableUid(value.GetState_SourceUniqueId()))).ToArray();
        if (components.Length != targetUids.Count)
            throw new ApiException(422, "PCB_SWAP_TARGET_LINK_INVALID", "Every swap target must resolve to exactly one PCB component before configuring native swap metadata.", new
            {
                target_uids = targetUids.Order(StringComparer.Ordinal).ToArray(),
                resolved = components.Select(value => StableUid(value.GetState_SourceUniqueId())).Order(StringComparer.Ordinal).ToArray()
            });
        server.PreProcess();
        try
        {
            foreach (var component in components)
            {
                var uid = StableUid(component.GetState_SourceUniqueId());
                var pins = context.Mirror["parts"]!.AsArray().OfType<JsonObject>().Where(value => value["source_unique_id"]!.GetValue<string>().Equals(uid, StringComparison.OrdinalIgnoreCase)).SelectMany(value => value["pins"]!.AsArray().OfType<JsonObject>()).ToArray();
                var pads = ComponentPads(board, component, context.PcbPath);
                var pinConfigured = false;
                var partConfigured = false;
                foreach (var pad in pads)
                {
                    var name = pad.GetState_Name() ?? "";
                    var matches = pins.Where(value => value["number"]!.GetValue<string>().Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length != 1)
                        throw new ApiException(422, "PCB_SWAP_PIN_PAD_MAP_AMBIGUOUS", $"{uid}/{name}", new
                        {
                            pin_matches = matches.Length
                        });
                    var pin = matches[0];
                    var desiredPad = pin["pin_swap_id"]?.GetValue<string>() ?? "";
                    var desiredPart = pin["part_swap_id"]?.GetValue<string>() ?? "";
                    var desiredOwnerPart = PcbOwnerPartId(pin["part_id"]!.GetValue<int>());
                    var pairEndpoint = pairEndpointKeys.Contains($"{uid}/{pin["part_id"]!.GetValue<int>()}/{name}");
                    if (desiredPad.Length == 0 && desiredPart.Length == 0 && !pairEndpoint)
                        continue;
                    pad.BeginModify();
                    try
                    {
                        if (desiredPad.Length > 0 && !string.Equals(pad.GetState_SwapID_Pad() ?? "", desiredPad, StringComparison.Ordinal))
                        {
                            changes.Add(new JsonObject { { "pad_unique_id", pad.GetState_UniqueId() ?? "" }, { "pad_name", name }, { "field", "swap_id_pad" }, { "from", pad.GetState_SwapID_Pad() ?? "" }, { "to", desiredPad } });
                            pad.SetState_SwapID_Pad(desiredPad);
                        }
                        if (desiredPart.Length > 0 && !string.Equals(pad.GetState_SwapID_Part() ?? "", desiredPart, StringComparison.Ordinal))
                        {
                            changes.Add(new JsonObject { { "pad_unique_id", pad.GetState_UniqueId() ?? "" }, { "pad_name", name }, { "field", "swap_id_part" }, { "from", pad.GetState_SwapID_Part() ?? "" }, { "to", desiredPart } });
                            pad.SetState_SwapID_Part(desiredPart);
                        }
                        if (pad.GetState_OwnerPart_ID() != desiredOwnerPart)
                        {
                            changes.Add(new JsonObject { { "pad_unique_id", pad.GetState_UniqueId() ?? "" }, { "pad_name", name }, { "field", "owner_part_id" }, { "from", pad.GetState_OwnerPart_ID() }, { "to", desiredOwnerPart } });
                            pad.SetState_OwnerPart_ID(desiredOwnerPart);
                        }
                    }
                    finally { pad.EndModify(); }
                    pinConfigured |= desiredPad.Length > 0 || pairEndpoint;
                    partConfigured |= desiredPart.Length > 0;
                }
                if (pinConfigured && !component.GetState_EnablePinSwapping())
                {
                    component.SetState_EnablePinSwapping(true);
                    changes.Add(new JsonObject { { "source_unique_id", uid }, { "field", "enable_pin_swapping" }, { "from", false }, { "to", true } });
                }
                if (partConfigured && !component.GetState_EnablePartSwapping())
                {
                    component.SetState_EnablePartSwapping(true);
                    changes.Add(new JsonObject { { "source_unique_id", uid }, { "field", "enable_part_swapping" }, { "from", false }, { "to", true } });
                }
            }

            var nativeManager = PCB.IPCB_BoardHelper.GetState_PinPairsManager(board) ?? throw new ApiException(501, "NATIVE_PIN_PAIRS_MANAGER_UNAVAILABLE", "Altium did not expose the board's native pin-pairs manager after PCB swap metadata was configured.");
            RTP.IPCB_PinPairsManager manager;
            try
            {
                manager = (RTP.IPCB_PinPairsManager)(object)nativeManager;
            }
            catch (Exception error) { throw new ApiException(501, "NATIVE_PIN_PAIRS_MANAGER_CAST_UNAVAILABLE", error.Message); }
            manager.InvalidateAll();
            foreach (var operation in operations.Where(value => Required(value, "kind") == "swap" && Required(value, "mode") != "pair"))
            {
                var uid = Required(operation, "source_unique_id");
                var component = components.Single(value => StableUid(value.GetState_SourceUniqueId()).Equals(uid, StringComparison.OrdinalIgnoreCase));
                foreach (var pair in Array(operation, "pin_pairs"))
                {
                    var leftEndpoint = Endpoint(pair, "left");
                    var rightEndpoint = Endpoint(pair, "right");
                    var left = component.Internal_Getstate_PadByName(leftEndpoint.Pin) as PCB.IPCB_Pad ?? throw new ApiException(422, "PCB_SWAP_PAD_MISSING", $"{uid}/{leftEndpoint.Pin}");
                    var right = component.Internal_Getstate_PadByName(rightEndpoint.Pin) as PCB.IPCB_Pad ?? throw new ApiException(422, "PCB_SWAP_PAD_MISSING", $"{uid}/{rightEndpoint.Pin}");
                    var leftGroup = left.GetState_SwapID_Pad() ?? "";
                    var rightGroup = right.GetState_SwapID_Pad() ?? "";
                    if (leftGroup.Length == 0 || !leftGroup.Equals(rightGroup, StringComparison.Ordinal))
                        throw new ApiException(422, "PCB_SWAP_PAD_GROUP_INVALID", "The declared endpoints must carry the same non-empty PCB pin-swap ID before native pair registration.", new
                        {
                            source_unique_id = uid,
                            left_pad = leftEndpoint.Pin,
                            right_pad = rightEndpoint.Pin,
                            left_group = leftGroup,
                            right_group = rightGroup
                        });
                    var leftExisting = PCB.IPCB_PinPairsManagerHelper.GetPinPairOf(nativeManager, left);
                    var rightExisting = PCB.IPCB_PinPairsManagerHelper.GetPinPairOf(nativeManager, right);
                    PCB.IPCB_PinPair nativePair;
                    if (leftExisting is null && rightExisting is null)
                    {
                        var pins = Altium.Dxp.Interfaces.DxpImports.GetDotNetHelperFactory().CreateInterfaceListAdapter();
                        pins.Add(left);
                        pins.Add(right);
                        nativePair = nativeManager.Internal_CreateFromPins(pins.AsInterfaceList()) as PCB.IPCB_PinPair ?? throw new ApiException(422, "NATIVE_PIN_PAIR_CREATE_FAILED", "Altium returned no native pin-pair object for the exact declared PCB pads.", new
                        {
                            source_unique_id = uid,
                            left_pad = leftEndpoint.Pin,
                            right_pad = rightEndpoint.Pin,
                            list_authority = "RT_InterfaceListAdapter.AsInterfaceList passed to IPCB_PinPairsManager.Internal_CreateFromPins(Object)"
                        });
                        nativePair.Rebuild();
                        manager.InvalidateAll();
                        changes.Add(new JsonObject { { "source_unique_id", uid }, { "field", "native_pin_pair" }, { "from", null }, { "to", NativePinPairEvidence(nativePair) } });
                    }
                    else
                    {
                        if (leftExisting is null || rightExisting is null)
                            throw new ApiException(422, "NATIVE_PIN_PAIR_MEMBERSHIP_PARTIAL", "Only one declared endpoint belongs to a native board pin pair.", new
                            {
                                source_unique_id = uid,
                                left_pad = leftEndpoint.Pin,
                                right_pad = rightEndpoint.Pin
                            });
                        nativePair = leftExisting;
                    }
                    _ = RequireExactNativePinPair(nativeManager, left, right, uid, plan);
                }
            }
            EnsurePcbDifferentialPairObjects(board, server, plan, changes);
        }
        finally { server.PostProcess(); }
        if (changes.Count > 0)
        {
            document.SetModified(true);
            using (EtchSelfWriteGuard.BeginSelfSave())
                document.DoSafeFileSave("");
            EtchSelfWriteGuard.Note(context.PcbPath);
            if (document.GetModified())
                throw new ApiException(422, "PCB_SWAP_METADATA_SAVE_FAILED", "The PcbDoc remained modified after native swap metadata save.");
        }
        return changes;
    }

    private static void EnsurePcbDifferentialPairObjects(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject plan, JsonArray changes)
    {
        var contracts = plan["differential_pair_contracts"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        if (contracts.Length == 0)
            return;
        var objects = PcbRuleActions.Objects(board);
        var nets = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>().ToDictionary(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase);
        var existing = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject")).Cast<PCB.IPCB_DifferentialPair>().ToList();
        foreach (var wanted in contracts.SelectMany(value => new[] { value["source_pair"]!.AsObject(), value["target_pair"]!.AsObject() }).GroupBy(value => PairKey(value), StringComparer.OrdinalIgnoreCase).Select(value => value.First()))
        {
            var positiveName = wanted["positive_net"]!.GetValue<string>();
            var negativeName = wanted["negative_net"]!.GetValue<string>();
            if (!nets.TryGetValue(positiveName, out var positive) || !nets.TryGetValue(negativeName, out var negative))
                throw new ApiException(422, "PCB_DIFFERENTIAL_PAIR_NET_MISSING", $"{positiveName}/{negativeName}");
            var matches = existing.Where(value => { var raw = (RTP.IPCB_DifferentialPair)(object)value; return string.Equals(raw.GetState_PositiveNet()?.GetState_Name(), positiveName, StringComparison.OrdinalIgnoreCase) && string.Equals(raw.GetState_NegativeNet()?.GetState_Name(), negativeName, StringComparison.OrdinalIgnoreCase); }).ToArray();
            if (matches.Length > 1)
                throw new ApiException(422, "PCB_DIFFERENTIAL_PAIR_AMBIGUOUS", $"{positiveName}/{negativeName}", new
                {
                    count = matches.Length
                });
            if (matches.Length == 1)
                continue;
            var pair = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_DifferentialPair ?? throw new ApiException(422, "PCB_DIFFERENTIAL_PAIR_CREATE_FAILED", $"{positiveName}/{negativeName}");
            var name = DifferentialPairName(positiveName, negativeName);
            pair.SetState_Name(name);
            pair.SetState_UniqueID("etch:" + ProviderDocuments.QualifiedHash(new JsonObject { { "positive_net", positiveName }, { "negative_net", negativeName } })[7..15]);
            PCB.IPCB_DifferentialPairHelper.SetState_PositiveNet(pair, positive);
            PCB.IPCB_DifferentialPairHelper.SetState_NegativeNet(pair, negative);
            board.AddPCBObject(pair);
            existing.Add(pair);
            changes.Add(new JsonObject { { "field", "native_differential_pair" }, { "from", null }, { "to", new JsonObject { { "name", name }, { "positive_net", positiveName }, { "negative_net", negativeName } } }, { "authority", "native IPCB_DifferentialPair object materialized from the compiled pair contract" } });
        }
    }

    private static string PairKey(JsonObject value) => value["positive_net"]!.GetValue<string>() + "\n" + value["negative_net"]!.GetValue<string>();
    private static string DifferentialPairName(string positive, string negative)
    {
        static string Trim(string value, string suffix) => value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? value[..^suffix.Length] : value;
        var a = Trim(Trim(positive, "_P"), "+");
        var b = Trim(Trim(negative, "_N"), "-");
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) && a.Length > 0 ? a : "ETCH_DP_" + ProviderDocuments.QualifiedHash(new JsonObject { { "positive", positive }, { "negative", negative } })[7..15];
    }

    private static PCB.IPCB_PinPair RequireExactNativePinPair(PCB.IPCB_PinPairsManager manager, PCB.IPCB_Pad left, PCB.IPCB_Pad right, string sourceUid, JsonObject plan)
    {
        var leftPair = PCB.IPCB_PinPairsManagerHelper.GetPinPairOf(manager, left);
        var rightPair = PCB.IPCB_PinPairsManagerHelper.GetPinPairOf(manager, right);
        if (leftPair is null || rightPair is null)
            throw new ApiException(422, "NATIVE_PIN_PAIR_NOT_REGISTERED", "The PCB-specific swap endpoints are not both registered in Altium's native board pin-pairs manager.", new
            {
                source_unique_id = sourceUid,
                left_pad = left.GetState_Name() ?? "",
                right_pad = right.GetState_Name() ?? "",
                left_registered = leftPair is not null,
                right_registered = rightPair is not null
            });
        var authorized = plan["authorized_pad_net_set"]!.AsArray().OfType<JsonObject>().ToArray();
        var expectedPads = authorized.Select(value => value["pad_unique_id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var expectedNets = authorized.Select(value => value["net"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var endpointIds = new HashSet<string>(new[] { left.GetState_UniqueId() ?? "", right.GetState_UniqueId() ?? "" }, StringComparer.OrdinalIgnoreCase);
        if (!endpointIds.IsSubsetOf(expectedPads))
            throw new ApiException(422, "NATIVE_PIN_PAIR_ENDPOINT_UNAUTHORIZED", "Declared native pair endpoints are absent from the immutable authorized pad/net set.", new
            {
                source_unique_id = sourceUid,
                endpoint_ids = endpointIds.Order(StringComparer.Ordinal).ToArray(),
                authorized_pad_ids = expectedPads.Order(StringComparer.Ordinal).ToArray()
            });
        ValidateExactNativePinPairTopology(leftPair, expectedPads, expectedNets, sourceUid, "left");
        ValidateExactNativePinPairTopology(rightPair, expectedPads, expectedNets, sourceUid, "right");
        if (!JsonNode.DeepEquals(NativePinPairEvidence(leftPair), NativePinPairEvidence(rightPair)))
            throw new ApiException(422, "NATIVE_PIN_PAIR_ENDPOINT_TOPOLOGY_SPLIT", "The declared endpoints resolve to different native board pin-pair topologies.", new
            {
                source_unique_id = sourceUid,
                left_pair = NativePinPairEvidence(leftPair),
                right_pair = NativePinPairEvidence(rightPair)
            });
        return leftPair;
    }

    private static void ValidateExactNativePinPairTopology(PCB.IPCB_PinPair pair, HashSet<string> expectedPads, HashSet<string> expectedNets, string sourceUid, string side)
    {
        var primitives = Enumerable.Range(0, pair.GetState_PrimitivesCount()).Select(index => PCB.IPCB_PinPairHelper.GetPrimitives(pair, index)).Where(value => value is not null).Cast<PCB.IPCB_Primitive>().ToArray();
        var pads = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")).Select(value => value.GetState_UniqueId() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var connections = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eConnectionObject")).ToArray();
        var components = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).ToArray();
        var other = primitives.Where(value => value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject") && value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eConnectionObject") && value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).ToArray();
        var connectionNets = connections.Select(RoomActions.NetName).Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (primitives.Length != expectedPads.Count + expectedNets.Count + 1 || !pads.SetEquals(expectedPads) || connections.Length != expectedNets.Count || !connectionNets.SetEquals(expectedNets) || components.Length != 1 || other.Length != 0)
            throw new ApiException(422, "NATIVE_PIN_PAIR_TOPOLOGY_MISMATCH", "Altium's native board pin-pair topology does not exactly match the hash-bound authorized pad/net subgraph.", new
            {
                source_unique_id = sourceUid,
                side,
                expected_pad_unique_ids = expectedPads.Order(StringComparer.Ordinal).ToArray(),
                expected_nets = expectedNets.Order(StringComparer.Ordinal).ToArray(),
                actual = NativePinPairEvidence(pair)
            });
    }

    private static HashSet<string> NativePinPairIds(PCB.IPCB_PinPair pair) => Enumerable.Range(0, pair.GetState_PrimitivesCount()).Select(index => PCB.IPCB_PinPairHelper.GetPrimitives(pair, index)?.GetState_UniqueId() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
    private static JsonObject NativePinPairEvidence(PCB.IPCB_PinPair pair)
    {
        var primitives = new JsonArray();
        for (var index = 0; index < pair.GetState_PrimitivesCount(); index++)
        {
            var primitive = PCB.IPCB_PinPairHelper.GetPrimitives(pair, index);
            primitives.Add(primitive is null ? new JsonObject { { "index", index }, { "missing", true } } : new JsonObject { { "index", index }, { "unique_id", primitive.GetState_UniqueId() ?? "" }, { "object_id", ((PCB.TObjectId)primitive.Internal_GetState_ObjectID()).ToString() }, { "runtime_type", primitive.GetType().FullName ?? "" }, { "display_name", pair.GetPinPairItemDisplayName(primitive) ?? "" }, { "net_name", RoomActions.NetName(primitive) } });
        }
        return new JsonObject { { "name", pair.GetState_Name() ?? "" }, { "primitive_count", pair.GetState_PrimitivesCount() }, { "primitive_unique_ids", new JsonArray(NativePinPairIds(pair).Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()) }, { "primitives", primitives } };
    }

    private static void ConfigureSwapUpdateMethod(IProject project, string? updateMethod, JsonElement[] operations)
    {
        if (!operations.Any(value => Required(value, "kind") == "swap"))
            return;
        if (updateMethod != "net-label")
            throw new ApiException(422, "SCHEMATIC_UPDATE_METHOD_INVALID", updateMethod ?? "missing");
        if (project.DM_GetPinSwapBy_Netlabel() && project.DM_GetPinSwapBy_Pin() == false)
            return;
        project.DM_SetPinSwapBy_Netlabel(true);
        project.DM_SetPinSwapBy_Pin(false);
        var document = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", project.DM_ProjectFullPath());
        document.SetModified(true);
    }

    private static JsonArray NetState(IDocument flat)
    {
        var members = new SortedDictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < flat.DM_PartCount(); i++)
            if (flat.Internal_DM_Parts(i) is IPart part)
                for (var p = 0; p < part.DM_PinCount(); p++)
                    if (part.Internal_DM_Pins(p) is INetItem pin)
                    {
                        var key = PartStableId(part) + $"/part/{pin.DM_PartID()}/pin/" + (pin.DM_PinNumber() ?? "");
                        if (!members.TryAdd(key, pin.DM_NetName() ?? ""))
                            throw new ApiException(422, "NETLIST_MEMBER_IDENTITY_COLLISION", key);
                    }
        return new JsonArray(members.Select(pair => (JsonNode?)new JsonObject { { "member", pair.Key }, { "net", pair.Value } }).ToArray());
    }
    private static JsonArray Delta(JsonArray before, JsonArray after)
    {
        var a = before.OfType<JsonObject>().ToDictionary(v => v["member"]!.GetValue<string>(), v => v["net"]!.GetValue<string>(), StringComparer.Ordinal);
        var b = after.OfType<JsonObject>().ToDictionary(v => v["member"]!.GetValue<string>(), v => v["net"]!.GetValue<string>(), StringComparer.Ordinal);
        return new JsonArray(a.Keys.Union(b.Keys, StringComparer.Ordinal).Where(key => a.GetValueOrDefault(key) != b.GetValueOrDefault(key)).Order(StringComparer.Ordinal).Select(key => (JsonNode?)new JsonObject { { "member", key }, { "from_net", a.GetValueOrDefault(key) ?? "" }, { "to_net", b.GetValueOrDefault(key) ?? "" } }).ToArray());
    }
    private static JsonArray CanonicalDelta(IEnumerable<JsonElement> values) => new(values.Select(value => { JsonFields.Only(value, "netlist delta", "member", "from_net", "to_net"); return (JsonNode?)new JsonObject { { "member", Required(value, "member") }, { "from_net", JsonFields.String(value, "from_net") ?? "" }, { "to_net", JsonFields.String(value, "to_net") ?? "" } }; }).OrderBy(value => value!["member"]!.GetValue<string>(), StringComparer.Ordinal).ToArray());
    private static JsonArray CanonicalDelta(JsonElement[] values) => CanonicalDelta((IEnumerable<JsonElement>)values);

    private static LinkSnapshot LinkState(NativeContext context)
    {
        var schematic = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<string>();
        foreach (var group in context.Mirror["parts"]!.AsArray().OfType<JsonObject>().Where(part => part["source_unique_id"]!.GetValue<string>().Length > 0).GroupBy(part => part["source_unique_id"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var names = group.Select(part => part["designator"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length != 1)
                issues.Add($"schematic UID {group.Key} has conflicting designators: {string.Join(",", names)}");
            else
                schematic[group.Key] = names[0];
        }
        var pcbRows = PcbLinkRows(context.PcbPath);
        foreach (var group in pcbRows.Where(row => row.Uid.Length > 0).GroupBy(row => row.Uid, StringComparer.OrdinalIgnoreCase))
            if (group.Count() != 1)
                issues.Add($"PCB UID {group.Key} occurs {group.Count()} times");
        var pcb = pcbRows.Where(row => row.Uid.Length > 0).GroupBy(row => row.Uid, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Designator, StringComparer.OrdinalIgnoreCase);
        foreach (var uid in schematic.Keys.Except(pcb.Keys, StringComparer.OrdinalIgnoreCase))
            issues.Add($"schematic UID {uid} has no PCB link");
        foreach (var uid in pcb.Keys.Except(schematic.Keys, StringComparer.OrdinalIgnoreCase))
            issues.Add($"PCB UID {uid} has no schematic link");
        var links = schematic.Keys.Intersect(pcb.Keys, StringComparer.OrdinalIgnoreCase).ToDictionary(uid => uid, uid => (Designator: schematic[uid], PcbDesignator: pcb[uid]), StringComparer.OrdinalIgnoreCase);
        return new(links, issues.Order(StringComparer.Ordinal).ToArray());
    }
    private static void RequireCompleteLinks(LinkSnapshot snapshot)
    {
        if (snapshot.Issues.Length > 0)
            throw new ApiException(422, "COMPONENT_LINK_STATE_INCOMPLETE", "Native PCB-schematic stable link state is incomplete or ambiguous.", snapshot.Issues);
    }
    private static void VerifyLinks(LinkSnapshot before, LinkSnapshot after, JsonElement[] operations)
    {
        RequireCompleteLinks(after);
        if (!before.Links.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(after.Links.Keys))
            throw new ApiException(422, "COMPONENT_LINK_SET_CHANGED", "PCB-schematic stable link set changed during annotation/swap apply.");
        var annotations = operations.Where(op => Required(op, "kind") == "annotate").ToDictionary(op => Required(op, "source_unique_id"), op => (From: Required(op, "from"), To: Required(op, "to")), StringComparer.OrdinalIgnoreCase);
        // Each side is compared with its own expected value, never with the other side's: the schematic side is
        // the full physical part designator (multipart: "U1A"), the PCB side the component designator ("U1").
        // An unannotated component keeps its exact before link; an annotated one has the natively verified
        // `from` designator replaced by `to` on each side, keeping that side's native suffix (U1A -> U9A, U1 -> U9).
        var mismatch = AnnotationLinkCore.FirstMismatch(
            before.Links.ToDictionary(pair => pair.Key, pair => new AnnotationLinkCore.Link(pair.Value.Designator, pair.Value.PcbDesignator), StringComparer.OrdinalIgnoreCase),
            after.Links.ToDictionary(pair => pair.Key, pair => new AnnotationLinkCore.Link(pair.Value.Designator, pair.Value.PcbDesignator), StringComparer.OrdinalIgnoreCase),
            annotations);
        if (mismatch is not null)
            throw new ApiException(422, "COMPONENT_LINK_MISMATCH", mismatch.Uid, new
            {
                expected = mismatch.ExpectedSchematic,
                expected_pcb = mismatch.ExpectedPcb,
                schematic = mismatch.Schematic,
                pcb = mismatch.Pcb
            });
    }

    private static JsonArray PcbFlags(string path) => new(PcbLinkRows(path).Select(row => (JsonNode?)new JsonObject { { "source_unique_id", row.Uid }, { "source_designator", row.SourceDesignator }, { "designator", row.Designator }, { "enable_pin_swapping", row.PinSwap }, { "enable_part_swapping", row.PartSwap } }).ToArray());
    private static PcbLink[] PcbLinkRows(string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        var rows = new List<PcbLink>();
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                    continue;
                var c = (PCB.IPCB_Component)value;
                rows.Add(new(StableUid(c.GetState_SourceUniqueId()), c.GetState_SourceDesignator() ?? "", PCB.IPCB_ComponentHelper.GetState_Name(c)?.GetState_Text() ?? "", c.GetState_EnablePinSwapping(), c.GetState_EnablePartSwapping()));
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return rows.OrderBy(row => row.Uid, StringComparer.Ordinal).ToArray();
    }

    private static JsonArray CachedPcbPadRows(string path, string pcbSha, string providerFingerprint)
    {
        var key = pcbSha + "|" + providerFingerprint;
        if (PadStateCache.TryGetValue(key, out var cached))
            return (JsonArray)cached.DeepClone();
        var observed = PcbPadOwnerRows(path);
        PadStateCache[key] = (JsonArray)observed.DeepClone();
        return observed;
    }

    private static PcbPadState[] BoardPadStates(JsonArray rows)
    {
        var pads = rows.OfType<JsonObject>().Where(value => value["kind"] is null || value["kind"]?.GetValue<string>() == "pad").Select(value => new PcbPadState(value["pad_unique_id"]?.GetValue<string>() ?? "", value["pad_name"]?.GetValue<string>() ?? "", value["net"]?.GetValue<string>() ?? "", value["routed_or_plane_connected"]?.GetValue<bool>() == true)).OrderBy(value => value.UniqueId, StringComparer.Ordinal).ToArray();
        if (pads.Any(value => string.IsNullOrWhiteSpace(value.UniqueId)))
            throw new ApiException(422, "PCB_PAD_IDENTITY_MISSING", "Board-wide pad state contains a pad without a stable native UniqueID.");
        if (pads.Select(value => value.UniqueId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != pads.Length)
            throw new ApiException(422, "PCB_PAD_IDENTITY_AMBIGUOUS", "Board-wide pad state contains duplicate native UniqueIDs.");
        return pads;
    }

    private static PcbPadState[] NativeBoardPadStates(string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var routed = RoutedNetNames(board);
        var pads = new List<PcbPadState>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    continue;
                var pad = (PCB.IPCB_Pad)value;
                var net = pad.GetState_Net()?.GetState_Name() ?? "";
                pads.Add(new PcbPadState(pad.GetState_UniqueId() ?? "", pad.GetState_Name() ?? "", net, net.Length > 0 && routed.Contains(net)));
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        var rows = new JsonArray(pads.Select(value => (JsonNode?)PadNode(value)).ToArray());
        return BoardPadStates(new JsonArray(rows.OfType<JsonObject>().Select(value => (JsonNode?)new JsonObject { { "kind", "pad" }, { "pad_unique_id", value["pad_unique_id"]!.DeepClone() }, { "pad_name", value["pad_name"]!.DeepClone() }, { "net", value["net"]!.DeepClone() }, { "routed_or_plane_connected", value["routed_or_plane_connected"]!.DeepClone() } }).ToArray()));
    }

    private static Dictionary<string, PcbPadState> PcbPadStateMap(JsonArray rows) => BoardPadStates(rows).ToDictionary(value => value.UniqueId, StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, PcbPadState> PcbPadStateMap(string path) => NativeBoardPadStates(path).ToDictionary(value => value.UniqueId, StringComparer.OrdinalIgnoreCase);
    private static JsonObject PadNode(PcbPadState value) => new() { { "pad_unique_id", value.UniqueId }, { "pad_name", value.Name }, { "net", value.Net }, { "routed_or_plane_connected", value.RoutedOrPlaneConnected } };

    private static JsonArray PcbPadOwnerRows(string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var routedNets = RoutedNetNames(board);
        var rows = new List<JsonObject>();
        var ownedPadIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in PcbComponents(board, path))
        {
            var ownerId = component.GetState_UniqueId() ?? "";
            var ownerSourceId = component.GetState_SourceUniqueId() ?? "";
            var ownerSourceDesignator = component.GetState_SourceDesignator() ?? "";
            var ownerDesignator = PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "";
            var ownerUnion = component.GetState_UnionIndex();
            rows.Add(new JsonObject { { "kind", "component" }, { "unique_id", ownerId }, { "source_unique_id", ownerSourceId }, { "designator", ownerDesignator }, { "union_index", ownerUnion } });
            foreach (var pad in ComponentPads(board, component, path))
            {
                var padId = pad.GetState_UniqueId() ?? "";
                ownedPadIds.Add(padId);
                var net = pad.GetState_Net()?.GetState_Name() ?? "";
                rows.Add(new JsonObject { { "kind", "pad" }, { "pad_unique_id", padId }, { "pad_name", pad.GetState_Name() ?? "" }, { "net", net }, { "routed_or_plane_connected", net.Length > 0 && routedNets.Contains(net) }, { "locked", !pad.GetState_Moveable() }, { "pad_union_index", pad.GetState_UnionIndex() }, { "owner_part_id", pad.GetState_OwnerPart_ID() }, { "swap_id_pad", pad.GetState_SwapID_Pad() ?? "" }, { "swap_id_part", pad.GetState_SwapID_Part() ?? "" }, { "swapped_pad_name", pad.GetState_SwappedPadName() ?? "" }, { "owner_unique_id", ownerId }, { "owner_source_unique_id", ownerSourceId }, { "owner_source_designator", ownerSourceDesignator }, { "owner_designator", ownerDesignator }, { "owner_union_index", ownerUnion }, { "ownership_authority", "native IPCB_Component.Internal_Getstate_PadByName identity" }, { "swap_metadata_authority", "native IPCB_Pad swap-ID and owner-part state" } });
            }
        }
        var boardIterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            boardIterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(boardIterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(boardIterator))
            {
                if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    continue;
                var pad = (PCB.IPCB_Pad)value;
                var padId = pad.GetState_UniqueId() ?? "";
                if (ownedPadIds.Contains(padId))
                    continue;
                var net = pad.GetState_Net()?.GetState_Name() ?? "";
                rows.Add(new JsonObject { { "kind", "pad" }, { "pad_unique_id", padId }, { "pad_name", pad.GetState_Name() ?? "" }, { "net", net }, { "routed_or_plane_connected", net.Length > 0 && routedNets.Contains(net) }, { "locked", !pad.GetState_Moveable() }, { "pad_union_index", pad.GetState_UnionIndex() }, { "owner_part_id", pad.GetState_OwnerPart_ID() }, { "swap_id_pad", pad.GetState_SwapID_Pad() ?? "" }, { "swap_id_part", pad.GetState_SwapID_Part() ?? "" }, { "swapped_pad_name", pad.GetState_SwappedPadName() ?? "" }, { "owner_unique_id", "" }, { "owner_source_unique_id", "" }, { "owner_source_designator", "" }, { "owner_designator", "" }, { "owner_union_index", -1 }, { "ownership_authority", "native component group and pad-name ownership lookups returned no owner" }, { "swap_metadata_authority", "native IPCB_Pad swap-ID and owner-part state" } });
            }
        }
        finally { var owned = boardIterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return new JsonArray(rows.OrderBy(row => row["kind"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(row => row["unique_id"]?.GetValue<string>() ?? row["pad_unique_id"]?.GetValue<string>() ?? "", StringComparer.Ordinal).Select(row => (JsonNode?)row).ToArray());
    }

    private static PCB.IPCB_Component[] PcbComponents(PCB.IPCB_Board board, string path)
    {
        var result = new List<PCB.IPCB_Component>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                    result.Add((PCB.IPCB_Component)value);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result.OrderBy(value => StableUid(value.GetState_SourceUniqueId()), StringComparer.Ordinal).ToArray();
    }

    private static PCB.IPCB_Pad[] ComponentPads(PCB.IPCB_Board board, PCB.IPCB_Component component, string path)
    {
        var boardPads = new List<PCB.IPCB_Pad>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    boardPads.Add((PCB.IPCB_Pad)value);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return boardPads.Where(pad => { var candidate = component.Internal_Getstate_PadByName(pad.GetState_Name() ?? "") as PCB.IPCB_Pad; if (candidate is null) return false; var candidateId = candidate.GetState_UniqueId() ?? ""; var padId = pad.GetState_UniqueId() ?? ""; return ReferenceEquals(candidate, pad) || (candidateId.Length > 0 && candidateId.Equals(padId, StringComparison.OrdinalIgnoreCase)); }).OrderBy(pad => pad.GetState_UniqueId(), StringComparer.Ordinal).ToArray();
    }

    private static HashSet<string> RoutedNetNames(PCB.IPCB_Board board)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var routedKinds = new HashSet<int> { (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eFillObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject"), (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject") };
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "");
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (!routedKinds.Contains(value.Internal_GetState_ObjectID()) || value is not PCB.IPCB_Primitive primitive)
                    continue;
                var net = primitive.Internal_GetState_Net() as PCB.IPCB_Net;
                var name = net?.GetState_Name();
                if (!string.IsNullOrWhiteSpace(name))
                    result.Add(name);
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result;
    }

    private static JsonArray VerifySwapPadNetGuard(Dictionary<string, PcbPadState> before, Dictionary<string, PcbPadState> after, JsonObject plan)
    {
        if (!before.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(after.Keys))
            throw new ApiException(422, "PCB_SWAP_PAD_SET_CHANGED", "Native swap created or deleted a board pad.", new
            {
                before = before.Keys.Order(StringComparer.Ordinal).ToArray(),
                after = after.Keys.Order(StringComparer.Ordinal).ToArray()
            });
        var changed = before.Keys.Where(id => !before[id].Net.Equals(after[id].Net, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToArray();
        var changedSet = changed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new JsonArray();
        var authorizedGlobal = plan["authorized_pad_net_set"]!.AsArray().OfType<JsonObject>().Select(value => value["pad_unique_id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (changed.Any(id => !authorizedGlobal.Contains(id)))
            throw new ApiException(422, "PCB_SWAP_UNAUTHORIZED_PAD_NET_CHANGE", "A pad outside the immutable plan authorization changed net.", new
            {
                changed,
                authorized = authorizedGlobal.Order(StringComparer.Ordinal).ToArray()
            });
        foreach (var swap in plan["authorized_swaps"]!.AsArray().OfType<JsonObject>())
        {
            var leftNet = swap["left_net"]!.GetValue<string>();
            var rightNet = swap["right_net"]!.GetValue<string>();
            var authorized = swap["authorized_pads"]!.AsArray().OfType<JsonObject>().Select(value => value["pad_unique_id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var pairChanges = changed.Where(id => authorized.Contains(id) && ((before[id].Net.Equals(leftNet, StringComparison.OrdinalIgnoreCase) && after[id].Net.Equals(rightNet, StringComparison.OrdinalIgnoreCase)) || (before[id].Net.Equals(rightNet, StringComparison.OrdinalIgnoreCase) && after[id].Net.Equals(leftNet, StringComparison.OrdinalIgnoreCase)))).ToArray();
            if (pairChanges.Length != 2 || pairChanges.Count(id => before[id].Net.Equals(leftNet, StringComparison.OrdinalIgnoreCase)) != 1 || pairChanges.Count(id => before[id].Net.Equals(rightNet, StringComparison.OrdinalIgnoreCase)) != 1)
                throw new ApiException(422, "PCB_SWAP_NET_REASSIGNMENT_MISMATCH", "Exactly two authorized pads must mutually exchange the declared nets.", new
                {
                    pair_key = swap["pair_key"]?.GetValue<string>(),
                    left_net = leftNet,
                    right_net = rightNet,
                    pair_changes = pairChanges,
                    all_changes = changed
                });
            foreach (var id in pairChanges)
                if (!consumed.Add(id))
                    throw new ApiException(422, "PCB_SWAP_PAD_CHANGE_REUSED", id);
            result.Add(new JsonObject { { "pair_key", swap["pair_key"]!.DeepClone() }, { "source_unique_id", swap["source_unique_id"]!.DeepClone() }, { "left_net", leftNet }, { "right_net", rightNet }, { "pad_changes", new JsonArray(pairChanges.Order(StringComparer.Ordinal).Select(id => (JsonNode?)new JsonObject { { "pad_unique_id", id }, { "pad_name_before", before[id].Name }, { "pad_name_after", after[id].Name }, { "from_net", before[id].Net }, { "to_net", after[id].Net } }).ToArray()) } });
        }
        if (!consumed.SetEquals(changedSet))
            throw new ApiException(422, "PCB_SWAP_UNEXPLAINED_PAD_NET_CHANGE", "The board-wide pad/net delta was not exactly consumed by the declared swap pairs.", new
            {
                changed,
                consumed = consumed.Order(StringComparer.Ordinal).ToArray()
            });
        return result;
    }

    private static JsonObject SwapFixtureHealth(NativeContext context, JsonElement[] operations, string? updateMethod, JsonObject plan)
    {
        var swaps = operations.Where(value => Required(value, "kind") == "swap").ToArray();
        if (swaps.Length == 0)
            return new JsonObject { { "status", "not-applicable" } };
        var pairMode = swaps.Any(value => Required(value, "mode") == "pair");
        var uids = swaps.Select(value => Required(value, "source_unique_id")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var endpointKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var swap in swaps)
        {
            var uid = Required(swap, "source_unique_id");
            foreach (var pair in Array(swap, "pin_pairs"))
            {
                var left = Endpoint(pair, "left");
                var right = Endpoint(pair, "right");
                endpointKeys.Add($"{uid}/{left.PartId}/{left.Pin}");
                endpointKeys.Add($"{uid}/{right.PartId}/{right.Pin}");
            }
        }
        var parts = new JsonArray(context.Mirror["parts"]!.AsArray().OfType<JsonObject>().Where(value => uids.Contains(value["source_unique_id"]!.GetValue<string>())).Select(value => (JsonNode?)value.DeepClone()).ToArray());
        var selectedPins = parts.OfType<JsonObject>().SelectMany(part => part["pins"]!.AsArray().OfType<JsonObject>().Select(pin => (Part: part, Pin: pin))).Where(value => endpointKeys.Contains($"{value.Part["source_unique_id"]!.GetValue<string>()}/{value.Pin["part_id"]!.GetValue<int>()}/{value.Pin["number"]!.GetValue<string>()}")).ToArray();
        var pads = (JsonArray)plan["authorized_pad_net_set"]!.DeepClone();
        var padIds = pads.OfType<JsonObject>().Select(value => value["pad_unique_id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ownerRows = context.Mirror["pcb_pad_owner_readback"]!.AsArray().OfType<JsonObject>().Where(value => value["kind"]?.GetValue<string>() == "pad" && padIds.Contains(value["pad_unique_id"]?.GetValue<string>() ?? "")).ToArray();
        var targetRows = ownerRows.Where(value => uids.Contains(StableUid(value["owner_source_unique_id"]?.GetValue<string>()))).ToArray();
        var groupField = pairMode ? "pair_swap_id" : "pin_swap_id";
        var links = LinkState(context);
        var linksResolved = links.Issues.Length == 0;
        var groupsAdvertised = selectedPins.Length == endpointKeys.Count && selectedPins.All(value => !string.IsNullOrWhiteSpace(value.Pin[groupField]?.GetValue<string>()));
        var expectedGroups = selectedPins.Select(value => value.Pin[groupField]?.GetValue<string>() ?? "").Where(value => value.Length > 0).ToHashSet(StringComparer.Ordinal);
        var pcbGroupsAdvertised = pairMode ? targetRows.Length == endpointKeys.Count : targetRows.Length == endpointKeys.Count && targetRows.All(value => expectedGroups.Contains(value["swap_id_pad"]?.GetValue<string>() ?? ""));
        var padMappingComplete = targetRows.Length == endpointKeys.Count && targetRows.All(row => { var name = row["pad_name"]?.GetValue<string>() ?? ""; var pin = selectedPins.SingleOrDefault(value => value.Pin["number"]!.GetValue<string>().Equals(name, StringComparison.OrdinalIgnoreCase)); return pin.Pin is not null && row["owner_part_id"]?.GetValue<int>() == PcbOwnerPartId(pin.Pin["part_id"]!.GetValue<int>()); });
        var targetNetTopology = new JsonArray(selectedPins.Select(value => CompiledNetTopology(context.Flattened, value.Part["source_unique_id"]!.GetValue<string>(), value.Pin)).OrderBy(value => value["net"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
        var nativePairObjects = PcbDifferentialPairEvidence(context.PcbPath, plan);
        var nativePairObjectsComplete = !pairMode || nativePairObjects.Count == plan["differential_pair_contracts"]!.AsArray().Count * 2;
        var labelsPresent = selectedPins.Length == endpointKeys.Count && selectedPins.All(value => CompiledNetHasExplicitLabel(context.Flattened, value.Pin["net"]?.GetValue<string>() ?? ""));
        var twoEndedTargetNets = targetNetTopology.Count == endpointKeys.Count && targetNetTopology.OfType<JsonObject>().All(value => value["pin_count"]!.GetValue<int>() == 2 && value["remote_component_count"]!.GetValue<int>() == 1 && value["target_pin_count"]!.GetValue<int>() == 1);
        var ownershipConfirmed = ownerRows.Length == padIds.Count && ownerRows.All(value => !string.IsNullOrWhiteSpace(value["owner_unique_id"]?.GetValue<string>()) && !string.IsNullOrWhiteSpace(value["owner_source_unique_id"]?.GetValue<string>()));
        var padsBound = pads.OfType<JsonObject>().All(value => !string.IsNullOrWhiteSpace(value["net"]?.GetValue<string>()));
        var padsUnrouted = pads.OfType<JsonObject>().All(value => value["routed_or_plane_connected"]?.GetValue<bool>() == false);
        var passed = linksResolved && groupsAdvertised && pcbGroupsAdvertised && padMappingComplete && labelsPresent && twoEndedTargetNets && ownershipConfirmed && padsBound && padsUnrouted && nativePairObjectsComplete;
        if (!passed)
            throw new ApiException(422, "SWAP_FIXTURE_HEALTH_FAILED", "The schematic-first swap fixture must expose explicit net labels, exactly two physical pins on each target net, compiled pin/pad nets, the declared swap or Pair Group, complete pad mapping and ownership, native differential-pair objects in pair mode, complete links, and unrouted pads before a native swap attempt.", new
            {
                pair_mode = pairMode,
                links_resolved = linksResolved,
                schematic_swap_groups_advertised = groupsAdvertised,
                pcb_swap_groups_advertised = pcbGroupsAdvertised,
                pcb_pad_mapping_complete = padMappingComplete,
                explicit_net_labels = labelsPresent,
                two_ended_target_nets = twoEndedTargetNets,
                target_net_topology = targetNetTopology,
                native_differential_pair_objects = nativePairObjects,
                native_differential_pair_objects_complete = nativePairObjectsComplete,
                ownership_confirmed = ownershipConfirmed,
                pads_bound = padsBound,
                pads_unrouted = padsUnrouted
            });
        return new JsonObject { { "status", "passed" }, { "pair_mode", pairMode }, { "schematic_update_method", updateMethod }, { "component_links_resolved", linksResolved }, { "schematic_swap_groups_advertised", groupsAdvertised }, { "pcb_swap_groups_advertised", pcbGroupsAdvertised }, { "pcb_pad_mapping_complete", padMappingComplete }, { "explicit_net_labels_present", labelsPresent }, { "two_ended_target_nets", twoEndedTargetNets }, { "target_net_topology", targetNetTopology }, { "native_differential_pair_objects", nativePairObjects }, { "typed_pad_ownership_confirmation", ownershipConfirmed }, { "ownership_authority", "native IPCB_Component.Internal_Getstate_PadByName identity + IPCB_Pad owner-part mapping" }, { "verification_level", plan["verification_level"]!.DeepClone() }, { "authorized_pad_count", pads.Count }, { "pads_net_bound", padsBound }, { "pads_unrouted", padsUnrouted }, { "parts", parts }, { "authorized_pads", pads } };
    }

    private static JsonArray PcbDifferentialPairEvidence(string pcbPath, JsonObject plan)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, pcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", pcbPath);
        var wanted = plan["differential_pair_contracts"]?.AsArray().OfType<JsonObject>().SelectMany(value => new[] { value["source_pair"]!.AsObject(), value["target_pair"]!.AsObject() }).Select(PairKey).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new JsonArray();
        foreach (var pair in PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject")).Cast<PCB.IPCB_DifferentialPair>())
        {
            var raw = (RTP.IPCB_DifferentialPair)(object)pair;
            var positive = raw.GetState_PositiveNet()?.GetState_Name() ?? "";
            var negative = raw.GetState_NegativeNet()?.GetState_Name() ?? "";
            if (wanted.Contains(positive + "\n" + negative))
                rows.Add(new JsonObject { { "name", pair.GetState_Name() ?? "" }, { "unique_id", pair.GetState_UniqueId() ?? "" }, { "positive_net", positive }, { "negative_net", negative } });
        }
        return new JsonArray(rows.OfType<JsonObject>().OrderBy(value => value["positive_net"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value.DeepClone()).ToArray());
    }

    private static JsonObject CompiledNetTopology(IDocument flattened, string sourceUniqueId, JsonObject targetPin)
    {
        var netName = targetPin["net"]?.GetValue<string>() ?? "";
        var endpoints = new JsonArray();
        var targetCount = 0;
        var remoteComponents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        INet? found = null;
        for (var index = 0; index < flattened.DM_NetCount(); index++)
            if (flattened.Internal_DM_Nets(index) is INet net && string.Equals(net.DM_NetName(), netName, StringComparison.OrdinalIgnoreCase))
            {
                found = net;
                break;
            }
        if (found is not null)
            for (var index = 0; index < found.DM_PinCount(); index++)
                if (found.Internal_DM_Pins(index) is INetItem pin)
                {
                    var component = StableUid(pin.DM_PartUniqueId() ?? "");
                    var number = pin.DM_PinNumber() ?? "";
                    var isTarget = component.Equals(StableUid(sourceUniqueId), StringComparison.OrdinalIgnoreCase) && pin.DM_PartID() == targetPin["part_id"]!.GetValue<int>() && number.Equals(targetPin["number"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
                    if (isTarget)
                        targetCount++;
                    else if (component.Length > 0)
                        remoteComponents.Add(component);
                    endpoints.Add(new JsonObject { { "component_source_unique_id", component }, { "designator", pin.DM_FullLogicalPartDesignator() ?? pin.DM_FullPhysicalPartDesignator() ?? "" }, { "part_id", pin.DM_PartID() }, { "pin", number }, { "target", isTarget } });
                }
        return new JsonObject { { "net", netName }, { "pin_count", found?.DM_PinCount() ?? 0 }, { "label_count", found?.DM_NetLabelCount() ?? 0 }, { "target_pin_count", targetCount }, { "remote_component_count", remoteComponents.Count }, { "endpoints", endpoints } };
    }

    private static bool CompiledNetHasExplicitLabel(IDocument flattened, string netName)
    {
        if (string.IsNullOrWhiteSpace(netName))
            return false;
        for (var index = 0; index < flattened.DM_NetCount(); index++)
            if (flattened.Internal_DM_Nets(index) is INet net && string.Equals(net.DM_NetName(), netName, StringComparison.OrdinalIgnoreCase))
                return net.DM_NetLabelCount() > 0;
        return false;
    }

    private static string[] Resources(IProject project, string projectPath, string pcbPath, bool physical) => new[] { projectPath, pcbPath }.Concat(PcbEcoActions.SchematicDocumentSources(project).Select(value => value.Path)).Concat(physical ? [Path.ChangeExtension(projectPath, ".Annotation")] : []).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    private static void RequireClean(IClient client, string[] resources)
    {
        var dirty = resources.Where(path => IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true).ToArray();
        if (dirty.Length > 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing annotation/swap apply with modified native documents.", dirty);
    }
    private static BackupEntry[] Backup(string[] resources)
    {
        var root = Path.Combine(Path.GetDirectoryName(resources[0])!, EtchSidecars.Backups, "annotation-swap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var result = new List<BackupEntry>();
        for (var i = 0; i < resources.Length; i++)
        {
            var path = resources[i];
            if (!File.Exists(path))
            {
                result.Add(new(path, false, null, null));
                continue;
            }
            var backup = Path.Combine(root, $"{i:D3}-{Path.GetFileName(path)}");
            File.Copy(path, backup, false);
            result.Add(new(path, true, backup, Hash(path)));
        }
        return result.ToArray();
    }
    private static void SaveModified(IClient client, IProject project, string[] resources, bool forceProjectSave)
    {
        foreach (var path in resources.Where(path => !path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)))
        {
            var doc = IClientHelper.GetDocumentByPath(client, path);
            if (doc?.GetModified() == true && !doc.DoSafeFileSave(""))
                throw new ApiException(422, "DOCUMENT_SAVE_REJECTED", path);
        }
        var projectDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", project.DM_ProjectFullPath());
        if (forceProjectSave)
            projectDocument.SetModified(true);
        if (projectDocument.GetModified() && !projectDocument.DoSafeFileSave(""))
            throw new ApiException(422, "PROJECT_SAVE_REJECTED", project.DM_ProjectFullPath());
    }
    private static void Reopen(IClient client, string[] resources)
    {
        foreach (var path in resources.Where(IsDesignDocument))
        {
            Close(client, path);
            var kind = path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) ? "PCB" : "SCH";
            if (IClientHelper.OpenDocument(client, kind, path) is null)
                throw new ApiException(422, "DOCUMENT_REOPEN_FAILED", path);
        }
    }
    private static void Rollback(IClient client, BackupEntry[] backups)
    {
        var projectPath = backups.Select(entry => entry.Path).Single(path => path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase));
        foreach (var path in backups.Select(entry => entry.Path))
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is not null)
                document.SetModified(false);
        }
        // Close every document through the client while its project is still open, and only then the
        // project. IWorkspace.DM_CloseProject over still-open documents that hold an executed in-memory
        // change removes them from the client, SCH/PCB server and EDP inventories, yet Altium keeps the
        // change for that path: reopening the same path (even after reloading the file) compiles the
        // changed netlist (test machine 2026-10-05, jobs in docs/MANAGED-API.md). Closing documents first unloads it.
        foreach (var path in backups.Select(entry => entry.Path).Where(path => !path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)))
            if (IClientHelper.GetDocumentByPath(client, path) is not null)
                Close(client, path);
        WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        foreach (var entry in backups)
        {
            if (entry.Existed)
                File.Copy(entry.BackupPath!, entry.Path, true);
            else if (File.Exists(entry.Path))
                File.Delete(entry.Path);
        }
        _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        foreach (var path in backups.Where(entry => entry.Existed).Select(entry => entry.Path).Where(IsDesignDocument))
        {
            var kind = path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) ? "PCB" : "SCH";
            _ = IClientHelper.OpenDocument(client, kind, path);
        }
    }
    private static JsonArray VerifyRestored(BackupEntry[] backups)
    {
        var rows = new JsonArray();
        foreach (var entry in backups)
        {
            var exists = File.Exists(entry.Path);
            var actual = exists ? Hash(entry.Path) : null;
            if (entry.Existed && (!exists || !actual!.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new ApiException(500, "ANNOTATION_SWAP_ROLLBACK_HASH_MISMATCH", entry.Path, new
                {
                    expected = entry.Sha256,
                    actual
                });
            if (!entry.Existed && exists)
                throw new ApiException(500, "ANNOTATION_SWAP_ROLLBACK_CREATED_FILE_REMAINS", entry.Path);
            rows.Add(new JsonObject { { "path", entry.Path }, { "existed", entry.Existed }, { "sha256", actual is null ? null : "sha256:" + actual } });
        }
        return rows;
    }
    private static bool IsDesignDocument(string path) => path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase);
    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 4; i++)
        {
            var doc = IClientHelper.GetDocumentByPath(client, path);
            if (doc is null)
                return;
            IClientHelper.CloseDocument(client, doc);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }
    private static PinEndpoint Endpoint(JsonElement pair, string name)
    {
        if (!pair.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "SWAP_ENDPOINT_REQUIRED", name);
        JsonFields.Only(value, $"swap {name} endpoint", "part_id", "pin");
        return new(RequiredInt(value, "part_id"), Required(value, "pin"));
    }
    private static int PcbOwnerPartId(int schematicPartId) => schematicPartId > 0 ? schematicPartId - 1 : throw new ApiException(422, "SCHEMATIC_PART_ID_INVALID", schematicPartId.ToString());
    private static JsonObject? PinByEndpoint(JsonObject[] pins, PinEndpoint endpoint) => pins.SingleOrDefault(pin => pin["part_id"]!.GetValue<int>() == endpoint.PartId && pin["number"]!.GetValue<string>().Equals(endpoint.Pin, StringComparison.OrdinalIgnoreCase));
    private static INetItem NativePin(INetItem[] pins, PinEndpoint endpoint) => pins.SingleOrDefault(pin => pin.DM_PartID() == endpoint.PartId && pin.DM_PinNumber().Equals(endpoint.Pin, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(422, "SWAP_PIN_MISSING", $"part {endpoint.PartId} pin {endpoint.Pin}");
    private static string MemberKey(string uid, JsonObject pin) => uid + $"/part/{pin["part_id"]!.GetValue<int>()}/pin/" + pin["number"]!.GetValue<string>();
    private static string PartStableId(IPart part) => StableUid(!string.IsNullOrWhiteSpace(part.DM_UniqueIdName()) ? part.DM_UniqueIdName() : !string.IsNullOrWhiteSpace(part.DM_SourceUniqueId()) ? part.DM_SourceUniqueId() : part.DM_UniqueId());
    private static string PartStableId(RT.IPart part) => StableUid(!string.IsNullOrWhiteSpace(part.DM_UniqueIdName()) ? part.DM_UniqueIdName() : !string.IsNullOrWhiteSpace(part.DM_SourceUniqueId()) ? part.DM_SourceUniqueId() : part.DM_UniqueId());
    private static string StableUid(string? value) => (value ?? "").Trim().TrimStart('\\');
    private static bool IsPhysicalAnnotation(JsonElement operation) => operation.ValueKind == JsonValueKind.Object && JsonFields.String(operation, "kind") == "annotate" && JsonFields.String(operation, "mode") == "physical";
    private static JsonObject Blocker(string code, string detail) => new() { { "code", code }, { "detail", detail } };
    private static JsonElement[] Array(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Array ? field.EnumerateArray().Select(item => item.Clone()).ToArray() : throw new ApiException(400, "ARRAY_REQUIRED", name);
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static int RequiredInt(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var result) && result > 0 ? result : throw new ApiException(400, "POSITIVE_INTEGER_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void RequireHash(string path, string expected)
    {
        if (expected.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            expected = expected[7..];
        var actual = Hash(path);
        if (expected.Length != 64 || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(expected.ToLowerInvariant()), System.Text.Encoding.ASCII.GetBytes(actual)))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
    }
    private static void Write(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private static string ProviderFingerprint() => ProviderDocuments.QualifiedHash(new JsonObject { { "provider", "org.etch.annotation-swap" }, { "version", Version }, { "native_assemblies", new JsonArray(typeof(ProjectHelper).Assembly.GetName().Name, typeof(ChangeServiceFactory).Assembly.GetName().Name) }, { "native_methods", new JsonArray("IDMObjectHelper.Part_SetOld/NewDesignator", "IChangeManager.CreateECO_ChangeObject(eModification_AnnotateComponent)", ReOverlay.Current?.Annotation?.PhysicalAnnotatorLabel ?? "overlay physical annotator", ReOverlay.Current?.Annotation?.GenerateEcoLabel ?? "overlay ECO generation", "IChangeManager.NormalizePinSwaps", "IChangeManager.ExecuteChanges(true)", "ProjectHelper.DoCompare(eCompareOnly)", "IDifferenceManager.Action_PerformECOs(true)", "IProcessLauncher.GetCommandState/SendMessage(PCB:PinSwap)", "IPCB_Component.SetState_EnablePinSwapping", "IPCB_Pad.SetState_SwapID_Pad", "IPCB_PinPairsManager.InvalidateAll", "IPCB_PinPairsManager.Internal_CreateFromPins(Object)", "IPCB_PinPairsManager.GetPinPairOf", "IPCB_PinPair.Rebuild", "IPCB_BoardIterator complete pad/net census", "IPCB_Board batch DRC") }, { "pad_verification", "PcbDoc-hash + exact-provider-keyed authorized set; full board-wide before/after pad/net guard; typed owner required" }, { "pcb_pin_swap_state", "transaction-scoped native PCB:PinSwap checked state plus component-specific EnablePinSwapping and exact schematic swap IDs projected to component-owned PCB pads; exact declared board pin topology created and persisted before execution" }, { "governed_modal_path", "IPhysicalAnnotator.Initialize may raise the exact fingerprint-bound Eco Annotation acknowledgement; in-process policy only" }, { "misleading_stub_excluded", "IChangeManager.DM_CreateECO_SwapPin throws NotImplementedException in the installed implementation" }, { "ui_automation", "governed physical-annotation acknowledgement plus operator-approved M-W5 computed-coordinate PCB canvas clicks only" } });
    private static string PolicyHash() => ProviderDocuments.QualifiedHash(new JsonObject { { "schema", "org.etch.annotation-swap-policy" }, { "version", Version }, { "minimum_approval_tier", "elevated" }, { "selection", "caller-declared-only" }, { "multipart_pin_identity", "source UID + part ID + pin number" }, { "expected_netlist_delta", "exact-derived two-net exchange contract for swaps" }, { "schematic_update_method", "net-label, explicit in plan and configured transactionally" }, { "native_semantics", "exact logical/physical annotation ECOs, NormalizePinSwaps, transaction-scoped PCB:PinSwap, PCB-specific component/pad swap configuration, exact native topology, native comparator propagation, and board-wide pad/net readback" }, { "pad_authorization", "all pads whose net is one of the two compiled endpoint nets; resolved once per plan and cached only by PcbDoc hash + exact provider fingerprint" }, { "transaction", "all project-pair resources and physical Annotation file with byte-exact rollback; candidate component/pad metadata is transactional and the global PCB:PinSwap command state is restored in finally" }, { "postconditions", new JsonArray("compiled logical netlist delta exact", "exactly two authorized pads mutually exchange nets per declared pair", "no other board pad changes net", "stable component links exact", "native sync empty", "native DRC clean", "PCB-specific swap metadata retained", "PCB:PinSwap command state restored") }, { "ui_automation", "governed physical-annotation acknowledgement plus operator-approved M-W5 computed-coordinate PCB canvas only" } });
    private static SyncDifferenceSummary SyncDifferences(string artifactPath)
    {
        var value = ProviderDocuments.Read(artifactPath);
        var total = value["difference_count"]?.GetValue<int>() ?? throw new ApiException(500, "SYNC_ARTIFACT_INVALID", "Native synchronization artifact omitted difference_count.", new
        {
            artifact_path = artifactPath
        });
        var rows = value["advisory"]?["native_differences"] as JsonArray ?? throw new ApiException(500, "SYNC_ARTIFACT_INVALID", "Native synchronization artifact omitted advisory.native_differences.", new
        {
            artifact_path = artifactPath
        });
        if (rows.Count != total)
            throw new ApiException(500, "SYNC_ARTIFACT_INVALID", "Native synchronization difference count did not match its typed rows.", new
            {
                artifact_path = artifactPath,
                difference_count = total,
                row_count = rows.Count
            });
        var sourceActionable = rows.OfType<JsonObject>().Count(row => row["valid_update_source"]?.GetValue<bool>() == true);
        var targetOnly = rows.OfType<JsonObject>().Count(row => row["valid_update_source"]?.GetValue<bool>() != true && row["valid_update_target"]?.GetValue<bool>() == true);
        return new(total, sourceActionable, targetOnly);
    }
    private static JsonObject VerifyDrcNonRegression(JsonObject before, JsonObject after)
    {
        var beforeTotal = before["violation_count"]?.GetValue<int>() ?? throw new ApiException(500, "DRC_RECEIPT_INVALID", "Preflight DRC omitted violation_count.");
        var afterTotal = after["violation_count"]?.GetValue<int>() ?? throw new ApiException(500, "DRC_RECEIPT_INVALID", "Post-apply DRC omitted violation_count.");
        var beforeWarnings = before["warning_count"]?.GetValue<int>() ?? 0;
        var afterWarnings = after["warning_count"]?.GetValue<int>() ?? 0;
        var beforeProfile = DrcRuleProfile(before);
        var afterProfile = DrcRuleProfile(after);
        var regressions = new JsonArray();
        if (afterTotal > beforeTotal)
            regressions.Add(new JsonObject { { "kind", "total-increased" }, { "before", beforeTotal }, { "after", afterTotal } });
        if (afterWarnings > beforeWarnings)
            regressions.Add(new JsonObject { { "kind", "warnings-increased" }, { "before", beforeWarnings }, { "after", afterWarnings } });
        foreach (var pair in afterProfile)
        {
            var prior = beforeProfile.TryGetValue(pair.Key, out var value) ? value : 0;
            if (pair.Value > prior)
                regressions.Add(new JsonObject { { "kind", "rule-count-increased" }, { "rule_identity", pair.Key }, { "before", prior }, { "after", pair.Value } });
        }
        if (before["drc_passed"]?.GetValue<bool>() == true && after["drc_passed"]?.GetValue<bool>() != true)
            regressions.Add(new JsonObject { { "kind", "clean-baseline-became-dirty" } });
        var result = new JsonObject { { "status", regressions.Count == 0 ? (afterTotal == 0 ? "clean" : "baseline-nonregressed") : "regressed" }, { "before_violation_count", beforeTotal }, { "after_violation_count", afterTotal }, { "before_warning_count", beforeWarnings }, { "after_warning_count", afterWarnings }, { "before_report_sha256", before["report_sha256"]?.DeepClone() }, { "after_report_sha256", after["report_sha256"]?.DeepClone() }, { "before_rule_profile", new JsonObject(beforeProfile.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value)).ToArray()) }, { "after_rule_profile", new JsonObject(afterProfile.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value)).ToArray()) }, { "regressions", regressions }, { "authority", "two native batch DRC runs; no increase in total, warnings, or any typed rule-identity bucket; a clean baseline must remain clean" } };
        if (regressions.Count != 0)
            throw new ApiException(422, "NATIVE_DRC_REGRESSION", "Native PCB DRC regressed from the transaction-bound preflight baseline.", result.DeepClone());
        return result;
    }
    private static Dictionary<string, int> DrcRuleProfile(JsonObject receipt)
    {
        var rows = receipt["violations"] as JsonArray ?? throw new ApiException(500, "DRC_RECEIPT_INVALID", "Native DRC receipt omitted typed violations.");
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows.OfType<JsonObject>())
        {
            var rule = row["rule"] as JsonObject;
            var identity = rule?["unique_id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(identity))
                identity = string.Join("|", rule?["object_id"]?.ToJsonString() ?? "", rule?["family"]?.GetValue<string>() ?? "", row["name"]?.GetValue<string>() ?? "");
            result[identity] = result.TryGetValue(identity, out var count) ? count + 1 : 1;
        }
        return result;
    }
    private static void Fault(string? wanted, string phase)
    {
        if (wanted == phase)
            throw new ApiException(422, "ANNOTATION_SWAP_FORCED_FAULT", "Forced rollback canary at " + phase);
    }
    private static object NoOp(JsonObject plan, JsonElement parameters, ApprovalAttributionActions.Attribution? attribution)
    {
        var config = ServerConfig.Load();
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receipt = new JsonObject { { "schema", "org.etch.annotation-swap-apply-receipt" }, { "version", Version }, { "status", "no-op" }, { "plan_hash", plan["content_hash"]!.DeepClone() }, { "native_modification_count", 0 }, { "native_pcb_sync_action_count", 0 }, { "post_annotation_sync_difference_count", 0 }, { "approval_consumed", attribution is not null }, { "physical_annotation_requested", false }, { "governed_modal_allowed", false }, { "native_authority", Authority } };
        Write(receiptPath, receipt);
        if (attribution is not null)
            ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
        var journal = new JsonObject { { "schema", "org.etch.annotation-swap-transaction-journal" }, { "version", Version }, { "status", "no-op" }, { "plan_hash", plan["content_hash"]!.DeepClone() }, { "receipt_hash", receipt["content_hash"]!.DeepClone() } };
        Write(journalPath, journal);
        return new
        {
            status = "no-op",
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            receipt_path = receiptPath,
            receipt_hash = receipt["content_hash"]!.GetValue<string>(),
            journal_path = journalPath,
            approval_consumed = attribution is not null
        };
    }

    internal sealed record NativeContext(IProject Project, IDocument Flattened, IDocument PcbDocument, string ProjectPath, string PcbPath, JsonObject Mirror);
    private sealed record BackupEntry(string Path, bool Existed, string? BackupPath, string? Sha256);
    private sealed record PcbLink(string Uid, string SourceDesignator, string Designator, bool PinSwap, bool PartSwap);
    private sealed record PcbPadState(string UniqueId, string Name, string Net, bool RoutedOrPlaneConnected);
    private sealed record PinEndpoint(int PartId, string Pin);
    private sealed record SwapExecution(string Route, string? Command);
    private sealed record PinSwapCommandScope(bool InitiallyChecked, bool Toggled, JsonObject Evidence);
    private sealed record SyncDifferenceSummary(int Total, int SourceActionable, int TargetOnly);
    private sealed record PcbPinSwapState(bool Enabled, bool Checked, bool Visible, string Caption, string Image);
    private sealed record LinkSnapshot(Dictionary<string, (string Designator, string PcbDesignator)> Links, string[] Issues);
    internal sealed record PadClick(string UniqueId, string Name, int BoardX, int BoardY, int NativeClientX, int NativeClientY, int ClientX, int ClientY);
    internal sealed record WindowEvent(string Kind, string PadUniqueId, string PadName, int BoardX, int BoardY, int ClientX, int ClientY, uint Message, bool Posted, long UnixMs);
    internal sealed record CanvasWindow(IntPtr Handle, string ClassName, string Title, int Width, int Height);
    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr value);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr value);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr value);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out int processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr handle, ref NativePoint point);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool value);
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, NativeInput[] inputs, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder value, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder value, int count);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type; public NativeInputUnion Data;
        public static NativeInput Keyboard(ushort key, bool up) => new() { Type = 1, Data = new NativeInputUnion { Keyboard = new NativeKeyboardInput { VirtualKey = key, Flags = up ? 2u : 0u } } };
        public static NativeInput Mouse(int x, int y, uint flags) => new() { Type = 0, Data = new NativeInputUnion { Mouse = new NativeMouseInput { X = x, Y = y, Flags = flags } } };
    }
    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)] public NativeMouseInput Mouse; [FieldOffset(0)] public NativeKeyboardInput Keyboard; [FieldOffset(0)] public NativeHardwareInput Hardware;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        public int X, Y; public uint MouseData, Flags, Time; public IntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        public ushort VirtualKey, Scan; public uint Flags, Time; public IntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeHardwareInput
    {
        public uint Message; public ushort ParameterLow, ParameterHigh;
    }
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }
    private struct NativePoint
    {
        public int X, Y;
    }
}

internal interface IAnnotationRe
{
    RT.IDocument[] AnnotationDocuments(IProject project);
    void ApplyPhysicalAnnotations(AnnotationSwapActions.NativeContext context, RT.IChangeManager manager, JsonElement[] operations);
    object DescribeNativeChangeList(rt_basic.IInterfaceList? values);
    /// <summary>Provider-fingerprint labels of the overlay's native methods (kept byte-identical to earlier plans).</summary>
    string PhysicalAnnotatorLabel { get; }
    string GenerateEcoLabel { get; }
}
