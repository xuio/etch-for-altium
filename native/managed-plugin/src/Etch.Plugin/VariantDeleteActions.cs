using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using Etch.ProviderData;
using DXP;
using EDP;
using Rt = RT_Workspace;

namespace Etch.Plugin;

/// <summary>
/// <c>design.variant.delete</c>: delete exactly one project variant through Altium's own Variant
/// Management dialog (design rule: UI route; verified against live ground truth). The typed
/// <c>DM_RemoveVariant</c> route is semantically equal but not byte-equal to the UI, so it is not used.
/// <para>
/// The target is an explicit native variant UID. Grid navigation (VK_RIGHT on the exact owned
/// <c>Grid_Components</c>) only locates a candidate column; it is never identity. Before Delete is
/// pressed, the native Edit Project Variant dialog must show the target's unique non-empty
/// description; otherwise Edit is cancelled and nothing is deleted. Every button is a declared
/// structural identity with one UI Automation Invoke route. Backup → UI delete → native standard
/// save → close → reopen → compile → variant census readback; any failure restores the closed
/// project bytes and verifies the restored census.
/// </para>
/// </summary>
internal static class VariantDeleteActions
{
    internal const string ActionName = "design.variant.delete";
    private const string ManagerAlias = "sha256:871ce0bd8d358e25fc626029c140ab08d96ea87ba66f144ba557302ef3371b37";
    private const string EditAlias = "sha256:ea7b0a5a6ddbb8a75cf8adb8aaa24c9329a129afd0dbbbc47da5929516a74412";
    private const string ConfirmAlias = "sha256:c2af8f43fe2091f30e5aef49380a9d6659300c865d372cc0904d76251297d0c5";
    private const string ManagerClass = "TVariantManagementForm";
    private const string ManagerTitle = "Variant Management";
    private const int MaximumRightKeys = 40;
    private static readonly string[] FaultPoints = ["ui-delete", "save", "reopen"];

