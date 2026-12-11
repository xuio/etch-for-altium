using System.Security.Cryptography;
using System.IO;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.annotation_swap.inspect params", "project_path", "pcb_path", "artifact_path");
        var context = Context(client, parameters, true);
        return InspectionArtifacts.Complete(parameters, context.Mirror);
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.annotation_swap.plan params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "schematic_update_method", "operations", "expected_netlist_delta", "sync_preflight", "plan_path", "artifact_path");
        JsonFields.Require(parameters, "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "plan_path");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        RequireHash(projectPath, Required(parameters, "expected_project_sha256"));
        RequireHash(pcbPath, Required(parameters, "expected_pcb_sha256"));
        var operations = Array(parameters, "operations");
        var expectedDelta = Array(parameters, "expected_netlist_delta");
        var updateMethod = JsonFields.String(parameters, "schematic_update_method");
        var syncPreflight = SyncPreflightPolicy(JsonFields.String(parameters, "sync_preflight"));
        var context = Context(client, parameters, true);
        RequireUserClean(context);
        var plan = BuildPlan(client, context, operations, expectedDelta, updateMethod, syncPreflight);
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        Write(planPath, plan);
        return new
        {
            status = "planned",
            plan_path = planPath,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            operation_count = operations.Length,
            blocker_count = plan["blockers"]!.AsArray().Count,
            compile_effect = context.CompileEffect,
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
        // Candidate-target rule (as design.pcb.apply, ServerConfig.IsCandidateOrDaily): a project pair below
        // <work root>\canaries\ or below the daily work root, never below a release root, applies without the
        // sealed approval when none is supplied; every derived resource must pass the same test and the receipt
        // says approval=candidate-target. A release-root target keeps the sealed approval unchanged.
        var candidateTarget = !testOnly && !ApprovalAttributionActions.InComposite && !parameters.TryGetProperty("approval_path", out _)
            && ServerConfig.IsCandidateOrDaily(projectPath) && ServerConfig.IsCandidateOrDaily(pcbPath);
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
        var syncPreflight = SyncPreflightPolicy(saved["sync_preflight"]?.GetValue<string>());
        var executionRoute = SwapExecutionRoute(operations);
        var pcbOriginRoute = executionRoute.Route is "typed-pad-net" or "native-pin-pairs" or "selection-command";
        var initial = Context(client, JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath,
            pcb_path = pcbPath
        }, JsonOptions.Default), true);
        var memorySteps = new JsonArray();
        var preApplySheets = initial.PreCompileSheets;
        // PS-MEM-PEAK4: weak probes on every context etch drops; "alive" after a later gen2 collection means held.
        var heldProbes = new Dictionary<string, WeakReference>(StringComparer.Ordinal) { { "initial_context", new WeakReference(initial) }, { "initial_flattened_rcw", new WeakReference(initial.Flattened) } };
        JsonObject Held() => HeldMemory(preApplySheets, heldProbes);
        // PS-MEM-PEAK9: the project is open and compiled, nothing mutated yet: the host samples the open baseline B here.
        AutomationModule.LeaseDocumentPaths([projectPath]);
        RecordMemoryStep(memorySteps, "after-initial-compile", Held());
        var compileEffect = initial.CompileEffect;
        var fresh = BuildPlan(client, initial, operations, expectedDelta, updateMethod, syncPreflight);
        if (!FileSha256.Matches(expected, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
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
        if (syncPreflight != "refuse" && !pcbOriginRoute)
            throw new ApiException(409, "SYNC_PREFLIGHT_POLICY_ROUTE_UNSUPPORTED", "sync_preflight=keep-unrelated applies only to PCB-origin swap routes (update-schematic direction).", new { execution_route = executionRoute.Route });
        // sync_preflight=keep-unrelated (plan-bound): source-actionable differences that existed before the swap and
        // carry no connectivity impact stay as they are. Update Schematics skips exactly these stable IDs and the
        // post-sync check accepts only them; a connectivity difference still refuses.
        var keptDifferenceIds = syncPreflight == "keep-unrelated" ? UnrelatedSourceDifferenceIds(preflightArtifact, null) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // keep-unrelated: board-only differences the preflight already held (no schematic action) are not the swap's.
        var preexistingTargetOnlyIds = syncPreflight == "keep-unrelated" ? PreexistingTargetOnlyIds(preflightArtifact) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preflightDifferences = (pcbOriginRoute ? preflightSummary.SourceActionable : preflightSummary.Total) - keptDifferenceIds.Count;
        if (preflightDifferences != 0)
            throw new ApiException(409, "ANNOTATION_SWAP_PREFLIGHT_SYNC_DIRTY", "Native state must be clean in the declared transaction's update direction before annotation/swap apply.", new
            {
                direction = pcbOriginRoute ? "update-schematic" : "update-pcb",
                difference_count = preflightDifferences,
                total_native_difference_count = preflightSummary.Total,
                source_actionable_difference_count = preflightSummary.SourceActionable,
                target_only_difference_count = preflightSummary.TargetOnly,
                kept_unrelated_difference_count = keptDifferenceIds.Count,
                artifact_path = preflightArtifact
            });
        var attribution = candidateTarget ? null : testOnly ? TestHostApproval.Require(parameters, saved) : ApprovalAttributionActions.Require(parameters, saved);
        var physicalRequested = operations.Any(IsPhysicalAnnotation);
        var resources = Resources(initial.Project, projectPath, pcbPath, physicalRequested);
        if (candidateTarget)
            RequireCandidateResources(resources);
        if (testOnly)
            TestHostApproval.RequireCanaryResources(resources);
        RequireUserClean(initial);
        RequireCompileUnchanged(initial, "initial-compile");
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
        var journal = new JsonObject { { "schema", "org.etch.annotation-swap-transaction-journal" }, { "version", Version }, { "status", "prepared" }, { "plan_hash", expected }, { "execution_route", executionRoute.Route }, { "execution_command", executionRoute.Command }, { "preflight_sync_summary", new JsonObject { { "direction", pcbOriginRoute ? "update-schematic" : "update-pcb" }, { "difference_count", preflightDifferences }, { "total_native_difference_count", preflightSummary.Total }, { "source_actionable_difference_count", preflightSummary.SourceActionable }, { "target_only_difference_count", preflightSummary.TargetOnly }, { "sync_preflight", syncPreflight }, { "kept_difference_ids", new JsonArray(keptDifferenceIds.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()) }, { "artifact_path", preflightArtifact } } }, { "resources", new JsonArray(backups.Select(entry => (JsonNode?)new JsonObject { { "path", entry.Path }, { "existed", entry.Existed }, { "backup", entry.BackupPath }, { "sha256", entry.Sha256 is null ? null : "sha256:" + entry.Sha256 } }).ToArray()) }, { "started_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        journal["memory_steps"] = memorySteps;
        if (attribution?.TestOnly == true)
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
                RecordMemoryStep(memorySteps, "before-metadata-reopen", Held());
                Reopen(client, resources);
                initial = Context(client, JsonSerializer.SerializeToElement(new
                {
                    project_path = projectPath,
                    pcb_path = pcbPath
                }, JsonOptions.Default), true);
                heldProbes["metadata_context"] = new WeakReference(initial);
                RecordMemoryStep(memorySteps, "after-metadata-compile", Held());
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
            if (executionRoute.Route is "typed-pad-net" or "native-pin-pairs" or "selection-command")
            {
                PinSwapCommandScope? optionScope = null;
                Exception? executionFailure = null;
                try
                {
                    // PCB:PinSwap is the interactive-routing mode command.  The typed
                    // board PinPairsManager consumes the PCB-specific component flag
                    // and registered pin-pair topology directly and must not be gated
                    // by editor-mode state.  Only interactive routes enter that mode.
                    if (executionRoute.Route is "selection-command")
                    {
                        phase = "enable-interactive-pin-swap-mode";
                        optionScope = BeginPinSwapCommandScope(client, initial.PcbPath);
                        journal["native_pin_swap_option"] = optionScope.Evidence.DeepClone();
                        Write(journalPath, journal);
                    }
                    phase = executionRoute.Route switch
                    {
                        "typed-pad-net" => "typed-pad-net",
                        "native-pin-pairs" => "native-pin-pairs-manager",
                        _ => "native-selection-command"
                    };
                    routeEvidence = executionRoute.Route switch
                    {
                        "typed-pad-net" => ExecuteTypedPadNets(client, initial, operations),
                        "native-pin-pairs" => ExecuteNativePinPairs(client, initial, operations, saved),
                        _ => ExecuteSelectedCommand(client, initial, saved, executionRoute.Command!)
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
                    ? new JsonObject { { "required", false }, { "reason", executionRoute.Route == "typed-pad-net" ? "typed pad-net route reassigns the two unrouted pads directly; no editor mode, focus or input" : "typed IPCB_PinPairsManager route uses PCB-specific component enablement and registered board pin-pair topology" }, { "observed_command_state", JsonSerializer.SerializeToNode(PcbPinSwapCommandState(client), JsonOptions.Default) } }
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
            // PS-MEM-PEAK10 (c): native-pass boundaries; a live sample over the hard cap K aborts here (507) and the
            // catch below restores every candidate resource byte-exact.
            AutomationModule.MemoryBoundary();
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
            // PS-MEM-PEAK2: drop the pre-apply context (flattened netlist, PCB document wrappers) before the
            // reopen + recompile so its runtime-callable wrappers can be finalized; nothing below reads it.
            initial = null!;
            RecordMemoryStep(memorySteps, "before-reopen", Held());
            phase = "reopen";
            Reopen(client, resources);
            phase = "compile";
            var afterContext = Context(client, JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                pcb_path = pcbPath
            }, JsonOptions.Default), true);
            heldProbes["reopen_context"] = new WeakReference(afterContext);
            heldProbes["reopen_flattened_rcw"] = new WeakReference(afterContext.Flattened);
            RecordMemoryStep(memorySteps, "after-reopen-compile", Held());
            AutomationModule.MemoryBoundary();
            Fault(fault, "compiled");
            if (updateMethod is not null && (afterContext.Mirror["project_swap_settings"]!["by_netlabel"]!.GetValue<bool>() != true || afterContext.Mirror["project_swap_settings"]!["by_pin"]!.GetValue<bool>() != false))
                throw new ApiException(422, "SCHEMATIC_UPDATE_METHOD_READBACK_MISMATCH", updateMethod);
            phase = pcbOriginRoute ? "native-schematic-sync" : "native-pcb-sync";
            var syncApply = pcbOriginRoute ? NormalizingSchematicSync(afterContext.Project, () => PcbEcoActions.ApplyCompiledAllToSchematic(client, afterContext.Project, projectPath, pcbPath, keptDifferenceIds, preexistingTargetOnlyIds, normalizePinSwaps: true)) : PcbEcoActions.ApplyCompiledAll(client, afterContext.Project, projectPath, pcbPath);
            nativeSyncActionCount = syncApply.ActionCount;
            afterContext = null!;
            RecordMemoryStep(memorySteps, "after-native-sync", Held());
            AutomationModule.MemoryBoundary();
            phase = "final-compile";
            afterContext = Context(client, JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath,
                pcb_path = pcbPath
            }, JsonOptions.Default), true);
            heldProbes["final_context"] = new WeakReference(afterContext);
            RecordMemoryStep(memorySteps, "after-final-compile", Held());
            AutomationModule.MemoryBoundary();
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
            AutomationModule.MemoryBoundary();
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
            var keptAfter = keptDifferenceIds.Count == 0 ? 0 : UnrelatedSourceDifferenceIds(syncArtifact, keptDifferenceIds).Count;
            var syncDifferences = (pcbOriginRoute ? syncSummary.SourceActionable : syncSummary.Total) - keptAfter;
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
            var drcGate = VerifyDrcNonRegression(preflightDrc, drcJson, DeclaresUnroute(operations) ? UnrouteDrcExemption(saved, PlannedUnrouteNets(operations, saved)) : null);
            journal["native_drc_gate"] = drcGate.DeepClone();
            Write(journalPath, journal);
            // Proof that only intended changes were saved: drop the final compile's in-memory state (object diff
            // empty, checked first), reopen the sheets from disk and compare them with the pre-apply readback.
            phase = "sheet-readback";
            RequireCompileUnchanged(afterContext, "final-compile");
            RecordMemoryStep(memorySteps, "before-sheet-readback", Held());
            foreach (var path in preApplySheets.Keys)
            {
                if (IClientHelper.GetDocumentByPath(client, path) is { } open && open.GetModified())
                    open.SetModified(false);
                Close(client, path);
                if (IClientHelper.OpenDocument(client, "SCH", path) is null)
                    throw new ApiException(422, "DOCUMENT_REOPEN_FAILED", path);
            }
            var sheetReadback = SheetReadback(preApplySheets, ReadSheets(client, preApplySheets.Keys, false), operations.All(op => JsonFields.String(op, "kind") == "swap"), updateMethod == "pin" ? DeclaredPinPairs(operations) : null);
            journal["sheet_readback"] = sheetReadback.DeepClone();
            Write(journalPath, journal);
            if (physicalRequested)
                AutomationModule.RetainNativeDependencyPaths(resources.Where(path => path.EndsWith(".Annotation", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)).ToArray());
            var after = resources.Where(File.Exists).ToDictionary(path => path, Hash, StringComparer.OrdinalIgnoreCase);
            var receipt = new JsonObject { { "schema", "org.etch.annotation-swap-apply-receipt" }, { "version", Version }, { "status", "converged" }, { "plan_hash", expected }, { "schematic_update_method", updateMethod }, { "fixture_health", fixtureHealth.DeepClone() }, { "verification_level", saved["verification_level"]!.DeepClone() }, { "native_execute_return", true }, { "native_modification_count", modificationCount }, { "native_pcb_sync_action_count", nativeSyncActionCount }, { "preflight_sync_difference_count", preflightDifferences }, { "preflight_sync_total_native_difference_count", preflightSummary.Total }, { "preflight_sync_source_actionable_difference_count", preflightSummary.SourceActionable }, { "preflight_sync_target_only_difference_count", preflightSummary.TargetOnly }, { "sync_preflight", syncPreflight }, { "preflight_kept_difference_count", keptDifferenceIds.Count }, { "expected_netlist_delta", expectedCanonical.DeepClone() }, { "actual_netlist_delta", actualDelta.DeepClone() }, { "swap_pcb_pad_net_delta", swapDelta.DeepClone() }, { "link_verification", "passed" }, { "post_annotation_sync_direction", pcbOriginRoute ? "update-schematic" : "update-pcb" }, { "post_annotation_sync_difference_count", syncDifferences }, { "post_annotation_sync_total_native_difference_count", syncSummary.Total }, { "post_annotation_sync_source_actionable_difference_count", syncSummary.SourceActionable }, { "post_annotation_sync_target_only_difference_count", syncSummary.TargetOnly }, { "native_drc_preflight", preflightDrc.DeepClone() }, { "native_drc", drcJson }, { "native_drc_gate", drcGate.DeepClone() }, { "physical_annotation_requested", physicalRequested }, { "governed_modal_allowed", physicalRequested }, { "native_authority", Authority }, { "resources_after", new JsonArray(after.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => (JsonNode?)new JsonObject { { "path", pair.Key }, { "sha256", "sha256:" + pair.Value } }).ToArray()) }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
            receipt["compile_effect"] = compileEffect?.DeepClone();
            receipt["sheet_readback"] = sheetReadback.DeepClone();
            var unrouteSummary = UnrouteSummary(routeEvidence);
            if (unrouteSummary is not null)
                receipt["unroute"] = unrouteSummary.DeepClone();
            if (attribution is not null)
                ApprovalAttributionActions.Attach(receipt, attribution);
            else
                receipt["approval"] = "candidate-target";
            Write(receiptPath, receipt);
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["receipt_hash"] = receipt["content_hash"]!.DeepClone();
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Write(journalPath, journal);
            if (attribution is not null)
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
                unroute = unrouteSummary,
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
                oracle = ColdReplan(client, backups, projectPath, pcbPath, operations, expectedDelta, updateMethod, syncPreflight, expected, beforeNet);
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
            catch (Exception rollback) { throw new ApiException(500, "ANNOTATION_SWAP_ROLLBACK_FAILED", "Native annotation/swap apply and rollback both failed.", new { phase, failure = "rollback-exception", apply_code = (error as ApiException)?.Code, apply_details = (error as ApiException)?.Details, apply_error = error.ToString(), rollback_error = rollback.ToString(), journal_path = journalPath }); }
            if (journal["status"]?.GetValue<string>() != "rolled-back")
                throw new ApiException(500, "ANNOTATION_SWAP_ROLLBACK_FAILED", "Apply failed and the bytes were restored, but Altium still holds the executed change in memory.", new { phase, failure = "in-memory-oracle", apply_error = error.Message, apply_code = (error as ApiException)?.Code, in_memory_oracle = oracle, journal_path = journalPath });
            if (error is ApiException api)
            {
                if (api.Code == "NETLIST_MISMATCH")
                    throw new ApiException(422, "NETLIST_MISMATCH", "Compiled netlist delta mismatched the declared contract; the complete candidate transaction was rolled back.", new
                    {
                        phase,
                        details = api.Details,
                        journal_path = journalPath
                    });
                // PS-MEM-PEAK10 (c): the hard-cap abort keeps its 507 after the byte-exact rollback; restart Altium.
                if (api.Code == "MEMORY_BUDGET_EXCEEDED_DURING_APPLY")
                    throw new ApiException(507, "MEMORY_BUDGET_EXCEEDED_DURING_APPLY", "Private memory passed the lifecycle hard cap during apply; the complete candidate transaction was rolled back.", new
                    {
                        phase,
                        details = api.Details,
                        journal_path = journalPath
                    });
            }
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
        var syncPreflight = SyncPreflightPolicy(saved["sync_preflight"]?.GetValue<string>());
        if (operations.Length == 0 || operations.Any(op => Required(op, "kind") != "swap" || (JsonFields.String(op, "execution_route") ?? "native-normalize") != "native-normalize"))
            throw new ApiException(409, "SWAP_TRIAL_ROUTE_UNSUPPORTED", "The trial runs only native-normalize pin swaps.");
        if (saved["pcb_swap_metadata_changes"]?.AsArray().Count is not 0)
            throw new ApiException(409, "SWAP_TRIAL_METADATA_CHANGES_UNSUPPORTED", "PCB swap metadata changes need a persisted PCB write; run them through apply.");
        OutputFolders.Prepare(parameters, config, "artifact_path");
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        _ = workspace.DM_OpenProject(projectPath, true) ?? throw new ApiException(422, "PROJECT_OPEN_FAILED", projectPath);
        var initial = Context(client, JsonSerializer.SerializeToElement(new { project_path = projectPath, pcb_path = pcbPath }, JsonOptions.Default), true);
        var fresh = BuildPlan(client, initial, operations, expectedDelta, updateMethod, syncPreflight);
        if (!FileSha256.Matches(expected, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "ANNOTATION_SWAP_PLAN_STALE", "Saved annotation/swap plan no longer reproduces from native state.", new { expected, fresh = fresh["content_hash"]?.GetValue<string>() });
        if (saved["blockers"]!.AsArray().Count != 0)
            throw new ApiException(409, "ANNOTATION_SWAP_PLAN_BLOCKED", "Blocked annotation/swap plan cannot be tried.", saved["blockers"]!.DeepClone());
        var resources = Resources(initial.Project, projectPath, pcbPath, false);
        RequireUserClean(initial);
        RequireCompileUnchanged(initial, "initial-compile");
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
            var cold = ColdReplan(client, backups, projectPath, pcbPath, operations, expectedDelta, updateMethod, syncPreflight, expected, beforeNet);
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
                oracle = ColdReplan(client, backups, projectPath, pcbPath, operations, expectedDelta, updateMethod, syncPreflight, expected, beforeNet);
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
    private static JsonObject ColdReplan(IClient client, BackupEntry[] restored, string projectPath, string pcbPath, JsonElement[] operations, JsonElement[] expectedDelta, string? updateMethod, string syncPreflight, string expectedPlanHash, JsonArray beforeNet)
    {
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        var closedSheets = CloseRestoredSheets(client, restored);
        _ = workspace.DM_OpenProject(projectPath, true) ?? throw new ApiException(422, "PROJECT_OPEN_FAILED", projectPath);
        var cold = Context(client, JsonSerializer.SerializeToElement(new { project_path = projectPath, pcb_path = pcbPath }, JsonOptions.Default), true);
        var coldNet = NetState(cold.Flattened);
        var replan = BuildPlan(client, cold, operations, expectedDelta, updateMethod, syncPreflight);
        var hash = replan["content_hash"]?.GetValue<string>();
        return new JsonObject
        {
            { "plan_hash", hash },
            { "plan_hash_equal", FileSha256.Matches(expectedPlanHash, hash) },
            { "netlist_equal", JsonNode.DeepEquals(coldNet, beforeNet) },
            { "netlist_delta", Delta(beforeNet, coldNet) },
            { "blockers", replan["blockers"]?.DeepClone() },
            { "closed_restored_sheets", closedSheets },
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
        // Snapshot BEFORE etch resolves or compiles: only these documents can hold the user's unsaved edits.
        var modifiedBefore = OpenModifiedPaths(client);
        var preSheets = new Dictionary<string, SheetState>(StringComparer.OrdinalIgnoreCase);
        var postSheets = preSheets;
        var compileStarted = false;
        string[] userModified = [];
        JsonObject? compileEffect = null;
        IProject project;
        try
        {
            project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            if (compile)
            {
                var sheetPaths = PcbEcoActions.SchematicDocumentSources(project).Select(value => value.Path).ToArray();
                // Read only what is already open (the only sheets that can hold the user's edits); opening a sheet here
                // would mark it modified (title refresh) and the guarded compile would refuse it. Sheets the compile
                // loads are covered by the guarded compile's own primitive census.
                preSheets = ReadSheets(client, sheetPaths, false);
                compileStarted = true;
                // project.compile's guarded route, not a bare DM_Compile: it leases the sheets, lets the compile change
                // only volatile generated parameters (else COMPILE_TRANSIENT_NATIVE_DRIFT with the object), checks the
                // disk bytes and clears the transient modified flag on candidate sheets, so the job leaves no sheet
                // dirty (a bare compile left a sheet the job opened modified: UNEXPECTED_MODIFIED_DOCUMENT).
                var guarded = JsonSerializer.SerializeToElement(WorkspaceActions.Compile(client, JsonSerializer.SerializeToElement(new
                {
                    project_path = projectPath,
                    load_mode = "loaded"
                }, JsonOptions.Default), includeDiagnostics: false), JsonOptions.Default);
                var compiled = guarded.GetProperty("success").GetBoolean();
                postSheets = ReadSheets(client, sheetPaths, false);
                // Record etch's own compile effect at once, also when the compile failed, so a later run never
                // mistakes a sheet this compile left modified for the user's unsaved work.
                var projectDocuments = new[] { projectPath, pcbPath, annotationPath }.Concat(preSheets.Keys).ToArray();
                var transientCleanup = JsonNode.Parse(guarded.GetProperty("candidate_compile_transient_cleanup").GetRawText());
                // SWAP-COMPILE-FALSE-CHANGE: a clock the census permitted may move only its bounds (text width); not a real change.
                (userModified, compileEffect) = CompileEffect(modifiedBefore, projectDocuments, preSheets, postSheets, transientCleanup);
                compileEffect["transient_cleanup"] = transientCleanup;
                if (!compiled)
                    throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project did not compile before annotation/swap inspection.", new
                    {
                        violation_count = guarded.GetProperty("violation_count").GetInt32()
                    });
            }
        }
        finally
        {
            if (compileStarted && compileEffect is null)
                RecordInterruptedCompile(client, modifiedBefore, preSheets);
            if (annotationExists && File.Exists(PhysicalDialogMarker)) File.Delete(PhysicalDialogMarker);
        }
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
        var padRows = PcbPadOwnerRows(pcbPath);
        var mirror = new JsonObject { { "schema", "org.etch.annotation-swap-state" }, { "version", "1.1.0" }, { "project_path", projectPath }, { "project_sha256", "sha256:" + Hash(projectPath) }, { "pcb_path", pcbPath }, { "pcb_sha256", pcbSha }, { "exact_provider_fingerprint", exactProvider }, { "compiled", true }, { "project_swap_settings", new JsonObject { { "by_pin", project.DM_GetPinSwapBy_Pin() }, { "by_netlabel", project.DM_GetPinSwapBy_Netlabel() } } }, { "annotation_settings", new JsonObject { { "sort_order", annotation.GetSortOrder().ToString() }, { "sort_location", annotation.GetSortLocation().ToString() }, { "package_completion", annotation.GetPackageCompletion().ToString() }, { "replace_subparts", annotation.GetReplaceSubparts().ToString() }, { "physical_naming_format", annotation.GetPhysicalNamingFormat() }, { "documents", orderedDocuments } } }, { "parts", orderedParts }, { "annotation_source_parts", orderedSourceParts }, { "pcb_component_swap_settings", pcbFlags }, { "pcb_pad_owner_readback", padRows }, { "netlist", NetState(flat) }, { "authority", "compiled EDP pin/net authority plus hash/provider-keyed board-wide native pad identity/net state; typed pad ownership is optional strengthening evidence only; inspect-only and non-UI" } };
        mirror["content_hash"] = ProviderDocuments.QualifiedHash(mirror);
        if (!compile)
            return new(project, flat, pcbDoc, projectPath, pcbPath, mirror);
        return new(project, flat, pcbDoc, projectPath, pcbPath, mirror) { UserModified = userModified, CompileEffect = compileEffect, PreCompileSheets = preSheets.ToDictionary(pair => pair.Key, pair => pair.Value.Loaded ? pair.Value : postSheets[pair.Key], StringComparer.OrdinalIgnoreCase) };
    }

    private static JsonObject Pin(INetItem pin) => new() { { "number", pin.DM_PinNumber() ?? "" }, { "name", pin.DM_PinName() ?? "" }, { "full_unique_id", pin.DM_FullUniqueId() ?? "" }, { "part_id", pin.DM_PartID() }, { "net", pin.DM_NetName() ?? "" }, { "pin_swap_id", pin.DM_PinSwapId() ?? "" }, { "part_swap_id", pin.DM_PartSwapId() ?? "" }, { "pair_swap_id", pin.DM_PairSwapId() ?? "" }, { "part_pin_swap_id", pin.DM_PartPinSwapId() ?? "" } };

    private static JsonObject BuildPlan(IClient client, NativeContext context, JsonElement[] operations, JsonElement[] expectedDelta, string? updateMethod, string syncPreflight = "refuse")
    {
        var blockers = new JsonArray();
        var unrouteNets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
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
        if (hasSwap && updateMethod is not ("net-label" or "pin"))
            blockers.Add(Blocker("SCHEMATIC_UPDATE_METHOD_INVALID", updateMethod ?? "missing"));
        // Swaps whose Update Schematics runs with PinSwapBy_Pin (PCB-origin routes) change schematic pins: method "pin".
        else if (hasSwap && (updateMethod == "pin") != PinUpdateRoute(operations))
            blockers.Add(Blocker("SCHEMATIC_UPDATE_METHOD_ROUTE_MISMATCH", updateMethod + " for route " + SwapExecutionRoute(operations).Route + "; PCB-origin routes (typed-pad-net, native-pin-pairs, selection-command) use \"pin\", native-normalize uses \"net-label\""));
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
                JsonFields.Only(op, "swap operation", "kind", "source_unique_id", "mode", "pin_pairs", "execution_route", "command", "pin_swap_command_registry_hash", "routed_copper");
                var routedCopper = JsonFields.String(op, "routed_copper") ?? "refuse";
                if (routedCopper is not ("refuse" or "unroute"))
                    blockers.Add(Blocker("ROUTED_COPPER_POLICY_INVALID", routedCopper));
                else if (routedCopper == "unroute" && (JsonFields.String(op, "execution_route") ?? "native-normalize") != "typed-pad-net")
                    blockers.Add(Blocker("ROUTED_COPPER_UNROUTE_ROUTE_UNSUPPORTED", "routed_copper=unroute needs execution_route=typed-pad-net"));
                var uid = Required(op, "source_unique_id");
                var mode = Required(op, "mode");
                if (mode is not ("pin" or "part" or "pair"))
                    blockers.Add(Blocker("SWAP_MODE_INVALID", mode));
                var executionRoute = JsonFields.String(op, "execution_route") ?? "native-normalize";
                var executionCommand = JsonFields.String(op, "command");
                if (executionRoute is not ("native-normalize" or "typed-pad-net" or "native-pin-pairs" or "selection-command"))
                    blockers.Add(Blocker("SWAP_EXECUTION_ROUTE_UNSUPPORTED", executionRoute));
                if (executionRoute == "native-pin-pairs" && mode != "pin")
                    blockers.Add(Blocker("PIN_PAIRS_MANAGER_MODE_UNSUPPORTED", mode));
                // A pair-to-pair swap is two pad exchanges on one component (P<->P, N<->N), the same
                // typed writer as a pin swap; a part swap spans parts and stays on native-normalize.
                if (executionRoute == "typed-pad-net" && mode is not ("pin" or "pair"))
                    blockers.Add(Blocker("TYPED_PAD_NET_MODE_UNSUPPORTED", mode));
                JsonNode commandSurface = commandRegistry.DeepClone();
                if (executionRoute is "selection-command")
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
                var componentFlags = pcbFlags.Where(value => PcbKey(context.Mirror, value["source_unique_id"]!.GetValue<string>()).Equals(PcbUid(context.Mirror, uid), StringComparison.OrdinalIgnoreCase)).ToArray();
                if (componentFlags.Length != 1)
                    blockers.Add(Blocker("PCB_SWAP_TARGET_LINK_INVALID", uid));
                else if ((mode is "pin" or "pair") && !componentFlags[0]["enable_pin_swapping"]!.GetValue<bool>())
                    blockers.Add(Blocker("PCB_PIN_SWAP_DISABLED", uid));
                else if (mode == "part" && !componentFlags[0]["enable_part_swapping"]!.GetValue<bool>())
                    blockers.Add(Blocker("PCB_PART_SWAP_DISABLED", uid));
                var target = ComponentParts(parts, uid);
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
                        if (routedCopper == "unroute")
                        {
                            unrouteNets.Add(leftNet);
                            unrouteNets.Add(rightNet);
                        }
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
                            else if (PcbKey(context.Mirror, owner["owner_source_unique_id"]?.GetValue<string>()).Equals(PcbUid(context.Mirror, uid), StringComparison.OrdinalIgnoreCase))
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
                            if (pad.RoutedOrPlaneConnected && routedCopper != "unroute")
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
        var plan = new JsonObject { { "schema", Schema }, { "version", Version }, { "project_resource", new JsonObject { { "path", context.ProjectPath }, { "sha256", "sha256:" + Hash(context.ProjectPath) } } }, { "pcb_resource", new JsonObject { { "path", context.PcbPath }, { "sha256", pcbSha } } }, { "state_hash", context.Mirror["content_hash"]!.DeepClone() }, { "schematic_update_method", updateMethod }, { "operations", normalized }, { "expected_netlist_delta", expectedCanonical }, { "derived_netlist_delta", derivedCanonical }, { "pcb_swap_metadata_changes", swapMetadataChanges }, { "differential_pair_contracts", differentialPairContracts }, { "board_pad_state", boardPadState }, { "board_pad_state_hash", ProviderDocuments.QualifiedHash(new JsonObject { { "pads", boardPadState.DeepClone() } }) }, { "authorized_swaps", authorizedSwaps }, { "native_normalization_preflight", nativeNormalization }, { "authorized_pad_net_set", new JsonArray(authorizedPads.Values.Select(value => (JsonNode?)PadNode(value)).ToArray()) }, { "verification_level", "board-wide-pad-net-guard; explicit-net-label-gate; typed-component-pad-ownership; native-pad-swap-id-readback; compiled-differential-pair-membership-and-polarity" }, { "exact_provider_fingerprint", exactProvider }, { "blockers", blockers }, { "required_tier", "elevated" }, { "policy_hash", PolicyHash() }, { "provider_fingerprint", ProviderFingerprint() }, { "native_authority", Authority }, { "contract", new JsonArray("mirror native eligibility and annotation state before planning", "caller declares every annotation and exact multipart pin endpoint; etch never chooses", "both endpoint nets carry explicit schematic net labels and propagate to component-owned PCB pads", "pair mode requires exactly two native compiled differential pairs, one shared Pair Group across four pins, and positive-to-positive plus negative-to-negative mapping", "project declared schematic swap groups onto exact component-owned PCB pads through native PCB setters and prove save/reopen readback before invoking PinSwapper", "expected compiled logical netlist delta must derive exactly; declared swaps exchange the two pin nets", "capture every board pad on either declared net as the immutable authorized set", "resolve board pad ownership fresh from the open board on every inspect (no cross-call cache) and never re-resolve during apply", "preflight native schematic-to-PCB comparison must be empty", "logical annotation uses native annotation ECO; physical annotation uses Altium PhysicalAnnotator with one governed exact-dialog acknowledgement", "Altium NormalizePinSwaps validates and translates raw membership changes", "exactly two authorized pad identities exchange nets per declared pair and no other board pad changes net", "exact compiled netlist delta or NETLIST_MISMATCH rollback", "PCB-schematic link verification", "empty native sync check", "native PCB DRC clean", "forced failure restores the complete project pair byte-exactly and leaves approval unconsumed") } };
        if (syncPreflight != "refuse")
            plan["sync_preflight"] = syncPreflight;
        if (unrouteNets.Count > 0)
        {
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
            var census = NetCopperCensus(board, unrouteNets);
            var rows = new JsonArray();
            foreach (var net in unrouteNets)
            {
                var copper = census.TryGetValue(net, out var found) ? found : new NetCopper();
                rows.Add(copper.ToJson(net));
                if (copper.Fixed > 0)
                    blockers.Add(Blocker("TYPED_PAD_NET_CONNECTED_COPPER_UNSUPPORTED", $"{net}: fill/region/polygon or polygon/component-owned copper cannot be unrouted"));
                if (copper.LockedRouting > 0)
                    blockers.Add(Blocker("PCB_SWAP_UNROUTE_LOCKED_ROUTING", $"{net}: {copper.LockedRouting} locked track/arc/via"));
            }
            plan["blockers"] = new JsonArray(blockers.Select(value => value?.DeepClone()).ToArray());
            plan["unroute_copper"] = rows;
        }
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
            var allPins = ComponentNativeParts(parts, uid).SelectMany(part => Enumerable.Range(0, part.DM_PinCount()).Select(i => part.Internal_DM_Pins(i)).OfType<INetItem>()).ToArray();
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
        if (routes[0] is "selection-command" && commands.Length != 1)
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
                var components = PcbComponents(board, context.PcbPath).Where(value => PcbKey(context.Mirror, value.GetState_SourceUniqueId()).Equals(PcbUid(context.Mirror, uid), StringComparison.OrdinalIgnoreCase)).ToArray();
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

    /// <summary>Exchanges the nets of the declared unrouted pad pairs through the typed PCB
    /// object API (<c>IPCB_Primitive.SetState_Net</c>) inside one PCB server transaction. The
    /// caller's transaction then saves, reopens, runs Altium's reverse design update to the
    /// schematic and verifies the exact compiled delta, pad guard, links, sync and DRC.</summary>
    private static JsonObject ExecuteTypedPadNets(IClient client, NativeContext context, JsonElement[] operations)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
        var routed = RoutedNetNames(board);
        var census = NetCopperCensus(board, null);
        var targets = new List<(string Uid, PinEndpoint LeftEndpoint, PinEndpoint RightEndpoint, PCB.IPCB_Pad Left, PCB.IPCB_Pad Right, PCB.IPCB_Net LeftNet, PCB.IPCB_Net RightNet, string LeftBefore, string RightBefore)>();
        foreach (var operation in operations.Where(value => Required(value, "kind") == "swap"))
        {
            var uid = Required(operation, "source_unique_id");
            var opUnroute = JsonFields.String(operation, "routed_copper") == "unroute";
            var physical = PcbUid(context.Mirror, uid);
            var components = PcbComponents(board, context.PcbPath).Where(value => PcbKey(context.Mirror, value.GetState_SourceUniqueId()).Equals(physical, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (components.Length != 1)
                throw new ApiException(422, "PCB_SWAP_TARGET_LINK_INVALID", uid, new
                {
                    component_count = components.Length
                });
            foreach (var pair in Array(operation, "pin_pairs"))
            {
                var leftEndpoint = Endpoint(pair, "left");
                var rightEndpoint = Endpoint(pair, "right");
                var left = components[0].Internal_Getstate_PadByName(leftEndpoint.Pin) as PCB.IPCB_Pad ?? throw new ApiException(422, "PCB_SWAP_PAD_MISSING", $"{uid}/{leftEndpoint.Pin}");
                var right = components[0].Internal_Getstate_PadByName(rightEndpoint.Pin) as PCB.IPCB_Pad ?? throw new ApiException(422, "PCB_SWAP_PAD_MISSING", $"{uid}/{rightEndpoint.Pin}");
                var leftNet = left.GetState_Net() ?? throw new ApiException(422, "PCB_SWAP_PAD_NET_MISSING", left.GetState_UniqueId() ?? leftEndpoint.Pin);
                var rightNet = right.GetState_Net() ?? throw new ApiException(422, "PCB_SWAP_PAD_NET_MISSING", right.GetState_UniqueId() ?? rightEndpoint.Pin);
                var leftBefore = leftNet.GetState_Name() ?? "";
                var rightBefore = rightNet.GetState_Name() ?? "";
                if (leftBefore.Length == 0 || rightBefore.Length == 0 || leftBefore.Equals(rightBefore, StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(422, "PCB_SWAP_PAD_NET_INVALID", $"{leftBefore}<->{rightBefore}");
                // Exact only for unrouted endpoints: reassigning a routed net would need a
                // connected-subgraph partition, which this route does not attempt.
                if (opUnroute)
                {
                    foreach (var net in new[] { leftBefore, rightBefore })
                        if (census.TryGetValue(net, out var copper) && (copper.Fixed > 0 || copper.LockedRouting > 0))
                            throw new ApiException(422, copper.Fixed > 0 ? "TYPED_PAD_NET_CONNECTED_COPPER_UNSUPPORTED" : "PCB_SWAP_UNROUTE_LOCKED_ROUTING", "routed_copper=unroute removes only free, unlocked tracks, arcs and vias.", copper.ToJson(net));
                }
                else if (routed.Contains(leftBefore) || routed.Contains(rightBefore))
                    throw new ApiException(422, "TYPED_PAD_NET_CONNECTED_COPPER_UNSUPPORTED", "The typed pad-net swap is exact only for nets without tracks, arcs, vias, fills, regions or polygons.", new
                    {
                        source_unique_id = uid,
                        left_net = leftBefore,
                        right_net = rightBefore
                    });
                targets.Add((uid, leftEndpoint, rightEndpoint, left, right, leftNet, rightNet, leftBefore, rightBefore));
            }
        }
        // Every target resolved and validated: only now remove the declared nets' routing.
        var unrouted = UnrouteDeclaredNets(server, board, context, operations);
        var evidence = new JsonArray();
        server.PreProcess();
        try
        {
            foreach (var target in targets)
            {
                target.Left.BeginModify();
                try { ((PCB.IPCB_Primitive)target.Left).SetState_Net(target.RightNet); }
                finally { target.Left.EndModify(); }
                target.Right.BeginModify();
                try { ((PCB.IPCB_Primitive)target.Right).SetState_Net(target.LeftNet); }
                finally { target.Right.EndModify(); }
            }
        }
        finally { server.PostProcess(); }
        foreach (var target in targets)
        {
            var leftAfter = target.Left.GetState_Net()?.GetState_Name() ?? "";
            var rightAfter = target.Right.GetState_Net()?.GetState_Name() ?? "";
            if (!leftAfter.Equals(target.RightBefore, StringComparison.OrdinalIgnoreCase) || !rightAfter.Equals(target.LeftBefore, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "TYPED_PAD_NET_SWAP_NO_MUTATION", "The typed pad-net exchange did not read back exactly.", new
                {
                    source_unique_id = target.Uid,
                    left_pad = target.LeftEndpoint.Pin,
                    right_pad = target.RightEndpoint.Pin,
                    left_before = target.LeftBefore,
                    right_before = target.RightBefore,
                    left_after = leftAfter,
                    right_after = rightAfter
                });
            evidence.Add(new JsonObject { { "source_unique_id", target.Uid }, { "left_pad_unique_id", target.Left.GetState_UniqueId() ?? "" }, { "left_pad_name", target.Left.GetState_Name() ?? "" }, { "right_pad_unique_id", target.Right.GetState_UniqueId() ?? "" }, { "right_pad_name", target.Right.GetState_Name() ?? "" }, { "left_net_before", target.LeftBefore }, { "right_net_before", target.RightBefore }, { "left_net_after", leftAfter }, { "right_net_after", rightAfter } });
        }
        var document = IClientHelper.GetDocumentByPath(client, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.PcbPath);
        document.SetModified(true);
        return new JsonObject { { "unrouted_copper", unrouted }, { "route", "typed-pad-net" }, { "native_api", "IPCB_Pad.GetState_Net + IPCB_Primitive.SetState_Net inside IPCB_ServerInterface.PreProcess/PostProcess" }, { "native_command_returned", true }, { "selected_pad_count", targets.Count * 2 }, { "focus_required", false }, { "visibility_required", false }, { "synthesized_input", false }, { "pairs", evidence }, { "authority", "typed PCB object API on exact component-owned unrouted pads; the reverse design update, compiled delta, board-wide pad guard, links, sync and DRC are verified by the transaction" } };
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

    /// <summary>Typed readout of the global interactive-routing pin-swap option (PCB:PinSwap command state) for the
    /// given PCB document, made current through the client API; no dialog and no input.</summary>
    internal static JsonObject PinSwapOptionReadout(IClient client, string pcbPath)
    {
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        ForegroundLease.ShowDocument(client, document);
        var state = PcbPinSwapCommandState(client);
        return new JsonObject { { "native_command", "PCB:PinSwap" }, { "enabled", state.Enabled }, { "checked", state.Checked }, { "visible", state.Visible }, { "caption", state.Caption }, { "authority", "IProcessLauncherHelper.GetCommandState on the PCB document made current by IClientHelper.ShowDocument; no dialog, no input" } };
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

    private static bool IsPairPlan(JsonObject plan) => plan["operations"]!.AsArray().OfType<JsonObject>().Where(value => value["kind"]?.GetValue<string>() == "swap").Any(value => value["mode"]?.GetValue<string>() == "pair");

    private static HashSet<string> TargetInteractionPadIds(NativeContext context, JsonObject plan)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in plan["operations"]!.AsArray().OfType<JsonObject>().Where(value => value["kind"]?.GetValue<string>() == "swap"))
        {
            var uid = operation["source_unique_id"]!.GetValue<string>();
            var matches = PcbComponents(board, context.PcbPath).Where(value => PcbKey(context.Mirror, value.GetState_SourceUniqueId()).Equals(PcbUid(context.Mirror, uid), StringComparison.OrdinalIgnoreCase)).ToArray();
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

    private static JsonArray ConfigurePcbSwapMetadata(IClient client, NativeContext context, JsonElement[] operations, JsonObject plan)
    {
        // The PCB component carries its own source unique id; schematic pins and pair endpoints are keyed by the
        // schematic uid of the operation. Map back, or every pad looks pin-less and no metadata is written.
        var schematicUidByPcb = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in operations.Where(value => Required(value, "kind") == "swap"))
            schematicUidByPcb[PcbUid(context.Mirror, Required(operation, "source_unique_id"))] = Required(operation, "source_unique_id");
        var targetUids = schematicUidByPcb.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targetUids.Count == 0)
            return [];
        var pairEndpointKeys = operations.Where(value => Required(value, "kind") == "swap" && Required(value, "mode") == "pair").SelectMany(value => Array(value, "pin_pairs").SelectMany(pair => new[] { Endpoint(pair, "left"), Endpoint(pair, "right") }.Select(endpoint => $"{Required(value, "source_unique_id")}/{endpoint.PartId}/{endpoint.Pin}"))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var document = IClientHelper.GetDocumentByPath(client, context.PcbPath) ?? IClientHelper.OpenDocument(client, "PCB", context.PcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.PcbPath);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.PcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.PcbPath);
        var changes = new JsonArray();
        var components = PcbComponents(board, context.PcbPath).Where(value => targetUids.Contains(PcbKey(context.Mirror, value.GetState_SourceUniqueId()))).ToArray();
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
                var uid = schematicUidByPcb[PcbKey(context.Mirror, component.GetState_SourceUniqueId())];
                var pins = ComponentParts(context.Mirror["parts"]!.AsArray().OfType<JsonObject>().ToArray(), uid).SelectMany(value => value["pins"]!.AsArray().OfType<JsonObject>()).ToArray();
                if (pins.Length == 0)
                    throw new ApiException(422, "PCB_SWAP_TARGET_PINS_MISSING", $"{uid}: the compiled schematic part has no pins to map onto the PCB pads.");
                var pads = ComponentPads(board, component, context.PcbPath);
                var pinConfigured = false;
                var partConfigured = false;
                foreach (var pad in pads)
                {
                    var name = pad.GetState_Name() ?? "";
                    var matches = pins.Where(value => value["number"]!.GetValue<string>().Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                    // A footprint pad without a schematic pin (thermal/mechanical pad) carries no swap ids: nothing to set.
                    if (matches.Length == 0)
                        continue;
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
            // The typed pad-net route exchanges the two pads' nets directly and does not
            // consume board pin-pair topology, so it registers none.
            var registerPinPairs = SwapExecutionRoute(operations).Route != "typed-pad-net";
            foreach (var operation in operations.Where(value => registerPinPairs && Required(value, "kind") == "swap" && Required(value, "mode") != "pair"))
            {
                var uid = Required(operation, "source_unique_id");
                var component = components.Single(value => PcbKey(context.Mirror, value.GetState_SourceUniqueId()).Equals(PcbUid(context.Mirror, uid), StringComparison.OrdinalIgnoreCase));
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
                {
                    PcbPreSave.Clear(document);
                    document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved();
                }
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

    /// <summary>PINSWAP25: the swap's Update Schematics normalizes pin swaps; Altium only emits SwapPin rows with
    /// PinSwapBy_Pin on, so the sync runs inside SwapOptionScope (set, sync, restore both, read back). The options
    /// are not marked modified: the persisted values stay the net-label method set by ConfigureSwapUpdateMethod.</summary>
    private static T NormalizingSchematicSync<T>(IProject project, Func<T> sync)
    {
        try
        {
            return SwapOptionScope.WithPinSwapByPin(
                () => new SwapOptionScope.PinSwapOptions(project.DM_GetPinSwapBy_Pin(), project.DM_GetPinSwapBy_Netlabel()),
                value => { project.DM_SetPinSwapBy_Pin(value.ByPin); project.DM_SetPinSwapBy_Netlabel(value.ByNetlabel); },
                _ => sync());
        }
        catch (SwapOptionScope.SetMismatchException error)
        {
            throw new ApiException(422, "NATIVE_SWAP_OPTION_SET_FAILED", error.Message, new { before = new { by_pin = error.Before.ByPin, by_netlabel = error.Before.ByNetlabel }, during = new { by_pin = error.During.ByPin, by_netlabel = error.During.ByNetlabel } }, error);
        }
        catch (SwapOptionScope.RestoreMismatchException error)
        {
            throw new ApiException(500, "NATIVE_SWAP_OPTION_RESTORE_FAILED", error.Message, new { before = new { by_pin = error.Before.ByPin, by_netlabel = error.Before.ByNetlabel }, after = error.After is { } after ? new { by_pin = after.ByPin, by_netlabel = after.ByNetlabel } : null, sync_error = error.InnerException?.Message }, error);
        }
    }

    private static bool PinUpdateRoute(JsonElement[] operations) => SwapExecutionRoute(operations).Route is "typed-pad-net" or "native-pin-pairs" or "selection-command";

    /// <summary>Declared pin pairs of the plan's swaps (schematic source component, part, pin numbers): the only
    /// schematic pins the "pin" update method may change.</summary>
    private static PinSwapSheetCheck.DeclaredPair[] DeclaredPinPairs(JsonElement[] operations) =>
        operations.Where(op => JsonFields.String(op, "kind") == "swap").SelectMany(op => Array(op, "pin_pairs").Select(pair =>
        {
            var left = pair.GetProperty("left");
            var right = pair.GetProperty("right");
            if (left.GetProperty("part_id").GetInt32() != right.GetProperty("part_id").GetInt32())
                throw new ApiException(422, "SCHEMATIC_PIN_SWAP_CROSS_PART", "The pin update method checks pin swaps within one part.");
            return new PinSwapSheetCheck.DeclaredPair(Required(op, "source_unique_id"), left.GetProperty("part_id").GetInt32(), left.GetProperty("pin").GetString()!, right.GetProperty("pin").GetString()!);
        })).ToArray();

    private static void ConfigureSwapUpdateMethod(IProject project, string? updateMethod, JsonElement[] operations)
    {
        if (!operations.Any(value => Required(value, "kind") == "swap"))
            return;
        if (updateMethod is not ("net-label" or "pin"))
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
        var partRows = context.Mirror["parts"]!.AsArray().OfType<JsonObject>().Select(part => new AnnotationLinkCore.SchematicPart(part["source_unique_id"]?.GetValue<string>() ?? "", part["designator"]?.GetValue<string>() ?? "", part["part_id"]?.GetValue<int>() ?? 0, part["max_part_count"]?.GetValue<int>() ?? 1)).ToArray();
        foreach (var group in context.Mirror["parts"]!.AsArray().OfType<JsonObject>().Where(part => part["source_unique_id"]!.GetValue<string>().Length > 0).GroupBy(part => part["source_unique_id"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var names = group.Select(part => part["designator"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (names.Length != 1)
                issues.Add($"schematic UID {group.Key} has conflicting designators: {string.Join(",", names)}");
            else
                schematic[group.Key] = names[0];
        }
        var pcbRows = PcbLinkRows(context.PcbPath);
        // Hierarchical boards carry the sheet-symbol path in the PCB UID ("SHEET\SUB\COMP"); link it by its leaf.
        var keys = AnnotationLinkCore.SchematicKeys(pcbRows.Select(row => row.Uid), schematic.Keys);
        string Key(string uid) => keys.TryGetValue(uid, out var key) ? key : uid;
        foreach (var group in pcbRows.Where(row => row.Uid.Length > 0).GroupBy(row => Key(row.Uid), StringComparer.OrdinalIgnoreCase))
            if (group.Count() != 1)
                issues.Add($"PCB UID {group.Key} occurs {group.Count()} times");
        var pcb = pcbRows.Where(row => row.Uid.Length > 0).GroupBy(row => Key(row.Uid), StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Designator, StringComparer.OrdinalIgnoreCase);
        foreach (var uid in schematic.Keys.Except(pcb.Keys, StringComparer.OrdinalIgnoreCase))
        {
            // A multi-part component links through one part's UID; its other parts are linked when exactly
            // one sibling gate (same component designator) carries the PCB link with that component designator.
            if (AnnotationLinkCore.LinkedThroughSibling(uid, partRows, pcb))
                continue;
            issues.Add($"schematic UID {uid} has no PCB link");
        }
        foreach (var uid in pcb.Keys.Except(schematic.Keys, StringComparer.OrdinalIgnoreCase))
            issues.Add(!AnnotationLinkCore.Leaf(uid).Equals(uid, StringComparison.OrdinalIgnoreCase) && schematic.ContainsKey(AnnotationLinkCore.Leaf(uid))
                ? $"PCB UID {uid} has no unique schematic link (leaf {AnnotationLinkCore.Leaf(uid)} is carried by several PCB components, e.g. a repeated channel)"
                : $"PCB UID {uid} has no schematic link");
        var links = schematic.Keys.Intersect(pcb.Keys, StringComparer.OrdinalIgnoreCase).ToDictionary(uid => uid, uid => (Designator: schematic[uid], PcbDesignator: pcb[uid]), StringComparer.OrdinalIgnoreCase);
        return new(links, issues.Order(StringComparer.Ordinal).ToArray());
    }
    /// <summary>The PCB-linked UID of the physical component that owns schematic part <paramref name="uid"/>: the UID
    /// itself when the board carries it, else the single sibling part (same designator, multi-part component) the board
    /// carries; otherwise the UID unchanged (the link checks then report it).</summary>
    internal static string PcbUid(JsonObject mirror, string uid) => PcbUidCache.GetOrCreateValue(mirror).GetOrAdd(uid, key => ResolvePcbUid(mirror, key));

    // Memoized per mirror (a context's mirror is not mutated after it is hashed).
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonObject, System.Collections.Concurrent.ConcurrentDictionary<string, string>> PcbUidCache = new();

    private static string ResolvePcbUid(JsonObject mirror, string uid)
    {
        var pcbUids = PcbKeys(mirror).Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (pcbUids.Contains(uid))
            return uid;
        var parts = mirror["parts"]?.AsArray().OfType<JsonObject>().ToArray() ?? System.Array.Empty<JsonObject>();
        var owner = parts.FirstOrDefault(value => (value["source_unique_id"]?.GetValue<string>() ?? "").Equals(uid, StringComparison.OrdinalIgnoreCase));
        if (owner is null || (owner["max_part_count"]?.GetValue<int>() ?? 1) < 2)
            return uid;
        var designator = ComponentDesignator(owner);
        var linked = parts.Where(value => (value["max_part_count"]?.GetValue<int>() ?? 1) > 1 && ComponentDesignator(value).Equals(designator, StringComparison.OrdinalIgnoreCase))
            .Select(value => value["source_unique_id"]?.GetValue<string>() ?? "").Where(pcbUids.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return linked.Length == 1 ? linked[0] : uid;
    }

    /// <summary>The schematic UID a PCB component source UID links to (<see cref="AnnotationLinkCore.SchematicKeys"/>):
    /// a hierarchical board carries the sheet-symbol path ("SHEET\SUB\COMP"), the schematic part only the leaf.</summary>
    internal static string PcbKey(JsonObject mirror, string? pcbUid)
    {
        var uid = AnnotationLinkCore.Stable(pcbUid);
        return PcbKeys(mirror).TryGetValue(uid, out var key) ? key : uid;
    }
    private static IReadOnlyDictionary<string, string> PcbKeys(JsonObject mirror) => PcbKeyCache.GetValue(mirror, value => AnnotationLinkCore.SchematicKeys(
        value["pcb_component_swap_settings"]?.AsArray().OfType<JsonObject>().Select(row => row["source_unique_id"]?.GetValue<string>() ?? "") ?? [],
        value["parts"]?.AsArray().OfType<JsonObject>().Select(part => part["source_unique_id"]?.GetValue<string>() ?? "") ?? []));
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonObject, IReadOnlyDictionary<string, string>> PcbKeyCache = new();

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

    // One board walk (components, pads, routed nets) instead of one full walk per component: the per-component scan
    // cost components x board objects native calls (24 min on a 1046-component board). Each pad's owner is resolved
    // once (IPCB_Pad.Component) and asked once whether PadByName(pad name) is this pad; AnnotationSwapPadOwnerCore builds
    // the same rows in the same order. Identity preconditions not met (empty/duplicate unique ids, an owner that is
    // not a board component) -> the per-component scan, unchanged.
    private static JsonArray PcbPadOwnerRows(string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var componentKind = (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject");
        var padKind = (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject");
        var routedKinds = new HashSet<int> { (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eFillObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject"), (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject") };
        var routedNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var components = new List<PCB.IPCB_Component>();
        var pads = new List<PCB.IPCB_Pad>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var kind = value.Internal_GetState_ObjectID();
                if (kind == componentKind)
                    components.Add((PCB.IPCB_Component)value);
                else if (kind == padKind)
                    pads.Add((PCB.IPCB_Pad)value);
                else if (routedKinds.Contains(kind) && AltiumCast.Pcb<PCB.IPCB_Net>((PCB.IPCB_Primitive?)((PCB.IPCB_Primitive)value).Internal_GetState_Net(), "eNetObject")?.GetState_Name() is { } routedName && !string.IsNullOrWhiteSpace(routedName))
                    routedNets.Add(routedName);
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        var componentRows = new AnnotationSwapPadOwnerCore.Component[components.Count];
        var componentIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < components.Count; index++)
        {
            var component = components[index];
            componentRows[index] = new(component.GetState_UniqueId() ?? "", component.GetState_SourceUniqueId() ?? "", component.GetState_SourceDesignator() ?? "", PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "", component.GetState_UnionIndex());
            if (componentRows[index].UniqueId.Length == 0 || !componentIndex.TryAdd(componentRows[index].UniqueId, index))
                return LegacyPcbPadOwnerRows(path);
        }
        var padRows = new AnnotationSwapPadOwnerCore.Pad[pads.Count];
        for (var index = 0; index < pads.Count; index++)
        {
            var pad = pads[index];
            var ownerIndex = -1;
            if (AltiumCast.Pcb<PCB.IPCB_Component>((PCB.IPCB_Primitive?)pad.Internal_GetState_Component(), "eComponentObject") is { } owner && !componentIndex.TryGetValue(owner.GetState_UniqueId() ?? "", out ownerIndex))
                return LegacyPcbPadOwnerRows(path);
            padRows[index] = new(pad.GetState_UniqueId() ?? "", pad.GetState_Name() ?? "", pad.GetState_Net()?.GetState_Name() ?? "", !pad.GetState_Moveable(), pad.GetState_UnionIndex(), pad.GetState_OwnerPart_ID(), pad.GetState_SwapID_Pad() ?? "", pad.GetState_SwapID_Part() ?? "", pad.GetState_SwappedPadName() ?? "", ownerIndex, ownerIndex >= 0 && OwnerPadMatches(components[ownerIndex], pad));
        }
        return AnnotationSwapPadOwnerCore.SingleWalkEligible(componentRows, padRows) ? AnnotationSwapPadOwnerCore.Rows(componentRows, padRows, routedNets) : LegacyPcbPadOwnerRows(path);
    }

    private static bool OwnerPadMatches(PCB.IPCB_Component component, PCB.IPCB_Pad pad)
    {
        var candidate = AltiumCast.Pcb<PCB.IPCB_Pad>((PCB.IPCB_Primitive?)component.Internal_Getstate_PadByName(pad.GetState_Name() ?? ""), "ePadObject");
        if (candidate is null)
            return false;
        var candidateId = candidate.GetState_UniqueId() ?? "";
        var padId = pad.GetState_UniqueId() ?? "";
        return ReferenceEquals(candidate, pad) || (candidateId.Length > 0 && candidateId.Equals(padId, StringComparison.OrdinalIgnoreCase));
    }

    // Per-component scan (one board walk per component); fallback of PcbPadOwnerRows and its equivalence reference.
    private static JsonArray LegacyPcbPadOwnerRows(string path)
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
        // PCB pads carry the PCB component's source unique id, which can differ from the schematic one: map it the same way the plan does.
        var pcbUids = uids.Select(uid => PcbUid(context.Mirror, uid)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetRows = ownerRows.Where(value => pcbUids.Contains(PcbKey(context.Mirror, value["owner_source_unique_id"]?.GetValue<string>()))).ToArray();
        var groupField = pairMode ? "pair_swap_id" : "pin_swap_id";
        var links = LinkState(context);
        var linksResolved = links.Issues.Length == 0;
        var groupsAdvertised = selectedPins.Length == endpointKeys.Count && selectedPins.All(value => !string.IsNullOrWhiteSpace(value.Pin[groupField]?.GetValue<string>()));
        var expectedGroups = selectedPins.Select(value => value.Pin[groupField]?.GetValue<string>() ?? "").Where(value => value.Length > 0).ToHashSet(StringComparer.Ordinal);
        var pcbGroupsAdvertised = pairMode ? targetRows.Length == endpointKeys.Count : targetRows.Length == endpointKeys.Count && targetRows.All(value => expectedGroups.Contains(value["swap_id_pad"]?.GetValue<string>() ?? ""));
        var padMappingComplete = targetRows.Length == endpointKeys.Count && targetRows.All(row => { var name = row["pad_name"]?.GetValue<string>() ?? ""; var pin = selectedPins.SingleOrDefault(value => value.Pin["number"]!.GetValue<string>().Equals(name, StringComparison.OrdinalIgnoreCase)); return pin.Pin is not null && row["owner_part_id"]?.GetValue<int>() == PcbOwnerPartId(pin.Pin["part_id"]!.GetValue<int>()); });
        var targetNetTopology = new JsonArray(selectedPins.Select(value => CompiledNetTopology(context.Flattened, context.Mirror, value.Part["source_unique_id"]!.GetValue<string>(), value.Pin)).OrderBy(value => value["net"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
        var nativePairObjects = PcbDifferentialPairEvidence(context.PcbPath, plan);
        var nativePairObjectsComplete = !pairMode || nativePairObjects.Count == plan["differential_pair_contracts"]!.AsArray().Count * 2;
        var labelsPresent = selectedPins.Length == endpointKeys.Count && selectedPins.All(value => CompiledNetHasExplicitLabel(context.Flattened, value.Pin["net"]?.GetValue<string>() ?? ""));
        var twoEndedTargetNets = targetNetTopology.Count == endpointKeys.Count && targetNetTopology.OfType<JsonObject>().All(value => value["pin_count"]!.GetValue<int>() == 2 && value["remote_component_count"]!.GetValue<int>() == 1 && value["target_pin_count"]!.GetValue<int>() == 1);
        var ownershipConfirmed = ownerRows.Length == padIds.Count && ownerRows.All(value => !string.IsNullOrWhiteSpace(value["owner_unique_id"]?.GetValue<string>()) && !string.IsNullOrWhiteSpace(value["owner_source_unique_id"]?.GetValue<string>()));
        var padsBound = pads.OfType<JsonObject>().All(value => !string.IsNullOrWhiteSpace(value["net"]?.GetValue<string>()));
        var plannedUnrouteNets = PlannedUnrouteNets(operations, plan);
        var padsUnrouted = pads.OfType<JsonObject>().All(value => value["routed_or_plane_connected"]?.GetValue<bool>() == false || plannedUnrouteNets.Contains(value["net"]?.GetValue<string>() ?? ""));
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
                pads_unrouted = padsUnrouted,
                planned_unroute_nets = plannedUnrouteNets.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                pcb_target_uids = pcbUids.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                expected_swap_groups = expectedGroups.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                target_pad_rows = new JsonArray(ownerRows.Select(row => (JsonNode?)new JsonObject { { "pad_unique_id", row["pad_unique_id"]?.DeepClone() }, { "pad_name", row["pad_name"]?.DeepClone() }, { "owner_source_unique_id", row["owner_source_unique_id"]?.DeepClone() }, { "owner_part_id", row["owner_part_id"]?.DeepClone() }, { "swap_id_pad", row["swap_id_pad"]?.DeepClone() } }).ToArray())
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

    /// <summary>Compiled net of one target pin: the flattened document names each pin's part by its sheet-symbol path
    /// ("SHEET\COMP") while the plan target is the schematic UID ("COMP"), so the target is matched through
    /// <see cref="AnnotationLinkCore.TargetPins"/> (exact UID, else a leaf unique on the net; a repeated channel matches none).</summary>
    private static JsonObject CompiledNetTopology(IDocument flattened, JsonObject mirror, string sourceUniqueId, JsonObject targetPin)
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
        var pins = new List<INetItem>();
        if (found is not null)
            for (var index = 0; index < found.DM_PinCount(); index++)
                if (found.Internal_DM_Pins(index) is INetItem pin)
                    pins.Add(pin);
        var components = pins.Select(pin => StableUid(pin.DM_PartUniqueId() ?? "")).ToArray();
        var schematicUids = mirror["parts"]?.AsArray().OfType<JsonObject>().Select(part => part["source_unique_id"]?.GetValue<string>() ?? "") ?? [];
        var targetComponent = AnnotationLinkCore.TargetPins(components, sourceUniqueId, schematicUids);
        for (var index = 0; index < pins.Count; index++)
        {
            var pin = pins[index];
            var component = components[index];
            var number = pin.DM_PinNumber() ?? "";
            var isTarget = targetComponent[index] && pin.DM_PartID() == targetPin["part_id"]!.GetValue<int>() && number.Equals(targetPin["number"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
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
    /// <summary>The candidate-target exception holds only when every resource the transaction writes is itself a
    /// candidate target (no schematic or annotation file below a release root).</summary>
    private static void RequireCandidateResources(string[] resources)
    {
        var outside = resources.Where(path => !ServerConfig.IsCandidateOrDaily(path)).ToArray();
        if (outside.Length != 0)
            throw new ApiException(403, "ANNOTATION_SWAP_APPROVAL_REQUIRED", "A resource lies outside the candidate targets; supply approval_path.", new
            {
                resources = outside
            });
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
            { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
            result.Add(new(path, true, backup, Hash(path)));
        }
        return result.ToArray();
    }
    private static void SaveModified(IClient client, IProject project, string[] resources, bool forceProjectSave)
    {
        foreach (var path in resources.Where(path => !path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)))
        {
            var doc = IClientHelper.GetDocumentByPath(client, path);
            PcbPreSave.Clear(doc);
            if (doc?.GetModified() == true && !Etch.ProviderData.RestartRollbackCore.Sealed(doc.DoSafeFileSave("")))
                throw new ApiException(422, "DOCUMENT_SAVE_REJECTED", path);
        }
        var projectDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", project.DM_ProjectFullPath());
        if (forceProjectSave)
            projectDocument.SetModified(true);
        PcbPreSave.Clear(projectDocument);
        if (projectDocument.GetModified() && !Etch.ProviderData.RestartRollbackCore.Sealed(projectDocument.DoSafeFileSave("")))
            throw new ApiException(422, "PROJECT_SAVE_REJECTED", project.DM_ProjectFullPath());
    }
    /// <summary>Closes every design document and reopens only the PcbDocs. Sheets stay closed: opening a sheet in the
    /// job marks it modified and the guarded compile that follows refuses an already-open modified sheet; it loads
    /// closed sheets itself under its primitive-census guard. A sheet that is still modified is never discarded.</summary>
    /// <summary>PS-MEM-PEAK3: records private and managed MB at one native phase of the pin-swap apply into
    /// journal.memory_steps. Diagnostic only: it never forces a collection (PS-MEM-PEAK2 showed a forced full GC frees
    /// only 12-210 MB because the managed set is still reachable).</summary>
    private static void RecordMemoryStep(JsonArray steps, string step, JsonObject held)
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        // Numbers of the most recent GC (no collection is forced here): per-generation size and fragmentation after it.
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        string[] names = ["gen0", "gen1", "gen2", "loh", "poh"];
        var generations = new JsonObject();
        for (var i = 0; i < names.Length && i < info.GenerationInfo.Length; i++)
            generations[names[i]] = new JsonObject { { "size_after_mb", info.GenerationInfo[i].SizeAfterBytes / 1048576 }, { "fragmentation_after_mb", info.GenerationInfo[i].FragmentationAfterBytes / 1048576 } };
        steps.Add(new JsonObject { { "step", step }, { "utc", DateTimeOffset.UtcNow.ToString("O") }, { "private_mb", process.PrivateMemorySize64 / 1048576 }, { "managed_mb", GC.GetTotalMemory(false) / 1048576 }, { "gc_index", info.Index }, { "gc_generation", info.Generation }, { "gen2_collections", GC.CollectionCount(2) }, { "heap_size_mb", info.HeapSizeBytes / 1048576 }, { "committed_mb", info.TotalCommittedBytes / 1048576 }, { "fragmented_mb", info.FragmentedBytes / 1048576 }, { "pinned_objects", info.PinnedObjectsCount }, { "generations", generations }, { "held", held } });
    }
    /// <summary>PS-MEM-PEAK4: size of the apply's own long-lived structures and whether each dropped context is still
    /// reachable (weak probe), so the holder of the managed set can be named without a heap dump.</summary>
    private static JsonObject HeldMemory(Dictionary<string, SheetState> sheets, Dictionary<string, WeakReference> probes)
    {
        var held = new JsonObject { { "pre_apply_sheets", sheets.Count }, { "pre_apply_sheet_objects", sheets.Values.Sum(sheet => sheet.Objects.Count) }, { "pre_apply_sheet_chars", sheets.Values.Sum(sheet => sheet.Objects.Values.Sum(value => (long)value.Fingerprint.Length + (value.Text?.Length ?? 0) + (value.UniqueId?.Length ?? 0))) }, { "etch_compile_dirty_sheets", EtchCompileDirty.Count }, { "etch_compile_dirty_changes", EtchCompileDirty.Values.Sum(value => value.Changes.Count) } };
        foreach (var (name, probe) in probes)
            held[name + "_alive"] = probe.IsAlive;
        return held;
    }
    private static void Reopen(IClient client, string[] resources)
    {
        foreach (var path in resources.Where(IsDesignDocument))
        {
            var pcb = path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase);
            if (!pcb && IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true)
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "A candidate sheet is still modified before reopen; it is not discarded.", new { path });
            Close(client, path);
            if (pcb && IClientHelper.OpenDocument(client, "PCB", path) is null)
                throw new ApiException(422, "DOCUMENT_REOPEN_FAILED", path);
        }
    }
    /// <summary>Rollback reopens the restored documents inside this job, and opening a sheet marks it modified, so the
    /// guarded compile would refuse it. Close each sheet this job reopened, but only when its disk bytes equal the
    /// recorded source hash; the cold compile then loads it itself under the primitive-census guard.</summary>
    private static JsonArray CloseRestoredSheets(IClient client, BackupEntry[] restored)
    {
        var rows = new JsonArray();
        foreach (var entry in restored.Where(value => value.Existed && value.Path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase)))
        {
            var document = IClientHelper.GetDocumentByPath(client, entry.Path);
            if (document is null)
                continue;
            var actual = Hash(entry.Path);
            if (!actual.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(500, "ANNOTATION_SWAP_ROLLBACK_HASH_MISMATCH", entry.Path, new { expected = entry.Sha256, actual, stage = "cold-replan-close" });
            document.SetModified(false);
            Close(client, entry.Path);
            rows.Add(new JsonObject { { "path", entry.Path }, { "sha256", "sha256:" + actual }, { "closed", true } });
        }
        return rows;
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
            ForegroundLease.CloseDocument(client, doc);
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
    /// <summary>Every compiled part (gate) of the component that owns <paramref name="uid"/>. Each part of a
    /// multipart component has its own source unique id, so a part swap names one of them and the
    /// gates are joined by physical designator; a single-part component returns its own part only.</summary>
    internal static JsonObject[] ComponentParts(JsonObject[] parts, string uid)
    {
        var own = parts.Where(p => (p["source_unique_id"]?.GetValue<string>() ?? "").Equals(uid, StringComparison.OrdinalIgnoreCase)).ToArray();
        var designator = own.Length == 0 ? "" : ComponentDesignator(own[0]);
        if (own.Length == 0 || designator.Length == 0 || (own[0]["max_part_count"]?.GetValue<int>() ?? 1) < 2)
            return own;
        return parts.Where(p => own.Contains(p) || ((p["max_part_count"]?.GetValue<int>() ?? 1) > 1 && ComponentDesignator(p).Equals(designator, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private static string ComponentDesignator(JsonObject part) =>
        ComponentDesignator(part["designator"]?.GetValue<string>() ?? "", part["part_id"]?.GetValue<int>() ?? 0, part["max_part_count"]?.GetValue<int>() ?? 1);

    /// <summary>Component designator of one gate: the full physical designator carries the gate suffix on
    /// multipart parts (U11A, U11B, U1AA = part 27), so the suffix that matches the part id is stripped;
    /// a designator without that suffix (all gates named U2) is returned unchanged.</summary>
    internal static string ComponentDesignator(string full, int partId, int maxPartCount) => AnnotationLinkCore.ComponentDesignator(full, partId, maxPartCount);

    private static IPart[] ComponentNativeParts(IPart[] parts, string uid)
    {
        var own = parts.Where(part => string.Equals(PartStableId(part), uid, StringComparison.OrdinalIgnoreCase)).ToArray();
        var designator = own.Length == 0 ? "" : NativeComponentDesignator(own[0]);
        if (own.Length == 0 || designator.Length == 0 || own[0].DM_MaxPartCount() < 2)
            return own;
        return parts.Where(part => own.Contains(part) || (part.DM_MaxPartCount() > 1 && string.Equals(NativeComponentDesignator(part), designator, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private static string NativeComponentDesignator(IPart part) =>
        ComponentDesignator(part.DM_FullPhysicalDesignator() ?? part.DM_PhysicalDesignator() ?? "", part.DM_PartID(), part.DM_MaxPartCount());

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
        if (FileSha256.Bare(expected).Length != 64 || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(FileSha256.Bare(expected)), System.Text.Encoding.ASCII.GetBytes(FileSha256.Bare(actual))))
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
    private static string ProviderFingerprint() => ProviderDocuments.QualifiedHash(new JsonObject { { "provider", "org.etch.annotation-swap" }, { "version", Version }, { "native_assemblies", new JsonArray(typeof(ProjectHelper).Assembly.GetName().Name, typeof(ChangeServiceFactory).Assembly.GetName().Name) }, { "native_methods", new JsonArray("IDMObjectHelper.Part_SetOld/NewDesignator", "IChangeManager.CreateECO_ChangeObject(eModification_AnnotateComponent)", ReOverlay.Current?.Annotation?.PhysicalAnnotatorLabel ?? "overlay physical annotator", ReOverlay.Current?.Annotation?.GenerateEcoLabel ?? "overlay ECO generation", "IChangeManager.NormalizePinSwaps", "IChangeManager.ExecuteChanges(true)", "ProjectHelper.DoCompare(eCompareOnly)", "IDifferenceManager.Action_PerformECOs(true)", "IProcessLauncher.GetCommandState/SendMessage(PCB:PinSwap)", "IPCB_Component.SetState_EnablePinSwapping", "IPCB_Pad.SetState_SwapID_Pad", "IPCB_Primitive.SetState_Net (typed pad-net route)", "IPCB_PinPairsManager.InvalidateAll", "IPCB_PinPairsManager.Internal_CreateFromPins(Object)", "IPCB_PinPairsManager.GetPinPairOf", "IPCB_PinPair.Rebuild", "IPCB_BoardIterator complete pad/net census", "IPCB_Board batch DRC") }, { "pad_verification", "authorized set read fresh from the open board on every call; full board-wide before/after pad/net guard; typed owner required" }, { "pcb_pin_swap_state", "transaction-scoped native PCB:PinSwap checked state plus component-specific EnablePinSwapping and exact schematic swap IDs projected to component-owned PCB pads; exact declared board pin topology created and persisted before execution" }, { "governed_modal_path", "IPhysicalAnnotator.Initialize may raise the exact fingerprint-bound Eco Annotation acknowledgement; in-process policy only" }, { "misleading_stub_excluded", "IChangeManager.DM_CreateECO_SwapPin throws NotImplementedException in the installed implementation" }, { "ui_automation", "governed physical-annotation acknowledgement only; no synthesized input" } });
    private static string PolicyHash() => ProviderDocuments.QualifiedHash(new JsonObject { { "schema", "org.etch.annotation-swap-policy" }, { "version", Version }, { "minimum_approval_tier", "elevated" }, { "selection", "caller-declared-only" }, { "multipart_pin_identity", "source UID + part ID + pin number" }, { "expected_netlist_delta", "exact-derived two-net exchange contract for swaps" }, { "schematic_update_method", "net-label, explicit in plan and configured transactionally" }, { "native_semantics", "exact logical/physical annotation ECOs, NormalizePinSwaps, transaction-scoped PCB:PinSwap, PCB-specific component/pad swap configuration, exact native topology, native comparator propagation, and board-wide pad/net readback" }, { "pad_authorization", "all pads whose net is one of the two compiled endpoint nets; resolved once per plan and cached only by PcbDoc hash + exact provider fingerprint" }, { "transaction", "all project-pair resources and physical Annotation file with byte-exact rollback; candidate component/pad metadata is transactional and the global PCB:PinSwap command state is restored in finally" }, { "postconditions", new JsonArray("compiled logical netlist delta exact", "exactly two authorized pads mutually exchange nets per declared pair", "no other board pad changes net", "stable component links exact", "native sync empty", "native DRC clean", "PCB-specific swap metadata retained", "PCB:PinSwap command state restored") }, { "ui_automation", "governed physical-annotation acknowledgement only; no synthesized input" } });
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
    private static JsonObject VerifyDrcNonRegression(JsonObject before, JsonObject after, UnrouteExemption? exemption = null)
    {
        var beforeTotal = before["violation_count"]?.GetValue<int>() ?? throw new ApiException(500, "DRC_RECEIPT_INVALID", "Preflight DRC omitted violation_count.");
        var afterTotal = after["violation_count"]?.GetValue<int>() ?? throw new ApiException(500, "DRC_RECEIPT_INVALID", "Post-apply DRC omitted violation_count.");
        // A declared unroute (routed_copper=unroute) leaves the swapped connections as ratsnest: only un-routed-net
        // rows on a declared unroute net whose two primitives are both authorized pads of those nets may grow; every
        // other row, including un-routed rows elsewhere or by net alone, keeps the per-rule check.
        bool Declared(JsonObject row) => exemption is not null && DeclaredUnroutedRow(row, exemption.PadIds, exemption.Nets);
        var unroutedGrowth = 0;
        if (exemption is not null)
        {
            unroutedGrowth = Math.Max(0, Rows(after).Count(Declared) - Rows(before).Count(Declared));
            afterTotal -= unroutedGrowth;
        }
        var beforeWarnings = before["warning_count"]?.GetValue<int>() ?? 0;
        var afterWarnings = after["warning_count"]?.GetValue<int>() ?? 0;
        var beforeProfile = DrcRuleProfile(new JsonObject { { "violations", new JsonArray(Rows(before).Where(row => !Declared(row)).Select(row => row.DeepClone()).ToArray()) } });
        var afterProfile = DrcRuleProfile(new JsonObject { { "violations", new JsonArray(Rows(after).Where(row => !Declared(row)).Select(row => row.DeepClone()).ToArray()) } });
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
        if (before["drc_passed"]?.GetValue<bool>() == true && after["drc_passed"]?.GetValue<bool>() != true && unroutedGrowth == 0)
            regressions.Add(new JsonObject { { "kind", "clean-baseline-became-dirty" } });
        var result = new JsonObject { { "status", regressions.Count == 0 ? (afterTotal == 0 ? "clean" : "baseline-nonregressed") : "regressed" }, { "before_violation_count", beforeTotal }, { "after_violation_count", afterTotal }, { "before_warning_count", beforeWarnings }, { "after_warning_count", afterWarnings }, { "before_report_sha256", before["report_sha256"]?.DeepClone() }, { "after_report_sha256", after["report_sha256"]?.DeepClone() }, { "before_rule_profile", new JsonObject(beforeProfile.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value)).ToArray()) }, { "after_rule_profile", new JsonObject(afterProfile.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value)).ToArray()) }, { "regressions", regressions }, { "authority", "two native batch DRC runs; no increase in total, warnings, or any typed rule-identity bucket; a clean baseline must remain clean" } };
        if (exemption is not null)
            result["unroute_exemption"] = new JsonObject
            {
                { "match", "un-routed-net rule (eRule_BrokenNets) + net name from the native violation description (else short descriptor) in the declared unroute nets + both primitive pad unique ids in the authorized pad set of those nets" },
                { "nets", new JsonArray(exemption.Nets.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()) },
                { "unrouted_growth", unroutedGrowth },
                { "exempted_rows", new JsonArray(Rows(after).Where(Declared).Select(row => (JsonNode?)new JsonObject { { "net", UnroutedRowNet(row) }, { "pad1", (row["primitive1"] as JsonObject)?["unique_id"]?.DeepClone() }, { "pad2", (row["primitive2"] as JsonObject)?["unique_id"]?.DeepClone() }, { "description", row["description"]?.DeepClone() }, { "short_descriptor", row["short_descriptor"]?.DeepClone() } }).ToArray()) }
            };
        if (regressions.Count != 0)
        {
            // Diagnostics: the typed identity of every non-exempt post-apply row (rule kind + both primitives), so a
            // declared-unroute row that failed to match the exemption shows why.
            static JsonNode? Clip(JsonNode? value) => value is JsonValue v && v.TryGetValue<string>(out var text) ? (text.Length > 240 ? text[..240] : text) : null;
            static JsonNode? Identity(JsonNode? value) => value is JsonObject o ? new JsonObject { { "object_kind", o["object_kind"]?.DeepClone() }, { "unique_id", o["unique_id"]?.DeepClone() }, { "rule_kind", o["rule_kind"]?.DeepClone() } } : null;
            result["after_rows"] = new JsonArray(Rows(after).Where(row => !Declared(row)).Take(20).Select(row => (JsonNode?)new JsonObject { { "rule", Identity(row["rule"]) }, { "primitive1", Identity(row["primitive1"]) }, { "primitive2", Identity(row["primitive2"]) }, { "description", Clip(row["description"]) }, { "short_descriptor", Clip(row["short_descriptor"]) } }).ToArray());
            result["exempt_pad_ids"] = exemption is null ? null : new JsonArray(exemption.PadIds.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
        }
        if (regressions.Count != 0)
            throw new ApiException(422, "NATIVE_DRC_REGRESSION", "Native PCB DRC regressed from the transaction-bound preflight baseline.", result.DeepClone());
        return result;
    }
    // Native TRuleKind of the Un-Routed Net rule (live readback: AD26 reports eRule_BrokenNets, never "UnRoutedNet").
    private static bool IsUnroutedRow(JsonObject row) => (row["rule"] as JsonObject)?["rule_kind"]?.GetValue<string>() == "eRule_BrokenNets";
    private static IEnumerable<JsonObject> Rows(JsonObject receipt) => (receipt["violations"] as JsonArray ?? throw new ApiException(500, "DRC_RECEIPT_INVALID", "Native DRC receipt omitted typed violations.")).OfType<JsonObject>();

    internal sealed record UnrouteExemption(IReadOnlySet<string> PadIds, IReadOnlySet<string> Nets);

    /// <summary>The net of a native un-routed-net violation, from its native description or short descriptor:
    /// the last "Net NAME" before " Between " (report form "Un-Routed Net Constraint: Net NAME Between Pad A-1(...)
    /// ... And Pad B-2(...) ...", or the bare "Net NAME Between ..."); null when absent or ambiguous.</summary>
    internal static string? UnroutedRowNet(JsonObject row)
    {
        foreach (var field in new[] { "description", "short_descriptor" })
        {
            var text = row[field] is JsonValue value && value.TryGetValue<string>(out var raw) ? raw : "";
            var between = text.IndexOf(" Between ", StringComparison.Ordinal);
            if (between < 0)
                continue;
            var head = text[..between];
            var start = head.LastIndexOf("Net ", StringComparison.Ordinal);
            if (start < 0 || (start > 0 && head[start - 1] != ' ' && head[start - 1] != ':'))
                continue;
            var net = head[(start + 4)..].Trim();
            if (net.Length > 0 && !net.Any(char.IsWhiteSpace))
                return net;
        }
        return null;
    }

    /// <summary>An un-routed-net row on a declared unroute net whose two native primitives are both authorized pads
    /// of the declared unroute nets. Never by net alone.</summary>
    internal static bool DeclaredUnroutedRow(JsonObject row, IReadOnlySet<string> padIds, IReadOnlySet<string> nets)
    {
        if (!IsUnroutedRow(row))
            return false;
        var net = UnroutedRowNet(row);
        if (net is null || !nets.Contains(net))
            return false;
        var ids = new[] { row["primitive1"], row["primitive2"] }.OfType<JsonObject>().Select(value => value["unique_id"]?.GetValue<string>()).ToArray();
        return ids.Length == 2 && ids.All(value => !string.IsNullOrEmpty(value) && padIds.Contains(value));
    }

    /// <summary>Board pads on the planned unroute nets (the authorized pad-net set holds every pad of both nets of
    /// each pair) plus those nets: the only un-routed-net rows the DRC gate may exempt.</summary>
    private static UnrouteExemption UnrouteDrcExemption(JsonObject plan, HashSet<string> nets)
    {
        var pads = (plan["authorized_pad_net_set"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(value => nets.Contains(value["net"]?.GetValue<string>() ?? ""))
            .Select(value => value["pad_unique_id"]?.GetValue<string>() ?? "").Where(value => value.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new UnrouteExemption(pads, nets);
    }

    internal static string SyncPreflightPolicy(string? value) => value switch
    {
        null or "refuse" => "refuse",
        "keep-unrelated" => "keep-unrelated",
        _ => throw new ApiException(400, "SYNC_PREFLIGHT_POLICY_INVALID", "sync_preflight must be refuse or keep-unrelated.", new { sync_preflight = value })
    };

    /// <summary>Stable IDs of source-actionable differences without connectivity impact (optionally only those in <paramref name="within"/>).</summary>
    private static HashSet<string> UnrelatedSourceDifferenceIds(string artifactPath, IReadOnlySet<string>? within)
    {
        var rows = ProviderDocuments.Read(artifactPath)["advisory"]?["native_differences"] as JsonArray ?? throw new ApiException(500, "SYNC_ARTIFACT_INVALID", "Native synchronization artifact omitted advisory.native_differences.", new { artifact_path = artifactPath });
        return rows.OfType<JsonObject>().Where(row => row["valid_update_source"]?.GetValue<bool>() == true && !HasConnectivityImpact(row))
            .Select(row => row["difference_id"]?.GetValue<string>() ?? "").Where(value => value.Length > 0 && (within is null || within.Contains(value))).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static HashSet<string> PreexistingTargetOnlyIds(string artifactPath)
    {
        var rows = ProviderDocuments.Read(artifactPath)["advisory"]?["native_differences"] as JsonArray ?? throw new ApiException(500, "SYNC_ARTIFACT_INVALID", "Native synchronization artifact omitted advisory.native_differences.", new { artifact_path = artifactPath });
        return ReverseSyncKeepCore.PreexistingTargetOnly(rows.OfType<JsonObject>().Select(row => (row["difference_id"]?.GetValue<string>() ?? "", row["valid_update_source"]?.GetValue<bool>() == true)));
    }

    internal static bool HasConnectivityImpact(JsonObject row) => (row["impact"]?["domains"] as JsonArray)?.Any(value => string.Equals(value?.GetValue<string>(), "connectivity", StringComparison.OrdinalIgnoreCase)) != false;

    /// <summary>Free, unlocked routing: unroute never removes polygon- or component-owned or locked objects.</summary>
    private static bool Removable(PCB.IPCB_Primitive value) => !value.GetState_InPolygon() && !value.GetState_InComponent() && value.GetState_Moveable();

    private sealed class NetCopper
    {
        internal int Track, Arc, Via, LockedRouting, Fill, Region, Polygon, Owned;
        internal int Fixed => Fill + Region + Polygon + Owned;
        internal int Total => Track + Arc + Via + LockedRouting + Fixed;
        internal JsonObject ToJson(string net) => new() { { "net", net }, { "track", Track }, { "arc", Arc }, { "via", Via }, { "locked_routing", LockedRouting }, { "fill", Fill }, { "region", Region }, { "polygon", Polygon }, { "polygon_or_component_owned", Owned } };
    }

    /// <summary>Per-net copper census (null = every net): free unlocked tracks/arcs/vias, locked routing, and fixed copper.</summary>
    private static Dictionary<string, NetCopper> NetCopperCensus(PCB.IPCB_Board board, IReadOnlySet<string>? nets)
    {
        var ids = new Dictionary<int, string> { [(int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject")] = "track", [(int)AltiumEnum.Value<PCB.TObjectId>("eArcObject")] = "arc", [(int)AltiumEnum.Value<PCB.TObjectId>("eViaObject")] = "via", [(int)AltiumEnum.Value<PCB.TObjectId>("eFillObject")] = "fill", [(int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject")] = "region", [(int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject")] = "polygon" };
        var result = new Dictionary<string, NetCopper>(StringComparer.OrdinalIgnoreCase);
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "");
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (!ids.TryGetValue(value.Internal_GetState_ObjectID(), out var kind))
                    continue;
                var primitive = (PCB.IPCB_Primitive)value;
                var name = ((PCB.IPCB_Net?)primitive.Internal_GetState_Net())?.GetState_Name();
                if (string.IsNullOrWhiteSpace(name) || nets is not null && !nets.Contains(name))
                    continue;
                if (!result.TryGetValue(name, out var copper))
                    result[name] = copper = new NetCopper();
                if (kind is "fill")
                    copper.Fill++;
                else if (kind is "region")
                    copper.Region++;
                else if (kind is "polygon")
                    copper.Polygon++;
                else if (primitive.GetState_InPolygon() || primitive.GetState_InComponent())
                    copper.Owned++;
                else if (!primitive.GetState_Moveable())
                    copper.LockedRouting++;
                else if (kind is "track")
                    copper.Track++;
                else if (kind is "arc")
                    copper.Arc++;
                else
                    copper.Via++;
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result;
    }
    /// <summary>Nets whose routed copper the plan itself removes (routed_copper=unroute): exactly the plan's
    /// unroute_copper rows with only free, unlocked tracks/arcs/vias. Copper the plan does not remove (fills,
    /// regions, polygons, locked routing, any other net) still fails the unrouted-pad health check.</summary>
    internal static HashSet<string> PlannedUnrouteNets(JsonElement[] operations, JsonObject plan)
    {
        var nets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!DeclaresUnroute(operations))
            return nets;
        foreach (var row in (plan["unroute_copper"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            int Count(string key) => row[key]?.GetValue<int>() ?? 0;
            var net = row["net"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(net) && Count("locked_routing") == 0 && Count("fill") + Count("region") + Count("polygon") + Count("polygon_or_component_owned") == 0)
                nets.Add(net);
        }
        return nets;
    }

    private static bool DeclaresUnroute(JsonElement[] operations) => operations.Any(value => value.ValueKind == JsonValueKind.Object && JsonFields.String(value, "kind") == "swap" && JsonFields.String(value, "routed_copper") == "unroute");

    /// <summary>routed_copper=unroute: removes the tracks, arcs and vias of both nets of every declared pad pair
    /// (typed IPCB_Board.RemovePCBObject) so the exchange leaves ratsnest instead of mis-netted copper. Fills, regions
    /// and polygons stay and keep the routed-copper refusal.</summary>
    private static JsonObject UnrouteDeclaredNets(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, NativeContext context, JsonElement[] operations)
    {
        var nets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in operations.Where(value => Required(value, "kind") == "swap" && JsonFields.String(value, "routed_copper") == "unroute"))
        {
            var uid = Required(operation, "source_unique_id");
            var physical = PcbUid(context.Mirror, uid);
            var matched = PcbComponents(board, context.PcbPath).Where(value => PcbKey(context.Mirror, value.GetState_SourceUniqueId()).Equals(physical, StringComparison.OrdinalIgnoreCase)).ToArray();
            var component = matched.Length == 1 ? matched[0] : throw new ApiException(422, "PCB_SWAP_TARGET_LINK_INVALID", uid, new { component_count = matched.Length });
            foreach (var pair in Array(operation, "pin_pairs"))
                foreach (var endpoint in new[] { Endpoint(pair, "left"), Endpoint(pair, "right") })
                {
                    var pad = (PCB.IPCB_Pad?)component.Internal_Getstate_PadByName(endpoint.Pin) ?? throw new ApiException(422, "PCB_SWAP_PAD_MISSING", $"{uid}/{endpoint.Pin}");
                    var name = pad.GetState_Net()?.GetState_Name();
                    if (!string.IsNullOrWhiteSpace(name))
                        nets.Add(name);
                }
        }
        var counts = new JsonObject();
        if (nets.Count == 0)
            return new JsonObject { { "nets", new JsonArray() }, { "removed", counts } };
        var kinds = new Dictionary<int, string> { [(int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject")] = "eTrackObject", [(int)AltiumEnum.Value<PCB.TObjectId>("eArcObject")] = "eArcObject", [(int)AltiumEnum.Value<PCB.TObjectId>("eViaObject")] = "eViaObject" };
        var doomed = new List<(PCB.IPCB_Primitive Primitive, string Kind)>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", context.PcbPath);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (kinds.TryGetValue(value.Internal_GetState_ObjectID(), out var kind) && ((PCB.IPCB_Net?)((PCB.IPCB_Primitive)value).Internal_GetState_Net())?.GetState_Name() is { } net && nets.Contains(net) && Removable((PCB.IPCB_Primitive)value))
                    doomed.Add(((PCB.IPCB_Primitive)value, kind));
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        server.PreProcess();
        try
        {
            foreach (var item in doomed)
                board.RemovePCBObject(item.Primitive);
        }
        finally { server.PostProcess(); }
        foreach (var group in doomed.GroupBy(value => value.Kind, StringComparer.Ordinal))
            counts[group.Key] = group.Count();
        var left = NetCopperCensus(board, nets).Where(pair => pair.Value.Total > 0).ToArray();
        if (left.Length > 0)
            throw new ApiException(422, "PCB_UNROUTE_INCOMPLETE", "Copper is left on a declared unroute net after removal.", new JsonArray(left.Select(pair => (JsonNode?)pair.Value.ToJson(pair.Key)).ToArray()));
        return new JsonObject { { "nets", new JsonArray(nets.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()) }, { "removed", counts }, { "native_api", "IPCB_Board.RemovePCBObject inside IPCB_ServerInterface.PreProcess/PostProcess" } };
    }

    /// <summary>Top-level receipt copy of the typed route's unroute evidence (nets, removed counts per
    /// object kind and their total); null when the plan declared no <c>routed_copper: "unroute"</c>.</summary>
    internal static JsonObject? UnrouteSummary(JsonObject routeEvidence)
    {
        if (routeEvidence["unrouted_copper"] is not JsonObject unrouted || unrouted["nets"] is not JsonArray nets || nets.Count == 0)
            return null;
        var removed = unrouted["removed"] as JsonObject ?? new JsonObject();
        var total = removed.Sum(pair => pair.Value?.GetValue<int>() ?? 0);
        return new JsonObject { { "nets", nets.DeepClone() }, { "removed", removed.DeepClone() }, { "removed_total", total } };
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

    internal sealed record NativeContext(IProject Project, IDocument Flattened, IDocument PcbDocument, string ProjectPath, string PcbPath, JsonObject Mirror)
    {
        /// <summary>Project documents that were modified before etch resolved or compiled anything (user edits).</summary>
        public string[] UserModified { get; init; } = [];
        /// <summary>What etch's own compile did to the schematic sheets (null without compile).</summary>
        public JsonObject? CompileEffect { get; init; }
        /// <summary>Object-level readback of every schematic sheet before etch's compile.</summary>
        public Dictionary<string, SheetState> PreCompileSheets { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed record BackupEntry(string Path, bool Existed, string? BackupPath, string? Sha256);
    private sealed record PcbLink(string Uid, string SourceDesignator, string Designator, bool PinSwap, bool PartSwap);
    private sealed record PcbPadState(string UniqueId, string Name, string Net, bool RoutedOrPlaneConnected);
    private sealed record PinEndpoint(int PartId, string Pin);
    private sealed record SwapExecution(string Route, string? Command);
    private sealed record PinSwapCommandScope(bool InitiallyChecked, bool Toggled, JsonObject Evidence);
    private sealed record SyncDifferenceSummary(int Total, int SourceActionable, int TargetOnly);
    private sealed record PcbPinSwapState(bool Enabled, bool Checked, bool Visible, string Caption, string Image);
    private sealed record LinkSnapshot(Dictionary<string, (string Designator, string PcbDesignator)> Links, string[] Issues);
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
