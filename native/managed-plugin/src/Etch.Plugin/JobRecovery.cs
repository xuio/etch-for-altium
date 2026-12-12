using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;

namespace Etch.Plugin;

internal static class JobJournal
{
    private static readonly string Root = Path.Combine(ServerConfig.Root, "jobs");
    private static readonly object Gate = new();
    internal static object StartupRecovery { get; private set; } = new { interrupted = Array.Empty<string>(), restart_rollback = Array.Empty<object>(), stale_document_locks = Array.Empty<object>() };

    internal static void Initialize()
    {
        Directory.CreateDirectory(Root);
        var interrupted = new List<string>();
        var rollbacks = new List<object>();
        lock (Gate)
            foreach (var path in Directory.EnumerateFiles(Root, "*.json"))
            {
                try
                {
                    var node = JsonNode.Parse(File.ReadAllText(path))?.AsObject();
                    var status = node?["status"]?.GetValue<string>();
                    if (status is not ("queued" or "running"))
                        continue;
                    node!["status"] = "interrupted";
                    node["completed_utc"] = DateTimeOffset.UtcNow;
                    node["recovery_reason"] = "Altium host restarted before a terminal receipt was written";
                    var id = Path.GetFileNameWithoutExtension(path);
                    if (RestoreAfterRestart(id) is { } rollback)
                    {
                        node["restart_rollback"] = rollback;
                        var summary = Etch.ProviderData.RestartRollbackCore.Summary(rollback);
                        rollbacks.Add(new { job_id = id, status = summary["status"]!.GetValue<string>(), reason = summary["reason"]?.GetValue<string>(), restored_paths = summary["restored_paths"]!.DeepClone() });
                        if (rollback["status"]!.GetValue<string>() == "needs_attention")
                            node["error"] = JsonSerializer.SerializeToNode(new ApiError("JOB_RESTART_ROLLBACK_NEEDS_ATTENTION",
                                "The host restarted during this job; files it had written could not be restored safely and were left as found.",
                                new { files = rollback["files"]!.DeepClone() }), JsonOptions.Default);
                    }
                    WriteAtomic(path, node);
                    interrupted.Add(Path.GetFileNameWithoutExtension(path));
                }
                catch (Exception ex) { AutomationModule.WriteDiagnostic("job-journal-recovery-error", path + Environment.NewLine + ex); }
            }
        var stale = DocumentLease.RecoverStale();
        StartupRecovery = new
        {
            interrupted = interrupted.ToArray(),
            restart_rollback = rollbacks.ToArray(),
            stale_document_locks = stale
        };
    }

    /// <summary>Bind (null: unbind) the restart-rollback recorder to the running job: each native save an action records
    /// goes into the job's ledger (JOURNAL-NO-RESTART-ROLLBACK).</summary>
    internal static void AttachRollback(string? jobId)
    {
        if (jobId is null)
        {
            Etch.ProviderData.RestartRollbackCore.Attach(null);
            return;
        }
        var ledger = RollbackLedgerPath(jobId);
        Etch.ProviderData.RestartRollbackCore.Attach((path, backup, pre, post) =>
        {
            lock (Gate)
                Etch.ProviderData.RestartRollbackCore.Append(ledger, new(path, backup, pre, post));
        });
    }

