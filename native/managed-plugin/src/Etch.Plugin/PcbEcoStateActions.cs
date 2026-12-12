using System.Reflection;
using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using Altium.WorkspaceManager.Changes;
using Altium.WorkspaceManager.DataModel;
using Altium.WorkspaceManager.Differences;
using Etch.ProviderData;
using Changes.Interfaces;
using Differences.Interfaces;
using DXP;
using EDP;
using RT_Workspace;

namespace Etch.Plugin;

/// <summary>
/// A deliberately document-pair-scoped state engine. Altium owns comparison,
/// native difference-to-change translation and ECO execution. Etch owns immutable review, approval, journaling,
/// rollback and convergence proof.
/// </summary>
internal static class PcbEcoStateActions
{
    private const string Schema = SavedPlanInputs.PcbEcoSchema;
    private const string Version = SavedPlanInputs.PcbEcoVersion;
    private const string Authority = "Altium ProjectHelper.DoCompare + Difference.CreateECO + ChangeManager.ExecuteChanges via DifferenceManager.Action_PerformECOs(true)";

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.eco.plan params", "project_path", "pcb_path", "expected_project_sha256", "expected_pcb_sha256", "plan_path", "report_path", "selected_difference_ids", "denied_difference_kinds", "policy", "artifact_path");
        JsonFields.Require(parameters, "project_path", "pcb_path", "plan_path", "report_path", "expected_project_sha256", "expected_pcb_sha256");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var reportPath = config.RequireAllowedPath(Required(parameters, "report_path"));
        OutputFolderCore.RefuseDesignFile(reportPath, "report_path");   // never a design file (native backstop)
        RequireHash(projectPath, Required(parameters, "expected_project_sha256"));
        RequireHash(pcbPath, Required(parameters, "expected_pcb_sha256"));
        var selection = Selection.FromParameters(parameters);
        RefuseBoardLevelAnnotation(projectPath, selection);
        JobPhases.Begin();
        using var sheets = LoadSheets(client, projectPath);
        var comparison = Compare(client, projectPath, pcbPath, reportPath, true);
        var plan = BuildPlan(projectPath, pcbPath, comparison, selection);
        Write(planPath, plan);
        return new
        {
            status = "planned",
            plan_path = planPath,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            operation_count = plan["operations"]!.AsArray().Count,
            selected_operation_count = plan["summary"]!["selected_operation_count"]!.GetValue<int>(),
            blocker_count = plan["blockers"]!.AsArray().Count,
            required_tier = "elevated",
            report_path = reportPath,
            native_timings_ms = JobPhases.Take(),
            authority = Authority
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        using var profEco = Prof.Span("eco.apply");
        JsonFields.Only(parameters, "pcb.eco_from_schematic params", "project_path", "pcb_path", "show_designators", "plan_path", "expected_plan_hash", "approval_path", "attribution_ledger_path", "journal_path", "receipt_path", "report_path", "second_report_path", "fault_after", "artifact_path", "plan_now", "expected_project_sha256", "expected_pcb_sha256", "selected_difference_ids", "denied_difference_kinds", "policy");
        var showDesignators = PcbDesignatorVisibility.ShowParameter(parameters);   // H187: new components hidden unless true
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var reportPath = config.RequireAllowedPath(Required(parameters, "report_path"));
        OutputFolderCore.RefuseDesignFile(reportPath, "report_path");   // never a design file (native backstop)
        var secondReportPath = config.RequireAllowedPath(Required(parameters, "second_report_path"));
        JobPhases.Begin();
        // plan_now (daily etch eco --apply): plan from this job's own fresh comparison and apply that
        // plan, instead of a separate pcb.eco.plan job whose comparison this job would repeat anyway.
        // Only in the daily work root without an approval; the plan is still written to plan_path.
        var planNow = JsonFields.Bool(parameters, "plan_now", false);
        // Self-test canary rule: an `etch upgrade check` job on scratch files etch staged into its own canary work dir
        // counts like the daily work root (the host's grant names both files; SelfTestCanaryCore).
        var selfTestCanary = SelfTestCanaryCore.CurrentCovers(pcbPath) && SelfTestCanaryCore.CurrentCovers(projectPath);
        if (planNow && ((!ServerConfig.IsDailyWorkPath(pcbPath) && !selfTestCanary) || parameters.TryGetProperty("approval_path", out _)))
            throw new ApiException(409, "ECO_PLAN_NOW_DAILY_ONLY", "plan_now applies only to a daily work-root PcbDoc without an approval; plan with pcb.eco.plan and apply the saved plan.");
        ApprovalAttributionActions.Preflight(parameters);
        if (planNow)
            RefuseBoardLevelAnnotation(projectPath, Selection.FromParameters(parameters));
        // Every sheet stays loaded from the fresh comparison through the post-ECO compile and the second plan.
        using var sheets = LoadSheets(client, projectPath);
        JsonObject saved;
        string expected;
        NativeComparison freshComparison;
        if (planNow)
        {
            RequireHash(projectPath, Required(parameters, "expected_project_sha256"));
            RequireHash(pcbPath, Required(parameters, "expected_pcb_sha256"));
            OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "report_path", "second_report_path", "attribution_ledger_path", "artifact_path");
            freshComparison = Compare(client, projectPath, pcbPath, reportPath, true);
            JobPhases.Mark("eco.compare_fresh");
            saved = BuildPlan(projectPath, pcbPath, freshComparison, Selection.FromParameters(parameters));
            Write(planPath, saved);
            expected = saved["content_hash"]!.GetValue<string>();
            JobPhases.Mark("eco.plan_now");
        }
        else
        {
            expected = Required(parameters, "expected_plan_hash");
            saved = ApprovalInputGuard.Plan(() => SavedPlanInputs.PcbEco(planPath, expected));
            if (saved["project_resource"]?["sha256"]?.GetValue<string>() != "sha256:" + PcbEcoActions.Hash(projectPath) || saved["pcb_resource"]?["sha256"]?.GetValue<string>() != "sha256:" + PcbEcoActions.Hash(pcbPath))
                throw new ApiException(409, "NATIVE_STATE_STALE", "Project or PCB bytes changed after ECO planning.");
            var selection = Selection.FromPlan(saved);
            RefuseBoardLevelAnnotation(projectPath, selection);
            JobPhases.Mark("eco.read_plan_hash");
            OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "report_path", "second_report_path", "attribution_ledger_path", "artifact_path");
            freshComparison = Compare(client, projectPath, pcbPath, reportPath, true);
            JobPhases.Mark("eco.compare_fresh");
            var fresh = BuildPlan(projectPath, pcbPath, freshComparison, selection);
            JobPhases.Mark("eco.replan");
            if (!FileSha256.Matches(expected, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
                throw new ApiException(409, "ECO_PLAN_STALE", "Saved ECO plan no longer reproduces from Altium's native comparator.", new
                {
                    expected,
                    fresh = fresh["content_hash"]?.GetValue<string>()
                });
        }
        if ((saved["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(409, "ECO_PLAN_BLOCKED", "Blocked ECO plan cannot be applied.", saved["blockers"]?.DeepClone());
        var selected = saved["operations"]!.AsArray().OfType<JsonObject>().Where(value => value["decision"]?.GetValue<string>() is "update-target" or "update-source").ToArray();
        var toSource = selected.Any(value => value["decision"]!.GetValue<string>() == "update-source");
        if (toSource && selected.Any(value => value["decision"]!.GetValue<string>() != "update-source"))
            throw new ApiException(409, "ECO_PLAN_MIXED_DIRECTION", "An ECO plan updates either the PCB or the schematics, not both.");
        var nativeDecision = toSource ? AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument1") : AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument2");
        // Single-use holds for a zero-change plan too: a supplied approval is checked and consumed.
        if (selected.Length == 0)
            return NoOp(receiptPath, journalPath, saved, projectPath, pcbPath,
                parameters.TryGetProperty("approval_path", out _) ? ApprovalAttributionActions.Require(parameters, saved) : null);
        // Daily mode: a PcbDoc in the daily work root with no approval supplied applies the plan the
        // operator just reviewed (etch eco --apply). Everywhere else the attributed chain is required.
        var daily = !parameters.TryGetProperty("approval_path", out _) && (ServerConfig.IsDailyWorkPath(pcbPath) || selfTestCanary);
        var attribution = daily ? null : ApprovalAttributionActions.Require(parameters, saved);
        var resources = TransactionResources(freshComparison.Project, projectPath, pcbPath);
        // ECO-DIRTY1: a modified flag the job's own sheet load set (nothing edited) is not an unsaved change.
        var loadTransient = sheets.ClearLoadTransient();
        // ECO-DIRTY1C: a refusal carries the loader's path per sheet and the clear's evidence, so a live 409 shows why.
        RequireClean(client, resources, sheets, loadTransient);
        JobPhases.Mark("eco.clean_check");
        var backups = PrepareBackups(resources, journalPath);
        var before = ResourceHashes(resources, projectPath);
        JobPhases.Mark("eco.backup_hash");
        var phase = "prepared";
        var fault = JsonFields.String(parameters, "fault_after");
        var journal = new JsonObject { { "schema", "org.etch.pcb-eco-transaction-journal" }, { "version", "1.0.0" }, { "status", "prepared" }, { "plan_hash", expected }, { "resources", BackupJson(backups, projectPath) }, { "started_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        Write(journalPath, journal);
        try
        {
            Fault(fault, "prepared");
            phase = "native-selection";
            ApplyDecisions(freshComparison, saved, selected.Length, nativeDecision);
            JobPhases.Mark("eco.select");
            Fault(fault, "selected");
            phase = "native-perform";
            AutomationModule.ReportActivity(phase, "Altium is creating and executing the reviewed native ECO without a dialog", 0, selected.Length);
            // H187: snapshot the board's components so the ones this ECO adds get hidden designators.
            string[] componentKeys = toSource ? [] : PcbDesignatorVisibility.Keys(PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, pcbPath)
                ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", pcbPath));
            var profExecute = Prof.SpanN("eco.execute", selected.Length);
            // Back-annotation (Update Schematics) runs the selected differences through the public
            // IDifferenceManager.Action_PerformECOs (every other difference is eUpdateNone); the forward
            // direction keeps the configured route.
            var execution = toSource ? PerformSelectedPublic(freshComparison.Differences, selected.Length) : PcbEcoActions.ExecuteSelected(freshComparison.Project, freshComparison.Differences, selected.Length, nativeDecision);
            profExecute.Dispose();
            var performed = execution.NativeReturn;
            Application.DoEvents();
            JobPhases.Mark("eco.perform");
            Fault(fault, "performed");
            phase = "save";
            var schematicPaths = freshComparison.Schematics.Select(value => value.Path).ToArray();
            var profSave = Prof.Span("eco.save");
            if (toSource)
            {
                var savedSheets = 0;
                foreach (var path in schematicPaths)
                {
                    var sheet = IClientHelper.GetDocumentByPath(client, path);
                    if (sheet is null || !sheet.GetModified())
                        continue;
                    PcbPreSave.Clear(sheet);
                    if (!Etch.ProviderData.RestartRollbackCore.Sealed(sheet.DoSafeFileSave("")))
                        throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
                    savedSheets++;
                }
                if (savedSheets == 0)
                    throw new ApiException(422, "SCHDOC_NOT_MODIFIED_AFTER_BACK_ANNOTATION", "Altium executed the back-annotation but no schematic document changed.");
                Fault(fault, "saved");
                profSave.Dispose();
            }
            else
            {
                var target = IClientHelper.GetDocumentByPath(client, pcbPath) ?? throw new ApiException(422, "PCBDOC_NOT_OPEN_AFTER_ECO", pcbPath);
                _ = PcbDesignatorVisibility.HideAdded(PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, pcbPath)
                    ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", pcbPath), componentKeys, showDesignators);
                target.SetModified(true);
                PcbPreSave.Clear(target);
                if (!Etch.ProviderData.RestartRollbackCore.Sealed(target.DoSafeFileSave("")))
                    throw new ApiException(422, "PCBDOC_SAVE_REJECTED", pcbPath);
                Fault(fault, "saved");
                profSave.Dispose();
                phase = "reopen";
                PcbEcoActions.Close(client, pcbPath);
                if (IClientHelper.OpenDocument(client, "PCB", pcbPath) is null)
                    throw new ApiException(422, "PCBDOC_REOPEN_FAILED", pcbPath);
            }
            JobPhases.Mark("eco.save_reopen");
            phase = "compile";
            var postProject = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            AutomationModule.LeaseDocumentPaths(PcbEcoActions.SchematicDocumentSources(postProject).Select(value => value.Path).ToArray());
            postProject.DM_ClearViolations();
            bool postCompiled;
            using (Prof.Span("eco.post_compile"))
                postCompiled = postProject.DM_Compile();
            if (!postCompiled)
                throw new ApiException(422, "POST_ECO_COMPILE_FAILED", "Project did not compile after native ECO apply.", new
                {
                    violation_count = postProject.DM_ViolationCount()
                });
            Fault(fault, "compiled");
            JobPhases.Mark("eco.compile");
            var after = ResourceHashes(resources, projectPath);
            // Forward ECO may change only the PCB; back-annotation only the schematic sources.
            var writable = toSource ? schematicPaths.Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>([Path.GetFullPath(pcbPath)], StringComparer.OrdinalIgnoreCase);
            var unrelated = before.Where(pair => !writable.Contains(Path.GetFullPath(pair.Key)) && after.GetValueOrDefault(pair.Key) != pair.Value).Select(pair => ResourceId(projectPath, pair.Key)).Order(StringComparer.Ordinal).ToArray();
            if (unrelated.Length != 0)
                throw new ApiException(422, "ECO_UNRELATED_DOCUMENT_CHURN", toSource ? "Native back-annotation changed resources outside the schematic sources." : "Native ECO changed resources outside the target PCB.", unrelated);
            JobPhases.Mark("eco.churn_check");
            phase = "second-plan";
            var second = BuildPlan(projectPath, pcbPath, Compare(client, projectPath, pcbPath, secondReportPath, true), Selection.All());
            // Converged: no applied difference remains and no new difference appeared. Differences
            // left unselected on purpose (--only, deny kinds) may remain.
            JobPhases.Mark("eco.second_compare");
            var appliedIds = selected.Select(value => value["difference_id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unselectedIds = saved["operations"]!.AsArray().OfType<JsonObject>().Select(value => value["difference_id"]!.GetValue<string>()).Where(id => !appliedIds.Contains(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var secondOperations = second["operations"]!.AsArray().OfType<JsonObject>().ToArray();
            var remaining = secondOperations.Select(value => value["difference_id"]!.GetValue<string>()).ToArray();
            // Back-annotated designators rename the schematic's designator-derived objects (auto net names,
            // component class members), so the PCB now differs there. Those are forward-only follow-ups for
            // a later update-target ECO, never a reason to roll the schematic back.
            var (followUps, rekeyed) = toSource ? BackAnnotationFollowUps(saved["operations"]!.AsArray().OfType<JsonObject>(), secondOperations, appliedIds) : ([], 0);
            var followUpIds = followUps.Select(value => value["difference_id"]!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (remaining.Any(id => !unselectedIds.Contains(id) && !followUpIds.Contains(id)))
                throw new ApiException(422, "ECO_CONVERGENCE_FAILED", "Native compile/reinspection still shows an applied difference or a new one.", new
                {
                    plan_hash = second["content_hash"]?.GetValue<string>(),
                    remaining_applied = remaining.Where(appliedIds.Contains).ToArray(),
                    new_differences = secondOperations.Where(value => value["difference_id"]!.GetValue<string>() is var id && !appliedIds.Contains(id) && !unselectedIds.Contains(id) && !followUpIds.Contains(id)).Select(value => new { difference_id = value["difference_id"]!.GetValue<string>(), kind = value["kind"]?.GetValue<string>(), valid_update_source = value["valid_update_source"]?.GetValue<bool>(), valid_update_target = value["valid_update_target"]?.GetValue<bool>() }).Take(50).ToArray(),
                    follow_up_target_differences = followUps.Length,
                    summary = second["summary"]?.DeepClone()
                });
            var followUpSummary = new JsonObject { { "count", followUps.Length }, { "kinds", new JsonObject(followUps.GroupBy(value => value["kind"]!.GetValue<string>(), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => KeyValuePair.Create(group.Key, (JsonNode?)group.Count()))) }, { "rekeyed_unselected", rekeyed }, { "next", followUps.Length == rekeyed ? null : "pcb.eco.plan with policy.default_action update-target (forward ECO to the PCB)" } };
            var receipt = new JsonObject { { "schema", "org.etch.pcb-eco-apply-receipt" }, { "version", "1.0.0" }, { "status", "converged" }, { "plan_hash", expected }, { "project_options_hash", saved["project_options_hash"]?.DeepClone() }, { "project_resource", saved["project_resource"]?.DeepClone() }, { "pcb_sha256_before", before[pcbPath] }, { "pcb_sha256_after", after[pcbPath] }, { "selected_operation_count", selected.Length }, { "native_perform_returned", performed }, { "ui_automation_used", false }, { "compiled", true }, { "violation_count", postProject.DM_ViolationCount() }, { "unrelated_resource_churn", new JsonArray() }, { "second_plan_hash", second["content_hash"]?.DeepClone() }, { "second_plan_empty", remaining.Length == 0 }, { "follow_up_target_differences", followUpSummary.DeepClone() }, { "direction", toSource ? "schematic" : "pcb" }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, { "authority", Authority + "; compile and empty second native comparison" } };
            if (attribution is not null)
                ApprovalAttributionActions.Attach(receipt, attribution);
            else
                receipt["approval"] = "daily-work-root";
            Write(receiptPath, receipt);
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["receipt_hash"] = receipt["content_hash"]?.DeepClone();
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
                pcb_sha256_before = before[pcbPath],
                pcb_sha256_after = after[pcbPath],
                selected_operation_count = selected.Length,
                second_plan_hash = second["content_hash"]!.GetValue<string>(),
                second_plan_empty = remaining.Length == 0,
                remaining_unselected = remaining.Length - followUps.Length,
                follow_up_target_differences = followUpSummary,
                plan_path = planPath,
                native_timings_ms = JobPhases.Take(),
                direction = toSource ? "schematic" : "pcb",
                sheet_load_transient = loadTransient,
                sheet_load_routes = sheets.Routes,
                authority = Authority
            };
        }
        catch (Exception error)
        {
            try
            {
                Rollback(client, backups);
                journal["status"] = "rolled-back";
                journal["failed_phase"] = phase;
                journal["error_code"] = (error as ApiException)?.Code ?? error.GetType().Name;
                journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Write(journalPath, journal);
            }
            catch (Exception rollback) { journal["status"] = "rollback-failed"; journal["failed_phase"] = phase; journal["apply_error"] = error.Message; journal["rollback_error"] = rollback.Message; Write(journalPath, journal); throw new ApiException(500, "ECO_PAIR_ROLLBACK_FAILED", "Native ECO apply and document-pair rollback both failed.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, journal_path = journalPath }); }
            throw new ApiException(422, "PCB_ECO_APPLY_ROLLED_BACK", "Native ECO apply failed; the complete project/PCB transaction set was restored.", new
            {
                phase,
                error = error.Message,
                apply_code = (error as ApiException)?.Code,
                apply_details = (error as ApiException)?.Details,
                journal_path = journalPath
            });
        }
    }

    /// <summary>Refuses (409, before any sheet is loaded or ECO built) a designator back-annotation on a project that
    /// uses board-level annotation: Altium keeps the physical designators in the project's .Annotation document, so
    /// update-source of eDifference_ComponentDesignator changes no sheet (seen live: SCHDOC_NOT_MODIFIED_AFTER_BACK_ANNOTATION,
    /// rolled back). Other directions and kinds are unaffected.</summary>
    private static void RefuseBoardLevelAnnotation(string projectPath, Selection selection)
    {
        const string designator = "eDifference_ComponentDesignator";
        if (selection.DefaultAction != "update-source" || selection.DenyKinds.Contains(designator, StringComparer.OrdinalIgnoreCase))
            return;
        if (selection.AllowKinds.Length != 0 && !selection.AllowKinds.Contains(designator, StringComparer.OrdinalIgnoreCase))
            return;
        var folder = Path.GetDirectoryName(Path.GetFullPath(projectPath));
        if (folder is null || !Directory.Exists(folder))
            return;
        var files = Directory.GetFiles(folder, "*.Annotation", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (files.Length != 0)
            throw new ApiException(409, "ECO_BOARD_LEVEL_ANNOTATION", "The project uses board-level annotation (.Annotation); designator back-annotation to the schematic is not supported.", new
            {
                project_path = projectPath,
                annotation_files = files,
                hint = "deny_kinds [\"" + designator + "\"] to back-annotate other kinds"
            });
    }

    /// <summary>Loads every schematic sheet of the project for this job's compiles (see PcbEcoActions.SchematicSourcesLoaded).</summary>
    /// <summary>ECO-DIRTY1C (main 04:50): whether the project was open, and which documents were, is recorded before the
    /// project is resolved; only a project this job opens itself lets the loader record (and later clear) its sheets.</summary>
    private static PcbEcoActions.SchematicSourcesLoaded LoadSheets(IClient client, string projectPath)
    {
        var openAtJobStart = PcbEcoActions.SchematicSourcesLoaded.OpenAtJobStart(client, projectPath);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
        return new(client, project, openAtJobStart);
    }

    /// <summary>New differences a back-annotation may leave behind (returned with how many of them are re-keyed):
    /// designator-derived kinds (auto net names, component class members) that Altium can update in the PCB
    /// (valid_update_target), for a later forward ECO; and differences the plan left unselected whose id changed
    /// with the designator (same kind, at most as many as vanished). Anything else is a convergence failure.</summary>
    internal static (JsonObject[] FollowUps, int Rekeyed) BackAnnotationFollowUps(IEnumerable<JsonObject> plannedOperations, IReadOnlyList<JsonObject> secondOperations, ISet<string> appliedIds)
    {
        static string Id(JsonObject value) => value["difference_id"]!.GetValue<string>();
        static string Kind(JsonObject value) => value["kind"]?.GetValue<string>() ?? "";
        var planned = plannedOperations.ToArray();
        var plannedIds = planned.Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var secondIds = secondOperations.Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var vanished = planned.Where(value => !appliedIds.Contains(Id(value)) && !secondIds.Contains(Id(value))).GroupBy(Kind, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var followUps = new List<JsonObject>();
        var rekeyed = 0;
        foreach (var value in secondOperations.Where(value => !plannedIds.Contains(Id(value))).OrderBy(Id, StringComparer.Ordinal))
        {
            if (BackAnnotationFollowUpKinds.Contains(Kind(value)) && value["valid_update_target"]?.GetValue<bool>() == true)
                followUps.Add(value);
            else if (vanished.TryGetValue(Kind(value), out var left) && left > 0)
            {
                vanished[Kind(value)] = left - 1;
                rekeyed++;
                followUps.Add(value);
            }
        }
        return (followUps.ToArray(), rekeyed);
    }

    internal static readonly HashSet<string> BackAnnotationFollowUpKinds = new(StringComparer.Ordinal) { "eDifference_NetName", "eDifference_ExtraComponentClassMember", "eDifference_MissingComponentClassMember" };

    private static NativeComparison Compare(IClient client, string projectPath, string pcbPath, string reportPath, bool compile)
    {
        using var profCompare = compile ? Prof.Span("eco.compare", "compile") : Prof.Span("eco.compare", "compiled");
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        var schematics = PcbEcoActions.SchematicDocumentSources(project);
        AutomationModule.LeaseDocumentPaths(schematics.Select(value => value.Path).ToArray());
        WarmProject.Retain(project);
        JobPhases.Mark("compare.resolve_project");
        if (compile)
        {
            project.DM_ClearViolations();
            if (!project.DM_Compile())
                throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project did not compile before native ECO comparison.", new
                {
                    violation_count = project.DM_ViolationCount()
                });
        }
        JobPhases.Mark("compare.compile");
        var target = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).FirstOrDefault(value => value is not null && Path.GetFullPath(value.DM_FullPath()).Equals(Path.GetFullPath(pcbPath), StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(409, "PCBDOC_NOT_IN_PROJECT", pcbPath);
        var source = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document.");
        var targetEco = ((RT_Workspace.IDocument)target).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)target;
        var sourceEco = ((RT_Workspace.IDocument)source).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)source;
        IDifferenceService service = DifferenceServiceFactory.DifferenceService;
        IChangeService changes = ChangeServiceFactory.ChangeService;
        service.SetChangeService(changes);
        if (service.GetChangeService() is null)
            throw new ApiException(503, "NATIVE_CHANGE_SERVICE_UNAVAILABLE", "Altium did not retain its native ChangeService.");
        var differences = service.CreateDocumentDifferenceManager();
        Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
        if (File.Exists(reportPath))
            File.Delete(reportPath);
        JobPhases.Mark("compare.setup");
        var returned = new ProjectHelper().DoCompare(targetEco, null, null, (RT_Workspace.IProject)project, AltiumEnum.Value<TCompareMode>("eCompareOnly"), reportPath, string.Empty, differences);
        differences.SetProject1((RT_Workspace.IProject)project);
        differences.SetProject2((RT_Workspace.IProject)project);
        differences.SetConnective1((RT_Workspace.IDMObject)sourceEco);
        differences.SetConnective2((RT_Workspace.IDMObject)targetEco);
        JobPhases.Mark("compare.do_compare");
        var support = ((IDifferenceManager2)differences).CheckSupportForActions();
        JobPhases.Mark("compare.check_support");
        var described = PcbEcoActions.Describe(differences, service);
        JobPhases.Mark("compare.describe");
        return new(project, differences, service, described, schematics, returned, support, reportPath);
    }

    private static JsonObject BuildPlan(string projectPath, string pcbPath, NativeComparison comparison, Selection selection)
    {
        using var profBuild = Prof.Span("eco.build_plan");
        var available = new HashSet<string>(comparison.Described.Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default).GetProperty("difference_id").GetString()!), StringComparer.OrdinalIgnoreCase);
        var missing = selection.SelectedIds.Where(value => !available.Contains(value)).Order(StringComparer.Ordinal).ToArray();
        var blockers = new JsonArray(missing.Select(value => (JsonNode?)new JsonObject { { "id", "selected-difference-missing/" + value }, { "code", "ECO_DIFFERENCE_ID_STALE" }, { "difference_id", value } }).ToArray());
        var operations = new JsonArray();
        var selectedCount = 0;
        var actionable = 0;
        foreach (var raw in comparison.Described.Select(value => JsonSerializer.SerializeToNode(value, JsonOptions.Default)!.AsObject()).OrderBy(value => value["difference_id"]!.GetValue<string>(), StringComparer.Ordinal))
        {
            var id = raw["difference_id"]!.GetValue<string>();
            var kind = raw["kind"]!.GetValue<string>();
            // update-target writes the PCB (ECO); update-source writes the schematics (back-annotation).
            var toSource = selection.DefaultAction == "update-source";
            var valid = raw[toSource ? "valid_update_source" : "valid_update_target"]!.GetValue<bool>();
            if (valid)
                actionable++;
            var explicitlySelected = selection.SelectedIds.Length == 0 || selection.SelectedIds.Contains(id, StringComparer.OrdinalIgnoreCase);
            var allowed = selection.AllowKinds.Length == 0 || selection.AllowKinds.Contains(kind, StringComparer.OrdinalIgnoreCase);
            var denied = selection.DenyKinds.Contains(kind, StringComparer.OrdinalIgnoreCase);
            var requested = explicitlySelected && allowed && !denied && selection.DefaultAction != "none";
            var decision = valid && requested ? selection.DefaultAction : "none";
            if (decision != "none")
                selectedCount++;
            // Back-annotation skips PCB-only differences (rules, rooms, ...) unless picked by id.
            else if (requested && !valid && (!toSource || selection.SelectedIds.Length > 0))
                blockers.Add(new JsonObject { { "id", "native-mapping-unsupported/" + id }, { "code", "ECO_NATIVE_MAPPING_UNSUPPORTED" }, { "difference_id", id }, { "kind", kind }, { "reason", toSource ? "Altium did not advertise a valid schematic-side action for this typed difference." : "Altium did not advertise a valid target-document action for this typed difference." } });
            operations.Add(new JsonObject { { "address", "sync/difference/" + id }, { "difference_id", id }, { "kind", kind }, { "object_kind", raw["object_kind"]?.DeepClone() }, { "descriptor", raw["tree_descriptor"]?.DeepClone() }, { "semantic_fields", raw["semantic_fields"]?.DeepClone() }, { "valid_update_source", raw["valid_update_source"]?.DeepClone() }, { "valid_update_target", raw["valid_update_target"]?.DeepClone() }, { "decision", decision }, { "impact", raw["impact"]?.DeepClone() }, { "netlist_affecting", true }, { "risk", "elevated" }, { "required_tier", "elevated" }, { "required_approvals", new JsonArray(new JsonObject { { "principal_kind", "operator" }, { "minimum_tier", "elevated" }, { "reason", toSource ? "PCB-to-schematic back-annotation" : "schematic-to-PCB netlist mutation" } }) } });
        }
        if (selectedCount > selection.MaxActions)
            blockers.Add(new JsonObject { { "id", "action-limit" }, { "code", "ECO_ACTION_LIMIT_EXCEEDED" }, { "selected", selectedCount }, { "maximum", selection.MaxActions } });
        if (selection.RequireAllActionable && selectedCount != actionable)
            blockers.Add(new JsonObject { { "id", "partial-selection" }, { "code", "ECO_POLICY_REJECTED_PARTIAL_SELECTION" }, { "selected", selectedCount }, { "actionable", actionable } });
        var sourceRoot = Path.GetDirectoryName(projectPath)!;
        var sourceDocuments = new JsonArray(comparison.Schematics.Select(value => (JsonNode?)new JsonObject { { "resource_id", Relative(sourceRoot, value.Path) }, { "sha256", "sha256:" + value.Hash } }).OrderBy(value => value!["resource_id"]!.GetValue<string>(), StringComparer.Ordinal).ToArray());
        var plan = new JsonObject { { "schema", Schema }, { "version", Version }, { "project_resource", new JsonObject { { "resource_id", Path.GetFileName(projectPath) }, { "sha256", "sha256:" + PcbEcoActions.Hash(projectPath) } } }, { "pcb_resource", new JsonObject { { "resource_id", Relative(sourceRoot, pcbPath) }, { "sha256", "sha256:" + PcbEcoActions.Hash(pcbPath) } } }, { "schematic_resources", sourceDocuments }, { "project_options_hash", ProjectOptionsActions.CurrentSemanticHash(projectPath) }, { "selection", selection.ToJson() }, { "policy_hash", PolicyHash() }, { "provider_fingerprint", ProviderFingerprint() }, { "required_tier", "elevated" }, { "operations", operations }, { "blockers", blockers }, { "summary", new JsonObject { { "difference_count", operations.Count }, { "actionable_count", actionable }, { "selected_operation_count", selectedCount }, { "blocker_count", blockers.Count }, { "required_tier", "elevated" } } }, { "native_authority", Authority }, { "transaction_contract", new JsonArray("complete proposed operation set before mutation", "single project-pair journal", "native typed Difference.CreateECO translation plus silent ChangeManager execution", "compile and re-inspect", "empty second plan", "all-resource rollback on any failure") } };
        plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);
        return plan;
    }

    private static PcbEcoActions.NativeEcoExecutionResult PerformSelectedPublic(IDifferenceManager differences, int expected)
    {
        var actions = differences.GetActionCount();
        if (actions != expected)
            throw new ApiException(409, "ECO_NATIVE_ACTION_SET_MISMATCH", "Altium's selected Difference set changed before native ECO execution.", new { expected, actions, route = "Action_PerformECOs" });
        if (!differences.Action_PerformECOs(true))
            throw new ApiException(422, "NATIVE_ECO_EXECUTION_REJECTED", "Altium rejected the selected back-annotation ECOs.", new { expected_action_count = expected, route = "Action_PerformECOs" });
        return new(expected, expected, true);
    }

    private static void ApplyDecisions(NativeComparison comparison, JsonObject plan, int expected, TSynchronizeDecision direction)
    {
        var decisions = plan["operations"]!.AsArray().OfType<JsonObject>().ToDictionary(value => value["difference_id"]!.GetValue<string>(), value => value["decision"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        comparison.Differences.SetActionTo(direction);
        var described = comparison.Described.Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)).ToArray();
        for (var index = 0; index < described.Length; index++)
        {
            var id = described[index].GetProperty("difference_id").GetString()!;
            if (!decisions.TryGetValue(id, out var decision))
                throw new ApiException(409, "ECO_DIFFERENCE_ID_STALE", id);
            if (decision == "none")
                comparison.Differences.GetDifference(index).SetSynchronizeDecision(AltiumEnum.Value<TSynchronizeDecision>("eUpdateNone"));
        }
        if (comparison.Differences.GetActionCount() != expected)
            throw new ApiException(409, "ECO_NATIVE_ACTION_SET_MISMATCH", "Altium's executable ECO set differs from the approved plan.", new
            {
                expected,
                actual = comparison.Differences.GetActionCount()
            });
    }

    private static string[] TransactionResources(EDP.IProject project, string projectPath, string pcbPath)
    {
        var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { projectPath, pcbPath };
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, index);
            if (document is null)
                continue;
            var path = document.DM_FullPath();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                values.Add(ServerConfig.Load().RequireAllowedPath(path));
        }
        var root = Path.GetDirectoryName(projectPath)!;
        var stem = Path.GetFileNameWithoutExtension(projectPath);
        foreach (var suffix in new[] { ".PrjPcbStructure", ".PrjPcbVariants", ".PrjPcbSettings" })
        {
            var path = Path.Combine(root, stem + suffix);
            if (File.Exists(path))
                values.Add(path);
        }
        return values.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static void RequireClean(IClient client, IEnumerable<string> resources, PcbEcoActions.SchematicSourcesLoaded sheets, object[] loadTransient)
    {
        var dirty = resources.Where(path => IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true).ToArray();
        foreach (var writable in resources.Where(item => item.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))) DesignPcbStateActions.RequireWritablePcbDoc(client, writable);
        if (dirty.Length != 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "ECO transaction resources contain unsaved changes.", new
            {
                paths = dirty,
                project_open_at_job_start = sheets.ProjectOpenAtJobStart,
                sheet_load_routes = sheets.Routes,
                sheet_load_transient = loadTransient
            });
    }
    private static BackupEntry[] PrepareBackups(IEnumerable<string> resources, string journalPath)
    {
        using var profBackup = Prof.Span("eco.backup");
        var root = journalPath + ".files";
        Directory.CreateDirectory(root);
        return resources.Select((path, index) => { var backup = Path.Combine(root, index.ToString("D4") + "-" + Path.GetFileName(path) + ".bak"); { File.Copy(path, backup, true); Etch.ProviderData.RestartRollbackCore.Track(path, backup); } return new BackupEntry(path, backup, PcbEcoActions.Hash(path)); }).ToArray();
    }
    private static JsonArray BackupJson(IEnumerable<BackupEntry> values, string projectPath) => new(values.Select(value => (JsonNode?)new JsonObject { { "resource_id", ResourceId(projectPath, value.Path) }, { "path", value.Path }, { "backup_path", value.Backup }, { "sha256", "sha256:" + value.Hash } }).ToArray());
    private static Dictionary<string, string> ResourceHashes(IEnumerable<string> resources, string projectPath) => resources.ToDictionary(path => path, path => "sha256:" + PcbEcoActions.Hash(path), StringComparer.OrdinalIgnoreCase);
    private static void Rollback(IClient client, IEnumerable<BackupEntry> backups)
    {
        foreach (var entry in backups)
        {
            var document = IClientHelper.GetDocumentByPath(client, entry.Path);
            if (document is not null)
            {
                document.SetModified(false);
                IClientHelper.CloseDocument(client, document);
            }
        }
        // File.Copy keeps the backup's older last-write time, so a restored sheet looked older than the copy Altium
        // saved during the ECO and Altium kept serving its loaded content for one more job (seen live: the next plan
        // saw the rolled-back designators, ECO_PLAN_STALE). The restore time marks the restored bytes as newest.
        var restoredAt = DateTime.UtcNow;
        foreach (var entry in backups)
        {
            File.Copy(entry.Backup, entry.Path, true);
            File.SetLastWriteTimeUtc(entry.Path, restoredAt);
            if (PcbEcoActions.Hash(entry.Path) != entry.Hash)
                throw new IOException("restored hash mismatch: " + entry.Path);
        }
        // Altium's data model can keep the rolled-back sheet content loaded; the next load reloads these sheets.
        PcbEcoActions.SchematicSourcesLoaded.MarkStale(backups.Select(value => value.Path));
        var pcb = backups.FirstOrDefault(value => Path.GetExtension(value.Path).Equals(".PcbDoc", StringComparison.OrdinalIgnoreCase));
        if (pcb is not null)
            _ = IClientHelper.OpenDocument(client, "PCB", pcb.Path);
    }
    private static object NoOp(string receiptPath, string journalPath, JsonObject plan, string projectPath, string pcbPath, ApprovalAttributionActions.Attribution? attribution)
    {
        var receipt = new JsonObject { { "schema", "org.etch.pcb-eco-apply-receipt" }, { "version", "1.0.0" }, { "status", "no-op" }, { "plan_hash", plan["content_hash"]?.DeepClone() }, { "project_options_hash", plan["project_options_hash"]?.DeepClone() }, { "project_resource", plan["project_resource"]?.DeepClone() }, { "pcb_resource", plan["pcb_resource"]?.DeepClone() }, { "selected_operation_count", 0 }, { "second_plan_empty", true }, { "approval_consumed", attribution is not null }, { "authority", "native comparison contained no approved target operations" } };
        Write(receiptPath, receipt);
        if (attribution is not null)
            ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
        var journal = new JsonObject { { "schema", "org.etch.pcb-eco-transaction-journal" }, { "version", "1.0.0" }, { "status", "no-op" }, { "plan_hash", plan["content_hash"]?.DeepClone() }, { "receipt_hash", receipt["content_hash"]?.DeepClone() } };
        Write(journalPath, journal);
        return new
        {
            status = "no-op",
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            receipt_path = receiptPath,
            receipt_hash = receipt["content_hash"]!.GetValue<string>(),
            journal_path = journalPath,
            project_path = projectPath,
            pcb_path = pcbPath,
            second_plan_empty = true,
            approval_consumed = attribution is not null
        };
    }
    private static string ProviderFingerprint()
    {
        var assemblies = new[] { typeof(IDifferenceManager).Assembly, typeof(DifferenceServiceFactory).Assembly, typeof(ChangeServiceFactory).Assembly }.DistinctBy(value => value.FullName).OrderBy(value => value.GetName().Name, StringComparer.Ordinal).Select(value => (JsonNode?)new JsonObject { { "name", value.GetName().Name }, { "sha256", "sha256:" + PcbEcoActions.Hash(value.Location) } }).ToArray();
        return ProviderDocuments.QualifiedHash(new JsonObject { { "provider", "org.etch.pcb-eco" }, { "version", Version }, { "assemblies", new JsonArray(assemblies) }, { "native_methods", new JsonArray("ProjectHelper.DoCompare(eCompareOnly)", "IDifferenceManager2.CheckSupportForActions()", "IDifferenceManager.Action_PerformECOs(true)") }, { "native_call_chain", "Difference.CreateECO -> ChangeManager.ExecuteChanges" }, { "ui_automation", false } });
    }
    private static string PolicyHash() => ProviderDocuments.QualifiedHash(new JsonObject { { "schema", "org.etch.pcb-eco-policy" }, { "version", "1.0.0" }, { "authority", "Altium owns compare, typed difference-to-change translation and execution" }, { "direction", "schematic-to-pcb" }, { "minimum_approval_tier", "elevated" }, { "stable_identity", "M-S2 difference_id" }, { "partial_apply", "forbidden" }, { "unsupported_native_mapping", "fail closed before mutation" }, { "rollback_scope", "project-pair and settings" }, { "convergence", "compile plus empty second native comparison" }, { "ui_automation", false } });
    private static void Write(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private static void RequireHash(string path, string expected)
    {
        var actual = PcbEcoActions.Hash(path);
        if (expected.StartsWith("sha256:", StringComparison.Ordinal))
            expected = expected[7..];
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
    }
    private static void Fault(string? supplied, string phase)
    {
        if (supplied == phase)
            throw new ApiException(422, "ECO_FORCED_FAULT", "Forced rollback canary at " + phase);
    }
    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
    private static string ResourceId(string projectPath, string path) => Path.GetFullPath(path).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase) ? Path.GetFileName(projectPath) : Relative(Path.GetDirectoryName(projectPath)!, path);
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);

    private sealed record NativeComparison(EDP.IProject Project, IDifferenceManager Differences, IDifferenceService Service, object[] Described, (string Path, string Hash)[] Schematics, bool ComparisonReturned, bool SupportInitialized, string ReportPath);
    private sealed record BackupEntry(string Path, string Backup, string Hash);
    private sealed record Selection(string DefaultAction, string[] SelectedIds, string[] AllowKinds, string[] DenyKinds, int MaxActions, bool RequireAllActionable)
    {
        internal static Selection All() => new("update-target", [], [], [], 100000, false);
        internal static Selection FromParameters(JsonElement value)
        {
            string[] Read(string name) => value.TryGetProperty(name, out _) ? JsonFields.Strings(value, name) : [];
            var selected = Read("selected_difference_ids");
            var denied = Read("denied_difference_kinds");
            if (!value.TryGetProperty("policy", out var policy))
                return new("update-target", selected, [], denied, 10000, false);
            if (policy.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "policy");
            JsonFields.Only(policy, "eco policy", "default_action", "allow_kinds", "deny_kinds", "max_actions", "require_all_actionable");
            var action = JsonFields.String(policy, "default_action") ?? "update-target";
            if (action is not ("update-target" or "update-source" or "none"))
                throw new ApiException(400, "ECO_DEFAULT_ACTION_INVALID", action);
            var allow = policy.TryGetProperty("allow_kinds", out _) ? JsonFields.Strings(policy, "allow_kinds") : [];
            var policyDeny = policy.TryGetProperty("deny_kinds", out _) ? JsonFields.Strings(policy, "deny_kinds") : [];
            var allDeny = denied.Concat(policyDeny).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            if (allow.Intersect(allDeny, StringComparer.OrdinalIgnoreCase).Any())
                throw new ApiException(400, "ECO_POLICY_KIND_CONFLICT", "A kind cannot be both allowed and denied.");
            var max = JsonFields.Int(policy, "max_actions", 10000);
            if (max < 0 || max > 100000)
                throw new ApiException(400, "ECO_MAX_ACTIONS_INVALID", max.ToString());
            return new(action, selected.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray(), allow.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray(), allDeny, max, JsonFields.Bool(policy, "require_all_actionable", false));
        }
        internal static Selection FromPlan(JsonObject plan)
        {
            var value = plan["selection"]!.AsObject();
            return new(value["default_action"]!.GetValue<string>(), value["selected_difference_ids"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray(), value["allow_kinds"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray(), value["deny_kinds"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray(), value["max_actions"]!.GetValue<int>(), value["require_all_actionable"]!.GetValue<bool>());
        }
        internal JsonObject ToJson() => new() { { "default_action", DefaultAction }, { "selected_difference_ids", new JsonArray(SelectedIds.Select(value => (JsonNode?)value).ToArray()) }, { "allow_kinds", new JsonArray(AllowKinds.Select(value => (JsonNode?)value).ToArray()) }, { "deny_kinds", new JsonArray(DenyKinds.Select(value => (JsonNode?)value).ToArray()) }, { "max_actions", MaxActions }, { "require_all_actionable", RequireAllActionable } };
    }
}
