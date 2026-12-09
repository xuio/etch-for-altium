using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;
using Changes.Interfaces;
using Comparators.Interfaces;
using RT_ClientServerInterface;
using RT_Workspace;
using WS_Interfaces;

namespace Etch.Plugin;

/// <summary>
/// Terraform-style desired/observed state for the project options that determine
/// compilation, comparison and ECO semantics.  The native project object is the
/// sole semantic authority; the PrjPcb bytes are only the transaction artifact.
/// </summary>
internal static class ProjectOptionsActions
{
    private const string StateSchema = "org.etch.project-options";
    private const string PlanSchema = SavedPlanInputs.ProjectOptionsSchema;
    private const string Version = SavedPlanInputs.ProjectOptionsVersion;
    private static readonly string[] Families = ["comparison_options", "difference_levels", "eco_generation", "net_identifier", "erc_severity", "connection_matrix", "options"];

    internal static object Pull(JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.options.pull params", "project_path", "artifact_path");
        var path = Path(parameters, "project_path");
        var state = Observe(path);
        if (JsonFields.String(parameters, "artifact_path") is { Length: > 0 } artifact)
            Stamp(ServerConfig.Load().RequireAllowedPath(artifact), state);
        return state;
    }

    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.options.plan params", "project_path", "desired_path", "plan_path", "artifact_path");
        var projectPath = Path(parameters, "project_path");
        var desiredPath = Path(parameters, "desired_path");
        var planPath = Path(parameters, "plan_path");
        var desired = ReadState(desiredPath);
        var observed = Observe(projectPath);
        var plan = BuildPlan(projectPath, desiredPath, desired, observed);
        Stamp(planPath, plan);
        if (JsonFields.String(parameters, "artifact_path") is { Length: > 0 } artifact)
            Stamp(ServerConfig.Load().RequireAllowedPath(artifact), plan);
        return plan;
    }

    internal static object Apply(JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.options.apply params", "project_path", "desired_path", "plan_path", "expected_plan_hash", "journal_path", "receipt_path", "approval_path", "attribution_ledger_path", "fault_after", "artifact_path");
        var config = ServerConfig.Load();
        var projectPath = Path(parameters, "project_path");
        RequireCandidate(projectPath);
        // Candidate-target rule (same check as design.pcb.apply, ServerConfig.IsCandidateOrDaily): a canary project that is
        // never below a release root (no-follow) applies without the sealed approval when no approval is supplied; the
        // receipt says approval=candidate-target. Anywhere else, or with an approval_path, the sealed approval stays required.
        var candidateTarget = !ApprovalAttributionActions.InComposite && !parameters.TryGetProperty("approval_path", out _) && ServerConfig.IsCandidateOrDaily(projectPath);
        var desiredPath = Path(parameters, "desired_path");
        var planPath = Path(parameters, "plan_path");
        var journalPath = Path(parameters, "journal_path");
        var receiptPath = Path(parameters, "receipt_path");
        var expected = Required(parameters, "expected_plan_hash");
        var fault = JsonFields.String(parameters, "fault_after");
        ApprovalAttributionActions.Preflight(parameters);
        var saved = ApprovalInputGuard.Plan(() => SavedPlanInputs.ProjectOptions(planPath));
        OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "attribution_ledger_path", "artifact_path");
        using var stateLock = ProviderStateLock.Acquire(projectPath, "project.options.apply");
        var desired = ReadState(desiredPath);
        var observed = Observe(projectPath);
        var fresh = BuildPlan(projectPath, desiredPath, desired, observed);
        if (saved["content_hash"]?.GetValue<string>() != expected || fresh["content_hash"]?.GetValue<string>() != expected || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "PROJECT_OPTIONS_PLAN_STALE", "Saved project-options plan does not reproduce from live Altium state.", new
            {
                expected,
                saved = saved["content_hash"]?.GetValue<string>(),
                fresh = fresh["content_hash"]?.GetValue<string>()
            });
        var attribution = candidateTarget ? null : ApprovalAttributionActions.Require(parameters, fresh);
        var operations = fresh["operations"]!.AsArray();
        if (operations.Count == 0)
            return NoOp(receiptPath, journalPath, fresh, attribution);
        var beforeHash = Hash(projectPath);
        var backup = journalPath + ".PrjPcb.bak";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(backup)!);
        File.Copy(projectPath, backup, true);
        var journal = new JsonObject { { "schema", "org.etch.project-options-transaction-journal" }, { "version", Version }, { "status", "prepared" }, { "project_path", projectPath }, { "plan_hash", expected }, { "native_sha256_before", "sha256:" + beforeHash }, { "backup_path", backup }, { "boundary_crossings", new JsonArray("candidate native project-option mutation", "TOP-tier standing candidate approval attributed to goal:standing-autonomy-2026-08-26") } };
        Stamp(journalPath, journal);
        var phase = "prepared";
        try
        {
            phase = "native-apply";
            journal["status"] = phase;
            Stamp(journalPath, journal);
            ApplyNative(projectPath, fresh["desired_state"]!.AsObject(), operations);
            Fault(fault, phase);
            phase = "native-readback";
            journal["status"] = phase;
            Stamp(journalPath, journal);
            var after = Observe(projectPath);
            var drift = SemanticDiff(fresh["desired_state"]!.AsObject(), after);
            if (drift.Count != 0)
                throw new ApiException(422, "PROJECT_OPTIONS_READBACK_MISMATCH", "Native project options did not converge to desired state.", drift);
            Fault(fault, phase);
            var second = BuildPlan(projectPath, desiredPath, desired, after);
            if (second["operations"]!.AsArray().Count != 0)
                throw new ApiException(422, "PROJECT_OPTIONS_SECOND_PLAN_NOT_EMPTY", "Unchanged project options produced a non-empty second plan.", second["operations"]?.DeepClone());
            var receipt = new JsonObject { { "schema", "org.etch.project-options-apply-receipt" }, { "version", Version }, { "status", "converged" }, { "project_path", projectPath }, { "plan_hash", expected }, { "project_options_hash", after["semantic_hash"]?.DeepClone() }, { "native_sha256_before", "sha256:" + beforeHash }, { "native_sha256_after", "sha256:" + Hash(projectPath) }, { "second_plan_hash", second["content_hash"]?.DeepClone() }, { "second_plan_empty", true }, { "operation_count", operations.Count }, { "setter_count", SetterCount(fresh["desired_state"]!.AsObject(), operations) }, { "authority", "typed IProject/IProjectProperties/IWSM_Project/IComparisonOption native getters and family-minimal setters; IWSM_Project.Save; forced native re-pull" }, { "boundary_crossings", journal["boundary_crossings"]?.DeepClone() } };
            AttachApproval(receipt, attribution);
            Stamp(receiptPath, receipt);
            if (attribution is not null)
                ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Stamp(journalPath, journal);
            return new
            {
                status = "converged",
                project_path = projectPath,
                plan_hash = expected,
                project_options_hash = after["semantic_hash"]?.GetValue<string>(),
                second_plan_hash = second["content_hash"]?.GetValue<string>(),
                second_plan_empty = true,
                receipt_path = receiptPath,
                journal_path = journalPath
            };
        }
        catch (Exception error)
        {
            try
            {
                Rollback(projectPath, backup, beforeHash);
                journal["status"] = "rolled-back";
                journal["failed_phase"] = phase;
                journal["error_code"] = (error as ApiException)?.Code ?? error.GetType().Name;
                journal["error"] = error.Message;
                Stamp(journalPath, journal);
            }
            catch (Exception rollback) { journal["status"] = "rollback-failed"; journal["failed_phase"] = phase; journal["apply_error"] = error.Message; journal["rollback_error"] = rollback.Message; Stamp(journalPath, journal); throw new ApiException(500, "PROJECT_OPTIONS_ROLLBACK_FAILED", "Project-options apply and byte-exact rollback both failed.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, journal_path = journalPath }); }
            throw new ApiException(422, "PROJECT_OPTIONS_APPLY_ROLLED_BACK", "Project-options apply failed; candidate PrjPcb bytes were restored.", new
            {
                phase,
                error = error.Message,
                apply_code = (error as ApiException)?.Code,
                journal_path = journalPath
            });
        }
    }

    internal static JsonObject Observe(string projectPath)
    {
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        if (project is not IProjectProperties properties || project is not IWSM_Project wsm || project is not RT_Workspace.IProject nativeProject)
            throw new ApiException(503, "PROJECT_OPTIONS_NATIVE_INTERFACE_UNAVAILABLE", "Loaded project does not expose IProject, IProjectProperties and IWSM_Project.");
        var comparison = new JsonArray();
        for (var index = 0; index < wsm.GetComparisonOptionsCount(); index++)
        {
            var option = wsm.GetComparisonOptions(index);
            if (option is null)
                continue;
            comparison.Add(Comparison(option));
        }
        var classOptions = nativeProject.DM_GetProjectClassGenerationOptions();
        var state = new JsonObject
        {
            ["schema"] = StateSchema,
            ["version"] = Version,
            ["project_path"] = projectPath,
            ["native_sha256"] = "sha256:" + Hash(projectPath),
            ["provider_fingerprint"] = ProviderFingerprint(),
            ["comparison_options"] = new JsonArray(comparison.OfType<JsonObject>().OrderBy(v => v["object_kind_value"]!.GetValue<int>()).Select(v => (JsonNode?)v.DeepClone()).ToArray()),
            ["difference_levels"] = EnumRows<TDifferenceKind, TDifferenceCheckLevel>(properties.DM_GetDifferenceLevel),
            ["eco_generation"] = EnumRows<TModificationKind, TModificationLevel>(wsm.GetModificationLevels),
            ["net_identifier"] = new JsonObject { { "scope", nativeProject.DM_HierarchyMode().ToString() }, { "scope_value", Convert.ToInt32(nativeProject.DM_HierarchyMode()) }, { "allow_port_net_names", nativeProject.DM_GetAllowPortNetNames() }, { "allow_sheet_entry_net_names", nativeProject.DM_GetAllowSheetEntryNetNames() }, { "append_sheet_number_to_local_nets", nativeProject.DM_GetAppendSheetNumberToLocalNets() } },
            ["erc_severity"] = EnumRows<TErrorKind, TErrorLevel>(nativeProject.DM_ErrorLevels),
            ["connection_matrix"] = ConnectionMatrix(properties),
            ["options"] = new JsonObject
            {
                ["pin_swap_by_net_label"] = nativeProject.DM_GetPinSwapBy_Netlabel(),
                ["pin_swap_by_pin_position"] = nativeProject.DM_GetPinSwapBy_Pin(),
                ["output_path"] = nativeProject.DM_GetOutputPath() ?? "",
                ["relative_output_path"] = nativeProject.DM_GetRelativeOutputPath() ?? "",
                ["release_zip_path"] = nativeProject.DM_GetReleaseZipPath() ?? "",
                ["release_folder_path"] = nativeProject.DM_GetReleaseFolderPath() ?? "",
                ["log_folder_path"] = properties.DM_GetLogFolderPath() ?? "",
                ["timestamp_output_folder"] = nativeProject.DM_GetTimeStampedOutputFolder(),
                ["open_outputs"] = nativeProject.DM_GetOpenOutputs(),
                ["separate_folder_for_each_output"] = wsm.GetSeparateFolderForEachOutput(),
                ["netlist_single_pin_nets"] = properties.DM_GetNetlistSinglePinNets(),
                ["name_nets_hierarchically"] = properties.DM_GetNameNetsHierarchically(),
                ["power_port_names_take_priority"] = properties.DM_GetPowerPortNamesTakePriority(),
                ["report_suppressed_errors_in_messages"] = nativeProject.DM_ReportSuppressedErrorsInMessages(),
                ["reorder_documents_on_compile"] = wsm.GetReorderDocumentsOnCompile(),
                ["push_eco_to_annotation_file"] = wsm.GetPushECOToAnnotationFile(),
                ["default_pcb_protel"] = wsm.GetDefaultPcbProtel(),
                ["default_pcb_pcad"] = wsm.GetDefaultPcbPcad(),
                ["class_generation"] = new JsonObject { { "component_manual", classOptions.GetCompClassManualEnabled() }, { "component_manual_room", classOptions.GetCompClassManualRoomEnabled() }, { "net_auto_bus", classOptions.GetNetClassAutoBusEnabled() }, { "net_auto_component", classOptions.GetNetClassAutoCompEnabled() }, { "net_auto_named_harness", classOptions.GetNetClassAutoNamedHarnessEnabled() }, { "net_manual", classOptions.GetNetClassManualEnabled() }, { "net_separate_bus_sections", classOptions.GetNetClassSeparateForBusSections() } }
            }
        };
        state["semantic_hash"] = SemanticHash(state);
        state["content_hash"] = ProviderDocuments.QualifiedHash(state);
        return state;
    }

    private static JsonObject BuildPlan(string projectPath, string desiredPath, JsonObject desired, JsonObject observed)
    {
        var desiredSemantic = Semantic(desired);
        var observedSemantic = Semantic(observed);
        var operations = new JsonArray();
        foreach (var family in Families)
            if (!JsonNode.DeepEquals(desiredSemantic[family], observedSemantic[family]))
                operations.Add(new JsonObject { { "address", "project-options/" + family.Replace('_', '-') }, { "action", "update" }, { "before_hash", HashNode(observedSemantic[family]!) }, { "after_hash", HashNode(desiredSemantic[family]!) }, { "required_tier", "top" } });
        var plan = new JsonObject { { "schema", PlanSchema }, { "version", Version }, { "project_path", projectPath }, { "desired_path", desiredPath }, { "native_sha256", observed["native_sha256"]?.DeepClone() }, { "desired_hash", SemanticHash(desired) }, { "observed_hash", SemanticHash(observed) }, { "project_options_hash", SemanticHash(observed) }, { "desired_state", desiredSemantic }, { "operations", operations }, { "blockers", new JsonArray() }, { "required_tier", "top" }, { "policy_hash", PolicyHash() }, { "provider_fingerprint", ProviderFingerprint() }, { "summary", new JsonObject { { "empty", operations.Count == 0 }, { "operation_count", operations.Count }, { "required_tier", "top" } } }, { "authority", "live typed native project options compared against canonical desired state" } };
        plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);
        return plan;
    }

    private static void ApplyNative(string path, JsonObject desired, JsonArray operations)
    {
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = path
        }, JsonOptions.Default));
        if (project is not IProjectProperties properties || project is not IWSM_Project wsm || project is not RT_Workspace.IProject nativeProject)
            throw new ApiException(503, "PROJECT_OPTIONS_NATIVE_INTERFACE_UNAVAILABLE", path);
        var changed = operations.OfType<JsonObject>().Select(value => Text(value, "address").Split('/').Last().Replace('-', '_')).ToHashSet(StringComparer.Ordinal);
        wsm.BeginUpdate();
        try
        {
            if (changed.Contains("difference_levels"))
                ApplyEnumRows<TDifferenceKind, TDifferenceCheckLevel>(desired["difference_levels"]!.AsArray(), properties.DM_SetDifferenceLevel);
            if (changed.Contains("eco_generation"))
                ApplyEnumRows<TModificationKind, TModificationLevel>(desired["eco_generation"]!.AsArray(), wsm.SetModificationLevels);
            if (changed.Contains("erc_severity"))
                ApplyEnumRows<TErrorKind, TErrorLevel>(desired["erc_severity"]!.AsArray(), nativeProject.DM_SetErrorLevels);
            if (changed.Contains("connection_matrix"))
                ApplyConnectionMatrix(desired["connection_matrix"]!.AsArray(), properties);
            if (changed.Contains("comparison_options"))
                foreach (var row in desired["comparison_options"]!.AsArray().OfType<JsonObject>())
                {
                    var kind = EnumValue<TWorkspaceObjectId>(row, "object_kind", "object_kind_value");
                    var option = wsm.GetComparisonOptions_ById(kind) ?? throw new ApiException(422, "COMPARISON_OPTION_NATIVE_MISSING", row["object_kind"]?.GetValue<string>() ?? kind.ToString());
                    option.SetMinMatchPercentage(Int(row, "min_match_percentage"));
                    option.SetMinMatchCount(Int(row, "min_match_count"));
                    option.SetUseNameMatching(Bool(row, "use_name_matching"));
                    option.SetShowMatchDialog(Bool(row, "show_match_dialog"));
                    option.SetIncludeAllRules(Bool(row, "include_all_rules"));
                    option.SetObjectKind(kind);
                }
            if (changed.Contains("net_identifier"))
            {
                var net = desired["net_identifier"]!.AsObject();
                nativeProject.DM_SetHierarchyMode(EnumValue<TFlattenMode>(net, "scope", "scope_value"));
                nativeProject.DM_SetAllowPortNetNames(Bool(net, "allow_port_net_names"));
                nativeProject.DM_SetAllowSheetEntryNetNames(Bool(net, "allow_sheet_entry_net_names"));
                nativeProject.DM_SetAppendSheetNumberToLocalNets(Bool(net, "append_sheet_number_to_local_nets"));
            }
            if (changed.Contains("options"))
            {
                var options = desired["options"]!.AsObject();
                nativeProject.DM_SetPinSwapBy_Netlabel(Bool(options, "pin_swap_by_net_label"));
                nativeProject.DM_SetPinSwapBy_Pin(Bool(options, "pin_swap_by_pin_position"));
                nativeProject.DM_SetOutputPath(Text(options, "output_path"));
                nativeProject.DM_SetRelativeOutputPath(Text(options, "relative_output_path"));
                nativeProject.DM_SetReleaseZipPath(Text(options, "release_zip_path"));
                nativeProject.DM_SetReleaseFolderPath(Text(options, "release_folder_path"));
                properties.DM_SetLogFolderPath(Text(options, "log_folder_path"));
                nativeProject.DM_SetTimeStampedOutputFolder(Bool(options, "timestamp_output_folder"));
                nativeProject.DM_SetOpenOutputs(Bool(options, "open_outputs"));
                wsm.SetSeparateFolderForEachOutput(Bool(options, "separate_folder_for_each_output"));
                properties.DM_SetNetlistSinglePinNets(Bool(options, "netlist_single_pin_nets"));
                wsm.SetNameNetsHierarchically(Bool(options, "name_nets_hierarchically"));
                wsm.SetPowerPortNamesTakePriority(Bool(options, "power_port_names_take_priority"));
                wsm.SetReportSuppressedErrorsInMessages(Bool(options, "report_suppressed_errors_in_messages"));
                wsm.SetReorderDocumentsOnCompile(Bool(options, "reorder_documents_on_compile"));
                wsm.SetPushECOToAnnotationFile(Bool(options, "push_eco_to_annotation_file"));
                wsm.SetDefaultPcbProtel(Bool(options, "default_pcb_protel"));
                wsm.SetDefaultPcbPcad(Bool(options, "default_pcb_pcad"));
                var classes = options["class_generation"]!.AsObject();
                var native = nativeProject.DM_GetProjectClassGenerationOptions();
                native.SetCompClassManualEnabled(Bool(classes, "component_manual"));
                native.SetCompClassManualRoomEnabled(Bool(classes, "component_manual_room"));
                native.SetNetClassAutoBusEnabled(Bool(classes, "net_auto_bus"));
                native.SetNetClassAutoCompEnabled(Bool(classes, "net_auto_component"));
                native.SetNetClassAutoNamedHarnessEnabled(Bool(classes, "net_auto_named_harness"));
                native.SetNetClassManualEnabled(Bool(classes, "net_manual"));
                native.SetNetClassSeparateForBusSections(Bool(classes, "net_separate_bus_sections"));
            }
            nativeProject.DM_SetModified();
        }
        finally { wsm.EndUpdate(); }
        wsm.Save();
    }

    /// <summary>The TErrorKind member name of a compile violation's kind number, or null.</summary>
    internal static string? ErrorKindName(long id) => AltiumEnum.KindName<TErrorKind>(id);

    /// <summary>The project's net identifier scope (TFlattenMode member name), or null when the project has no options.</summary>
    internal static string? HierarchyModeName(object? project) =>
        project is null ? null : AltiumEnum.NameOf(((RT_Workspace.IProject)project).DM_HierarchyMode());

    /// <summary>Sets the project's net identifier scope to Hierarchical (sheet entry to port, power ports global), and
    /// saves the project through the workspace.</summary>
    internal static bool SetHierarchicalScope(object? project)
    {
        if (project is not IWSM_Project wsm)
            return false;
        var native = (RT_Workspace.IProject)project;
        // Same write path as project.options.apply: inside a workspace update, then the workspace saves the project.
        wsm.BeginUpdate();
        try
        {
            native.DM_SetHierarchyMode(AltiumEnum.Value<TFlattenMode>("eFlatten_Hierarchical_GlobalPorts"));
            native.DM_SetModified();
        }
        finally { wsm.EndUpdate(); }
        wsm.Save();
        return true;
    }

    private static JsonArray EnumRows<TKind, TLevel>(Func<TKind, TLevel> getter) where TKind : struct, Enum where TLevel : struct, Enum => new(Enum.GetValues<TKind>().Distinct().OrderBy(value => Convert.ToInt32(value)).Select(kind => (JsonNode?)new JsonObject { { "kind", kind.ToString() }, { "kind_value", Convert.ToInt32(kind) }, { "level", getter(kind).ToString() }, { "level_value", Convert.ToInt32(getter(kind)) } }).ToArray());
    private static void ApplyEnumRows<TKind, TLevel>(JsonArray rows, Action<TKind, TLevel> setter) where TKind : struct, Enum where TLevel : struct, Enum
    {
        var expected = Enum.GetValues<TKind>().Distinct().ToArray();
        if (rows.Count != expected.Length)
            throw new ApiException(422, "PROJECT_OPTION_ENUM_INCOMPLETE", typeof(TKind).FullName ?? typeof(TKind).Name, new
            {
                expected = expected.Length,
                actual = rows.Count
            });
        var seen = new HashSet<TKind>();
        foreach (var row in rows.OfType<JsonObject>())
        {
            var kind = EnumValue<TKind>(row, "kind", "kind_value");
            var level = EnumValue<TLevel>(row, "level", "level_value");
            if (!seen.Add(kind))
                throw new ApiException(422, "PROJECT_OPTION_ENUM_DUPLICATE", kind.ToString());
            setter(kind, level);
        }
        if (seen.Count != expected.Length)
            throw new ApiException(422, "PROJECT_OPTION_ENUM_INCOMPLETE", typeof(TKind).Name);
    }
    private static JsonArray ConnectionMatrix(IProjectProperties properties) => new(Enum.GetValues<TConnectionCode>().Distinct().OrderBy(value => Convert.ToInt32(value)).SelectMany(source => Enum.GetValues<TConnectionCode>().Distinct().OrderBy(value => Convert.ToInt32(value)).Select(target => (JsonNode?)new JsonObject { { "source", source.ToString() }, { "source_value", Convert.ToInt32(source) }, { "target", target.ToString() }, { "target_value", Convert.ToInt32(target) }, { "level", properties.DM_ErrorLevelsForConnections(source, target).ToString() }, { "level_value", Convert.ToInt32(properties.DM_ErrorLevelsForConnections(source, target)) } })).ToArray());
    private static void ApplyConnectionMatrix(JsonArray rows, IProjectProperties properties)
    {
        var codes = Enum.GetValues<TConnectionCode>().Distinct().ToArray();
        if (rows.Count != codes.Length * codes.Length)
            throw new ApiException(422, "CONNECTION_MATRIX_INCOMPLETE", "Expected a complete native connection matrix.", new
            {
                expected = codes.Length * codes.Length,
                actual = rows.Count
            });
        var seen = new HashSet<(TConnectionCode, TConnectionCode)>();
        foreach (var row in rows.OfType<JsonObject>())
        {
            var source = EnumValue<TConnectionCode>(row, "source", "source_value");
            var target = EnumValue<TConnectionCode>(row, "target", "target_value");
            var level = EnumValue<TErrorLevel>(row, "level", "level_value");
            if (!seen.Add((source, target)))
                throw new ApiException(422, "CONNECTION_MATRIX_DUPLICATE", source + "/" + target);
            properties.DM_SetErrorLevelsForConnections(source, target, level);
        }
    }
    private static JsonObject Comparison(IComparisonOption value) => new() { { "object_kind", value.GetObjectKind().ToString() }, { "object_kind_value", Convert.ToInt32(value.GetObjectKind()) }, { "min_match_percentage", value.GetMinMatchPercentage() }, { "min_match_count", value.GetMinMatchCount() }, { "use_name_matching", value.GetUseNameMatching() }, { "show_match_dialog", value.GetShowMatchDialog() }, { "include_all_rules", value.GetIncludeAllRules() } };
    private static JsonObject Semantic(JsonObject state)
    {
        var result = new JsonObject();
        foreach (var family in Families)
            result[family] = state[family]?.DeepClone() ?? throw new ApiException(422, "PROJECT_OPTIONS_FAMILY_MISSING", family);
        return result;
    }
    private static JsonArray SemanticDiff(JsonObject desired, JsonObject observed)
    {
        var rows = new JsonArray();
        foreach (var family in Families)
            if (!JsonNode.DeepEquals(desired[family], observed[family]))
                rows.Add(new JsonObject { { "family", family }, { "desired_hash", HashNode(desired[family]!) }, { "observed_hash", HashNode(observed[family]!) } });
        return rows;
    }
    private static string SemanticHash(JsonObject state) => ProviderDocuments.QualifiedHash(Semantic(state)); private static string HashNode(JsonNode value) => ProviderDocuments.QualifiedNodeHash(value);
    private static string ProviderFingerprint() => ProviderDocuments.QualifiedHash(new JsonObject { { "provider", "org.etch.project-options" }, { "version", Version }, { "native_interfaces", new JsonArray("RT_Workspace.IProject", "RT_Workspace.IProjectProperties", "WS_Interfaces.IWSM_Project", "Comparators.Interfaces.IComparisonOption") }, { "ui_automation", false } });
    private static string PolicyHash() => ProviderDocuments.QualifiedHash(new JsonObject { { "schema", "org.etch.project-options-policy" }, { "version", Version }, { "minimum_approval_tier", "top" }, { "candidate_only", true }, { "production_behavior", "stop" }, { "native_authority", true }, { "full_enum_coverage_required", true }, { "second_plan_empty_required", true }, { "rollback", "byte-exact PrjPcb" } });
    internal static string CurrentSemanticHash(string projectPath) => Observe(projectPath)["semantic_hash"]!.GetValue<string>();
    private static int SetterCount(JsonObject desired, JsonArray operations)
    {
        var changed = operations.OfType<JsonObject>().Select(value => Text(value, "address").Split('/').Last().Replace('-', '_')).ToHashSet(StringComparer.Ordinal);
        var count = 0;
        if (changed.Contains("comparison_options"))
            count += desired["comparison_options"]!.AsArray().Count * 6;
        if (changed.Contains("difference_levels"))
            count += desired["difference_levels"]!.AsArray().Count;
        if (changed.Contains("eco_generation"))
            count += desired["eco_generation"]!.AsArray().Count;
        if (changed.Contains("erc_severity"))
            count += desired["erc_severity"]!.AsArray().Count;
        if (changed.Contains("connection_matrix"))
            count += desired["connection_matrix"]!.AsArray().Count;
        if (changed.Contains("net_identifier"))
            count += 4;
        if (changed.Contains("options"))
            count += 25;
        return count;
    }
    private static object NoOp(string receiptPath, string journalPath, JsonObject plan, ApprovalAttributionActions.Attribution? attribution)
    {
        var consumed = attribution is not null;
        var receipt = new JsonObject { { "schema", "org.etch.project-options-apply-receipt" }, { "version", Version }, { "status", "no-op" }, { "plan_hash", plan["content_hash"]?.DeepClone() }, { "project_options_hash", plan["observed_hash"]?.DeepClone() }, { "second_plan_empty", true }, { "approval_consumed", consumed } };
        AttachApproval(receipt, attribution);
        Stamp(receiptPath, receipt);
        // Single-use holds for a zero-change plan too: the approval is consumed, so it cannot be applied again.
        if (attribution is not null)
            ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
        var journal = new JsonObject { { "schema", "org.etch.project-options-transaction-journal" }, { "version", Version }, { "status", "no-op" }, { "plan_hash", plan["content_hash"]?.DeepClone() }, { "receipt_path", receiptPath } };
        Stamp(journalPath, journal);
        return new
        {
            status = "no-op",
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            project_options_hash = plan["observed_hash"]?.GetValue<string>(),
            receipt_path = receiptPath,
            journal_path = journalPath,
            second_plan_empty = true,
            approval_consumed = consumed
        };
    }
    /// <summary>Sealed approval attached as before; a candidate target (no approval) records approval=candidate-target.</summary>
    private static void AttachApproval(JsonObject receipt, ApprovalAttributionActions.Attribution? attribution)
    {
        if (attribution is not null)
            ApprovalAttributionActions.Attach(receipt, attribution);
        else
            receipt["approval"] = "candidate-target";
    }
    private static void Rollback(string projectPath, string backup, string expectedHash)
    {
        WorkspaceActions.CloseProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        File.Copy(backup, projectPath, true);
        if (Hash(projectPath) != expectedHash)
            throw new IOException("Restored PrjPcb hash mismatch.");
        _ = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
    }
    private static JsonObject ReadState(string path)
    {
        var value = ProviderDocuments.Read(path);
        if (value["schema"]?.GetValue<string>() != StateSchema || value["version"]?.GetValue<string>() != Version)
            throw new ApiException(422, "PROJECT_OPTIONS_STATE_SCHEMA_INVALID", path);
        if (value["content_hash"]?.GetValue<string>() != ProviderDocuments.QualifiedHash(value))
            throw new ApiException(409, "PROJECT_OPTIONS_STATE_HASH_STALE", path);
        _ = Semantic(value);
        return value;
    }
    private static T EnumValue<T>(JsonObject row, string name, string number) where T : struct, Enum
    {
        var text = Text(row, name);
        if (!Enum.TryParse<T>(text, false, out var value) || !Enum.IsDefined(value) || Convert.ToInt32(value) != Int(row, number))
            throw new ApiException(422, "PROJECT_OPTION_ENUM_INVALID", name, new
            {
                text,
                numeric = Int(row, number)
            });
        return value;
    }
    private static bool Bool(JsonObject value, string name) => value[name]?.GetValue<bool>() ?? throw new ApiException(422, "PROJECT_OPTION_FIELD_REQUIRED", name); private static int Int(JsonObject value, string name) => value[name]?.GetValue<int>() ?? throw new ApiException(422, "PROJECT_OPTION_FIELD_REQUIRED", name); private static string Text(JsonObject value, string name) => value[name]?.GetValue<string>() ?? throw new ApiException(422, "PROJECT_OPTION_FIELD_REQUIRED", name);
    private static string Path(JsonElement parameters, string name) => ServerConfig.Load().RequireAllowedPath(Required(parameters, name)); private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void Stamp(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private static void Fault(string? requested, string phase)
    {
        if (requested == phase)
            throw new ApiException(422, "PROJECT_OPTIONS_FORCED_FAULT", "Forced rollback canary at " + phase);
    }
    private static void RequireCandidate(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        // Anchored at a work root (EtchPaths.HasRootSegment): a folder or file merely named "candidate" anywhere else is not one.
        if (!EtchPaths.HasRootSegment(full, "canaries"))
            throw new ApiException(403, "PROJECT_OPTIONS_CANDIDATE_REQUIRED", "Standing autonomy applies only to disposable candidate projects; production requires an operator-gated action.", full);
    }
}