    /// <summary>The job reached a terminal status: its ledger is no longer a restart-rollback candidate.</summary>
    internal static void ClearRollback(string jobId)
    {
        try { lock (Gate) File.Delete(RollbackLedgerPath(jobId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AutomationModule.WriteDiagnostic("job-rollback-clear-error", jobId + Environment.NewLine + ex); }
    }

    private static JsonObject? RestoreAfterRestart(string jobId)
    {
        var ledger = RollbackLedgerPath(jobId);
        if (!File.Exists(ledger))
            return null;
        JsonObject result;
        try { result = Etch.ProviderData.RestartRollbackCore.Restore(ledger); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            result = new JsonObject { { "status", "needs_attention" }, { "files", new JsonArray() }, { "error", ex.Message }, { "ledger", ledger } };
        }
        if (result["status"]!.GetValue<string>() != "needs_attention")
            File.Delete(ledger);   // a flagged ledger stays for the operator
        return result;
    }

    private static string RollbackLedgerPath(string jobId) => Path.Combine(Root, jobId + ".rollback-ledger");

    internal static string RequestHash(string action, JsonElement parameters) => Hash(Encoding.UTF8.GetBytes(action + "\n" + JsonSerializer.Serialize(parameters, JsonOptions.Default)));
    internal static void Persist(ManagedJob job, string? statusOverride = null)
    {
        var resultBytes = job.Result is null ? null : JsonSerializer.SerializeToUtf8Bytes(job.Result, JsonOptions.Default);
        var messages = job.Messages;
        var payload = new
        {
            schema = "org.etch.altium-managed-job",
            version = "1.0.0",
            job_id = job.Id,
            source_job_id = job.SourceJobId,
            action = job.Action,
            params_value = job.Params,
            params_sha256 = job.RequestSha256,
            idempotency_key = job.IdempotencyKey,
            status = statusOverride ?? job.Status,
            created_utc = job.CreatedUtc,
            started_utc = job.StartedUtc,
            completed_utc = job.CompletedUtc,
            result_bytes = job.ResultBytes,
            result_sha256 = resultBytes is null ? null : Hash(resultBytes),
            error = job.Error,
            held_release = job.HeldRelease,   // HELDREPLY1 (DIRTYFIXLIVE11B Flag 2): the stored record = the direct reply
            message_summary = messages is null ? null : new
            {
                before = messages.Before.TotalCount,
                after = messages.After.TotalCount,
                added = messages.Delta.AddedCount,
                removed = messages.Delta.RemovedCount,
                new_errors = messages.Delta.NewErrors.Count,
                new_warnings = messages.Delta.NewWarnings.Count,
                requires_attention = messages.Delta.RequiresAttention
            },
            artifacts = JobArtifacts.List(job),
            resource_budget = job.ResourceBudget,
            lifecycle_preflight = job.LifecyclePreflight,
            lifecycle_report = job.LifecycleReport,
            cancellation_requested = job.CancellationRequested,
            timings_ms = job.TimingsMs,
            authority = "atomic host journal; exact action and params retained for explicit replay; native completion is never inferred after a crash"
        };
        lock (Gate)
            WriteAtomic(PathFor(job.Id), payload);
    }

    internal static JobRequest ReplayRequest(string id, string idempotencyKey)
    {
        var path = PathFor(id);
        if (!File.Exists(path))
            throw new ApiException(404, "JOB_JOURNAL_NOT_FOUND", id);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var status = root.GetProperty("status").GetString();
        if (status is "queued" or "running")
            throw new ApiException(409, "JOB_NOT_TERMINAL", "Only terminal or interrupted jobs can be replayed.");
        var action = root.GetProperty("action").GetString() ?? throw new ApiException(409, "JOB_JOURNAL_INVALID", "action missing");
        var parameters = root.GetProperty("params_value").Clone();
        var expected = root.GetProperty("params_sha256").GetString();
        var actual = RequestHash(action, parameters);
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new ApiException(409, "JOB_JOURNAL_HASH_MISMATCH", "Stored action/params no longer match the immutable request hash.");
        return new(action, parameters, idempotencyKey);
    }

    internal static JobArtifact[] Artifacts(string id)
    {
        var path = PathFor(id);
        if (!File.Exists(path))
            throw new ApiException(404, "JOB_JOURNAL_NOT_FOUND", id);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("artifacts", out var value) || value.ValueKind != JsonValueKind.Array)
            return [];
        var artifacts = value.Deserialize<JobArtifact[]>(JsonOptions.Default) ?? [];
        return artifacts.Select(item => item with { Exists = File.Exists(item.Path) }).ToArray();
    }

    internal static object PublicJob(string id)
    {
        var path = PathFor(id);
        if (!File.Exists(path))
            throw new ApiException(404, "JOB_NOT_FOUND", $"Job not found: {id}");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        JsonElement? Optional(string name) => root.TryGetProperty(name, out var value) ? value.Clone() : null;
        return new
        {
            id = root.GetProperty("job_id").GetString(),
            action = root.GetProperty("action").GetString(),
            @params = root.GetProperty("params_value").Clone(),
            requestSha256 = root.GetProperty("params_sha256").GetString(),
            idempotencyKey = Optional("idempotency_key"),
            sourceJobId = Optional("source_job_id"),
            status = root.GetProperty("status").GetString(),
            createdUtc = Optional("created_utc"),
            startedUtc = Optional("started_utc"),
            completedUtc = Optional("completed_utc"),
            error = Optional("error"),
            held_release = Optional("held_release"),   // HELDREPLY1: as PublicJob/CompactJob of a live job
            lifecycleReport = Optional("lifecycle_report"),
            recoveryReason = Optional("recovery_reason"),
            // JOB-RB-VIEW1: the restart-rollback outcome of an interrupted job ({status, reason, restored_paths}), as /v1/recovery lists it.
            restart_rollback = root.TryGetProperty("restart_rollback", out var rollback) && rollback.ValueKind == JsonValueKind.Object
                ? Etch.ProviderData.RestartRollbackCore.Summary(JsonNode.Parse(rollback.GetRawText())!.AsObject())
                : null,
            durable_journal = true
        };
    }

    private static string PathFor(string id) => Path.Combine(Root, id + ".json");
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void WriteAtomic(string path, object value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions.Indented));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

internal sealed class DocumentLease : IDisposable
{
    private static readonly string Root = Path.Combine(ServerConfig.Root, "document-locks");
    private readonly string _jobId; private readonly List<string> _manifests = [];
    private readonly List<FileStream> _resourceHandles = [];
    private DocumentLease(string jobId)
    {
        _jobId = jobId;
    }

