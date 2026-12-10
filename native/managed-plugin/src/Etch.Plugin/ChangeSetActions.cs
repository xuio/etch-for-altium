using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>All-or-nothing coordinator for already-promoted typed actions.</summary>
internal static class ChangeSetActions
{
    private static readonly HashSet<string> AllowedChildren =
    [
        "library.apply", "library.transfer.apply", "schematic.apply", "schematic.document.set-sheet", "schematic.block.apply", "harness.apply",
        "pcb.impedance.apply", "pcb.stackup.apply", "pcb.rules.apply", "pcb.board_shape.apply", "pcb.cutouts.apply", "pcb.room.apply", "pcb.grids.apply", "variant.apply", "project.parameters.apply", "bom.apply",
        "project.compile", "project.compile_diagnostics", "pcb.drc",
    ];
    private static readonly HashSet<string> AllowedResourceKinds =
    [
        "SchDoc", "PcbDoc", "SchLib", "PcbLib", "LibPkg", "IntLib", "OutJob", "PrjPcb", "MbsDoc", "MbaDoc", "Harness",
    ];

    internal static object Plan(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("change_set.plan");
        JsonFields.Only(parameters, "change_set.plan params", "change_set");
        var changeSet = RequireChangeSet(parameters);
        // Capability pre-flight before any backup or step (public builds lack overlay-only actions).
        ReOverlay.RequireActions(ReadOperations(changeSet).Select(operation => operation.action));
        var resources = ReadResources(client, changeSet, requireCurrentHash: true);
        var operations = ReadOperations(changeSet);
        ValidateBindings(resources, operations);
        var conflicts = resources.Where(value => value.modified).Select(value => (object)new { resource = value.id, code = "unsaved-document-changes" }).ToList();
        var order = TopologicalOrder(operations);
        var plan = new
        {
            schema = "org.etch.native-change-set-plan",
            version = "1.0.0",
            change_set_id = RequiredString(changeSet, "change_set_id"),
            resources = resources.Select(value => new { value.id, value.kind, value.path, value.sha256, value.modified }).ToArray(),
            operations = order.Select((value, index) => new { sequence = index, value.id, value.action, value.resources, value.depends_on, @params = value.parameters }).ToArray(),
            conflicts,
            applicable = conflicts.Count == 0,
            commit_policy = "backup-all-execute-save-close-reopen-verify-or-restore-all",
            desired_hash = HashJson(changeSet)
        };
        return new
        {
            plan,
            plan_hash = HashJson(JsonSerializer.SerializeToElement(plan, JsonOptions.Default)),
            authority = "managed SDK document state and SHA-256"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("change_set.apply");
        JsonFields.Only(parameters, "change_set.apply params", "change_set", "expected_plan_hash");
        var expectedPlan = RequiredString(parameters, "expected_plan_hash");
        var planned = Plan(client, JsonSerializer.SerializeToElement(new
        {
            change_set = RequireChangeSet(parameters)
        }, JsonOptions.Default));
        var planElement = JsonSerializer.SerializeToElement(planned, JsonOptions.Default);
        var actualPlan = planElement.GetProperty("plan_hash").GetString()!;
        if (FileSha256.Bare(expectedPlan).Length != 64 || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(FileSha256.Bare(expectedPlan)), System.Text.Encoding.ASCII.GetBytes(FileSha256.Bare(actualPlan))))
            throw new ApiException(409, "CHANGE_SET_PLAN_STALE", "Native change-set plan no longer matches.", new
            {
                expected = expectedPlan,
                actual = actualPlan
            });
        var changeSet = RequireChangeSet(parameters);
        // Capability pre-flight before any backup or step (public builds lack overlay-only actions).
        ReOverlay.RequireActions(ReadOperations(changeSet).Select(operation => operation.action));
        var resources = ReadResources(client, changeSet, requireCurrentHash: true);
        if (resources.Any(value => value.modified))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Every change-set resource must be saved before apply.");
        var root = Path.Combine(Path.GetDirectoryName(resources[0].path)!, EtchSidecars.ChangeSets, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var backups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<object>();
        string phase = "backup";
        JobProgress.Phase("Backing up the change set resources");
        string? current = null;
        Dictionary<string, string> committedHashes;
        try
        {
            foreach (var resource in resources)
            {
                var backup = Path.Combine(root, resource.id + Path.GetExtension(resource.path) + ".bak");
                { File.Copy(resource.path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(resource.path, backup); }
                backups[resource.path] = backup;
            }
            phase = "execute";
            var ordered = TopologicalOrder(ReadOperations(changeSet)).ToList();
            using (var batch = JobProgress.Batch())
            foreach (var operation in ordered)
            {
                batch.Step(results.Count, ordered.Count, operation.action);
                current = operation.id;
                var capability = CapabilityCatalog.Find(operation.action) ?? throw new ApiException(404, "UNKNOWN_ACTION", operation.action);
                if (!capability.Maturity.StartsWith("available", StringComparison.Ordinal))
                    throw new ApiException(409, "CAPABILITY_NOT_PROMOTED", operation.action, capability);
                var started = System.Diagnostics.Stopwatch.StartNew();
                var result = ManagedActions.Execute(client, operation.action, operation.parameters);
                started.Stop();
                results.Add(new
                {
                    operation = operation.id,
                    operation.action,
                    status = "succeeded",
                    elapsed_ms = Math.Round(started.Elapsed.TotalMilliseconds, 3),
                    result
                });
            }
            phase = "close-reopen-verify";
            JobProgress.Phase("Closing, reopening and verifying");
            committedHashes = resources.ToDictionary(value => value.path, value => HashFile(value.path), StringComparer.OrdinalIgnoreCase);
            foreach (var resource in resources)
            {
                // A document the user had open whose kind etch cannot reopen stays open (only its file hash is checked).
                if (!ChangeSetEndCore.KeepOpenThroughVerify(resource.open, resource.kind))
                    Close(client, resource.path);
                if (ChangeSetEndCore.NativeReadback(resource.kind))
                {
                    var server = resource.kind.StartsWith("Sch", StringComparison.Ordinal) ? "SCH" : "PCB";
                    if (IClientHelper.OpenDocument(client, server, resource.path) is null)
                        throw new ApiException(422, "CHANGE_SET_REOPEN_FAILED", resource.path);
                }
                var reopenedHash = HashFile(resource.path);
                if (!reopenedHash.Equals(committedHashes[resource.path], StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(422, "CHANGE_SET_REOPEN_HASH_MISMATCH", resource.path, new
                    {
                        expected = committedHashes[resource.path],
                        actual = reopenedHash
                    });
            }
        }
        catch (Exception applyError)
        {
            var rollbackErrors = new List<object>();
            foreach (var resource in resources)
            {
                try
                {
                    Close(client, resource.path);
                    if (backups.TryGetValue(resource.path, out var backup))
                    {
                        File.Copy(backup, resource.path, true);
                        if (HashFile(resource.path) != resource.sha256)
                            throw new IOException("restored hash mismatch");
                    }
                }
                catch (Exception ex) { rollbackErrors.Add(new { resource = resource.id, error = ex.Message }); }
            }
            // Documents the user had open are open again on the restored file; the ones the apply opened stay closed.
            var rolledBackStates = resources.Select(resource => EndResource(client, resource, resource.sha256, rolledBack: true)).ToArray();
            if (rollbackErrors.Count > 0)
                throw new ApiException(500, "CHANGE_SET_ROLLBACK_FAILED", "Apply and rollback failed.", new
                {
                    phase,
                    operation = current,
                    apply_error = applyError.Message,
                    rollback_errors = rollbackErrors,
                    documents = rolledBackStates
                });
            throw new ApiException(422, "CHANGE_SET_APPLY_ROLLED_BACK", "The complete change set was restored.", new
            {
                phase,
                operation = current,
                error = applyError.Message,
                backup_root = root,
                documents = rolledBackStates
            });
        }
        // Committed and verified: the end step never undoes the write; a failure is reported per document.
        var documentStates = resources.Select(resource => EndResource(client, resource, committedHashes[resource.path], rolledBack: false)).ToArray();
        return new
            {
                status = "applied",
                change_set_id = RequiredString(changeSet, "change_set_id"),
                plan_hash = actualPlan,
                operations = results,
                resources = resources.Select(value => new { value.id, value.path, input_sha256 = value.sha256, output_sha256 = committedHashes[value.path] }).ToArray(),
                documents = documentStates,
                backup_root = root,
                authority = "managed SDK actions with all-resource file rollback"
            };
    }

    private static JsonElement RequireChangeSet(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("change_set", out var value) || value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "CHANGE_SET_REQUIRED", "change_set must be an object.");
        JsonFields.Only(value, "change_set", "schema", "version", "change_set_id", "resources", "operations", "required_gates");
        if (JsonFields.String(value, "schema") != "org.etch.change-set" || JsonFields.String(value, "version") != "1.0.0")
            throw new ApiException(400, "CHANGE_SET_SCHEMA", "Unsupported change-set schema/version.");
        RequiredString(value, "change_set_id");
        return value;
    }

    private static Resource[] ReadResources(IClient client, JsonElement changeSet, bool requireCurrentHash)
    {
        if (!changeSet.TryGetProperty("resources", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0)
            throw new ApiException(400, "CHANGE_SET_RESOURCES_REQUIRED", "resources must be non-empty.");
        var config = ServerConfig.Load();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<Resource>();
        foreach (var value in values.EnumerateArray())
        {
            JsonFields.Only(value, "change-set resource", "id", "kind", "path", "expected_sha256");
            var id = RequiredString(value, "id");
            if (!ids.Add(id))
                throw new ApiException(400, "DUPLICATE_RESOURCE_ID", id);
            var path = config.RequireAllowedPath(RequiredString(value, "path"));
            if (!paths.Add(path))
                throw new ApiException(400, "DUPLICATE_RESOURCE_PATH", path);
            if (!File.Exists(path))
                throw new ApiException(404, "RESOURCE_NOT_FOUND", path);
            var kind = RequiredString(value, "kind");
            if (!AllowedResourceKinds.Contains(kind))
                throw new ApiException(400, "CHANGE_SET_RESOURCE_KIND_NOT_SUPPORTED", kind);
            var expected = RequiredString(value, "expected_sha256");
            if (expected.Length != 64 || expected.Any(value => !Uri.IsHexDigit(value)))
                throw new ApiException(400, "SHA256_REQUIRED", id);
            var actual = HashFile(path);
            if (requireCurrentHash && !FileSha256.Matches(expected, actual))
                throw new ApiException(409, "NATIVE_STATE_STALE", path, new
                {
                    expected,
                    actual
                });
            var document = IClientHelper.GetDocumentByPath(client, path);
            result.Add(new Resource(id, kind, path, actual, document?.GetModified() ?? false, document is not null));
        }
        return [.. result];
    }

    private static Operation[] ReadOperations(JsonElement changeSet)
    {
        if (!changeSet.TryGetProperty("operations", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0)
            throw new ApiException(400, "CHANGE_SET_OPERATIONS_REQUIRED", "operations must be non-empty.");
        var result = new List<Operation>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values.EnumerateArray())
        {
            JsonFields.Only(value, "change-set operation", "id", "action", "resources", "depends_on", "params", "risk");
            var id = RequiredString(value, "id");
            if (!ids.Add(id))
                throw new ApiException(400, "DUPLICATE_OPERATION_ID", id);
            var action = RequiredString(value, "action");
            if (!AllowedChildren.Contains(action))
                throw new ApiException(409, "CHANGE_SET_ACTION_NOT_PROMOTED", action);
            var resources = StringArray(value, "resources", false);
            var depends = StringArray(value, "depends_on", true);
            var parameters = value.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
            result.Add(new Operation(id, action, resources, depends, parameters));
        }
        if (result.SelectMany(value => value.depends_on).Any(value => !ids.Contains(value)))
            throw new ApiException(400, "UNKNOWN_OPERATION_DEPENDENCY", "depends_on references an unknown operation.");
        return [.. result];
    }

    private static Operation[] TopologicalOrder(Operation[] operations)
    {
        var pending = operations.ToDictionary(value => value.id, StringComparer.Ordinal);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Operation>();
        while (pending.Count > 0)
        {
            var ready = pending.Values.Where(value => value.depends_on.All(emitted.Contains)).OrderBy(value => value.id, StringComparer.Ordinal).ToArray();
            if (ready.Length == 0)
                throw new ApiException(400, "CHANGE_SET_DEPENDENCY_CYCLE", "operations contain a dependency cycle.");
            foreach (var value in ready)
            {
                result.Add(value);
                emitted.Add(value.id);
                pending.Remove(value.id);
            }
        }
        return [.. result];
    }
    private static void ValidateBindings(Resource[] resources, Operation[] operations)
    {
        var byId = resources.ToDictionary(value => value.id, StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            foreach (var id in operation.resources)
                if (!byId.ContainsKey(id))
                    throw new ApiException(400, "UNKNOWN_OPERATION_RESOURCE", $"{operation.id}:{id}");
            var allowed = operation.resources.Select(id => byId[id].path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var bound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in operation.parameters.EnumerateObject())
            {
                if (property.Name is not ("path" or "source_path" or "destination_path" or "project_path" or "pcb_path" or "output_path") || property.Value.ValueKind != JsonValueKind.String)
                    continue;
                var path = ServerConfig.Load().RequireAllowedPath(property.Value.GetString()!);
                if (!allowed.Contains(path))
                    throw new ApiException(409, "CHANGE_SET_PATH_NOT_DECLARED", $"{operation.id}.{property.Name}", new
                    {
                        path,
                        resources = allowed
                    });
                bound.Add(path);
            }
            if (bound.Count == 0)
                throw new ApiException(400, "CHANGE_SET_OPERATION_UNBOUND", $"{operation.id} does not bind a declared resource path in params.");
        }
    }

    private static string[] StringArray(JsonElement value, string name, bool allowEmpty)
    {
        if (!value.TryGetProperty(name, out var array))
            return allowEmpty ? [] : throw new ApiException(400, "ARRAY_REQUIRED", name);
        if (array.ValueKind != JsonValueKind.Array || (!allowEmpty && array.GetArrayLength() == 0))
            throw new ApiException(400, "ARRAY_REQUIRED", name);
        var result = array.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "STRING_REQUIRED", name)).ToArray();
        if (result.Distinct(StringComparer.Ordinal).Count() != result.Length)
            throw new ApiException(400, "DUPLICATE_ARRAY_ITEM", name);
        return result;
    }
    /// <summary>The end of a change set for one resource (ChangeSetEndCore.Decide): a document the user had open is open
    /// again (reopened when the end found it closed), one the apply opened is closed. A modified flag Altium sets while
    /// reopening is cleared only while the file on disk is the expected one (committed, or restored after a rollback).
    /// Never throws: a failure is reported as the resource's state.</summary>
    private static object EndResource(IClient client, Resource resource, string expectedHash, bool rolledBack)
    {
        var decision = ChangeSetEndCore.Decide(resource.open, resource.kind, rolledBack);
        var flagCleared = false;
        var step = ChangeSetEndCore.EndFailed;
        try
        {
            var document = IClientHelper.GetDocumentByPath(client, resource.path);
            if (decision.Reopen && document is null)
            {
                step = ChangeSetEndCore.ReopenFailed;
                document = IClientHelper.OpenDocument(client, decision.OpenKind!, resource.path);
                if (document is null)
                    return EndReport(resource, ChangeSetEndCore.ReopenFailed, flagCleared, "open returned no document");
            }
            step = ChangeSetEndCore.EndFailed;
            if (document is not null && document.GetModified() && FileSha256.Matches(expectedHash, HashFile(resource.path)))
            {
                document.SetModified(false);
                flagCleared = !document.GetModified();
            }
            if (decision.Close && document is not null)
            {
                step = ChangeSetEndCore.CloseFailed;
                Close(client, resource.path);
                step = ChangeSetEndCore.EndFailed;
            }
            var state = decision.UnavailableState is { } unavailable && document is null ? unavailable
                : ChangeSetEndCore.State(resource.open, document is not null, document?.GetModified() ?? false);
            return EndReport(resource, state, flagCleared, null);
        }
        catch (Exception error)
        {
            // The step that threw: reopen, close, or any other end step (hash, flag read/clear).
            return EndReport(resource, step, flagCleared, error.Message);
        }
    }

    private static object EndReport(Resource resource, string state, bool flagCleared, string? error) =>
        new { resource.id, resource.path, resource.kind, open_before_apply = resource.open, state, reopen_flag_cleared = flagCleared, error };

    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private static string HashJson(JsonElement value) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions.Default)))).ToLowerInvariant();
    private sealed record Resource(string id, string kind, string path, string sha256, bool modified, bool open);
    private sealed record Operation(string id, string action, string[] resources, string[] depends_on, JsonElement parameters);
}

