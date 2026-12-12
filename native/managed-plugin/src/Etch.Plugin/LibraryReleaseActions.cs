using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Fail-closed file transaction used by the host-orchestrated multi-library release graph.</summary>
internal static class LibraryReleaseActions
{
    private sealed record Entry(string Id, string Source, string Target, string ExpectedSha256);

    internal static object Prepare(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.release.prepare params", "release_id", "entries", "journal_path", "artifact_path");
        var release = ReleaseId(parameters);
        var journal = RequiredPath(parameters, "journal_path");
        var entries = Entries(parameters, "source_path", "staging_path");
        OutputFolders.Prepare(parameters, ServerConfig.Load(), "journal_path", "artifact_path");
        using var stateLocks = ProviderStateLock.AcquireMany(entries.Select(value => value.Source), "library.release.prepare");
        var rows = new JsonArray();
        var staged = 0;
        foreach (var entry in entries)
        {
            JobProgress.Report(staged++, entries.Count(), "Staging " + Path.GetFileName(entry.Source));
            RequireLibraryPath(entry.Source);
            RequireLibraryPath(entry.Target);
            RequireClosedOrUnmodified(client, entry.Target);
            if (!File.Exists(entry.Source))
                throw new ApiException(404, "LIBRARY_RELEASE_SOURCE_NOT_FOUND", entry.Source);
            var sourceHash = Hash(entry.Source);
            if (entry.ExpectedSha256.Length > 0 && !FileSha256.Matches(entry.ExpectedSha256, sourceHash))
                throw new ApiException(409, "LIBRARY_RELEASE_SOURCE_HASH_MISMATCH", entry.Id, new
                {
                    expected = entry.ExpectedSha256,
                    actual = sourceHash
                });
            Directory.CreateDirectory(Path.GetDirectoryName(entry.Target)!);
            var temporary = entry.Target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.Copy(entry.Source, temporary, true);
            File.Move(temporary, entry.Target, true);
            var stagedHash = Hash(entry.Target);
            if (stagedHash != sourceHash)
                throw new ApiException(422, "LIBRARY_RELEASE_STAGE_HASH_MISMATCH", entry.Id);
            rows.Add(new JsonObject { { "id", entry.Id }, { "source_path", entry.Source }, { "staging_path", entry.Target }, { "source_sha256", sourceHash }, { "staging_sha256", stagedHash } });
        }
        var value = new JsonObject { { "schema", "org.etch.library-release-journal" }, { "version", "1.0.0" }, { "release_id", release }, { "phase", "prepared" }, { "entries", rows }, { "production_library_mutated", false }, { "updated_utc", DateTimeOffset.UtcNow } };
        Write(journal, value);
        return new
        {
            status = "prepared",
            release_id = release,
            journal_path = journal,
            entries = rows,
            target_mutation_count = 0,
            authority = "byte-exact candidate staging after native document preflight; release targets are not mutated"
        };
    }

