using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;
using DXP;
using EDP;
using WS_Interfaces;

namespace Etch.Plugin;

/// <summary>Provider-grade DsnWrk plan/apply through the live native workspace model with byte-exact operator-state restoration.</summary>
internal static class WorkspaceStateActions
{
    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.workspace.plan params", "path", "desired_bundle_path", "observed_bundle_path", "plan_path", "artifact_path");
        var input = Inputs(parameters);
        var plan = Build(input);
        DesignMerkle.WriteBomFree(input.PlanPath, plan, true);
        return new
        {
            status = plan["blockers"]?.AsArray().Count == 0 ? "planned" : "blocked",
            path = input.Path,
            plan_path = input.PlanPath,
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            summary = plan["summary"]?.DeepClone(),
            altium_object_model_touched = false,
            authority = "shared .NET low-tier workspace IR-v2 planner with exact desired/observed/native guards"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.workspace.apply params", "path", "desired_bundle_path", "observed_bundle_path", "plan_path", "expected_plan_hash", "journal_path", "receipt_path", "approval_path", "attribution_ledger_path", "fault_after", "artifact_path");
        var input = Inputs(parameters);
        var config = ServerConfig.Load();
        var expected = Required(parameters, "expected_plan_hash");
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        ApprovalAttributionActions.Preflight(parameters);
        var saved = ApprovalInputGuard.Plan(() => SavedPlanInputs.Workspace(input.PlanPath));
        OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "attribution_ledger_path", "artifact_path");
        using var stateLock = ProviderStateLock.Acquire(input.Path, "design.workspace.apply");
        var fresh = Build(input);
        if (!FileSha256.Matches(expected, saved["content_hash"]?.GetValue<string>()) || !FileSha256.Matches(expected, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "WORKSPACE_PLAN_STALE", "Saved and freshly reproduced workspace plans differ.", new
            {
                expected,
                saved = saved["content_hash"]?.GetValue<string>(),
                fresh = fresh["content_hash"]?.GetValue<string>()
            });
        if ((fresh["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(409, "WORKSPACE_PLAN_BLOCKED", "Workspace plan has blockers.", fresh["blockers"]?.DeepClone());
        var desired = DesignMerkle.ReadCollections(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot);
        // Candidate-target rule (as design.pcb.apply, ServerConfig.IsCandidateOrDaily): a workspace whose own path and every
        // desired member project path lie below <work root>\canaries\ or the daily work root, never below a release root,
        // applies without the sealed approval and attribution ledger when no approval is supplied; the receipt says
        // approval=candidate-target. Any other target (or a supplied approval) keeps the sealed route unchanged.
        var candidateTarget = !ApprovalAttributionActions.InComposite && !parameters.TryGetProperty("approval_path", out _) && ServerConfig.IsCandidateOrDaily(input.Path) && MemberPaths(desired).All(CandidateMember);
        var attribution = candidateTarget ? null : ApprovalAttributionActions.Require(parameters, fresh);
        var existed = File.Exists(input.Path);
        var nativeBefore = existed ? QualifiedHash(input.Path) : null;
        if (nativeBefore != fresh["native_sha256"]?.GetValue<string>())
            throw new ApiException(409, "NATIVE_STATE_STALE", "Workspace file changed after planning.", new
            {
                expected = fresh["native_sha256"]?.GetValue<string>(),
                actual = nativeBefore
            });
        var projectHashes = MemberHashes(desired);
        var active = LiveWorkspace();
        var activePathBefore = active.DM_WorkspaceFullPath();
        // OPERATOR_WORKSPACE_UNSAVED (P10-FIX1 ruling): an operator workspace without its own file on disk has no original
        // path to reopen, and restoring from the journal backup copy would leave that copy as Altium's current workspace.
        // Refused here, before the job's first write (journal directory, backups, staged input, operator export).
        if (OperatorWorkspaceUnsaved(activePathBefore))
            throw new ApiException(409, "OPERATOR_WORKSPACE_UNSAVED", "The current Altium workspace has no saved file; save or reopen a workspace file before design.workspace.apply.", new
            {
                active_workspace_has_path = !string.IsNullOrWhiteSpace(activePathBefore)
            });
        var focusedBefore = IWorkspaceHelper.DM_FocusedDocument((EDP.IWorkspace)(object)active)?.DM_FullPath();
        var focusedRestoreEligible = IsAllowedFocusPath(focusedBefore);
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        var targetDirectory = Path.GetDirectoryName(input.Path)!;
        Directory.CreateDirectory(targetDirectory);
        var backup = journalPath + ".native.bak";
        if (existed)
            { File.Copy(input.Path, backup, true); Etch.ProviderData.RestartRollbackCore.Track(input.Path, backup); }
        var staged = Path.Combine(targetDirectory, Path.GetFileNameWithoutExtension(input.Path) + ".provider-input.DsnWrk");
        File.WriteAllText(staged, WorkspaceMirrorCodec.NativeInput(desired, input.Path), new UTF8Encoding(false));
        var candidateSaved = journalPath + ".candidate-saved.DsnWrk";
        var candidateSnapshot = journalPath + ".candidate-snapshot.json";
        var operatorBackup = journalPath + ".operator-workspace.DsnWrk";
        var operatorVerify = journalPath + ".operator-workspace.verify.DsnWrk";
        active.Export_ToFile(operatorBackup);
        var operatorHash = QualifiedHash(operatorBackup);
        // The operator workspace is reopened from its ORIGINAL file (WORKSPACE-APPLY-OPERATOR-RESTORE): importing the backup
        // copy would make the copy Altium's current workspace (process-local filename under out_dir) and leave the original
        // reported as closed by the job lifecycle. The backup copy is the content reference only, and the restore source
        // when that file changed during the job (no file on disk is refused above: OPERATOR_WORKSPACE_UNSAVED).
        var operatorOriginal = OperatorOriginalPath(activePathBefore, journalPath, input.Path);
        var operatorOriginalHash = operatorOriginal is null ? null : QualifiedHash(operatorOriginal);
        var operatorSource = () => operatorOriginal is not null && QualifiedHash(operatorOriginal) == operatorOriginalHash ? operatorOriginal : operatorBackup;
        var journal = new JsonObject { { "schema", "org.etch.workspace-transaction-journal" }, { "version", DesignMerkle.Version }, { "status", "prepared" }, { "path", input.Path }, { "plan_hash", expected }, { "native_sha256_before", nativeBefore }, { "native_existed_before", existed }, { "backup_path", existed ? backup : null }, { "staged_native_input", staged }, { "candidate_saved_evidence", candidateSaved }, { "candidate_snapshot_evidence", candidateSnapshot }, { "operator_workspace_backup", operatorBackup }, { "operator_workspace_sha256", operatorHash }, { "active_workspace_path_before", activePathBefore }, { "focused_document_before", focusedBefore }, { "focused_document_restore_eligible", focusedRestoreEligible }, { "started_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        Stamp(journalPath, journal);
        var setters = 0;
        var faultAfter = JsonFields.String(parameters, "fault_after");
        var operatorWorkspaceSerializationNormalized = false;
        try
        {
            journal["status"] = "mutating";
            Stamp(journalPath, journal);
            active.Import_FromFile(staged, false);
            journal["native_stage"] = "candidate-imported";
            Stamp(journalPath, journal);
            Setter(ref setters, faultAfter, "after-native-import");
            active.Export_ToFile(input.Path);
            File.Copy(input.Path, candidateSaved, true);
            journal["native_stage"] = "candidate-saved";
            journal["candidate_saved_sha256"] = QualifiedHash(candidateSaved);
            Stamp(journalPath, journal);
            Setter(ref setters, faultAfter, "after-native-save");
            operatorWorkspaceSerializationNormalized |= RestoreOperator(active, operatorSource(), operatorBackup, operatorVerify, operatorHash, operatorOriginal);
            journal["native_stage"] = "operator-restored-after-save";
            Stamp(journalPath, journal);
            active.Import_FromFile(input.Path, false);
            journal["native_stage"] = "candidate-reopened";
            journal["reopened_loaded_project_count"] = active.DM_ProjectCount();
            Stamp(journalPath, journal);
            operatorWorkspaceSerializationNormalized |= RestoreOperator(active, operatorSource(), operatorBackup, operatorVerify, operatorHash, operatorOriginal);
            journal["native_stage"] = "operator-restored-after-reopen";
            journal["active_workspace_path_after_restore"] = active.DM_WorkspaceFullPath();
            Stamp(journalPath, journal);
            _ = WorkspaceMirrorActions.Pull(JsonSerializer.SerializeToElement(new
            {
                path = input.Path,
                output_directory = input.ObservedRoot,
                snapshot_path = candidateSnapshot,
                force_refresh = true
            }, JsonOptions.Default));
            var second = Build(input);
            if ((second["operations"]?.AsArray().Count ?? 0) != 0 || (second["blockers"]?.AsArray().Count ?? 0) != 0)
                throw new ApiException(422, "WORKSPACE_CONVERGENCE_FAILED", "Save/close/reopen/pull did not produce an empty second plan.", new
                {
                    second_plan_hash = second["content_hash"]?.GetValue<string>(),
                    summary = second["summary"]?.DeepClone(),
                    operations = second["operations"]?.DeepClone(),
                    blockers = second["blockers"]?.DeepClone()
                });
            var afterHashes = MemberHashes(desired);
            var changed = projectHashes.Keys.Where(path => projectHashes[path] != afterHashes.GetValueOrDefault(path)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (changed.Length != 0)
                throw new ApiException(422, "WORKSPACE_MEMBER_PROJECT_CHURN", "Workspace apply changed member project bytes.", changed);
            var focusedRestored = RestoreFocus(client, focusedRestoreEligible ? focusedBefore : null);
            var receipt = new JsonObject { { "schema", "org.etch.workspace-apply-receipt" }, { "version", DesignMerkle.Version }, { "status", "converged" }, { "path", input.Path }, { "plan_hash", expected }, { "native_sha256_before", nativeBefore }, { "native_sha256_after", QualifiedHash(input.Path) }, { "created", !existed }, { "second_plan_hash", second["content_hash"]?.DeepClone() }, { "second_plan_empty", true }, { "member_project_hashes_unchanged", true }, { "member_project_count", projectHashes.Count }, { "operator_workspace_temporarily_mutated", true }, { "operator_workspace_content_restored", true }, { "operator_workspace_serialization_normalized", operatorWorkspaceSerializationNormalized }, { "operator_workspace_sha256", operatorHash }, { "operator_workspace_runtime_path_before", activePathBefore }, { "operator_workspace_runtime_path_after", active.DM_WorkspaceFullPath() }, { "operator_workspace_reopened_at_original_path", operatorOriginal is not null && string.Equals(Path.GetFullPath(active.DM_WorkspaceFullPath() ?? ""), operatorOriginal, StringComparison.OrdinalIgnoreCase) }, { "focused_document_before", focusedBefore }, { "focused_document_restored", focusedRestored }, { "focused_document_restore_skipped", focusedBefore is not null && !focusedRestoreEligible }, { "native_flow", "live IWSM_Workspace.Export_ToFile backup -> Import_FromFile/Export_ToFile candidate -> operator reopen at original path (backup copy only if no original) -> Import_FromFile reopen -> operator reopen at original path" }, { "setter_count", setters }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
            if (attribution is not null)
                ApprovalAttributionActions.Attach(receipt, attribution);
            else
                receipt["approval"] = "candidate-target";
            Stamp(receiptPath, receipt);
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Stamp(journalPath, journal);
            if (attribution is not null)
                ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "converged",
                path = input.Path,
                plan_hash = expected,
                native_sha256 = QualifiedHash(input.Path),
                created = !existed,
                second_plan_hash = second["content_hash"]?.GetValue<string>(),
                second_plan_empty = true,
                member_project_hashes_unchanged = true,
                operator_workspace_content_restored = true,
                operator_workspace_serialization_normalized = operatorWorkspaceSerializationNormalized,
                focused_document_restored = focusedRestored,
                focused_document_restore_skipped = focusedBefore is not null && !focusedRestoreEligible,
                setter_count = setters,
                journal_path = journalPath,
                receipt_path = receiptPath,
                backup_path = existed ? backup : null,
                authority = "live native workspace import/export with exact semantic operator-workspace restore (byte-exact unless Altium normalizes absolute member paths to equivalent relative paths), native reopen, forced IR pull, empty second plan and byte-exact target rollback; process-local workspace filename is excluded runtime state"
            };
        }
        catch (Exception error)
        {
            try
            {
                operatorWorkspaceSerializationNormalized |= RestoreOperator(active, operatorSource(), operatorBackup, operatorVerify, operatorHash, operatorOriginal);
                if (existed)
                    File.Copy(backup, input.Path, true);
                else if (File.Exists(input.Path))
                    File.Delete(input.Path);
                if (existed)
                    _ = WorkspaceMirrorActions.Pull(JsonSerializer.SerializeToElement(new
                    {
                        path = input.Path,
                        output_directory = input.ObservedRoot,
                        force_refresh = true
                    }, JsonOptions.Default));
                else if (Directory.Exists(input.ObservedRoot))
                    Directory.Delete(input.ObservedRoot, true);
                if ((existed ? QualifiedHash(input.Path) : null) != nativeBefore)
                    throw new IOException("Restored workspace hash mismatch.");
                var after = MemberHashes(desired);
                if (projectHashes.Any(pair => after.GetValueOrDefault(pair.Key) != pair.Value))
                    throw new IOException("Member project changed during rollback.");
                var focusedRestored = RestoreFocus(client, focusedRestoreEligible ? focusedBefore : null);
                journal["status"] = "rolled-back";
                journal["rollback_verified"] = true;
                journal["operator_workspace_content_restored"] = true;
                journal["operator_workspace_serialization_normalized"] = operatorWorkspaceSerializationNormalized;
                journal["focused_document_restored"] = focusedRestored;
                journal["focused_document_restore_skipped"] = focusedBefore is not null && !focusedRestoreEligible;
                journal["active_workspace_path_after_restore"] = active.DM_WorkspaceFullPath();
                journal["error"] = error.Message;
                journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Stamp(journalPath, journal);
            }
            catch (Exception rollback) { throw new ApiException(500, "WORKSPACE_ROLLBACK_FAILED", "Workspace apply and exact semantic rollback both failed.", new { apply_error = error.Message, rollback_error = rollback.Message, journal_path = journalPath }); }
            throw new ApiException(422, "WORKSPACE_APPLY_ROLLED_BACK", "Workspace apply failed; native target, observed mirror, member projects and active operator workspace content were restored.", new
            {
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                journal_path = journalPath,
                rollback_verified = true
            });
        }
    }

    /// <summary>True when the current workspace has no rooted path with a file on disk (an unsaved/default workspace).</summary>
    internal static bool OperatorWorkspaceUnsaved(string? activePath)
    {
        return string.IsNullOrWhiteSpace(activePath) || !Path.IsPathRooted(activePath) || !File.Exists(activePath);
    }
    /// <summary>The operator workspace's own file when it exists on disk and is neither the target nor a journal artefact;
    /// else null (restore then falls back to the backup copy).</summary>
    internal static string? OperatorOriginalPath(string? activePath, string journalPath, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(activePath) || !Path.IsPathRooted(activePath) || !File.Exists(activePath))
            return null;
        var full = Path.GetFullPath(activePath);
        if (string.Equals(full, Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(Path.GetFullPath(journalPath) + ".", StringComparison.OrdinalIgnoreCase))
            return null;
        return full;
    }
    private static bool RestoreOperator(IWSM_Workspace workspace, string source, string backup, string verify, string expected, string? original)
    {
        workspace.Import_FromFile(source, true);
        if (original is not null && source == original && !string.Equals(Path.GetFullPath(workspace.DM_WorkspaceFullPath() ?? ""), original, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "OPERATOR_WORKSPACE_PATH_DRIFT", "Native operator workspace reopen did not return to its original path.");
        workspace.Export_ToFile(verify);
        if (FileSha256.Matches(expected, QualifiedHash(verify)))
            return false;
        if (NormalizedWorkspace(verify) == NormalizedWorkspace(backup))
            return true;
        throw new ApiException(422, "OPERATOR_WORKSPACE_RESTORE_DRIFT", "Native operator workspace restore changed semantic content.");
    }
    private static string NormalizedWorkspace(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        var rows = new List<string>();
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw;
            if (line.StartsWith("ProjectPath=", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(line.IndexOf('=') + 1)..];
                var absolute = Path.IsPathRooted(value) ? Path.GetFullPath(value) : Path.GetFullPath(Path.Combine(directory, value));
                line = "ProjectPath=" + absolute.ToUpperInvariant();
            }
            rows.Add(line);
        }
        return string.Join("\n", rows);
    }
    private static bool IsAllowedFocusPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;
        try
        {
            _ = ServerConfig.Load().RequireAllowedPath(path);
            return true;
        }
        catch (ApiException) { return false; }
    }
    private static bool RestoreFocus(IClient client, string? path)
    {
        if (!IsAllowedFocusPath(path))
            return false;
        var kind = Path.GetExtension(path!).Equals(".PCBDwf", StringComparison.OrdinalIgnoreCase) ? "PcbDrawing" : null;
        _ = WorkspaceActions.ShowDocument(client, JsonSerializer.SerializeToElement(new
        {
            path,
            kind
        }, JsonOptions.Default));
        return true;
    }
    private static IWSM_Workspace LiveWorkspace() => (IWSM_Workspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
    private static void Setter(ref int count, string? faultAfter, string stage)
    {
        count++;
        if (faultAfter == stage || faultAfter == "after-first-setter" && count == 1)
            throw new ApiException(422, "WORKSPACE_FAULT_INJECTED", stage);
    }
    private static IEnumerable<string> MemberPaths(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).Where(value => value["resource_type"]?.GetValue<string>() == "member").Select(value => value["spec"]?["project_path"]?.GetValue<string>() ?? "");
    private static bool CandidateMember(string path) => Path.IsPathRooted(path) && ServerConfig.IsCandidateOrDaily(path);
    private static Dictionary<string, string> MemberHashes(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).Where(value => value["resource_type"]?.GetValue<string>() == "member").Select(value => value["spec"]?["project_path"]?.GetValue<string>() ?? "").Where(File.Exists).ToDictionary(value => value, QualifiedHash, StringComparer.OrdinalIgnoreCase);
    private static InputsValue Inputs(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!path.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "WORKSPACE_EXTENSION_REQUIRED", path);
        var desired = config.RequireAllowedPath(Required(parameters, "desired_bundle_path"));
        var observed = config.RequireAllowedPath(Required(parameters, "observed_bundle_path"));
        var plan = config.RequireAllowedPath(Required(parameters, "plan_path"));
        if (!File.Exists(Path.Combine(desired, "manifest.json")))
            throw new ApiException(404, "WORKSPACE_DESIRED_BUNDLE_NOT_FOUND", desired);
        if (File.Exists(path) && !File.Exists(Path.Combine(observed, "manifest.json")))
            throw new ApiException(404, "WORKSPACE_OBSERVED_BUNDLE_NOT_FOUND", observed);
        return new(path, desired, observed, plan);
    }
    private static JsonObject Build(InputsValue input) => WorkspacePlanCore.Build(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot, File.Exists(Path.Combine(input.ObservedRoot, "manifest.json")) ? Path.Combine(input.ObservedRoot, "manifest.json") : null, File.Exists(Path.Combine(input.ObservedRoot, "manifest.json")) ? input.ObservedRoot : null, input.Path);
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name); private static string QualifiedHash(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void Stamp(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private sealed record InputsValue(string Path, string DesiredRoot, string ObservedRoot, string PlanPath);
}
