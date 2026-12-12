using System.Reflection;
using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using DXP;
using EDP;
using Etch.ProviderData;
using RTP = RT_PCB;

namespace Etch.Plugin;

/// <summary>Provider-bound, read-only discovery for Altium's native automatic net/pin optimizer.</summary>
internal static partial class SwapOptimizerActions
{
    private const string Schema = "org.etch.swap-optimizer-capability";
    private const string Version = "1.0.0";
    private static string ActiveMarker => Path.Combine(ServerConfig.Root, "swap-optimizer-dialog.active");
    /// <summary>Audited structure of Altium's "Configure Swapping Information In Components" modal
    /// (TConfigureAllPinSwap, config/dialog-structural-identities.json). Never expected: declared only as a
    /// safety net (Cancel, then fail the run). SWAPOPT-MODAL.</summary>
    internal const string ConfigureSwapAlias = "sha256:dcf6f275efac8c27684471d71b39b5bb99862787f92681e26f4975058397eb21";
    /// <summary>Audited "Results From Net/Pin Optimization" acknowledgement (OK), as in the dialog-policy registry.</summary>
    internal const string ResultsAckAlias = "sha256:2b52f82931dfd448b9c6eceddb0a85b5a0ab590f1d2d935028f1c0f4bfed4668";
    /// <summary>"Confirm Iterative Optimizer?" (TMessageForm, &amp;No/&amp;Yes), opened by PinSwapper:RunAutoPinSwapper
    /// when a component is eligible. Answered by the <c>iterative</c> parameter: false (default) = No, a single
    /// optimizer pass; true = Yes, iterative passes. SWAPOPT-ITERATIVE.</summary>
    internal const string IterativeConfirmAlias = "sha256:02dce137f9e3bca7574c17ea4cde7018a7975148da13c5200375e8f3d23bac45";
    private static readonly Regex OptimizerName = new(
        @"swap.?optimizer|optimi[sz].*(pin|part).*swap|(pin|part).*swap.*optimi[sz]|auto.*(pin|part).*swap|(pin|part).*swap.*auto",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static object Probe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.swap_optimizer.probe params", "project_path", "pcb_path", "artifact_path");
        JsonFields.Require(parameters, "project_path", "pcb_path");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var project = WorkspaceActions.ResolveProject(parameters);
        if (!Path.GetFullPath(project.DM_ProjectFullPath()).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", projectPath);
        var before = SourceHashes(project, projectPath, pcbPath);
        project.DM_ClearViolations();
        if (!WorkspaceActions.CompileLeased(project))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", projectPath, new
            {
                violation_count = project.DM_ViolationCount()
            });
        _ = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);