    internal static object Publish(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.release.publish params", "release_id", "entries", "journal_path", "artifact_path");
        var release = ReleaseId(parameters);
        var journal = RequiredPath(parameters, "journal_path");
        var entries = Entries(parameters, "staging_path", "target_path");
        OutputFolders.Prepare(parameters, ServerConfig.Load(), "journal_path", "artifact_path");
        using var stateLocks = ProviderStateLock.AcquireMany(entries.Select(value => value.Target), "library.release.publish");
        var backupRoot = Path.Combine(Path.GetDirectoryName(journal)!, ".release-backups", release);
        Directory.CreateDirectory(backupRoot);
        var checkedEntries = 0;
        foreach (var entry in entries)
        {
            JobProgress.Report(checkedEntries++, entries.Count(), "Checking " + Path.GetFileName(entry.Target));
            RequireLibraryPath(entry.Source);
            RequireLibraryPath(entry.Target);
            RequireClosedOrUnmodified(client, entry.Target);
            if (!File.Exists(entry.Source))
            {
                if (File.Exists(entry.Target) && FileSha256.Matches(entry.ExpectedSha256, Hash(entry.Target)))
                    continue;
                throw new ApiException(404, "LIBRARY_RELEASE_STAGE_NOT_FOUND", entry.Source);
            }
            var actual = Hash(entry.Source);
            if (!FileSha256.Matches(entry.ExpectedSha256, actual))
                throw new ApiException(409, "LIBRARY_RELEASE_STAGE_HASH_MISMATCH", entry.Id, new
                {
                    expected = entry.ExpectedSha256,
                    actual
                });
        }
        var rows = new JsonArray();
        var backups = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var backup = Path.Combine(backupRoot, entry.Id + Path.GetExtension(entry.Target));
            if (File.Exists(entry.Target))
            {
                if (!File.Exists(backup))
                    { File.Copy(entry.Target, backup, false); Etch.ProviderData.RestartRollbackCore.Track(entry.Target, backup); }
                backups[entry.Id] = backup;
            }
            rows.Add(new JsonObject { { "id", entry.Id }, { "staging_path", entry.Source }, { "target_path", entry.Target }, { "expected_sha256", entry.ExpectedSha256 }, { "backup_path", backups.GetValueOrDefault(entry.Id) } });
        }
        Write(journal, new JsonObject { { "schema", "org.etch.library-release-journal" }, { "version", "1.0.0" }, { "release_id", release }, { "phase", "publishing" }, { "entries", rows.DeepClone() }, { "updated_utc", DateTimeOffset.UtcNow } });
        try
        {
            foreach (var entry in entries)
            {
                if (File.Exists(entry.Source))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(entry.Target)!);
                    File.Move(entry.Source, entry.Target, true);
                }
                var actual = Hash(entry.Target);
                if (!FileSha256.Matches(entry.ExpectedSha256, actual))
                    throw new IOException($"Published hash mismatch for {entry.Id}: {actual}");
            }
            Write(journal, new JsonObject { { "schema", "org.etch.library-release-journal" }, { "version", "1.0.0" }, { "release_id", release }, { "phase", "published" }, { "entries", rows.DeepClone() }, { "published_utc", DateTimeOffset.UtcNow } });
            return new
            {
                status = "published",
                release_id = release,
                journal_path = journal,
                entries = rows,
                rollback_available = true,
                authority = "preflighted multi-file publication with per-target backups, exact hashes and verified all-or-rollback transaction semantics"
            };
        }
        catch (Exception exception)
        {
            var failures = new List<object>();
            foreach (var entry in entries)
            {
                if (backups.TryGetValue(entry.Id, out var backup))
                {
                    try
                    {
                        File.Copy(backup, entry.Target, true);
                        if (Hash(entry.Target) != Hash(backup))
                            failures.Add(new
                            {
                                id = entry.Id,
                                code = "rollback-hash-mismatch"
                            });
                    }
                    catch (Exception rollback) { failures.Add(new { id = entry.Id, code = "rollback-failed", message = rollback.Message }); }
                }
                else if (File.Exists(entry.Target))
                {
                    try
                    {
                        File.Delete(entry.Target);
                    }
                    catch (Exception rollback) { failures.Add(new { id = entry.Id, code = "rollback-delete-failed", message = rollback.Message }); }
                }
            }
            Write(journal, new JsonObject { { "schema", "org.etch.library-release-journal" }, { "version", "1.0.0" }, { "release_id", release }, { "phase", failures.Count == 0 ? "rolled-back" : "rollback-failed" }, { "error", exception.Message }, { "rollback_failures", JsonSerializer.SerializeToNode(failures, JsonOptions.Default) }, { "updated_utc", DateTimeOffset.UtcNow } });
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(failures.Count == 0, backups.Values);   // ROLLBACKSITES2
            throw new ApiException(422, "LIBRARY_RELEASE_ROLLED_BACK", exception.Message, new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                release_id = release,
                rollback_verified = failures.Count == 0,
                reloaded = false,   // ROLLBACKSITES2: file copies only, nothing is reopened
                reload_reason = "release targets are restored as files; no Altium document is reopened",
                rollback_failures = failures,
                journal_path = journal
            });
        }
    }

    private static List<Entry> Entries(JsonElement parameters, string sourceField, string targetField)
    {
        if (!parameters.TryGetProperty("entries", out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            throw new ApiException(400, "LIBRARY_RELEASE_ENTRIES_REQUIRED", "entries");
        var result = new List<Entry>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in value.EnumerateArray())
        {
            JsonFields.Only(item, "library release entry", "id", sourceField, targetField, "expected_sha256");
            var id = JsonFields.String(item, "id") ?? "";
            var source = RequiredPath(item, sourceField);
            var target = RequiredPath(item, targetField);
            var expected = (JsonFields.String(item, "expected_sha256") ?? "").ToLowerInvariant();
            if (!Regex.IsMatch(id, @"^[A-Za-z][A-Za-z0-9_.-]{0,63}$") || !ids.Add(id))
                throw new ApiException(400, "LIBRARY_RELEASE_ID_INVALID", id);
            if (!targets.Add(target))
                throw new ApiException(400, "LIBRARY_RELEASE_TARGET_DUPLICATE", target);
            if (expected.Length > 0 && !Regex.IsMatch(expected, @"^[0-9a-f]{64}$"))
                throw new ApiException(400, "LIBRARY_RELEASE_HASH_INVALID", id);
            result.Add(new Entry(id, source, target, expected));
        }
        return result;
    }
    private static string ReleaseId(JsonElement parameters)
    {
        var value = JsonFields.String(parameters, "release_id") ?? "";
        if (!Regex.IsMatch(value, @"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$"))
            throw new ApiException(400, "LIBRARY_RELEASE_ID_INVALID", value);
        return value;
    }
    private static void RequireLibraryPath(string path)
    {
        if (!(path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(400, "LIBRARY_RELEASE_PATH_INVALID", path);
    }
    private static void RequireClosedOrUnmodified(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null && document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        if (document is not null)
            IClientHelper.CloseDocument(client, document);
    }
    private static string RequiredPath(JsonElement value, string name)
    {
        var supplied = JsonFields.String(value, name);
        if (string.IsNullOrWhiteSpace(supplied))
            throw new ApiException(400, "PATH_REQUIRED", name);
        return ServerConfig.Load().RequireAllowedPath(supplied);
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void Write(string path, JsonNode value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, value.ToJsonString(JsonOptions.Indented), new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }
}
