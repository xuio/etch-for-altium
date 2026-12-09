using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Restart rollback for a job the host restart interrupted (JOURNAL-NO-RESTART-ROLLBACK). A writing action records each
/// native save it made (<see cref="Record"/>: file, its byte backup, the hash before and the hash it wrote) in the running
/// job's ledger; the host clears the ledger when the job reaches a terminal status (the action's own rollback, if any,
/// has run by then). At host start, for a job that ends "interrupted", <see cref="Restore"/> walks the ledger newest
/// first and restores a file from its backup ONLY while the file still has the recorded post-write hash and the backup
/// still has the recorded pre-write hash. Anything else (changed since, backup missing or different) is left untouched
/// and reported needs_attention: a file someone else changed is never overwritten.
/// </summary>
public static class RestartRollbackCore
{
    public sealed record Entry(string Path, string Backup, string? PreSha256, string PostSha256);

    private static Action<string, string, string?, string>? _recorder;

    /// <summary>Attach (null: detach) the running job's recorder. Called by the host (and the worker's entry) only.</summary>
    public static void Attach(Action<string, string, string?, string>? recorder) => Volatile.Write(ref _recorder, recorder);
    public static Action<string, string, string?, string>? Current => Volatile.Read(ref _recorder);

    /// <summary>A native save of <paramref name="path"/> completed; <paramref name="backup"/> holds the bytes before it.
    /// No job attached: a no-op. Never throws (the write it describes already succeeded).</summary>
    public static void Record(string path, string backup, string? preSha256, string postSha256)
    {
        try { Current?.Invoke(path, backup, preSha256, postSha256); }
        catch (Exception) { }
    }

    public static void Append(string ledgerPath, Entry entry)
    {
        var ledger = File.Exists(ledgerPath) ? JsonNode.Parse(File.ReadAllText(ledgerPath))!.AsObject() : new JsonObject { { "schema", "org.etch.job-restart-rollback-ledger" }, { "version", "1.0.0" }, { "entries", new JsonArray() } };
        ledger["entries"]!.AsArray().Add(new JsonObject { { "path", entry.Path }, { "backup", entry.Backup }, { "pre_sha256", entry.PreSha256 }, { "post_sha256", entry.PostSha256 }, { "recorded_utc", DateTimeOffset.UtcNow.ToString("O") } });
        var temporary = ledgerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, ledger.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, ledgerPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static Entry[] Read(string ledgerPath)
    {
        if (!File.Exists(ledgerPath))
            return [];
        var entries = JsonNode.Parse(File.ReadAllText(ledgerPath))?["entries"] as JsonArray ?? [];
        return entries.OfType<JsonObject>().Select(item => new Entry(item["path"]!.GetValue<string>(), item["backup"]!.GetValue<string>(), item["pre_sha256"]?.GetValue<string>(), item["post_sha256"]!.GetValue<string>())).ToArray();
    }

    /// <summary>Restore an interrupted job's files (newest record first). status: none | restored | needs_attention.</summary>
    public static JsonObject Restore(string ledgerPath)
    {
        var files = new JsonArray();
        var attention = false;
        foreach (var entry in Read(ledgerPath).Reverse())
        {
            var row = new JsonObject { { "path", entry.Path }, { "backup", entry.Backup }, { "expected_sha256", entry.PostSha256 } };
            var current = File.Exists(entry.Path) ? Sha256(entry.Path) : null;
            row["sha256_before"] = current;
            string? reason = null;
            if (!File.Exists(entry.Backup))
                reason = "backup_missing";
            else if (!string.Equals(current, entry.PostSha256, StringComparison.OrdinalIgnoreCase))
                reason = "changed_since_write";
            else if (entry.PreSha256 is not null && !string.Equals(Sha256(entry.Backup), entry.PreSha256, StringComparison.OrdinalIgnoreCase))
                reason = "backup_mismatch";
            if (reason is null)
            {
                try
                {
                    var temporary = entry.Path + "." + Guid.NewGuid().ToString("N") + ".restore.tmp";
                    try
                    {
                        File.Copy(entry.Backup, temporary, false);
                        File.Move(temporary, entry.Path, true);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                    var after = Sha256(entry.Path);
                    row["sha256_after"] = after;
                    if (entry.PreSha256 is not null && !string.Equals(after, entry.PreSha256, StringComparison.OrdinalIgnoreCase))
                        reason = "restore_verify_failed";
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    reason = "restore_failed";
                    row["error"] = error.Message;
                }
            }
            row["status"] = reason is null ? "restored" : "needs_attention";
            if (reason is not null)
            {
                row["reason"] = reason;
                attention = true;
            }
            files.Add(row);
        }
        return new JsonObject
        {
            { "status", files.Count == 0 ? "none" : attention ? "needs_attention" : "restored" },
            { "files", files },
            { "authority", "host restart rollback: restore from the action's byte backup only while the file has the recorded post-write hash and the backup the recorded pre-write hash; never overwrite a file changed since" }
        };
    }

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
