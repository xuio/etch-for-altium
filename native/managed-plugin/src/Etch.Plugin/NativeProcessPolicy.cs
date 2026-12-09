using DXP;
using EDP;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// Central fail-closed policy for Altium process dispatch. Commands whose
/// documented contract enters an interactive placement/routing loop may never
/// be reached through an ordinary API action. A narrowly governed candidate
/// experiment must name its pre-authorized exception explicitly.
/// </summary>
internal static class NativeProcessPolicy
{
    private static readonly HashSet<string> InteractiveProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PCB:ManualRoute", "PCB:InteractiveRouting", "PCB:InteractiveDiffPairRouting",
        "PCB:InteractiveMultiRouting", "PCB:AdvancedRoute", "PCB:AdvancedDiffPairRoute", "PCB:AdvancedMultiRoute", "PCB:PlaceTrack", "PCB:PlaceVia", "PCB:Move", "PCB:Drag",
        "SCH:PlaceWire", "SCH:PlaceBus", "SCH:PlacePort", "SCH:PlaceNetLabel",
        "SCH:PlaceComponent", "SCH:Move", "SCH:Drag"
    };

    /// <summary>Commands a governed candidate interaction may enter: the pin-swap routing preference (ManualRoute) and
    /// router commands run on a native selection without input events (candidate roots only, never whole-board).</summary>
    private static readonly HashSet<string> GovernedRouterProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PCB:ManualRoute", "PCB:Fanout", "ActiveRouteOptions:ActiveRouteCmd", "PCB:Gloss", "PCB:Retrace"
    };

    /// <summary>Commands that open a modal dialog even with Silent=True (live 1.8.7: Sch:RemoveTemplate raised its
    /// document-scope dialog; Sch:UpdateCurrentTemplate opens the template-update form). Never dispatched; the sheet
    /// template path uses Sch:ChangeCurrentTemplate and object-API removal instead.</summary>
    private static readonly HashSet<string> DialogBoundProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Sch:RemoveTemplate", "Sch:UpdateCurrentTemplate"
    };

    private static readonly HashSet<string> ExcludedActions = new(StringComparer.Ordinal)
    {
        "pcb.route.manual", "pcb.route.interactive", "pcb.diff_pair.route.interactive",
        "schematic.place.interactive"
    };

    internal static void RequireActionAllowed(string action)
    {
        if (ExcludedActions.Contains(action))
            throw new ApiException(409, "INTERACTIVE_ACTION_EXCLUDED",
                "Interactive/modal editor commands are excluded from ordinary dispatch.",
                new
                {
                    action,
                    policy = "native-process-policy-v1",
                    recovery = "use a typed non-interactive action or an explicitly governed candidate-only action class"
                });
    }

    internal static void Dispatch(IClient client, string process, ref string parameters, object? view)
    {
        RequireProcessAllowed(process);
        using var profSpan = Prof.Span("altium.process", process);
        Prof.Count("altium_process_calls");
        ((IProcessLauncher)client).SendMessage(process, ref parameters, view);
    }

    internal static void DispatchGovernedCandidate(IClient client, string process, ref string parameters, object? view, string candidatePath, string directive)
    {
        var normalized = Path.GetFullPath(candidatePath).Replace('/', '\\');
        // Roots and protected fragments come from server.json (governedCandidateRoots, protectedPathFragments).
        if (!ServerConfig.Load().IsGovernedCandidatePath(normalized))
            throw new ApiException(403, "GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED", "The governed interaction is restricted to explicit automation-host candidate roots.", new
            {
                process,
                path = normalized,
                directive
            });
        if (!string.Equals(directive, "goal:standing-autonomy-2026-08-26", StringComparison.Ordinal))
            throw new ApiException(403, "GOVERNED_INTERACTIVE_DIRECTIVE_REQUIRED", "The governed candidate interaction must bind the standing operator directive exactly.", new
            {
                process,
                path = normalized,
                directive
            });
        if (!GovernedRouterProcesses.Contains(process) && !process.StartsWith("PinSwapper:", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "GOVERNED_INTERACTIVE_PROCESS_NOT_ENUMERATED", process);
        ((IProcessLauncher)client).SendMessage(process, ref parameters, view);
    }

    internal static void RequireProcessAllowed(string process)
    {
        if (process.StartsWith("PinSwapper:", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "INTERACTIVE_PROCESS_EXCLUDED", "PinSwapper commands require the candidate-scoped governed dispatcher.", new
            {
                process,
                policy = "native-process-policy-v1"
            });
        if (DialogBoundProcesses.Contains(process))
            throw new ApiException(409, "DIALOG_BOUND_PROCESS_EXCLUDED", "The requested native process opens a modal dialog even when Silent and is excluded before invocation.", new
            {
                process,
                policy = "native-process-policy-v1",
                declared_dialog_bound_processes = DialogBoundProcesses.Order(StringComparer.OrdinalIgnoreCase).ToArray()
            });
        if (!InteractiveProcesses.Contains(process))
            return;
        throw new ApiException(409, "INTERACTIVE_PROCESS_EXCLUDED",
            "The requested native process owns an interactive editor loop and is excluded before invocation.",
            new
            {
                process,
                policy = "native-process-policy-v1",
                declared_interactive_processes = InteractiveProcesses.Order(StringComparer.OrdinalIgnoreCase).ToArray()
            });
    }

    internal static string[] DeclaredInteractiveProcesses() => InteractiveProcesses.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    internal static string[] DeclaredExcludedActions() => ExcludedActions.Order(StringComparer.Ordinal).ToArray();

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.process_policy.inspect params", "probe_process", "probe_action", "probe_storage_key", "probe_pin_frame", "probe_compile_stage", "artifact_path");
        var probeProcess = JsonFields.String(parameters, "probe_process");
        var probeAction = JsonFields.String(parameters, "probe_action");
        var probeStorageKey = JsonFields.String(parameters, "probe_storage_key");
        if (probeProcess is not null)
        {
            if (!InteractiveProcesses.Contains(probeProcess) && !probeProcess.StartsWith("PinSwapper:", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "PROCESS_POLICY_PROBE_NOT_INTERACTIVE", probeProcess);
            RequireProcessAllowed(probeProcess);
        }
        if (probeAction is not null)
        {
            if (!ExcludedActions.Contains(probeAction))
                throw new ApiException(400, "PROCESS_POLICY_PROBE_NOT_EXCLUDED", probeAction);
            RequireActionAllowed(probeAction);
        }
        if (probeStorageKey is not null)
            NativeStorageKeyPolicy.RequireSafe(probeStorageKey, "probe_storage_key");
        object? pinFrame = null;
        if (parameters.TryGetProperty("probe_pin_frame", out var pinFrameSpec))
            pinFrame = SchematicActions.ProbePinFrame(client, pinFrameSpec);
        object? compileStage = null;
        if (parameters.TryGetProperty("probe_compile_stage", out var compileStageSpec))
            compileStage = ProbeCompileStage(client, compileStageSpec);
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.native-process-policy",
            version = "1.0.0",
            declared_interactive_processes = DeclaredInteractiveProcesses(),
            declared_excluded_actions = DeclaredExcludedActions(),
            ordinary_dispatch = "fail-closed before IProcessLauncher.SendMessage",
            governed_candidate_dispatch = "candidate-root + exact standing directive + enumerated process only",
            pin_frame_probe = pinFrame,
            compile_stage_probe = compileStage
        });
    }

    private static object ProbeCompileStage(IClient client, JsonElement spec)
    {
        JsonFields.Only(spec, "probe_compile_stage", "project_path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(spec, "project_path") ?? throw new ApiException(400, "FIELD_REQUIRED", "project_path"));
        var normalized = Path.GetFullPath(path).Replace('/', '\\');
        if (!EtchPaths.HasRootSegment(normalized, "canaries") || ServerConfig.Load().IsProtectedPath(normalized))
            throw new ApiException(403, "COMPILE_STAGE_PROBE_CANDIDATE_REQUIRED", normalized);
        if (!File.Exists(path))
            throw new ApiException(404, "PROJECT_NOT_FOUND", path);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = path
        }, JsonOptions.Default));
        AutomationModule.LeaseDocumentPaths(PcbEcoActions.SchematicDocumentSources(project).Select(value => value.Path).ToArray());
        var projectBefore = Hash(path);
        var schematicsBefore = PcbEcoActions.SchematicDocumentHashes(project);
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Compile-stage conformance probe failed.", new
            {
                violation_count = project.DM_ViolationCount()
            });
        AssertCompiled(project, "compile");
        _ = ProjectSnapshotActions.SnapshotCompiled(client, project);
        AssertCompiled(project, "snapshot");
        var flattened = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", path);
        var netCount = flattened.DM_NetCount();
        var componentCount = flattened.DM_ComponentCount();
        AssertCompiled(project, "flattened-read");
        var projectAfter = Hash(path);
        var schematicsAfter = PcbEcoActions.SchematicDocumentHashes(project);
        var unchanged = projectBefore == projectAfter && schematicsBefore.SequenceEqual(schematicsAfter, StringComparer.Ordinal);
        if (!unchanged)
            throw new ApiException(500, "COMPILE_STAGE_PROBE_MUTATED_SOURCE", "Compile-stage conformance probe changed candidate source bytes.");
        return new
        {
            status = "passed",
            project_path = path,
            compile_count = 1,
            phase_reassertions = new[] { "compile", "snapshot", "flattened-read" },
            needs_compile_after = false,
            compiled_net_count = netCount,
            compiled_component_count = componentCount,
            source_unchanged = true,
            project_sha256 = projectAfter,
            schematic_sha256 = schematicsAfter,
            authority = "one native DM_Compile plus DM_NeedsCompile reassertion after compile, compiled snapshot and flattened-document read; candidate source hashes unchanged"
        };
    }

    private static void AssertCompiled(IProject project, string phase)
    {
        if (project.DM_NeedsCompile())
            throw new ApiException(409, "COMPILED_SNAPSHOT_INVALIDATED", "Compile-stage conformance probe observed DM_NeedsCompile after a fused phase.", new
            {
                phase
            });
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

internal static class NativeStorageKeyPolicy
{
    private static readonly char[] Reserved = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    internal static string RequireSafe(string value, string field)
    {
        if (!Etch.ProviderData.SchLibNameRules.IsStorageKey(value))
            throw new ApiException(400, "NATIVE_STORAGE_KEY_INVALID",
                "Altium storage/component record keys may not be blank or contain filesystem-reserved/control characters.",
                new
                {
                    field,
                    value,
                    reserved = new string(Reserved),
                    diagnostic = "prevents undocumented OLE storage normalization such as FB? -> FB_"
                });
        return value;
    }

    /// <summary>A name stored as a record value, not as a storage key (a symbol's footprint model name, e.g. Altium's
    /// own "RB8/3.5"): not blank, no control characters.</summary>
    internal static string RequireText(string value, string field)
    {
        if (!Etch.ProviderData.SchLibNameRules.IsRecordText(value))
            throw new ApiException(400, "NATIVE_RECORD_TEXT_INVALID", "The value may not be blank or contain control characters.", new { field, value });
        return value;
    }
}
