using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>Serial composition of promoted per-surface planners and applies.</summary>
internal static class ProjectConvergenceActions
{
    private static readonly HashSet<string> ExpectedHashActions = ["schematic.sheet_plan.apply", "design.pcb.apply", "design.variant.apply", "design.outjob.apply", "design.draftsman.apply", "design.workspace.apply"];
    private static readonly HashSet<string> AttributedActions = ["library.state.apply", "design.pcb.apply", "design.variant.apply", "design.outjob.apply", "design.draftsman.apply", "design.workspace.apply"];

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.convergence.plan params", "request_path", "plan_path", "receipt_path", "artifact_path");
        JsonFields.Require(parameters, "request_path", "plan_path");
        var config = ServerConfig.Load();
        var requestPath = config.RequireAllowedPath(Required(parameters, "request_path"));
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var request = ProviderDocuments.Read(requestPath);
        var (plan, memberResults) = BuildFresh(client, request, config);
        ProviderDocuments.Write(planPath, plan);
        var receiptPath = OptionalPath(config, parameters, "receipt_path");
        JsonObject? receipt = null;
        if (receiptPath is not null)
        {
            receipt = new JsonObject { { "schema", "org.etch.project-convergence-plan-receipt" }, { "version", ProjectConvergenceCore.Version }, { "status", plan["blockers"]!.AsArray().Count == 0 ? "planned" : "blocked" }, { "plan_hash", plan["content_hash"]!.DeepClone() }, { "request_hash", plan["request_hash"]!.DeepClone() }, { "member_results", memberResults }, { "side_effect_free", true }, { "altium_object_model_serial", true }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
            Stamp(receiptPath, receipt);
        }
        return new
        {
            status = plan["blockers"]!.AsArray().Count == 0 ? "planned" : "blocked",
            plan_path = planPath,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            summary = plan["summary"]?.DeepClone(),
            member_results = memberResults,
            receipt_path = receiptPath,
            receipt_hash = receipt?["content_hash"]?.GetValue<string>(),
            side_effect_free = true,
            altium_object_model_serial = true,
            authority = "explicit dependency graph over existing promoted member planners; no concurrent Altium object-model access"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.convergence.apply params", "request_path", "plan_path", "expected_plan_hash", "approval_path", "attribution_ledger_path", "receipt_path", "rollback_on_failure", "fault_before_member", "artifact_path");
        var config = ServerConfig.Load();
        var requestPath = config.RequireAllowedPath(Required(parameters, "request_path"));
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var expected = Required(parameters, "expected_plan_hash");
        ApprovalAttributionActions.Preflight(parameters);
        var saved = ApprovalInputGuard.Plan(() => SavedPlanInputs.ProjectConvergence(planPath));
        OutputFolders.Prepare(parameters, config, "attribution_ledger_path", "receipt_path", "artifact_path");
        var request = ProviderDocuments.Read(requestPath);
        var (fresh, _) = BuildFresh(client, request, config);
        if (!FileSha256.Matches(expected, saved["content_hash"]?.GetValue<string>()) || !FileSha256.Matches(expected, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "PROJECT_CONVERGENCE_PLAN_STALE", "Saved, freshly reproduced and expected composite plans differ.", new
            {
                expected,
                saved = saved["content_hash"]?.GetValue<string>(),
                fresh = fresh["content_hash"]?.GetValue<string>()
            });
        if (saved["blockers"]!.AsArray().Count != 0)
            throw new ApiException(409, "PROJECT_CONVERGENCE_PLAN_BLOCKED", "Composite plan contains member blockers.", saved["blockers"]?.DeepClone());
        var attribution = ApprovalAttributionActions.Require(parameters, saved);
        var active = saved["active_members"]!.AsArray().OfType<JsonObject>().OrderBy(row => row["sequence"]!.GetValue<int>()).ToArray();
        var memberHashes = active.ToDictionary(row => Required(row, "id"), row => Required(row, "member_plan_hash"), StringComparer.Ordinal);
        var backupRoot = Path.Combine(Path.GetDirectoryName(receiptPath)!, ".project-convergence-backups", Guid.NewGuid().ToString("N"));
        // Capability pre-flight: fail before any backup or member when a member needs the private overlay.
        ReOverlay.RequireActions(active.Select(row => Required(row, "apply_action")));
        var backups = BackupResources(active, backupRoot, config);
        var completed = new JsonArray();
        var failedMember = (string?)null;
        var faultBefore = JsonFields.String(parameters, "fault_before_member");
        var rollbackOnFailure = JsonFields.Bool(parameters, "rollback_on_failure", false);
        using var scope = ApprovalAttributionActions.BeginComposite(attribution, memberHashes);
        try
        {
            foreach (var member in active)
            {
                var id = Required(member, "id");
                failedMember = id;
                if (faultBefore == id)
                    throw new ApiException(422, "PROJECT_CONVERGENCE_FORCED_FAILURE", "Forced composite failure before member " + id);
                var applyParams = member["apply_params"]!.DeepClone().AsObject();
                var hash = Required(member, "member_plan_hash");
                if (ExpectedHashActions.Contains(Required(member, "apply_action")))
                    applyParams["expected_plan_hash"] = hash;
                if (AttributedActions.Contains(Required(member, "apply_action")))
                {
                    applyParams["approval_path"] = Required(parameters, "approval_path");
                    applyParams["attribution_ledger_path"] = Required(parameters, "attribution_ledger_path");
                }
                object result;
                using (ApprovalAttributionActions.BeginCompositeMember(id))
                    result = ManagedActions.Execute(client, Required(member, "apply_action"), JsonSerializer.SerializeToElement(applyParams, JsonOptions.Default));
                var resultNode = JsonSerializer.SerializeToNode(result, JsonOptions.Default) as JsonObject ?? new JsonObject();
                var journalPath = resultNode["journal_path"]?.GetValue<string>() ?? applyParams["journal_path"]?.GetValue<string>();
                var journalComplete = JournalComplete(journalPath, config);
                completed.Add(new JsonObject { { "id", id }, { "member_plan_hash", hash }, { "apply_action", Required(member, "apply_action") }, { "status", "landed" }, { "journal_path", journalPath }, { "journal_complete", journalComplete }, { "result_summary", ApplyResultSummary(resultNode) } });
                failedMember = null;
            }
            var rollbackAvailable = completed.Count == active.Length && completed.OfType<JsonObject>().All(row => row["journal_complete"]?.GetValue<bool>() == true) && backups.Count > 0;
            var receipt = Receipt(saved, "converged", completed, failedMember, backups, rollbackAvailable, false, null);
            ApprovalAttributionActions.Attach(receipt, attribution);
            Stamp(receiptPath, receipt);
            ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "converged",
                plan_hash = expected,
                completed_members = completed,
                empty_members = saved["empty_members"]?.DeepClone(),
                rollback_available = rollbackAvailable,
                backup_root = backupRoot,
                receipt_path = receiptPath,
                receipt_hash = receipt["content_hash"]!.GetValue<string>(),
                authority = "serial existing gated applies; one transaction per member; one exact composite approval"
            };
        }
        catch (Exception error)
        {
            var canRollback = completed.OfType<JsonObject>().All(row => row["journal_complete"]?.GetValue<bool>() == true) && backups.Count > 0;
            var rolledBack = false;
            string? rollbackError = null;
            if (rollbackOnFailure && canRollback)
            {
                try
                {
                    Restore(client, backups);
                    rolledBack = true;
                }
                catch (Exception failure) { rollbackError = failure.Message; }
            }
            var status = rolledBack ? "rolled-back" : completed.Count > 0 ? "partial" : "failed";
            var receipt = Receipt(saved, status, completed, failedMember, backups, canRollback && !rolledBack, rolledBack, error.Message, rollbackError);
            ApprovalAttributionActions.Attach(receipt, attribution);
            Stamp(receiptPath, receipt);
            if (completed.Count > 0 && !rolledBack)
                ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            throw new ApiException(422, rolledBack ? "PROJECT_CONVERGENCE_APPLY_ROLLED_BACK" : "PROJECT_CONVERGENCE_APPLY_STOPPED", "Composite apply stopped at the failed member; no dependent member was executed.", new
            {
                failed_member = failedMember,
                completed_members = completed,
                rollback_available = canRollback && !rolledBack,
                rolled_back = rolledBack,
                rollback_error = rollbackError,
                receipt_path = receiptPath,
                error = error.Message
            });
        }
    }

    private static (JsonObject Plan, JsonArray Results) BuildFresh(IClient client, JsonObject request, ServerConfig config)
    {
        var members = ProjectConvergenceCore.ValidateRequest(request);
        var plans = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var results = new JsonArray();
        ReOverlay.RequireActions(members.Select(row => Required(row, "plan_action")));
        foreach (var member in members)
        {
            var id = Required(member, "id");
            var action = Required(member, "plan_action");
            var output = config.RequireAllowedPath(Required(member, "plan_output_path"));
            foreach (var path in Strings(member, "resource_paths"))
            {
                var allowed = config.RequireAllowedPath(path);
                if (!Candidate(allowed))
                    throw new ApiException(403, "PROJECT_CONVERGENCE_CANDIDATE_REQUIRED", allowed);
            }
            object result;
            try
            {
                result = ManagedActions.Execute(client, action, JsonSerializer.SerializeToElement(member["plan_params"], JsonOptions.Default));
            }
            catch (ApiException error) { throw new ApiException(error.HttpStatus, "PROJECT_CONVERGENCE_MEMBER_PLAN_FAILED", $"Member {id} ({action}) failed: {error.Code}: {error.Message}", new { member_id = id, plan_action = action, cause = new { code = error.Code, message = error.Message, details = error.Details } }); }
            catch (Exception error) { throw new ApiException(422, "PROJECT_CONVERGENCE_MEMBER_PLAN_FAILED", $"Member {id} ({action}) failed: {error.Message}", new { member_id = id, plan_action = action, cause = new { code = error.GetType().Name, message = error.Message } }); }
            var node = JsonSerializer.SerializeToNode(result, JsonOptions.Default) as JsonObject ?? throw new ApiException(422, "PROJECT_CONVERGENCE_MEMBER_RESULT_INVALID", id);
            JsonObject plan;
            if (node["plan"] is JsonObject inline)
            {
                plan = inline.DeepClone().AsObject();
                ProviderDocuments.Write(output, plan);
            }
            else
            {
                if (!File.Exists(output))
                    throw new ApiException(422, "PROJECT_CONVERGENCE_MEMBER_PLAN_MISSING", id, new
                    {
                        output
                    });
                plan = ProviderDocuments.Read(output);
            }
            if (plan["content_hash"]?.GetValue<string>() != node["plan_hash"]?.GetValue<string>())
                throw new ApiException(409, "PROJECT_CONVERGENCE_MEMBER_PLAN_RESULT_MISMATCH", id, new
                {
                    result = node["plan_hash"]?.DeepClone(),
                    document = plan["content_hash"]?.DeepClone()
                });
            plans[id] = plan;
            results.Add(new JsonObject { { "id", id }, { "plan_action", action }, { "plan_hash", plan["content_hash"]?.DeepClone() }, { "result", node } });
        }
        return (ProjectConvergenceCore.Build(request, plans), results);
    }

    private static Dictionary<string, Backup> BackupResources(JsonObject[] active, string root, ServerConfig config)
    {
        var paths = active.SelectMany(row => Strings(row, "resource_paths")).Select(config.RequireAllowedPath).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new Dictionary<string, Backup>(StringComparer.OrdinalIgnoreCase);
        if (paths.Length == 0)
            return result;
        Directory.CreateDirectory(root);
        var index = 0;
        foreach (var path in paths)
        {
            if (!Candidate(path))
                throw new ApiException(403, "PROJECT_CONVERGENCE_CANDIDATE_REQUIRED", path);
            if (Path.GetFullPath(root).StartsWith(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "PROJECT_CONVERGENCE_BACKUP_RECURSION", path);
            var kind = File.Exists(path) ? "file" : Directory.Exists(path) ? "directory" : "missing";
            var backup = Path.Combine(root, (index++).ToString("D4") + ".bak");
            string? hash = null;
            if (kind == "file")
            {
                { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
                hash = Hash(path);
            }
            else if (kind == "directory")
            {
                CopyDirectory(path, backup);
                hash = HashDirectory(path);
            }
            result[path] = new Backup(path, backup, kind, hash);
        }
        return result;
    }
    private static void Restore(IClient client, Dictionary<string, Backup> backups)
    {
        foreach (var item in backups.Values.Reverse())
        {
            var document = IClientHelper.GetDocumentByPath(client, item.Path);
            if (document is not null)
            {
                document.SetModified(false);
                IClientHelper.CloseDocument(client, document);
            }
            if (item.Kind == "file")
            {
                if (Directory.Exists(item.Path))
                    Directory.Delete(item.Path, true);
                File.Copy(item.BackupPath, item.Path, true);
                if (Hash(item.Path) != item.Sha256)
                    throw new IOException("Composite rollback hash mismatch: " + item.Path);
            }
            else if (item.Kind == "directory")
            {
                if (File.Exists(item.Path))
                    File.Delete(item.Path);
                if (Directory.Exists(item.Path))
                    Directory.Delete(item.Path, true);
                CopyDirectory(item.BackupPath, item.Path);
                if (HashDirectory(item.Path) != item.Sha256)
                    throw new IOException("Composite rollback directory hash mismatch: " + item.Path);
            }
            else
            {
                if (File.Exists(item.Path))
                    File.Delete(item.Path);
                if (Directory.Exists(item.Path))
                    Directory.Delete(item.Path, true);
            }
        }
    }
    private static bool JournalComplete(string? path, ServerConfig config)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        path = config.RequireAllowedPath(path);
        if (!File.Exists(path))
            return false;
        var value = ProviderDocuments.Read(path);
        return value["status"]?.GetValue<string>() is "complete" or "converged";
    }
    // Member actions may return rich native inspection payloads containing
    // advisory floating-point millimetre values. Those payloads belong in the
    // member receipt; the IR-v2 composite receipt binds only deterministic
    // scalar identities so its hash never ingests non-canonical native data.
    private static JsonObject ApplyResultSummary(JsonObject result)
    {
        var summary = new JsonObject();
        foreach (var name in new[] { "status", "path", "plan_hash", "receipt_path", "receipt_hash", "journal_path", "native_sha256", "native_sha256_after", "output_sha256", "state_hash", "content_hash" })
            if (result[name] is JsonValue value && value.TryGetValue<string>(out var text))
                summary[name] = text;
        foreach (var name in new[] { "approval_attributed", "source_unchanged", "empty" })
            if (result[name] is JsonValue value && value.TryGetValue<bool>(out var flag))
                summary[name] = flag;
        return summary;
    }
    private static JsonObject Receipt(JsonObject plan, string status, JsonArray completed, string? failed, Dictionary<string, Backup> backups, bool rollbackAvailable, bool rolledBack, string? error, string? rollbackError = null)
    {
        var receipt = new JsonObject { { "schema", ProjectConvergenceCore.ReceiptSchema }, { "version", ProjectConvergenceCore.Version }, { "status", status }, { "plan_hash", plan["content_hash"]!.DeepClone() }, { "project_id", plan["project_id"]!.DeepClone() }, { "completed_members", completed.DeepClone() }, { "empty_members", plan["empty_members"]!.DeepClone() }, { "failed_member", failed }, { "rollback_available", rollbackAvailable }, { "rolled_back", rolledBack }, { "backups", new JsonArray(backups.Values.Select(value => (JsonNode?)new JsonObject { { "path", value.Path }, { "backup_path", value.BackupPath }, { "kind", value.Kind }, { "sha256", value.Sha256 } }).ToArray()) }, { "error", error }, { "rollback_error", rollbackError }, { "completed_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        return receipt;
    }
    // Anchored at a work root (EtchPaths.HasRootSegment): a segment merely named like "candidate" or "canary" is not one.
    private static bool Candidate(string path) => EtchPaths.HasRootSegment(Path.GetFullPath(path), "canaries");
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string HashDirectory(string path)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(path, file).Replace('\\', '/');
            var name = System.Text.Encoding.UTF8.GetBytes(relative + "\n");
            hash.AppendData(name);
            using var stream = File.OpenRead(file);
            var buffer = new byte[131072];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }
    private static IEnumerable<string> Strings(JsonObject value, string name) => value[name]!.AsArray().Select(node => node!.GetValue<string>());
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string? OptionalPath(ServerConfig config, JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? config.RequireAllowedPath(field.GetString()!) : null;
    private static void Stamp(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = DesignMerkle.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private sealed record Backup(string Path, string BackupPath, string Kind, string? Sha256);
}
