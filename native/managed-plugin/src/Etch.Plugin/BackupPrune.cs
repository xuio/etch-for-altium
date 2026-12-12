using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch;

/// <summary>A refusal of <see cref="BackupPrune.Run"/>; the action maps <see cref="Code"/> to a 409 reply.</summary>
public sealed class BackupPruneRefused(string code, string message, string path) : Exception(message)
{
    public string Code { get; } = code;
    public string Path { get; } = path;
}

/// <summary>
/// BAKPRUNE1: explicit cleanup of one folder's <c>.etch-backups</c> (never automatic). A successful write keeps its
/// pre-write backup <c>&lt;file&gt;.&lt;yyyyMMddHHmmssfff&gt;.bak</c> as the undo source (receipt restore, checkpoint
/// rollback); only a verified rollback removes it (RollbackBackupCleanup.AfterRollback). This keeps the
/// newest <c>keep</c> backups per document and lists (or, with <c>delete</c>, deletes) the older ones. Only plain
/// files directly inside the target's own <c>.etch-backups</c> folder that carry that name pattern are ever touched;
/// folders (constraint migration, annotation swap), other names and links are listed as <c>other</c> and kept.
/// </summary>
public static class BackupPrune
{
    private static readonly Regex Name = new(@"^(?<doc>.+)\.(?<stamp>\d{17})\.bak$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static JsonObject Run(string target, int keep, bool delete)
    {
        if (keep < 1)
            throw new BackupPruneRefused("BACKUPS_KEEP_INVALID", "keep must be 1 or more (the newest backup per document always stays).", target);
        var full = System.IO.Path.GetFullPath(target).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        if (EtchSidecars.IsBackupName(System.IO.Path.GetFileName(full)) || EtchSidecars.IsInsideBackups(full + System.IO.Path.DirectorySeparatorChar))
            throw new BackupPruneRefused("BACKUPS_TARGET_INSIDE_BACKUPS", "Name the design file or its folder, not the .etch-backups folder or a file in it.", full);
        string folder;
        if (Directory.Exists(full)) folder = full;
        else if (File.Exists(full)) folder = System.IO.Path.GetDirectoryName(full)!;
        else throw new BackupPruneRefused("BACKUPS_TARGET_MISSING", "No such design file or folder.", full);
        var root = EtchSidecars.BackupRoot(folder);
        var result = new JsonObject { ["root"] = root, ["keep"] = keep, ["delete"] = delete };
        var documents = new JsonArray();
        var other = new JsonArray();
        var failed = new JsonArray();
        long bytes = 0;
        int candidates = 0, removed = 0;
        if (!Directory.Exists(root))
        {
            result["status"] = "no-backups";
            Finish(result, documents, other, failed, candidates, removed, bytes);
            return result;
        }
        if (IsLink(root))
            throw new BackupPruneRefused("BACKUPS_ROOT_LINK", "The .etch-backups folder is a link; refusing to follow it.", root);
        var groups = new Dictionary<string, List<(string Name, string Stamp, long Bytes)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        {
            var match = Name.Match(entry.Name);
            if (entry is not FileInfo file || !match.Success || IsLink(file.FullName))
            {
                other.Add((JsonNode?)entry.Name);
                continue;
            }
            var doc = match.Groups["doc"].Value;
            if (!groups.TryGetValue(doc, out var list)) groups[doc] = list = new();
            list.Add((file.Name, match.Groups["stamp"].Value, file.Length));
        }
        foreach (var (doc, list) in groups.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = list.OrderByDescending(b => b.Stamp, StringComparer.Ordinal).ThenByDescending(b => b.Name, StringComparer.Ordinal).ToList();
            var kept = new JsonArray(ordered.Take(keep).Select(b => (JsonNode?)b.Name).ToArray());
            var remove = new JsonArray();
            foreach (var backup in ordered.Skip(keep))
            {
                var path = System.IO.Path.Combine(root, backup.Name);
                // Defence in depth: only a direct child file of this root is ever deleted.
                if (!string.Equals(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)), System.IO.Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
                    throw new BackupPruneRefused("BACKUPS_OUTSIDE_ROOT", "A backup resolved outside the .etch-backups folder.", path);
                candidates++;
                bytes += backup.Bytes;
                var row = new JsonObject { ["name"] = backup.Name, ["bytes"] = backup.Bytes };
                if (delete)
                {
                    try { File.Delete(path); removed++; row["deleted"] = true; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        row["deleted"] = false;
                        failed.Add((JsonNode?)new JsonObject { ["name"] = backup.Name, ["error"] = error.Message });
                    }
                }
                remove.Add((JsonNode?)row);
            }
            documents.Add((JsonNode?)new JsonObject { ["document"] = doc, ["kept"] = kept, ["remove"] = remove });
        }
        result["status"] = !delete ? "dry-run" : failed.Count > 0 ? "partial" : "deleted";
        Finish(result, documents, other, failed, candidates, removed, bytes);
        return result;
    }

    private static void Finish(JsonObject result, JsonArray documents, JsonArray other, JsonArray failed, int candidates, int removed, long bytes)
    {
        result["documents"] = documents;
        result["other"] = other;
        result["candidate_count"] = candidates;
        result["candidate_bytes"] = bytes;
        result["deleted_count"] = removed;
        result["failed"] = failed;
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
