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
    public static void Attach(Action<string, string, string?, string>? recorder)
    {
        lock (Tracked) Tracked.Clear();
        Volatile.Write(ref _recorder, recorder);
    }
    public static Action<string, string, string?, string>? Current => Volatile.Read(ref _recorder);

    /// <summary>A native save of <paramref name="path"/> completed; <paramref name="backup"/> holds the bytes before it.
    /// No job attached: a no-op. Never throws (the write it describes already succeeded).</summary>
    public static void Record(string path, string backup, string? preSha256, string postSha256)
    {
        try { Current?.Invoke(path, backup, preSha256, postSha256); }
        catch (Exception) { }
    }

    /// <summary>Backups taken by the running job, with the post hash last recorded for each (empty: no save seen yet).</summary>
    private static readonly List<(string Path, string Backup, string Pre, string LastPost)> Tracked = new();

    /// <summary>An action copied <paramref name="path"/> to <paramref name="backup"/> before a native save. Records a pending
    /// ledger entry (empty post hash): a restart before the save is sealed never restores it, only flags a changed file.
    /// No job attached: a no-op. Never throws.</summary>
    public static void Track(string path, string backup)
    {
        try
        {
            var recorder = Current;
            if (recorder is null)
                return;
            SealSaved();
            var pre = Sha256(backup);
            lock (Tracked) Tracked.Add((path, backup, pre, ""));
            recorder(path, backup, pre, "");
        }
        catch (Exception) { }
    }

    /// <summary>After a native save: for each tracked file whose bytes now differ from both its backup and its last recorded
    /// post hash, record the current hash as the post-write hash (the save just completed was the job's own). Never throws.</summary>
    public static void SealSaved()
    {
        try
        {
            var recorder = Current;
            if (recorder is null)
                return;
            (string Path, string Backup, string Pre, string LastPost)[] items;
            lock (Tracked) items = Tracked.ToArray();
            for (var index = 0; index < items.Length; index++)
            {
                var item = items[index];
                if (!File.Exists(item.Path))
                    continue;
                var current = Sha256(item.Path);
                if (string.Equals(current, item.Pre, StringComparison.OrdinalIgnoreCase) || string.Equals(current, item.LastPost, StringComparison.OrdinalIgnoreCase))
                    continue;
                recorder(item.Path, item.Backup, item.Pre, current);
                lock (Tracked)
                {
                    var at = Tracked.IndexOf(item);
                    if (at >= 0) Tracked[at] = item with { LastPost = current };
                }
            }
        }
        catch (Exception) { }
    }

    /// <summary>Wraps a native save that sits inside an expression (<c>if (!RestartRollbackCore.Sealed(doc.DoSafeFileSave(""))) ...</c>):
    /// seals right after a successful save, exactly like the statement form <c>doc.DoSafeFileSave(""); SealSaved();</c>, and returns
    /// <paramref name="saved"/> unchanged. A failed save is not sealed (a restart then flags it, never restores it). Never throws.</summary>
    public static bool Sealed(bool saved)
    {
        if (saved)
            SealSaved();
        return saved;
    }

    public static void Append(string ledgerPath, Entry entry)
    {
        var ledger = File.Exists(ledgerPath) ? JsonNode.Parse(File.ReadAllText(ledgerPath))!.AsObject() : new JsonObject { { "schema", "org.etch.job-restart-rollback-ledger" }, { "version", "1.0.0" }, { "entries", new JsonArray() } };
        ledger["entries"]!.AsArray().Add(new JsonObject { { "path", entry.Path }, { "backup", entry.Backup }, { "pre_sha256", entry.PreSha256 }, { "post_sha256", entry.PostSha256 }, { "recorded_utc", DateTimeOffset.UtcNow.ToString("O") } });
        var temporary = ledgerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, ledger.ToJsonString(new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }));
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

    /// <summary>Restore an interrupted job's files (newest record first; only the newest record per backup counts). status:
    /// none | restored | needs_attention. A pending record (empty post hash) is "unchanged" while the file still has the
    /// backup's bytes, else needs_attention reason save_unconfirmed; it is never restored.</summary>
    public static JsonObject Restore(string ledgerPath)
    {
        var files = new JsonArray();
        var attention = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var restored = false;
        foreach (var entry in Read(ledgerPath).Reverse())
        {
            if (!seen.Add(entry.Backup))
                continue;                                   // an older record of the same backup (pending, or an earlier seal)
            if (entry.PostSha256.Length == 0)
            {
                // Pending: the backup was taken but no save of the job's own was recorded. Never restore on a guess.
                var now = File.Exists(entry.Path) ? Sha256(entry.Path) : null;
                var unchanged = string.Equals(now, entry.PreSha256, StringComparison.OrdinalIgnoreCase);
                var pending = new JsonObject { { "path", entry.Path }, { "backup", entry.Backup }, { "expected_sha256", null }, { "sha256_before", now }, { "status", unchanged ? "unchanged" : "needs_attention" } };
                if (!unchanged)
                {
                    pending["reason"] = "save_unconfirmed";
                    attention = true;
                }
                files.Add(pending);
                continue;
            }
            var row = new JsonObject { { "path", entry.Path }, { "backup", entry.Backup }, { "expected_sha256", entry.PostSha256 } };
            var current = File.Exists(entry.Path) ? Sha256(entry.Path) : null;
            row["sha256_before"] = current;
            string? reason = null;
            if (entry.PreSha256 is not null && string.Equals(current, entry.PreSha256, StringComparison.OrdinalIgnoreCase))
            {
                row["status"] = "unchanged";                // already holds the backup's bytes (the action restored it itself)
                files.Add(row);
                continue;
            }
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
            restored |= reason is null;
            if (reason is not null)
            {
                row["reason"] = reason;
                attention = true;
            }
            files.Add(row);
        }
        return new JsonObject
        {
            { "status", attention ? "needs_attention" : restored ? "restored" : "none" },
            { "files", files },
            { "authority", "host restart rollback: restore from the action's byte backup only while the file has the recorded post-write hash and the backup the recorded pre-write hash; never overwrite a file changed since" }
        };
    }

    /// <summary>The job-view summary of a <see cref="Restore"/> result (JOB-RB-VIEW1): status, the reason of the first
    /// file flagged needs_attention (ledger_unreadable when the ledger itself could not be read, else null) and the
    /// paths restored byte-exact from their backups.</summary>
    public static JsonObject Summary(JsonObject restore)
    {
        var files = restore["files"] as JsonArray ?? new JsonArray();
        var reason = files.OfType<JsonObject>().Where(file => file["status"]?.GetValue<string>() == "needs_attention")
            .Select(file => file["reason"]?.GetValue<string>()).FirstOrDefault(value => value is not null);
        if (reason is null && restore["error"] is not null)
            reason = "ledger_unreadable";
        var restored = new JsonArray(files.OfType<JsonObject>().Where(file => file["status"]?.GetValue<string>() == "restored")
            .Select(file => (JsonNode?)JsonValue.Create(file["path"]?.GetValue<string>())).ToArray());
        return new JsonObject { { "status", restore["status"]?.GetValue<string>() ?? "none" }, { "reason", reason }, { "restored_paths", restored } };
    }

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