        var system = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "System");
        var moduleFiles = new[] { "PinSwapper.dll", "PinSwapper.dlg", "PinSwapper.ins", "AdvPcb.rcs" }
            .Select(name => DescribeFile(Path.Combine(system, name))).ToArray();
        var nativeCommands = NativeCommands(client);
        var launchers = LauncherBindings(Path.Combine(system, "AdvPcb.rcs"));
        var typedCandidates = TypedCandidates();
        var pcbServer = PCB.GlobalVars.PCBServer;
        var board = pcbServer is null ? null : PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(pcbServer, pcbPath);
        var routingOptions = pcbServer is null ? null : PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(pcbServer);
        var systemOptions = pcbServer is null ? null : PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(pcbServer);
        var routingGeneralParameters = "";
        string? routingGeneralParametersError = null;
        if (routingOptions is not null)
        {
            try
            {
                routingOptions.Export_ToParameters_GeneralOptions(ref routingGeneralParameters);
            }
            catch (Exception error) { routingGeneralParametersError = error.GetBaseException().Message; }
        }
        var processControl = IClientHelper.GetProcessControl(client);
        var processControlType = typeof(IClientHelper).GetMethod("GetProcessControl", BindingFlags.Public | BindingFlags.Static)?.ReturnType; // public-member-reflection
        var pcbSwapMetadata = new JsonObject
        {
            ["pad_members"] = JsonSerializer.SerializeToNode(SwapMembers(typeof(PCB.IPCB_Pad)), JsonOptions.Default),
            ["component_members"] = JsonSerializer.SerializeToNode(SwapMembers(typeof(PCB.IPCB_Component)), JsonOptions.Default),
            ["server_members"] = JsonSerializer.SerializeToNode(SwapMembers(typeof(PCB.IPCB_ServerInterface)), JsonOptions.Default),
            ["interactive_routing_option_members"] = JsonSerializer.SerializeToNode(AllMembers(typeof(PCB.IPCB_InteractiveRoutingOptions)), JsonOptions.Default),
            ["abstract_option_members"] = JsonSerializer.SerializeToNode(AllMembers(typeof(PCB.IPCB_AbstractOptions)), JsonOptions.Default),
            ["interactive_routing_option_runtime"] = routingOptions is null ? null : ReOverlay.Current?.Census?.RuntimeSwapSurface(routingOptions),
            ["system_option_members"] = JsonSerializer.SerializeToNode(AllMembers(typeof(PCB.IPCB_SystemOptions)), JsonOptions.Default),
            ["system_option_helper_members"] = JsonSerializer.SerializeToNode(AllMembers(typeof(PCB.IPCB_SystemOptionsHelper)), JsonOptions.Default),
            ["system_option_runtime"] = systemOptions is null ? null : ReOverlay.Current?.Census?.RuntimeSwapSurface(systemOptions),
            ["interactive_routing_general_parameters"] = routingGeneralParameters,
            ["interactive_routing_general_parameters_error"] = routingGeneralParametersError,
            ["process_control_declared_type"] = processControlType?.FullName,
            ["process_control_declared_members"] = processControlType is null ? null : JsonSerializer.SerializeToNode(AllMembers(processControlType), JsonOptions.Default),
            ["process_control_runtime_type"] = processControl?.GetType().FullName,
            ["pcb_server_swap_commands"] = NativeServerCommands(client, "PCB"),
            ["interactive_routing_helper_candidates"] = JsonSerializer.SerializeToNode(ReOverlay.Current?.Census?.RoutingOptionCandidates() ?? [], JsonOptions.Default),
            ["loaded_preference_candidates"] = JsonSerializer.SerializeToNode(ReOverlay.Current?.Census?.LoadedPreferenceCandidates() ?? [], JsonOptions.Default),
            ["loaded_swap_api_candidates"] = JsonSerializer.SerializeToNode(ReOverlay.Current?.Census?.LoadedSwapApiCandidates() ?? [], JsonOptions.Default)
        };
        var provider = new JsonObject
        {
            ["module_files"] = JsonSerializer.SerializeToNode(moduleFiles, JsonOptions.Default),
            ["native_commands"] = JsonSerializer.SerializeToNode(nativeCommands, JsonOptions.Default),
            ["launcher_bindings"] = JsonSerializer.SerializeToNode(launchers, JsonOptions.Default),
            ["typed_candidates"] = JsonSerializer.SerializeToNode(typedCandidates, JsonOptions.Default),
            ["pcb_swap_metadata"] = pcbSwapMetadata
        };
        var providerFingerprint = ProviderDocuments.QualifiedHash(provider);
        var typedAvailable = typedCandidates.Length > 0;
        var status = typedAvailable ? "typed-nonmodal-candidate-found" : "blocked-native-modal";
        var canonical = new JsonObject
        {
            ["status"] = status,
            ["provider_fingerprint"] = providerFingerprint,
            ["typed_nonmodal_proposal_available"] = typedAvailable,
            ["mutation_attempted"] = false,
            ["proposal_captured"] = false,
            ["apply_available"] = false,
            ["reason"] = typedAvailable ? "TYPED_OPTIMIZER_CANDIDATE_REQUIRES_CANARY" : "NO_TYPED_NONMODAL_OPTIMIZER_PROPOSAL_API",
            ["provider_surface"] = provider,
            ["required_contract"] = new JsonArray(
                "complete optimizer proposal before mutation",
                "declared component-set or net-class scope",
                "pin pairs, affected nets and exact derived netlist delta",
                "routed and plane-connected exclusions with explicit reasons",
                "ELEVATED approval of the concrete set",
                "native exact-set apply, Design Update, compile, link check, empty second plan and byte-exact rollback"),
            ["dialog_policy_proposal"] = new JsonObject
            {
                ["status"] = "queued-for-operator-review-not-approved",
                ["module_fingerprint"] = providerFingerprint,
                ["server_command"] = "PinSwapper:RunAutoPinSwapper",
                ["justification"] = "The installed provider exposes the automatic optimizer only as an editor command backed by a dialog resource; no typed proposal API exists.",
                ["suggested_action"] = "Allow a future, separately ruled in-process discovery run to open the exact optimizer dialog and capture its HWND/control fingerprint; do not approve, execute, or dismiss an unknown dialog.",
                ["window_fingerprint"] = null,
                ["registry_entry_ready"] = false
            },
            ["authority"] = "typed native server registry + installed command/resource manifests + loaded public managed API metadata; no command invocation, UI automation, focus, or mutation"
        };
        canonical["content_hash"] = ProviderDocuments.QualifiedHash(canonical);
        var after = SourceHashes(project, projectPath, pcbPath);
        if (!JsonNode.DeepEquals(before, after))
            throw new ApiException(422, "SWAP_OPTIMIZER_PROBE_MUTATED_NATIVE_FILES", "Read-only optimizer discovery changed candidate bytes.", new
            {
                before,
                after
            });
        return InspectionArtifacts.Complete(parameters, new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["canonical"] = canonical,
            ["content_hash"] = canonical["content_hash"]!.DeepClone(),
            ["advisory"] = new JsonObject { ["project_path"] = projectPath, ["pcb_path"] = pcbPath, ["source_hashes"] = after }
        });
    }

    private delegate bool WindowCallback(IntPtr handle, IntPtr parameter);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        internal int X; internal int Y;
    }

    internal static object PinSwapOption(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.pin_swap_option.set params", "project_path", "pcb_path", "checked", "component_designators", "source_unique_ids", "preference_dialog_probe", "preference_dialog_phase", "preference_result_path", "artifact_path", "pad_swap_ids", "plan_only");
        var config = ServerConfig.Load();
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var readOnly = JsonFields.Bool(parameters, "preference_dialog_probe", false);
        // Readout and setter take the design.pcb.apply candidate-target rule (ServerConfig.IsCandidateOrDaily): the
        // anchored canaries root or this instance's own work root, never a release root, no reparse segment on the way.
        if (!ServerConfig.IsCandidateOrDaily(pcbPath))
            throw new ApiException(403, "PIN_SWAP_OPTION_CANDIDATE_ONLY", "The native option setter is restricted to disposable candidate documents.");
        if (readOnly)
        {
            var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
            var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            var sourceBefore = new JsonObject { { "project_sha256", "sha256:" + Hash(projectPath) }, { "pcb_sha256", "sha256:" + Hash(pcbPath) } };
            var resultPath = config.RequireAllowedPath(Required(parameters, "preference_result_path"));
            OutputFolderCore.RefuseDesignFile(resultPath, "preference_result_path");
            // The global option is read through the typed command state; the former Preferences-dialog walk is gone.
            // preference_dialog_phase is accepted for compatibility and ignored.
            var readout = new JsonObject { { "status", "read" }, { "pin_swap_option", AnnotationSwapActions.PinSwapOptionReadout(client, pcbPath) }, { "project_path", projectPath }, { "pcb_path", pcbPath }, { "source_hashes_before", sourceBefore.DeepClone() }, { "mutation_attempted", false }, { "dialog_opened", false } };
            readout["source_hashes_after"] = new JsonObject { { "project_sha256", "sha256:" + Hash(projectPath) }, { "pcb_sha256", "sha256:" + Hash(pcbPath) } };
            if (!JsonNode.DeepEquals(readout["source_hashes_before"], readout["source_hashes_after"]))
                throw new ApiException(409, "PIN_SWAP_OPTION_READ_MUTATED_SOURCE", "Reading the pin-swap option changed a source file.");
            readout["content_hash"] = ProviderDocuments.QualifiedHash(readout);
            var readoutDocument = new JsonObject { { "schema", "org.etch.pin-swap-option-readout" }, { "version", "2.0.0" }, { "canonical", readout }, { "content_hash", readout["content_hash"]!.DeepClone() } };
            Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
            File.WriteAllBytes(resultPath, JsonSerializer.SerializeToUtf8Bytes(readoutDocument, JsonOptions.Indented));
            return InspectionArtifacts.Complete(parameters, readoutDocument);
        }
        if (!parameters.TryGetProperty("checked", out var desiredValue) || desiredValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ApiException(400, "FIELD_REQUIRED", "checked");
        var desired = desiredValue.GetBoolean();
        var designators = OptionalStringSet(parameters, "component_designators");
        var sourceUids = OptionalStringSet(parameters, "source_unique_ids");
        // PADSWAP-SET: per-pad native swap IDs; every named component joins the explicit scope.
        var padRequests = PadSwapRequests(parameters);
        foreach (var request in padRequests)
            designators.Add(request.Designator);
        var planOnly = JsonFields.Bool(parameters, "plan_only", false);
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        DesignPcbStateActions.RequireWritablePcbDoc(client, pcbPath);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", pcbPath);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, pcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", pcbPath);
        var all = PcbComponents(board, pcbPath);
        var explicitlyScoped = designators.Count > 0 || sourceUids.Count > 0;
        var targets = all.Where(component =>
        {
            var designator = PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "";
            var sourceUid = component.GetState_SourceUniqueId() ?? "";
            if (explicitlyScoped)
                return designators.Contains(designator) || sourceUids.Contains(sourceUid) || sourceUids.Contains(sourceUid.TrimStart('\\'));
            return ComponentPads(board, component, pcbPath).Any(pad => !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Pad()) || !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Part()));
        }).ToArray();
        if (targets.Length == 0)
            throw new ApiException(422, "PCB_PIN_SWAP_COMPONENT_SCOPE_EMPTY", "No PCB component matched the declared scope or carried native pad swap IDs.", new
            {
                component_designators = designators.Order(StringComparer.Ordinal).ToArray(),
                source_unique_ids = sourceUids.Order(StringComparer.Ordinal).ToArray()
            });
        var before = PinSwapComponentState(board, targets, pcbPath);
        // Plan: resolve every requested pad natively and refuse before any write.
        var padPlan = new List<(PCB.IPCB_Pad Pad, PadSwapRequest Request)>();
        var padChanges = new JsonArray();
        foreach (var request in padRequests)
        {
            var owners = all.Where(component => (PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "") == request.Designator).ToArray();
            var pads = owners.SelectMany(component => ComponentPads(board, component, pcbPath)).Where(pad => (pad.GetState_Name() ?? "") == request.Pad).ToArray();
            if (owners.Length != 1 || pads.Length == 0)
                throw new ApiException(422, "PCB_PAD_SWAP_PAD_NOT_FOUND", $"{request.Designator}/{request.Pad}: no such pad on exactly one PCB component; nothing was written.", new
                {
                    designator = request.Designator,
                    pad = request.Pad,
                    component_matches = owners.Length
                });
            if (pads.Length != 1)
                throw new ApiException(422, "PCB_PAD_SWAP_PAD_AMBIGUOUS", $"{request.Designator}/{request.Pad}: several pads share this name; nothing was written.", new
                {
                    designator = request.Designator,
                    pad = request.Pad,
                    pad_matches = pads.Length
                });
            var pad = pads[0];
            padPlan.Add((pad, request));
            if (request.SwapIdPad is { } wantPad && (pad.GetState_SwapID_Pad() ?? "") != wantPad)
                padChanges.Add(new JsonObject { { "designator", request.Designator }, { "pad", request.Pad }, { "pad_unique_id", pad.GetState_UniqueId() ?? "" }, { "field", "swap_id_pad" }, { "from", pad.GetState_SwapID_Pad() ?? "" }, { "to", wantPad } });
            if (request.SwapIdPart is { } wantPart && (pad.GetState_SwapID_Part() ?? "") != wantPart)
                padChanges.Add(new JsonObject { { "designator", request.Designator }, { "pad", request.Pad }, { "pad_unique_id", pad.GetState_UniqueId() ?? "" }, { "field", "swap_id_part" }, { "from", pad.GetState_SwapID_Part() ?? "" }, { "to", wantPart } });
        }
        var changed = targets.Where(component => component.GetState_EnablePinSwapping() != desired).ToArray();
        if (planOnly)
        {
            var plan = new JsonObject { { "schema", "org.etch.pin-swap-option-plan" }, { "version", "1.0.0" }, { "status", "planned" }, { "pcb_path", pcbPath }, { "pcb_sha256", "sha256:" + Hash(pcbPath) }, { "desired_checked", desired }, { "before", before }, { "enable_pin_swapping_changes", changed.Length }, { "pad_swap_changes", padChanges }, { "mutation_attempted", false } };
            plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);
            return InspectionArtifacts.Complete(parameters, plan);
        }
        if (changed.Length > 0 || padChanges.Count > 0)
        {
            server.PreProcess();
            try
            {
                foreach (var (pad, request) in padPlan)
                {
                    pad.BeginModify();
                    try
                    {
                        if (request.SwapIdPad is { } wantPad)
                            pad.SetState_SwapID_Pad(wantPad);
                        if (request.SwapIdPart is { } wantPart)
                            pad.SetState_SwapID_Part(wantPart);
                    }
                    finally { pad.EndModify(); }
                }
                foreach (var component in changed)
                {
                    component.BeginModify();
                    try
                    {
                        component.SetState_EnablePinSwapping(desired);
                    }
                    finally { component.EndModify(); }
                }
            }
            finally { server.PostProcess(); }
            document.SetModified(true);
            using (EtchSelfWriteGuard.BeginSelfSave())
                {
                    PcbPreSave.Clear(document);
                    document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved();
                }
            EtchSelfWriteGuard.Note(pcbPath);
            if (document.GetModified())
                throw new ApiException(422, "PCB_PIN_SWAP_OPTION_SAVE_FAILED", "The candidate PcbDoc remained modified after saving its component-specific swapping option.");
        }
        var after = PinSwapComponentState(board, targets, pcbPath);
        var padMismatch = padPlan.Where(entry => (entry.Request.SwapIdPad is { } p && (entry.Pad.GetState_SwapID_Pad() ?? "") != p) || (entry.Request.SwapIdPart is { } q && (entry.Pad.GetState_SwapID_Part() ?? "") != q)).Select(entry => $"{entry.Request.Designator}/{entry.Request.Pad}").ToArray();
        if (padMismatch.Length > 0)
            throw new ApiException(422, "PCB_PAD_SWAP_READBACK_FAILED", "At least one pad did not retain its native swap IDs after save.", new
            {
                pads = padMismatch
            });
        if (after.OfType<JsonObject>().Any(value => value["enable_pin_swapping"]!.GetValue<bool>() != desired))
            throw new ApiException(422, "PCB_PIN_SWAP_OPTION_READBACK_FAILED", "At least one target PCB component did not retain its native EnablePinSwapping state.", new
            {
                desired,
                before,
                after
            });
        var canonical = new JsonObject { { "schema", "org.etch.pin-swap-option-state" }, { "version", "2.0.0" }, { "pcb_path", pcbPath }, { "pcb_sha256", "sha256:" + Hash(pcbPath) }, { "desired_checked", desired }, { "explicit_scope", explicitlyScoped }, { "pad_swap_changes", padChanges }, { "before", before }, { "after", after }, { "changed_component_count", changed.Length }, { "pin_pairs_manager", PinPairsManagerState(board, targets, pcbPath) }, { "document_modified", document.GetModified() }, { "focus_required", false }, { "visibility_required", false }, { "global_interactive_routing_preference_touched", false }, { "authority", "native PCB-specific IPCB_Component EnablePinSwapping state plus board IPCB_PinPairsManager readback; no editor command, Preferences dialog, UI input, focus, or visibility" } };
        canonical["content_hash"] = ProviderDocuments.QualifiedHash(canonical);
        return InspectionArtifacts.Complete(parameters, new JsonObject { { "schema", "org.etch.pin-swap-option-receipt" }, { "version", "2.0.0" }, { "canonical", canonical }, { "content_hash", canonical["content_hash"]!.DeepClone() } });
    }

    /// <summary>
    /// Operator-approved observe attempt.  The installed optimizer exposes
    /// only a zero-parameter editor command and an acknowledgement dialog.  The
    /// action therefore runs provisionally on a byte-snapshotted candidate,
    /// proves restoration, and records the provider wall instead of inventing a
    /// scope/proposal or claiming that unowned PCB pads form a swap pair.
    /// </summary>
    internal static object Run(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.swap_optimizer.run params", "project_path", "pcb_path", "scope", "journal_path", "receipt_path", "fault_after", "artifact_path", "discovery_only", "iterative");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        if (!EtchPaths.HasRootSegment(projectPath, "canaries") || !EtchPaths.HasRootSegment(pcbPath, "canaries"))   // anchored at a work root
            throw new ApiException(403, "SWAP_OPTIMIZER_CANDIDATE_ONLY", "The governed optimizer exception is restricted to disposable candidate projects.");
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var scope = parameters.GetProperty("scope");
        JsonFields.Only(scope, "swap optimizer scope", "kind", "component_designators", "net_class");
        var kind = JsonFields.String(scope, "kind") ?? "all-eligible";
        if (kind is not ("all-eligible" or "component-set" or "net-class"))
            throw new ApiException(400, "SWAP_OPTIMIZER_SCOPE_INVALID", kind);
        if (kind != "all-eligible")
            throw new ApiException(409, "SWAP_OPTIMIZER_SCOPE_UNSUPPORTED", "The installed zero-parameter native command exposes no machine-verifiable component-set or net-class scope; selection state is not documented as optimizer scope.", new
            {
                requested = kind,
                native_command = "PinSwapper:RunAutoPinSwapper",
                parameter_count = 0
            });
        OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "artifact_path");
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        if (!Path.GetFullPath(project.DM_ProjectFullPath()).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", projectPath);
        project.DM_ClearViolations();
        if (!WorkspaceActions.CompileLeased(project, client))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", projectPath, new
            {
                violation_count = project.DM_ViolationCount()
            });
        var sources = new[] { projectPath, pcbPath }.Concat(PcbEcoActions.SchematicDocumentSources(project).Select(value => value.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var source in sources)
            if (!File.Exists(source))
                throw new ApiException(404, "FILE_NOT_FOUND", source);
        // SWAPOPT-MODAL: read swap information natively first; no native PinSwapper command runs before this.
        var discoveryOnly = JsonFields.Bool(parameters, "discovery_only", false);
        var iterative = JsonFields.Bool(parameters, "iterative", false);
        // TXPBitBtn ignores BM_CLICK here (PADSWAP-SET3 job 1bb164f0): press by UI Automation Invoke, which
        // compares the accessibility name ("No"/"Yes", as the live-proven Confirm Delete Variant declaration
        // on the same TMessageForm/TXPBitBtn "&No"/"&Yes" structure), not the Win32 caption.
        var iterativeAnswer = iterative ? "Yes" : "No";
        JsonObject IterativeConfirm(bool asked) => new() { { "requested", iterative }, { "asked", asked }, { "answer", asked ? iterativeAnswer : null } };
        var iterativeAsked = false;
        ActionDialogPolicy.Event[] dialogEvents = [];
        // Set when the confirm was matched and is about to be answered, so a failed attempt still records it.
        var iterativeMatched = 0;
        var hashesBefore = sources.Select(source => "sha256:" + Hash(source)).ToArray();
        var eligibility = SwapEligibility(client, pcbPath, out var eligibleCount);
        if (discoveryOnly)
            return Discovery(projectPath, pcbPath, scope, journalPath, receiptPath, sources, hashesBefore, eligibility, project.DM_ViolationCount());
        if (eligibleCount == 0)
            throw new ApiException(422, "SWAP_OPTIMIZER_NO_SWAP_INFO", "No PCB component has pin swapping enabled and carries native pad swap IDs; the native optimizer would open its configuration dialog, so no native command was run.", eligibility);
        var backupRoot = Path.Combine(Path.GetDirectoryName(projectPath)!, EtchSidecars.Backups, "swap-optimizer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backupRoot);
        var snapshots = new JsonArray();
        for (var index = 0; index < sources.Length; index++)
        {
            var source = sources[index];
            var backup = Path.Combine(backupRoot, $"{index:D3}-{Path.GetFileName(source)}");
            { File.Copy(source, backup, false); Etch.ProviderData.RestartRollbackCore.Track(source, backup); }
            snapshots.Add(new JsonObject { { "path", source }, { "sha256", "sha256:" + Hash(source) }, { "backup_path", backup } });
        }
        const string nativeCommand = "PinSwapper:RunAutoPinSwapper";
        var journal = new JsonObject { { "schema", "org.etch.swap-optimizer-transaction-journal" }, { "version", "1.0.0" }, { "status", "prepared" }, { "project_path", projectPath }, { "pcb_path", pcbPath }, { "scope", JsonNode.Parse(scope.GetRawText()) }, { "resources", snapshots }, { "native_command", nativeCommand }, { "discovery_only", false }, { "swap_eligibility", eligibility.DeepClone() }, { "operator_approval_date", "2026-08-25" }, { "started_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        WriteJournal(journalPath, journal);
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        DesignPcbStateActions.RequireWritablePcbDoc(client, pcbPath);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", pcbPath);
        ForegroundLease.ShowDocument(client, document);
        Directory.CreateDirectory(Path.GetDirectoryName(ActiveMarker)!);
        File.WriteAllText(ActiveMarker, $"design.swap_optimizer.run\n{journalPath}\n");
        Exception? failure = null;
        var modifiedAfterCommand = false;
        try
        {
            var process = nativeCommand;
            var processParameters = "";
            // Declared dialogs only: the iterative-optimizer confirmation (No unless iterative), the results
            // acknowledgement (OK) and, as a safety net, the configuration modal (Cancel, then fail). Any other
            // dialog is closed and fails the run.
            using (var dialogs = ActionDialogPolicy.Start("design.swap_optimizer.run",
                [new ActionDialogPolicy.Allow(IterativeConfirmAlias, "TMessageForm", "Confirm Iterative Optimizer?", "TXPBitBtn", iterativeAnswer, ActionDialogPolicy.ControlActivation.UiaInvoke,
                     Prepare: new("iterative-confirm-matched", _ => { Interlocked.Exchange(ref iterativeMatched, 1); return "MATCHED"; })),
                 new ActionDialogPolicy.Allow(ResultsAckAlias, "TMessageForm", "Results From Net/Pin Optimization", "TXPBitBtn", "OK", ActionDialogPolicy.ControlActivation.UiaInvoke),
                 new ActionDialogPolicy.Allow(ConfigureSwapAlias, "TConfigureAllPinSwap", "Configure Swapping Information In Components", "TXPBitBtn", "Cancel")], TimeSpan.FromMinutes(10)))
            {
                NativeProcessPolicy.DispatchGovernedCandidate(client, process, ref processParameters, IClientHelper.GetCurrentView(client), pcbPath, "goal:standing-autonomy-2026-08-26");
                System.Windows.Forms.Application.DoEvents();
                var events = dialogs.Complete(TimeSpan.FromMilliseconds(300));
                dialogEvents = events;
                iterativeAsked = events.Any(value => value.DeclaredIdentityAlias == IterativeConfirmAlias);
                if (events.Any(value => value.DeclaredIdentityAlias == ConfigureSwapAlias))
                    throw new ApiException(422, "SWAP_OPTIMIZER_CONFIGURATION_DIALOG", "Altium opened its pin-swap configuration dialog; it was cancelled and the run failed.");
            }
            modifiedAfterCommand = document.GetModified();
            if (JsonFields.String(parameters, "fault_after") == "native-command-returned")
                throw new ApiException(422, "SWAP_OPTIMIZER_FORCED_FAULT", "Forced failure after the native optimizer returned and before any ratification.");
        }
        catch (Exception error) { failure = error; }
        finally
        {
            if (File.Exists(ActiveMarker))
                File.Delete(ActiveMarker);
            Restore(client, project, projectPath, pcbPath, snapshots);
        }
        iterativeAsked |= Volatile.Read(ref iterativeMatched) == 1;
        var restored = snapshots.OfType<JsonObject>().Select(value => new JsonObject { { "path", value["path"]!.DeepClone() }, { "expected_sha256", value["sha256"]!.DeepClone() }, { "actual_sha256", "sha256:" + Hash(value["path"]!.GetValue<string>()) }, { "exact", value["sha256"]!.GetValue<string>() == "sha256:" + Hash(value["path"]!.GetValue<string>()) } }).ToArray();
        if (restored.Any(value => value["exact"]!.GetValue<bool>() == false))
            throw new ApiException(500, "SWAP_OPTIMIZER_ROLLBACK_FAILED", "Candidate bytes did not restore exactly.", restored);
        journal["status"] = failure is null ? "fingerprint-walled-restored" : "forced-failure-rolled-back";
        journal["modified_after_native_command"] = modifiedAfterCommand;
        journal["iterative_confirm"] = IterativeConfirm(iterativeAsked);
        journal["governed_dialogs"] = GovernedDialogs(dialogEvents);
        journal["restored_resources"] = new JsonArray(restored.Select(value => (JsonNode?)value.DeepClone()).ToArray());
        journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (failure is not null)
        {
            journal["error_code"] = (failure as ApiException)?.Code ?? failure.GetType().Name;
            journal["error_message"] = failure.Message;
        }
        WriteJournal(journalPath, journal);
        if (failure is not null)
            throw new ApiException(422, "SWAP_OPTIMIZER_ATTEMPT_ROLLED_BACK", "The provisional native optimizer attempt failed and every candidate source byte was restored.", new
            {
                cause = (failure as ApiException)?.Code ?? failure.GetType().Name,
                journal_path = journalPath,
                byte_exact = true
            });
        var receipt = new JsonObject { { "schema", "org.etch.swap-optimizer-receipt" }, { "version", "1.0.0" }, { "status", "fingerprint-walled" }, { "provider_fingerprint", RunFingerprint() }, { "scope", JsonNode.Parse(scope.GetRawText()) }, { "native_command", "PinSwapper:RunAutoPinSwapper" }, { "native_command_parameter_count", 0 }, { "iterative_confirm", IterativeConfirm(iterativeAsked) }, { "governed_dialog_fingerprint", "sha256:2b52f82931dfd448b9c6eceddb0a85b5a0ab590f1d2d935028f1c0f4bfed4668" }, { "governed_dialogs", GovernedDialogs(dialogEvents) }, { "operator_approval_date", "2026-08-25" }, { "observed_outcome_enumerated", false }, { "compiled_netlist_delta", null }, { "sync_delta", null }, { "changed_objects", null }, { "ratification", "not-offered" }, { "approval_consumed", false }, { "verification_level", "compiled-netlist+sync+empty-second-plan+drc; pad-level-ownership-pairing-unavailable" }, { "wall_reasons", new JsonArray("native command is zero-parameter and exposes no machine-verifiable component-set or net-class scope", "the only observed window is a post-run acknowledgement and exposes no typed proposal or changed-object set", "AD26 board readback exposes pad nets but not exact pad-to-component ownership pairing, so Etch cannot prove that an observed exchange stayed inside one configured swap group") }, { "rollback", new JsonObject { { "byte_exact", true }, { "resources", new JsonArray(restored.Select(value => (JsonNode?)value.DeepClone()).ToArray()) } } }, { "documentation", "https://www.altium.com/documentation/altium-designer/sch-pcb/swapping-pins-pairs-parts" }, { "authority", "zero-parameter native PinSwapper command + exact in-process dialog fingerprint + byte-exact candidate transaction; fail-closed without inferred proposal semantics" } };
        WriteJournal(receiptPath, receipt);
        return new
        {
            status = "fingerprint-walled",
            receipt_path = receiptPath,
            receipt_hash = receipt["content_hash"]!.GetValue<string>(),
            journal_path = journalPath,
            approval_consumed = false,
            byte_exact_rollback = true,
            iterative_confirm = IterativeConfirm(iterativeAsked),
            verification_level = receipt["verification_level"]!.GetValue<string>()
        };
    }

    /// <summary>Native, read-only swap information of every PCB component: pin swapping enabled and pads with
    /// swap IDs. Eligible = both. No editor command, no dialog.</summary>
    private static JsonObject SwapEligibility(IClient client, string pcbPath, out int eligibleCount)
    {
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", pcbPath);
        DesignPcbStateActions.RequireWritablePcbDoc(client, pcbPath);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", pcbPath);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, pcbPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", pcbPath);
        var all = PcbComponents(board, pcbPath);
        var withIds = all.Where(component => ComponentPads(board, component, pcbPath).Any(pad => !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Pad()) || !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Part()))).ToArray();
        var eligible = withIds.Where(component => component.GetState_EnablePinSwapping()).ToArray();
        eligibleCount = eligible.Length;
        return new JsonObject
        {
            { "component_count", all.Length },
            { "swap_enabled_count", all.Count(component => component.GetState_EnablePinSwapping()) },
            { "with_pad_swap_ids_count", withIds.Length },
            { "eligible_count", eligible.Length },
            { "eligible_designators", new JsonArray(eligible.Select(component => (JsonNode?)(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "")).ToArray()) },
            { "authority", "native IPCB_Component EnablePinSwapping + IPCB_Pad SwapID_Pad/SwapID_Part readback" }
        };
    }

    /// <summary>discovery_only: leased compile + native swap-information readback; no native PinSwapper
    /// command, no backup, no foreground, no dialog. Sources must stay byte-identical.</summary>
    private static object Discovery(string projectPath, string pcbPath, JsonElement scope, string journalPath, string receiptPath, string[] sources, string[] hashesBefore, JsonObject eligibility, int violationCount)
    {
        var resources = new JsonArray(sources.Select((source, index) => (JsonNode?)new JsonObject { { "path", source }, { "sha256_before", hashesBefore[index] }, { "sha256_after", "sha256:" + Hash(source) } }).ToArray());
        if (resources.OfType<JsonObject>().Any(value => value["sha256_before"]!.GetValue<string>() != value["sha256_after"]!.GetValue<string>()))
            throw new ApiException(500, "SWAP_OPTIMIZER_DISCOVERY_MUTATED_FILE", "Swap-optimizer discovery changed a source file.", resources);
        var compile = new JsonObject { { "mode", "leased" }, { "succeeded", true }, { "violation_count", violationCount } };
        var journal = new JsonObject { { "schema", "org.etch.swap-optimizer-transaction-journal" }, { "version", "1.0.0" }, { "status", "discovery-no-native-call" }, { "project_path", projectPath }, { "pcb_path", pcbPath }, { "scope", JsonNode.Parse(scope.GetRawText()) }, { "discovery_only", true }, { "native_command", null }, { "native_call_made", false }, { "compile", compile.DeepClone() }, { "swap_eligibility", eligibility.DeepClone() }, { "resources", resources.DeepClone() }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        WriteJournal(journalPath, journal);
        var receipt = new JsonObject { { "schema", "org.etch.swap-optimizer-receipt" }, { "version", "1.0.0" }, { "status", "discovery" }, { "native_command", null }, { "native_call_made", false }, { "compile", compile.DeepClone() }, { "swap_eligibility", eligibility.DeepClone() }, { "byte_identical", true }, { "authority", "leased project compile + native PCB swap-information readback; no PinSwapper command (SWAPOPT-MODAL)" } };
        WriteJournal(receiptPath, receipt);
        return new
        {
            status = "discovery",
            native_call_made = false,
            compile,
            swap_eligibility = eligibility,
            optimizer_would_refuse = eligibility["eligible_count"]!.GetValue<int>() == 0,
            byte_identical = true,
            journal_path = journalPath,
            receipt_path = receiptPath
        };
    }

    /// <summary>Each declared dialog the run met: alias, declared class and title, outcome, and the control the
    /// driver pressed (<see cref="DialogInvokedControl"/>: its own label only, never other window text).</summary>
    private static JsonArray GovernedDialogs(IEnumerable<ActionDialogPolicy.Event> events)
    {
        var list = new JsonArray();
        foreach (var value in events.Where(value => value.DeclaredIdentityAlias is not null))
            list.Add(new JsonObject
            {
                ["identity_alias"] = value.DeclaredIdentityAlias,
                ["dialog_class"] = value.DialogClass,
                ["dialog_title"] = value.DialogTitle,
                ["fingerprint_sha256"] = value.FingerprintSha256,
                ["status"] = value.Status,
                ["completed_utc"] = value.CompletedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["invoked_control"] = value.InvokedControl?.ToJson()
            });
        return list;
    }

    private static void Restore(IClient client, EDP.IProject project, string projectPath, string pcbPath, JsonArray snapshots)
    {
        foreach (var value in snapshots.OfType<JsonObject>())
        {
            var path = value["path"]!.GetValue<string>();
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is not null)
                open.SetModified(false);
        }
        IProjectHelper.DM_ServerDocument(project)?.SetModified(false);
        WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        foreach (var value in snapshots.OfType<JsonObject>())
            File.Copy(value["backup_path"]!.GetValue<string>(), value["path"]!.GetValue<string>(), true);
        _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        var document = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath) ?? throw new ApiException(422, "PCBDOC_REOPEN_FAILED", pcbPath);
        ForegroundLease.ShowDocument(client, document);
    }

    private static string RunFingerprint() => ProviderDocuments.QualifiedHash(new JsonObject { { "provider", "org.etch.swap-optimizer" }, { "version", Version }, { "native_command", "PinSwapper:RunAutoPinSwapper" }, { "native_command_parameter_count", 0 }, { "dialog_fingerprint", "sha256:2b52f82931dfd448b9c6eceddb0a85b5a0ab590f1d2d935028f1c0f4bfed4668" }, { "verification_limit", "pad-level ownership pairing unavailable" } });

    internal static JsonArray PinSwapperRegistry(IClient client)
    {
        var server = IClientHelper.GetServerRecordByName(client, "PinSwapper");
        if (server is null)
            return [];
        var rows = new List<JsonObject>();
        for (var index = 0; index < server.GetCommandCount(); index++)
        {
            var command = IServerRecordHelper.GetCommand(server, index);
            if (command is null)
                continue;
            var commandParameters = new JsonArray();
            for (var parameterIndex = 0; parameterIndex < command.GetParameterCount(); parameterIndex++)
            {
                var parameter = command.GetParameter(parameterIndex);
                commandParameters.Add(new JsonObject { { "index", parameterIndex }, { "value", parameter?.ToString() ?? "" } });
            }
            var name = command.GetOriginalId() ?? "";
            rows.Add(new JsonObject { { "index", index }, { "name", name }, { "summary", command.GetLongSummary() ?? "" }, { "parameter_count", command.GetParameterCount() }, { "parameters", commandParameters }, { "selection_behavior", name.StartsWith("RunManual", StringComparison.OrdinalIgnoreCase) ? "experiment-required" : name == "ConfigurePinSwapper" ? "configuration-dialog" : name.StartsWith("RunAuto", StringComparison.OrdinalIgnoreCase) ? "global-or-dialog" : name == "RunTASKINGPinSwapper" ? "experiment-required" : "unknown" } });
        }
        return new JsonArray(rows.OrderBy(value => value["name"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
    }

    private static object[] NativeCommands(IClient client) => PinSwapperRegistry(client).OfType<JsonObject>().Select(value => (object)value).ToArray();

    private sealed record PadSwapRequest(string Designator, string Pad, string? SwapIdPad, string? SwapIdPart);

    /// <summary>PADSWAP-SET: <c>pad_swap_ids</c> = [{designator, pad, swap_id_pad?, swap_id_part?}]; an omitted id keeps
    /// the pad's current value, an empty string clears it. Malformed or duplicate entries refuse before any native read.</summary>
    private static PadSwapRequest[] PadSwapRequests(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("pad_swap_ids", out var value) || value.ValueKind == JsonValueKind.Null)
            return [];
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "PCB_PAD_SWAP_IDS_INVALID", "pad_swap_ids must be an array of {designator, pad, swap_id_pad?, swap_id_part?}.");
        var requests = new List<PadSwapRequest>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "PCB_PAD_SWAP_IDS_INVALID", "Every pad_swap_ids entry must be an object.");
            JsonFields.Only(entry, "pad_swap_ids entry", "designator", "pad", "swap_id_pad", "swap_id_part");
            var designator = JsonFields.String(entry, "designator") ?? "";
            var pad = JsonFields.String(entry, "pad") ?? "";
            var swapPad = JsonFields.String(entry, "swap_id_pad");
            var swapPart = JsonFields.String(entry, "swap_id_part");
            if (designator.Length == 0 || pad.Length == 0 || (swapPad is null && swapPart is null))
                throw new ApiException(400, "PCB_PAD_SWAP_IDS_INVALID", "Each entry needs designator, pad and at least one of swap_id_pad / swap_id_part.", new
                {
                    designator,
                    pad
                });
            if (!seen.Add(designator + "/" + pad))
                throw new ApiException(400, "PCB_PAD_SWAP_IDS_INVALID", $"{designator}/{pad} is listed twice.");
            requests.Add(new PadSwapRequest(designator, pad, swapPad, swapPart));
        }
        return requests.ToArray();
    }

    private static HashSet<string> OptionalStringSet(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var array))
            return new(StringComparer.OrdinalIgnoreCase);
        if (array.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "FIELD_INVALID", name);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                throw new ApiException(400, "FIELD_INVALID", name);
            result.Add(item.GetString()!);
        }
        return result;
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
        return result.OrderBy(value => PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text(), StringComparer.Ordinal).ToArray();
    }

    private static PCB.IPCB_Pad[] ComponentPads(PCB.IPCB_Board board, PCB.IPCB_Component component, string path)
    {
        var result = new List<PCB.IPCB_Pad>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    continue;
                var pad = (PCB.IPCB_Pad)value;
                var candidate = component.Internal_Getstate_PadByName(pad.GetState_Name() ?? "") as PCB.IPCB_Pad;
                if (candidate is null)
                    continue;
                var candidateId = candidate.GetState_UniqueId() ?? "";
                var padId = pad.GetState_UniqueId() ?? "";
                if (ReferenceEquals(candidate, pad) || (candidateId.Length > 0 && candidateId.Equals(padId, StringComparison.OrdinalIgnoreCase)))
                    result.Add(pad);
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result.OrderBy(value => value.GetState_Name(), StringComparer.Ordinal).ToArray();
    }

    private static JsonArray PinSwapComponentState(PCB.IPCB_Board board, IEnumerable<PCB.IPCB_Component> components, string path) => new(components.Select(component =>
    {
        var pads = ComponentPads(board, component, path);
        var configured = pads.Where(pad => !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Pad()) || !string.IsNullOrWhiteSpace(pad.GetState_SwapID_Part())).ToArray();
        return (JsonNode?)new JsonObject { { "designator", PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "" }, { "source_unique_id", component.GetState_SourceUniqueId() ?? "" }, { "enable_pin_swapping", component.GetState_EnablePinSwapping() }, { "configured_pad_count", configured.Length }, { "pads", new JsonArray(pads.Select(pad => (JsonNode?)new JsonObject { { "pad", pad.GetState_Name() ?? "" }, { "unique_id", pad.GetState_UniqueId() ?? "" }, { "pin_descriptor", pad.GetState_PinDescriptorString() ?? "" }, { "net", pad.GetState_Net()?.GetState_Name() ?? "" }, { "pin_swap_id", pad.GetState_SwapID_Pad() ?? "" }, { "part_swap_id", pad.GetState_SwapID_Part() ?? "" }, { "owner_part_id", pad.GetState_OwnerPart_ID() } }).ToArray()) }, { "pin_swap_ids", new JsonArray(configured.Select(pad => (JsonNode?)new JsonObject { { "pad", pad.GetState_Name() ?? "" }, { "pin_swap_id", pad.GetState_SwapID_Pad() ?? "" }, { "part_swap_id", pad.GetState_SwapID_Part() ?? "" } }).ToArray()) } };
    }).OrderBy(value => value!["designator"]!.GetValue<string>(), StringComparer.Ordinal).ToArray());

    /// <summary>Board pin-pair manager readback for the option receipt: counts, a SHA-256 of every pair
    /// (name + primitive unique ids, in manager order) and only the pairs touching the target components.
    /// A whole-board dump made one receipt 10.8 MB; the hash still proves the full manager state.</summary>
    private static JsonObject PinPairsManagerState(PCB.IPCB_Board board, IEnumerable<PCB.IPCB_Component> targets, string pcbPath)
    {
        var native = PCB.IPCB_BoardHelper.GetState_PinPairsManager(board);
        if (native is null)
            return new JsonObject { { "available", false }, { "pin_pair_count", null } };
        try
        {
            var manager = (RTP.IPCB_PinPairsManager)(object)native;
            var touchedPads = new HashSet<string>(targets.SelectMany(component => ComponentPads(board, component, pcbPath)).Select(pad => pad.GetState_UniqueId() ?? "").Where(id => id.Length > 0), StringComparer.Ordinal);
            var touched = new JsonArray();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var count = manager.GetState_PinPairsCount();
            for (var index = 0; index < count; index++)
            {
                var pair = PCB.IPCB_PinPairsManagerHelper.GetState_PinPairs(native, index);
                if (pair is null)
                    continue;
                var primitives = new JsonArray();
                var hit = false;
                for (var primitiveIndex = 0; primitiveIndex < pair.GetState_PrimitivesCount(); primitiveIndex++)
                {
                    var primitive = PCB.IPCB_PinPairHelper.GetPrimitives(pair, primitiveIndex);
                    var uid = primitive?.GetState_UniqueId() ?? "";
                    hit |= touchedPads.Contains(uid);
                    primitives.Add(new JsonObject { { "unique_id", uid }, { "object_id", primitive?.Internal_GetState_ObjectID() }, { "display_name", primitive is null ? "" : pair.GetPinPairItemDisplayName(primitive) } });
                }
                var row = new JsonObject { { "index", index }, { "name", pair.GetState_Name() ?? "" }, { "primitive_count", pair.GetState_PrimitivesCount() }, { "primitives", primitives } };
                hash.AppendData(Encoding.UTF8.GetBytes(row.ToJsonString() + "\n"));
                if (hit)
                    // Tracks/vias of a routed pair made 14 touched rows 66 KB: keep the target pads and a hash of the list.
                    touched.Add(new JsonObject { { "index", index }, { "name", row["name"]!.DeepClone() }, { "primitive_count", row["primitive_count"]!.DeepClone() },
                        { "primitives_sha256", "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(primitives.ToJsonString()))).ToLowerInvariant() },
                        { "pads", new JsonArray(primitives.OfType<JsonObject>().Where(value => touchedPads.Contains(value["unique_id"]?.GetValue<string>() ?? "")).Select(value => (JsonNode?)value.DeepClone()).ToArray()) } });
            }
            return new JsonObject { { "available", true }, { "runtime_type", native.GetType().FullName }, { "state_id", manager.StateID() }, { "pin_pair_count", count }, { "pin_pairs_sha256", "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() }, { "touched_pin_pair_count", touched.Count }, { "touched_pin_pairs", touched }, { "readback_error", null } };
        }
        catch (Exception exception) { return new JsonObject { { "available", true }, { "runtime_type", native.GetType().FullName }, { "pin_pair_count", null }, { "readback_error", exception.GetBaseException().Message } }; }
    }

    private static JsonArray NativeServerCommands(IClient client, string serverName)
    {
        var server = IClientHelper.GetServerRecordByName(client, serverName);
        if (server is null)
            return [];
        var rows = new List<JsonObject>();
        for (var index = 0; index < server.GetCommandCount(); index++)
        {
            var command = IServerRecordHelper.GetCommand(server, index);
            if (command is null)
                continue;
            var name = command.GetOriginalId() ?? "";
            var summary = command.GetLongSummary() ?? "";
            if (!Regex.IsMatch(name + " " + summary, "pin.?swap|swap.?pin|part.?swap|swap.?part|interactive.?routing", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                continue;
            var parameters = new JsonArray();
            for (var parameterIndex = 0; parameterIndex < command.GetParameterCount(); parameterIndex++)
                parameters.Add(command.GetParameter(parameterIndex)?.ToString() ?? "");
            bool? enabled = null, checkedState = null, visible = null;
            string? caption = null, image = null, stateError = null;
            try
            {
                var launcher = (IProcessLauncher)client;
                var processParameters = "";
                var enabledValue = false;
                var checkedValue = false;
                var visibleValue = false;
                var captionValue = "";
                var imageValue = "";
                IProcessLauncherHelper.GetCommandState(launcher, serverName + ":" + name, ref processParameters, IClientHelper.GetCurrentView(client), ref enabledValue, ref checkedValue, ref visibleValue, ref captionValue, ref imageValue);
                enabled = enabledValue;
                checkedState = checkedValue;
                visible = visibleValue;
                caption = captionValue;
                image = imageValue;
            }
            catch (Exception error) { stateError = error.GetBaseException().Message; }
            rows.Add(new JsonObject { { "index", index }, { "name", name }, { "summary", summary }, { "parameter_count", command.GetParameterCount() }, { "parameters", parameters }, { "enabled", enabled }, { "checked", checkedState }, { "visible", visible }, { "caption", caption }, { "image", image }, { "state_error", stateError } });
        }
        return new JsonArray(rows.OrderBy(value => value["name"]!.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
    }

    internal static JsonObject RequireDifferentialPairLauncherBinding()
    {
        var path = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "System", "AdvPcb.rcs");
        var matches = LauncherBindings(path).Select(value => JsonSerializer.SerializeToNode(value, JsonOptions.Default)).OfType<JsonObject>()
            .Where(value => (value["text"]?.GetValue<string>() ?? "").Contains("PinSwapper:RunManualDifferentialPairSwapper", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new ApiException(409, "DIFFERENTIAL_PAIR_SWAPPER_LAUNCHER_AMBIGUOUS", "The installed AdvPcb launcher table must contain exactly one native differential-pair swap binding.", new
            {
                path,
                match_count = matches.Length,
                matches
            });
        var result = (JsonObject)matches[0].DeepClone();
        result["path"] = path;
        result["sha256"] = "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        result["command"] = "RunManualDifferentialPairSwapper";
        result["parameter_count"] = 0;
        return result;
    }

    private static object[] LauncherBindings(string path)
    {
        if (!File.Exists(path))
            return [];
        return File.ReadLines(path).Select((line, index) => new { line, line_number = index + 1 })
            .Where(value => value.line.Contains("PinSwapper:", StringComparison.OrdinalIgnoreCase))
            .Select(value => (object)new { value.line_number, text = Regex.Replace(value.line.Trim(), @"\s+", " ") })
            .ToArray();
    }

    private static object[] TypedCandidates()
    {
        var rows = new List<object>();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(value => (value.GetName().Name ?? "").StartsWith("Altium", StringComparison.Ordinal)))
        {
            Type[] types;
            try
            {
                types = assembly.GetExportedTypes();
            }
            catch { continue; }
            foreach (var type in types)
                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                {
                    if (!OptimizerName.IsMatch(type.FullName ?? "") && !OptimizerName.IsMatch(method.Name))
                        continue;
                    rows.Add(new
                    {
                        assembly = assembly.GetName().Name,
                        type = type.FullName,
                        method = method.Name,
                        return_type = method.ReturnType.FullName,
                        parameters = method.GetParameters().Select(value => value.ParameterType.FullName + " " + value.Name).ToArray()
                    });
                }
        }
        return rows.OrderBy(value => value.GetType().GetProperty("assembly")?.GetValue(value)?.ToString(), StringComparer.Ordinal) // etch-self-reflection
            .ThenBy(value => value.GetType().GetProperty("type")?.GetValue(value)?.ToString(), StringComparer.Ordinal) // etch-self-reflection
            .ThenBy(value => value.GetType().GetProperty("method")?.GetValue(value)?.ToString(), StringComparer.Ordinal).ToArray(); // etch-self-reflection
    }

    private static object[] SwapMembers(Type type) => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
        .Where(value => Regex.IsMatch(value.Name, "swap|group|owner|component|routing|interactive", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        .Select(value => (object)new
        {
            name = value.Name,
            return_type = value.ReturnType.FullName,
            parameters = value.GetParameters().Select(parameter => parameter.ParameterType.FullName + " " + parameter.Name).ToArray()
        })
        .OrderBy(value => value.GetType().GetProperty("name")?.GetValue(value)?.ToString(), StringComparer.Ordinal) // etch-self-reflection
        .ToArray();

    private static object[] AllMembers(Type type) => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
        .Select(value => (object)new
        {
            name = value.Name,
            return_type = value.ReturnType.FullName,
            parameters = value.GetParameters().Select(parameter => parameter.ParameterType.FullName + " " + parameter.Name).ToArray()
        })
        .OrderBy(value => value.GetType().GetProperty("name")?.GetValue(value)?.ToString(), StringComparer.Ordinal) // etch-self-reflection
        .ToArray();

    private static object DescribeFile(string path) => new { name = Path.GetFileName(path), present = File.Exists(path), sha256 = File.Exists(path) ? "sha256:" + Hash(path) : null, bytes = File.Exists(path) ? new FileInfo(path).Length : 0 };
    private static JsonObject SourceHashes(EDP.IProject project, string projectPath, string pcbPath) => new()
    {
        ["project_sha256"] = "sha256:" + Hash(projectPath),
        ["pcb_sha256"] = "sha256:" + Hash(pcbPath),
        ["schematic_documents_sha256"] = new JsonArray(PcbEcoActions.SchematicDocumentHashes(project).Order(StringComparer.Ordinal).Select(value => (JsonNode?)("sha256:" + value)).ToArray())
    };
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void WriteJournal(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) is { Length: > 0 } result ? result : throw new ApiException(400, "FIELD_REQUIRED", name);
}