    internal static object Delete(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.variant.delete params", "project_path", "variant_uid", "expected_project_sha256", "plan_path", "expected_plan_hash", "approval_request_path", "approval_ledger_path", "approval_path", "attribution_ledger_path", "navigation_right_keys", "fault_after", "artifact_path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "project_path"));
        var targetUid = Required(parameters, "variant_uid");
        var expected = Qualify(Required(parameters, "expected_project_sha256"), "expected_project_sha256");
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var expectedPlan = Qualify(Required(parameters, "expected_plan_hash"), "expected_plan_hash");
        var requestPath = config.RequireAllowedPath(Required(parameters, "approval_request_path"));
        var ledgerPath = config.RequireAllowedPath(Required(parameters, "approval_ledger_path"));
        int? hint = parameters.TryGetProperty("navigation_right_keys", out var hintValue) && hintValue.ValueKind != JsonValueKind.Null ? hintValue.GetInt32() : null;
        if (hint is < 1 or > MaximumRightKeys)
            throw new ApiException(400, "NAVIGATION_RIGHT_KEYS_INVALID", "1.." + MaximumRightKeys);
        var fault = JsonFields.String(parameters, "fault_after");
        if (fault is not null && !FaultPoints.Contains(fault))
            throw new ApiException(400, "FAULT_AFTER_INVALID", string.Join("|", FaultPoints));
        // N3: a sealed, single-use approval of exactly the saved plan (etch release approve) before any lease, backup,
        // document open or UI step; the ledger below only reproduces that plan.
        var sealedPlan = VariantApprovalInputs.Read(planPath);
        VariantApprovalInputs.Core(() => { VariantPlanCore.RequirePlan(sealedPlan); return sealedPlan; });
        if (!FileSha256.Matches(expectedPlan, sealedPlan["content_hash"]?.GetValue<string>()))
            throw new ApiException(409, "VARIANT_PLAN_STALE", "The saved plan is not the expected plan.", new { expected = expectedPlan, saved = sealedPlan["content_hash"]?.GetValue<string>() });
        var subject = VariantApprovalInputs.Core(() => VariantPlanCore.ApprovalSubject(sealedPlan));
        var attribution = ApprovalAttributionActions.RequireSealedRoute(parameters, subject, "design.variant.delete", "approval_ledger_path");
        if (!File.Exists(path) || !path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", path);
        var before = Qualified(File.ReadAllBytes(path));
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project bytes differ from expected_project_sha256.", new { expected, actual = before });

        // Protected set: every top-level file of the project folder (siblings, OutJobs, sidecars).
        var folder = Path.GetDirectoryName(path)!;
        var siblings = Directory.GetFiles(folder).Where(file => !file.Equals(path, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(file => file, file => Qualified(File.ReadAllBytes(file)), StringComparer.OrdinalIgnoreCase);
        var sidecars = new[] { path + "Variants", Path.ChangeExtension(path, ".Annotation") };
        // Folder snapshot (top-level files + History\*.Zip) for the native-save receipt check after reopen.
        var folderBefore = ProjectFolderSnapshot.Capture(path);
        foreach (var file in siblings.Keys.Append(path))
            if (IClientHelper.GetDocumentByPath(client, file) is { } open && open.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", file);
        AutomationModule.LeaseDocumentPaths(siblings.Keys.Append(path).Concat(sidecars).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        var original = File.ReadAllBytes(path);
        var backupRoot = Path.Combine(ServerConfig.Root, "transactions", "design.variant.delete");
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..8] + "-" + Path.GetFileName(path));
        File.WriteAllBytes(backup, original);

        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        client.StartServer("SCH");
        client.StartServer("PCB");
        IProject? project = null;
        JsonArray? censusBefore = null;
        string? description = null;
        var targetIndex = -1;
        var phase = "open";
        var trace = new Trace();
        try
        {
            project = Open(workspace, path);
            var observed = Observe(client, project, before, targetUid, siblings);
            censusBefore = observed.Census;
            targetIndex = observed.Index;
            description = observed.Description;
            var targetDescription = description;
            var manager = ((Rt.IProject)(object)project).DM_VariantManager();
            var variants = Enumerable.Range(0, manager.DM_VariantCount()).Select(manager.DM_Variant).ToArray();
            var approval = RequireApprovedPlan(observed.Observation, planPath, expectedPlan, requestPath, ledgerPath);

            phase = "ui-delete";
            DeleteThroughVariantManager(client, workspace, project, path, targetIndex, targetDescription, hint, trace);
            var remaining = Enumerable.Range(0, manager.DM_VariantCount()).Select(manager.DM_Variant).ToArray();
            if (remaining.Length != variants.Length - 1 || remaining.Any(variant => string.Equals(variant.DM_UniqueId(), targetUid, StringComparison.OrdinalIgnoreCase)))
                throw new ApiException(422, "VARIANT_UI_DELETE_NOT_APPLIED", "Variant Management closed but the target is still present.", new { remaining = remaining.Length });
            Fault(fault, "ui-delete");

            phase = "save";
            var document = ((Rt.IProject)(object)project).DM_ServerDocument() ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", path);
            if (document.GetFileName() != path)
                throw new ApiException(409, "SAVE_PATH_MISMATCH", path);
            using (EtchSelfWriteGuard.BeginSelfSave())
                if (!((Rt.IWorkspace)(object)workspace).DM_SaveSingleDocument(document, "") || document.GetModified())
                    throw new ApiException(422, "VARIANT_STANDARD_SAVE_FAILED", path);
            EtchSelfWriteGuard.Note(path);
            Fault(fault, "save");

            phase = "reopen";
            Close(client, workspace, path, siblings.Keys);
            project = Open(workspace, path);
            var after = Qualified(File.ReadAllBytes(path));
            var censusAfter = Census(project, after);
            var expectedAfter = new JsonArray(censusBefore.Where(value => !string.Equals(value?["unique_id"]?.GetValue<string>(), targetUid, StringComparison.OrdinalIgnoreCase)).Select(value => value?.DeepClone()).ToArray());
            if (!JsonNode.DeepEquals(censusAfter, expectedAfter))
                throw new ApiException(422, "VARIANT_DELETE_READBACK_MISMATCH", "Reopened variant census is not the original census without the target.", new { expected = expectedAfter, actual = censusAfter });
            var nativeSave = RequireSiblingsUnchanged(folderBefore, path);
            Fault(fault, "reopen");
            var consumption = new JsonObject
            {
                ["schema"] = "org.etch.variant-delete-receipt",
                ["version"] = DesignMerkle.Version,
                ["project_path"] = path,
                ["variant_uid"] = targetUid,
                ["plan_hash"] = expectedPlan,
                ["native_sha256_before"] = before,
                ["native_sha256_after"] = after,
                ["native_save_files"] = nativeSave.DeclaredJson()
            };
            ApprovalAttributionActions.Attach(consumption, attribution);
            consumption["content_hash"] = ProviderDocuments.QualifiedHash(consumption);
            ApprovalAttributionActions.Commit(attribution, "design.variant.delete:" + path, consumption["content_hash"]!.GetValue<string>());
            var result = new
            {
                status = "deleted",
                project_path = path,
                variant_uid = targetUid,
                description,
                variant_index = targetIndex,
                variant_count_before = censusBefore.Count,
                variant_count_after = censusAfter.Count,
                native_sha256_before = before,
                native_sha256_after = after,
                survivors = censusAfter.Select(value => value?["unique_id"]?.GetValue<string>()).ToArray(),
                navigation = trace.Navigation,
                dialog_events = trace.Events.Select(value => new { value.Status, value.DialogClass, value.DialogTitle, value.ControlText, value.Action, value.DeclaredIdentityAlias, value.StructuralIdentitySha256 }).ToArray(),
                plan_hash = expectedPlan,
                approval_request_hash = approval.RequestHash,
                approval_ledger_hash = approval.LedgerHash,
                approved_by = approval.ApprovedBy,
                approval_attribution = consumption["approval_attribution"]?.DeepClone(),
                attribution_hash = consumption["content_hash"]?.GetValue<string>(),
                save_route = "RT_Workspace.IWorkspace.DM_SaveSingleDocument(project, \"\")",
                backup_path = backup,
                siblings_unchanged = siblings.Count,
                native_save_files = nativeSave.DeclaredJson(),
                authority = "exact electrical-risk approval tuple bound to a same-state re-plan (project bytes, target UID/description, census, guards); Altium Variant Management UI (declared Edit description check, Delete, Yes, OK; UI Automation Invoke), native standard save, close/reopen/compile census readback, byte-exact rollback"
            };
            return InspectionArtifacts.Complete(parameters, result);
        }
        // A guard refused before any UI or write step: nothing to roll back.
        catch (Exception) when (phase == "open" && Qualified(File.ReadAllBytes(path)) == before) { throw; }
        catch (Exception error)
        {
            object rollback;
            try { rollback = Rollback(client, workspace, path, original, before, censusBefore, siblings, sidecars, folder, folderBefore); }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "VARIANT_ROLLBACK_FAILED", "Variant delete and its byte-exact rollback both failed.", new { phase, error = error.Message, code = (error as ApiException)?.Code, rollback_error = rollbackError.Message, backup_path = backup });
            }
            throw new ApiException(422, "VARIANT_DELETE_ROLLED_BACK", "Variant delete failed; the original project bytes and variant census were restored.", new
            {
                phase,
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                navigation = trace.Navigation,
                dialog_events = trace.Events.Select(value => new { value.Status, value.DialogClass, value.DialogTitle, value.ControlText, value.Action }).ToArray(),
                rollback,
                backup_path = backup
            });
        }
    }

    /// <summary>
    /// <c>design.variant.delete_plan</c>: read-only. Open and compile the project, take the full native
    /// census, run every delete guard (target UID unique, unique non-empty description, not the current
    /// variant, no OutJob reference) and write a variant plan (<see cref="VariantPlanCore.BuildDelete"/>)
    /// plus its approval request. The request is approved with the same ledger as variant plans
    /// (<c>etch approve-variant-plan</c>); with <c>approval_ledger_path</c> the approved plan is written.
    /// </summary>
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.variant.delete_plan params", "project_path", "variant_uid", "expected_project_sha256", "plan_path", "approval_request_path", "approval_ledger_path", "approval_subject_path", "artifact_path");
        JsonFields.Require(parameters, "project_path", "variant_uid", "expected_project_sha256", "plan_path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "project_path"));
        var targetUid = Required(parameters, "variant_uid");
        var expected = Qualify(Required(parameters, "expected_project_sha256"), "expected_project_sha256");
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        if (!File.Exists(path) || !path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", path);
        var before = Qualified(File.ReadAllBytes(path));
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Project bytes differ from expected_project_sha256.", new { expected, actual = before });
        var folder = Path.GetDirectoryName(path)!;
        var siblings = Directory.GetFiles(folder).Where(file => !file.Equals(path, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(file => file, file => Qualified(File.ReadAllBytes(file)), StringComparer.OrdinalIgnoreCase);
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        client.StartServer("SCH");
        client.StartServer("PCB");
        var project = Open(workspace, path);
        var projectDocument = IProjectHelper.DM_ServerDocument(project);
        var wasModified = projectDocument?.GetModified() == true;
        var observed = Observe(client, project, before, targetUid, siblings);
        if (projectDocument is not null && !wasModified && projectDocument.GetModified())
            projectDocument.SetModified(false);
        var changed = siblings.Where(pair => !File.Exists(pair.Key) || Qualified(File.ReadAllBytes(pair.Key)) != pair.Value).Select(pair => Path.GetFileName(pair.Key)).Append(Qualified(File.ReadAllBytes(path)) != before ? Path.GetFileName(path) : null).OfType<string>().ToArray();
        if (changed.Length != 0)
            throw new ApiException(500, "VARIANT_DELETE_PLAN_MUTATED_FILE", "Read-only delete planning changed project files.", new { changed });
        var unapproved = VariantApprovalInputs.Core(() => VariantPlanCore.BuildDelete(observed.Observation));
        var request = VariantApprovalInputs.Core(() => VariantPlanCore.ApprovalRequest(unapproved));
        var approvals = JsonFields.String(parameters, "approval_ledger_path") is string ledgerPath
            ? VariantApprovalInputs.Core(() => VariantPlanCore.RequireApprovalLedger(VariantApprovalInputs.Read(config.RequireAllowedPath(ledgerPath)), request))
            : null;
        var plan = approvals is null ? unapproved : VariantApprovalInputs.Core(() => VariantPlanCore.BuildDelete(observed.Observation, approvals));
        DesignMerkle.WriteBomFree(planPath, plan, true);
        if (JsonFields.String(parameters, "approval_request_path") is string requestPath)
            DesignMerkle.WriteBomFree(config.RequireAllowedPath(requestPath), request, true);
        // N3: the document `etch release approve` seals (plan.review + plan.approve) for design.variant.delete.
        if (JsonFields.String(parameters, "approval_subject_path") is string subjectPath)
            ProviderDocuments.Write(config.RequireAllowedPath(subjectPath), VariantPlanCore.ApprovalSubject(plan));
        return InspectionArtifacts.Complete(parameters, new
        {
            status = plan["blockers"]?.AsArray().Count == 0 ? "planned" : "blocked",
            project_path = path,
            plan_path = planPath,
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            approval_request_hash = request["content_hash"]?.GetValue<string>(),
            native_sha256 = before,
            target = plan["target"]?.DeepClone(),
            census_hash = plan["census_hash"]?.DeepClone(),
            guards = plan["guards"]?.DeepClone(),
            summary = plan["summary"]?.DeepClone(),
            authority = "native compiled variant census and delete guards, shared .NET electrical-risk variant plan with exact hash-bound approval tuple; read-only (project and sibling bytes verified unchanged)"
        });
    }

    private sealed record Observed(JsonObject Observation, JsonArray Census, int Index, string Description);
    private sealed record ApprovedPlan(string RequestHash, string LedgerHash, string ApprovedBy);

    /// <summary>Native census plus every delete guard; a failing guard refuses with its own code.</summary>
    private static Observed Observe(IClient client, IProject project, string projectHash, string targetUid, Dictionary<string, string> siblings)
    {
        var census = Census(project, projectHash);
        var manager = ((Rt.IProject)(object)project).DM_VariantManager();
        var variants = Enumerable.Range(0, manager.DM_VariantCount()).Select(manager.DM_Variant).ToArray();
        var matches = variants.Select((variant, index) => (variant, index)).Where(pair => string.Equals(pair.variant.DM_UniqueId(), targetUid, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1)
            throw new ApiException(404, "VARIANT_TARGET_NOT_FOUND", targetUid, new { variant_count = variants.Length });
        var description = matches[0].variant.DM_Description() ?? "";
        // The Edit dialog shows the description, never the UID: it must be non-empty and unique.
        if (description.Trim().Length == 0 || variants.Count(variant => string.Equals(variant.DM_Description(), description, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new ApiException(409, "VARIANT_TARGET_DESCRIPTION_AMBIGUOUS", "The target needs a unique non-empty description; nothing was deleted.", new { description });
        var current = IProjectHelper.DM_CurrentProjectVariant(project);
        if (current is not null && string.Equals(current.DM_UniqueId(), targetUid, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "VARIANT_CURRENT_DELETE_DENIED", "The target is the project's current variant.", new { description });
        var outJobs = RequireNoOutJobReference(client, project, description, siblings);
        var observation = new JsonObject
        {
            ["native_sha256"] = projectHash,
            ["provider_fingerprint"] = VariantMirrorCodec.ProviderFingerprint,
            ["target"] = new JsonObject { ["unique_id"] = matches[0].variant.DM_UniqueId(), ["description"] = description, ["index"] = matches[0].index },
            ["census"] = census.DeepClone(),
            ["guards"] = new JsonObject
            {
                ["target_unique_uid"] = true,
                ["description_unique_non_empty"] = true,
                ["not_current_variant"] = true,
                ["current_variant_unique_id"] = current?.DM_UniqueId(),
                ["no_outjob_reference"] = true,
                ["outjobs_checked"] = new JsonArray(outJobs.Select(value => (JsonNode?)Path.GetFileName(value)).ToArray())
            }
        };
        return new(observation, census, matches[0].index, description);
    }

    /// <summary>The same approval contract as <c>design.variant.apply</c>: the saved request must be the
    /// freshly reproduced request, the ledger must bind it, and the saved plan must equal the fresh
    /// approved plan and the expected hash with no blockers.</summary>
    private static ApprovedPlan RequireApprovedPlan(JsonObject observation, string planPath, string expectedPlan, string requestPath, string ledgerPath)
    {
        var saved = VariantApprovalInputs.Read(planPath);
        VariantApprovalInputs.Core(() => { VariantPlanCore.RequirePlan(saved); return saved; });
        if (!VariantPlanCore.IsDeletePlan(saved))
            throw new ApiException(409, "VARIANT_PLAN_STALE", "The saved plan is not a variant delete plan.");
        var unapproved = VariantApprovalInputs.Core(() => VariantPlanCore.BuildDelete(observation));
        var request = VariantApprovalInputs.Core(() => VariantPlanCore.ApprovalRequest(unapproved));
        if (!JsonNode.DeepEquals(request, VariantApprovalInputs.Read(requestPath)))
            throw new ApiException(409, "VARIANT_APPROVAL_REQUEST_STALE", "Saved approval request is not the exact freshly reproduced request.");
        var ledger = VariantApprovalInputs.Read(ledgerPath);
        var approvals = VariantApprovalInputs.Core(() => VariantPlanCore.RequireApprovalLedger(ledger, request));
        var fresh = VariantApprovalInputs.Core(() => VariantPlanCore.BuildDelete(observation, approvals));
        if (!FileSha256.Matches(expectedPlan, saved["content_hash"]?.GetValue<string>()) || !FileSha256.Matches(expectedPlan, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "VARIANT_PLAN_STALE", "Saved and freshly reproduced variant plans are not the exact approved plan.", new
            {
                expected = expectedPlan,
                saved = saved["content_hash"]?.GetValue<string>(),
                fresh = fresh["content_hash"]?.GetValue<string>()
            });
        if ((fresh["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(409, "VARIANT_PLAN_BLOCKED", "Variant plan has blockers.", fresh["blockers"]?.DeepClone());
        return new(request["content_hash"]!.GetValue<string>(), ledger["content_hash"]!.GetValue<string>(), ledger["approved_by"]!.GetValue<string>());
    }

    /// <summary>An expected hash in either printed form (bare hex or "sha256:" + hex, any case, like every other
    /// hash-bound action) as "sha256:" + lower-case hex; anything that is not a SHA-256 is HASH_INVALID.</summary>
    private static string Qualify(string value, string name)
    {
        var bare = Etch.ProviderData.FileSha256.Bare(value);
        if (bare.Length != 64 || !bare.All(char.IsAsciiHexDigit))
            throw new ApiException(400, "HASH_INVALID", name);
        return "sha256:" + bare;
    }

    /// <summary>Open Variant Management for the current project and drive the declared chain:
    /// Edit Variant... (after grid navigation) → Edit Project Variant: description check, Cancel →
    /// Delete Variant... → Confirm Delete Variant: Yes (only after the description check) → OK.</summary>
    private sealed class Trace
    {
        internal ActionDialogPolicy.Event[] Events = [];
        internal object? Navigation;
    }

    private static void DeleteThroughVariantManager(IClient client, IWorkspace workspace, IProject project, string path, int targetIndex, string description, int? hint, Trace trace)
    {
        ((Rt.IProject)(object)project).DM_SetAsCurrentProject();
        if (!string.Equals(((Rt.IWorkspace)(object)workspace).DM_GetCurrentProject()?.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "CURRENT_PROJECT_MISMATCH", path);
        ForegroundLease.Acquire();
        var proven = 0;
        var edit = new ActionDialogPolicy.Allow(ManagerAlias, ManagerClass, ManagerTitle, "TXPBitBtn", "Edit Variant...", ActionDialogPolicy.ControlActivation.UiaInvoke,
            Prepare: new("variant-grid-navigation", window => { var (receipt, value) = Navigate(window, targetIndex, hint); trace.Navigation = value; return receipt; }, EnablesControl: true),
            AfterChild: new("TXPBitBtn", "Delete Variant...", ActionDialogPolicy.ControlActivation.UiaInvoke), Deferred: true);
        var editCancel = new ActionDialogPolicy.Allow(EditAlias, "TEditProjectVariantForm", "Edit Project Variant", "TXPBitBtn", "Cancel", ActionDialogPolicy.ControlActivation.UiaInvoke,
            Prepare: new("variant-target-description", window =>
            {
                var (status, nodes) = DialogAutomationCapture.Descendants(window);
                var fields = nodes.Where(node => node.ClassName == "TXPEdit" && node.AutomationId == "Edit_Description").ToArray();
                if (status != "ok" || fields.Length != 1 || fields[0].Name != description)
                    throw new ApiException(409, "UI_SELECTED_VARIANT_MISMATCH", "Edit Project Variant does not show the target; nothing is deleted.", new { expected = description, shown = fields.Length == 1 ? fields[0].Name : null });
                Interlocked.Exchange(ref proven, 1);
                return "TARGET_DESCRIPTION_MATCHED";
            }));
        var confirm = new ActionDialogPolicy.Allow(ConfirmAlias, "TMessageForm", "Confirm Delete Variant", "TXPBitBtn", "Yes", ActionDialogPolicy.ControlActivation.UiaInvoke,
            Prepare: new("variant-target-proven", _ => Volatile.Read(ref proven) == 1 ? "TARGET_PROVEN" : throw new ApiException(409, "VARIANT_TARGET_NOT_PROVEN", "No Yes without the description check.")));
        var ok = new ActionDialogPolicy.Allow(ManagerAlias, ManagerClass, ManagerTitle, "TXPBitBtn", "OK", ActionDialogPolicy.ControlActivation.UiaInvoke, Deferred: true);
        ActionDialogPolicy.Event[] events;
        using (var policy = ActionDialogPolicy.Start(ActionName, [edit, editCancel, confirm, ok], TimeSpan.FromSeconds(180)))
        {
            nint Manager()
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
                nint window;
                while ((window = ActionDialogPolicy.OwnVisibleWindow(ManagerClass, ManagerTitle)) == 0 && DateTimeOffset.UtcNow < deadline && policy.Failure is null)
                    Thread.Sleep(25);
                return window;
            }
            var driver = Task.Run(() =>
            {
                var window = Manager();
                if (window == 0) throw new ApiException(422, "VARIANT_MANAGER_NOT_FOUND", ManagerTitle);
                policy.HandleDeclared(window, edit).GetAwaiter().GetResult();
            });
            // OK only after the confirmation's declared Yes was handled for the proven target.
            var dispatched = 0;
            var commit = Task.Run(() =>
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(150);
                while (DateTimeOffset.UtcNow < deadline && policy.Failure is null && Volatile.Read(ref dispatched) == 0)
                {
                    if (policy.Snapshot().Any(value => value.Status == "handled" && value.DeclaredIdentityAlias == ConfirmAlias && value.ControlText == "Yes"))
                    {
                        var window = ActionDialogPolicy.OwnVisibleWindow(ManagerClass, ManagerTitle);
                        if (window == 0) throw new ApiException(422, "VARIANT_MANAGER_LOST", ManagerTitle);
                        policy.HandleDeclared(window, ok).GetAwaiter().GetResult();
                        return;
                    }
                    Thread.Sleep(25);
                }
            });
            var arguments = "ObjectKind=Project|Action=VariantManagement";
            Exception? taskFailure = null;
            try
            {
                NativeProcessPolicy.Dispatch(client, "WorkspaceManager:DocumentOptions", ref arguments, IClientHelper.GetCurrentView(client));
            }
            finally
            {
                Interlocked.Exchange(ref dispatched, 1);
                try { Task.WaitAll([driver, commit], TimeSpan.FromSeconds(30)); }
                catch (AggregateException error) { taskFailure = error.InnerException ?? error; }
            }
            // The session failure (refused preparation, unknown dialog) is the primary cause.
            try { events = policy.Complete(TimeSpan.FromMilliseconds(500)); }
            finally { trace.Events = policy.Snapshot(); }
            if (taskFailure is not null) throw taskFailure;
        }
        bool Handled(string alias, string control) => events.Count(value => value.Status == "handled" && value.DeclaredIdentityAlias == alias && value.ControlText == control) == 1;
        if (!Handled(EditAlias, "Cancel") || !Handled(ConfirmAlias, "Yes") || !Handled(ManagerAlias, "OK") || !events.Any(value => value.Status == "handled" && value.ControlText == "Delete Variant...")
            || Volatile.Read(ref proven) != 1)
            throw new ApiException(422, "VARIANT_UI_CHAIN_INCOMPLETE", "The declared Edit/Cancel/Delete/Yes/OK chain did not complete.", new { events = events.Select(value => new { value.Status, value.DialogTitle, value.ControlText, value.Action }).ToArray() });
    }

    /// <summary>Focus the exact owned Grid_Components and move right with VK_RIGHT down/up pairs sent
    /// to that HWND only: until Edit Variant... becomes enabled (the first variant column), then
    /// <paramref name="targetIndex"/> more columns. A hint replaces the computed count. Navigation is
    /// never identity; the Edit description check decides.</summary>
    private static (string Receipt, object Navigation) Navigate(nint window, int targetIndex, int? hint)
    {
        var thread = GetWindowThreadProcessId(window, out var process);
        var (status, elements) = DialogAutomationCapture.Descendants(window);
        if (process != Environment.ProcessId || status != "ok")
            throw new ApiException(409, "VARIANT_MANAGER_UIA_UNAVAILABLE", status);
        var grids = elements.Where(value => value.ClassName == "TXPTreeList" && value.AutomationId == "Grid_Components").ToArray();
        if (grids.Length != 1)
            throw new ApiException(409, "VARIANT_GRID_NOT_UNIQUE", grids.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var grid = grids[0].Native;
        var handle = (nint)grid.Current.NativeWindowHandle;
        _ = GetWindowThreadProcessId(handle, out var gridProcess);
        if (handle == 0 || gridProcess != process || !IsChild(window, handle) || !grid.Current.IsEnabled)
            throw new ApiException(409, "VARIANT_GRID_NOT_OWNED", "");
        bool Focused()
        {
            var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            return GetGUIThreadInfo(thread, ref info) && info.Focus == handle;
        }
        bool EditEnabled()
        {
            var buttons = DialogAutomationCapture.Descendants(window).Elements.Where(value => value.ClassName == "TXPBitBtn" && value.Name == "Edit Variant...").ToArray();
            try { return buttons.Length == 1 && buttons[0].Native.Current.IsEnabled; }
            catch (ElementNotAvailableException) { return false; }
        }
        grid.SetFocus();
        if (!Focused())
            throw new ApiException(409, "VARIANT_GRID_FOCUS_REQUIRED", "");
        var pressed = 0;
        void Right()
        {
            if (!Focused() || !IsChild(window, handle))
                throw new ApiException(409, "VARIANT_GRID_FOCUS_LOST", "No further input.");
            if (SendMessageTimeout(handle, 0x0100, 0x27, 0, 0x2, 1000, out _) == 0 || SendMessageTimeout(handle, 0x0101, 0x27, 0, 0x2, 1000, out _) == 0)
                throw new ApiException(422, "VARIANT_GRID_KEY_REJECTED", "VK_RIGHT");
            pressed++;
            Thread.Sleep(100);
        }
        int? firstVariantColumn = null;
        if (hint is int fixedCount)
            for (var index = 0; index < fixedCount; index++) Right();
        else
        {
            while (!EditEnabled())
            {
                if (pressed >= MaximumRightKeys)
                    throw new ApiException(422, "VARIANT_COLUMN_NOT_FOUND", "Edit Variant... never became enabled.");
                Right();
            }
            firstVariantColumn = pressed;
            for (var index = 0; index < targetIndex; index++) Right();
        }
        if (!EditEnabled())
            throw new ApiException(422, "VARIANT_COLUMN_NOT_SELECTED", "Edit Variant... is not enabled after navigation.");
        var navigation = new { right_keys = pressed, first_variant_column = firstVariantColumn, target_index = targetIndex, hint, identity = "Edit Project Variant description (navigation is never identity)" };
        return ("RIGHT_KEYS=" + pressed, navigation);
    }

    private static string[] RequireNoOutJobReference(IClient client, IProject project, string description, Dictionary<string, string> hashes)
    {
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        var outJobs = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Where(value => value is not null && value.DM_FullPath().EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase)).Select(value => value!.DM_FullPath()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var outJob in outJobs)
        {
            var wasOpen = IClientHelper.GetDocumentByPath(client, outJob) is not null;
            var document = IClientHelper.GetDocumentByPath(client, outJob) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", outJob) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", outJob);
            try
            {
                var model = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, outJob) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", outJob);
                var names = new List<string> { model.GetState_VariantName() ?? "" };
                for (var index = 0; index < model.GetState_OutputerCount(); index++)
                    if (IWSM_OutputJobDocumentHelper.GetState_Outputer(model, index) is { } outputer)
                        names.Add(((WS_Interfaces.IWSM_Outputer)(object)outputer).GetConfigurationLevelVariant() ?? "");
                if (names.Any(name => string.Equals(name.Trim(), description.Trim(), StringComparison.OrdinalIgnoreCase)))
                    throw new ApiException(409, "VARIANT_OUTPUT_REFERENCE_DELETE_DENIED", "An OutJob references the target variant.", new { outjob = outJob, description });
                if (document.GetModified() || (hashes.TryGetValue(outJob, out var hash) && Qualified(File.ReadAllBytes(outJob)) != hash))
                    throw new ApiException(500, "READ_ONLY_OUTJOB_MUTATED", outJob);
            }
            finally
            {
                if (!wasOpen && IClientHelper.GetDocumentByPath(client, outJob) is { } opened)
                {
                    opened.SetModified(false);
                    IClientHelper.CloseDocument(client, opened);
                }
            }
        }
        return outJobs;
    }

    private static object Rollback(IClient client, IWorkspace workspace, string path, byte[] original, string before, JsonArray? censusBefore, Dictionary<string, string> siblings, string[] sidecars, string folder, ProjectFolderSnapshot.Snapshot folderBefore)
    {
        Close(client, workspace, path, siblings.Keys);
        File.WriteAllBytes(path, original);
        if (Qualified(File.ReadAllBytes(path)) != before)
            throw new IOException("Restored project hash mismatch.");
        // Native-save files back to the pre snapshot first (changed structure file from kept bytes, created structure/History
        // zips deleted), so a save that changed an existing .PrjPCBStructure no longer fails the sibling check below.
        var nativeSave = ProjectFolderSnapshot.Restore(folderBefore, path);
        // Never delete: a sidecar Altium created during the failed attempt is moved aside.
        var quarantined = new List<string>();
        foreach (var file in sidecars.Where(value => File.Exists(value) && !siblings.ContainsKey(value)))
        {
            var target = file + ".etch-rollback-" + DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfff");
            File.Move(file, target);
            quarantined.Add(target);
        }
        var changed = siblings.Where(pair => !File.Exists(pair.Key) || Qualified(File.ReadAllBytes(pair.Key)) != pair.Value).Select(pair => pair.Key).ToArray();
        var project = Open(workspace, path);
        var census = Census(project, before);
        var censusEqual = censusBefore is null || JsonNode.DeepEquals(census, censusBefore);
        if (!censusEqual || changed.Length != 0)
            throw new IOException("Rollback verification failed: census_equal=" + censusEqual + ", changed siblings=" + string.Join(",", changed));
        return new { rollback_verified = true, project_sha256 = before, census_equal = censusBefore is not null, quarantined, siblings_unchanged = siblings.Count, native_save_rollback = nativeSave.ToJson() };
    }

    /// <summary>
    /// Native save may create/change &lt;stem&gt;.PrjPCBStructure and create History\*.Zip (declared in the receipt with
    /// hashes); any other created, changed or removed top-level or History zip file is an unrelated change.
    /// </summary>
    private static ProjectFolderSnapshot.Outcome RequireSiblingsUnchanged(Dictionary<string, string> folderBefore, string path)
    {
        var outcome = ProjectFolderSnapshot.Compare(folderBefore, path);
        if (!outcome.Clean)
            throw new ApiException(422, "VARIANT_DELETE_UNRELATED_FILE_CHANGE", "Files other than the project changed.", new { changed = outcome.Changed, created = outcome.Created, removed = outcome.Removed });
        return outcome;
    }

    private static IProject Open(IWorkspace workspace, string path)
    {
        var project = workspace.DM_OpenProject(path, true) ?? throw new ApiException(422, "PROJECT_OPEN_FAILED", path);
        if (!string.Equals(project.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase) || !project.DM_Compile())
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", path);
        return project;
    }

    /// <summary>Close the project and any of its folder documents without saving.</summary>
    private static void Close(IClient client, IWorkspace workspace, string path, IEnumerable<string> siblings)
    {
        foreach (var file in siblings.Append(path))
            if (IClientHelper.GetDocumentByPath(client, file) is { } document)
            {
                document.SetModified(false);
                IClientHelper.CloseDocument(client, document);
            }
        workspace.DM_CloseProject(path);
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
            if (IWorkspaceHelper.DM_Projects(workspace, index) is { } open && string.Equals(open.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "PROJECT_CLOSE_FAILED", path);
    }

    /// <summary>Full native variant census (identity, options, parameters, variations) in manager order.</summary>
    private static JsonArray Census(IProject project, string projectHash) =>
        VariantMirrorActions.Snapshot(project, projectHash.StartsWith("sha256:", StringComparison.Ordinal) ? projectHash[7..] : projectHash)["variants"]?.DeepClone().AsArray()
            ?? throw new ApiException(422, "VARIANT_CENSUS_UNAVAILABLE", project.DM_ProjectFullPath());

    private static void Fault(string? requested, string point)
    {
        if (requested == point)
            throw new ApiException(422, "VARIANT_FORCED_FAULT", "Deliberate fault after " + point + ".");
    }

    private static string Qualified(byte[] bytes) => "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);

    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo { internal uint Size, Flags; internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int processId);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] private static extern nint SendMessageTimeout(nint window, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
}