    internal static DocumentLease Acquire(ManagedJob job, bool mutating)
    {
        Directory.CreateDirectory(Root);
        var lease = new DocumentLease(job.Id);
        try
        {
            foreach (var path in Paths(job.Params, job.Action).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
            {
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).ToLowerInvariant();
                // Journals/manifests are instance-local, but document ownership is not.
                // A durable OS handle prevents two instances from touching the same declared file.
                var sharedRoot = Path.Combine(InstanceConfiguration.BaseRoot, "instance-resource-locks");
                Directory.CreateDirectory(sharedRoot);
                try { lease._resourceHandles.Add(new FileStream(Path.Combine(sharedRoot, hash + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
                catch (IOException) { throw new ApiException(409, "DOCUMENT_LOCKED", "Another instance owns the declared document: " + path); }
                var manifest = Path.Combine(Root, hash + ".json");
                if (File.Exists(manifest))
                {
                    var owner = ReadOwner(manifest);
                    if (owner.pid > 0 && Alive(owner.pid))
                    {
                        DocumentLifecycle.Publish("health.lifecycle.locked", job.Id, new
                        {
                            owner_job_id = owner.job,
                            owner_process_id = owner.pid,
                            resource_hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).ToLowerInvariant()
                        });
                        throw new ApiException(409, "DOCUMENT_LOCKED", $"Document is leased by job {owner.job}: {path}", owner);
                    }
                    File.Delete(manifest);
                }
                using (var stream = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    JsonSerializer.Serialize(stream, new
                    {
                        schema = "org.etch.altium-document-lease",
                        version = "1.1.0",
                        path,
                        job_id = job.Id,
                        process_id = Environment.ProcessId,
                        mode = mutating ? "exclusive-write" : "serial-read",
                        created_utc = DateTimeOffset.UtcNow
                    }, JsonOptions.Indented);
                lease._manifests.Add(manifest);
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal static object[] RecoverStale()
    {
        Directory.CreateDirectory(Root);
        var recovered = new List<object>();
        foreach (var manifest in Directory.EnumerateFiles(Root, "*.json"))
            try
            {
                var owner = ReadOwner(manifest);
                if (owner.pid > 0 && Alive(owner.pid))
                    continue;
                File.Delete(manifest);
                recovered.Add(new
                {
                    manifest,
                    owner.job,
                    owner.path,
                    owner.pid
                });
            }
            catch (Exception ex)
            {
                string? quarantine = null;
                try
                {
                    quarantine = manifest + ".corrupt." + Guid.NewGuid().ToString("N");
                    File.Move(manifest, quarantine);
                }
                catch (Exception move) { recovered.Add(new { manifest, error = ex.Message, quarantine_error = move.Message }); continue; }
                recovered.Add(new
                {
                    manifest,
                    error = ex.Message,
                    quarantined_as = quarantine,
                    recovered = true
                });
            }
        return recovered.ToArray();
    }

    /// <summary>The declared document paths of a job's parameters (fields naming a path, project or document), each through
    /// the allowed-roots guard. A project-relative output folder of <paramref name="action"/>
    /// (<see cref="Etch.ProviderData.OutputFolderCore.LeftToAction"/>) is left to the action, which resolves it against
    /// the project folder first.</summary>
    /// <summary>The allowed-root-checked document paths of a job's params (lease targets). Only keys the action
    /// catalogue declares as file paths are checked (<see cref="Etch.ProviderData.DeclaredPathKeys"/>), so a nested
    /// plan field such as <c>source_hierarchical_path</c> ("Top\CH2") is data, not a path.</summary>
    internal static IEnumerable<string> Paths(JsonElement value, string? action = null, string? key = null) =>
        Etch.ProviderData.DeclaredPathKeys.GuardedPaths(value, action, key, supplied => ServerConfig.Load().RequireAllowedPath(supplied));
    private static (int pid, string? job, string? path) ReadOwner(string manifest)
    {
        using var value = JsonDocument.Parse(File.ReadAllText(manifest));
        var root = value.RootElement;
        return (root.TryGetProperty("process_id", out var pid) ? pid.GetInt32() : -1, root.TryGetProperty("job_id", out var job) ? job.GetString() : null, root.TryGetProperty("path", out var path) ? path.GetString() : null);
    }
    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch { return false; }
    }
    public void Dispose()
    {
        foreach (var manifest in _manifests)
            try
            {
                if (File.Exists(manifest) && ReadOwner(manifest).job == _jobId)
                    File.Delete(manifest);
            }
            catch { }
        _manifests.Clear();
        foreach (var handle in _resourceHandles) handle.Dispose();
        _resourceHandles.Clear();
    }
}
