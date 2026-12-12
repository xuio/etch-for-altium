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
    /// <summary>Error code of the refusal (for example BACKUPS_REFERENCE_SCAN_FAILED).</summary>
    public string Code { get; } = code;
    /// <summary>Path the refusal is about.</summary>
    public string Path { get; } = path;
}

/// <summary>
/// BAKPRUNE1: explicit cleanup of one folder's <c>.etch-backups</c> (never automatic). A successful write keeps its
/// pre-write backup <c>&lt;file&gt;.&lt;yyyyMMddHHmmssfff&gt;.bak</c> as the undo source (receipt restore, checkpoint
/// rollback); only a verified rollback removes it (RollbackBackupCleanup.AfterRollback). This keeps the
/// newest <c>keep</c> backups per document and lists (or, with <c>delete</c>, deletes) the older ones. Only plain
/// files directly inside the target's own <c>.etch-backups</c> folder that carry that name pattern are ever touched;
/// folders (constraint migration, annotation swap), other names and links are listed as <c>other</c> and kept.
/// DOCSTATE1B safety: a backup that a receipt, checkpoint or journal still names is never deleted, whatever its age.
/// The host reads every <c>*.json</c> in this folder's sidecars (<c>.etch-backups</c>, <c>.etch-change-sets</c>,
/// <c>.etch-library-transactions</c>, <c>.etch-staging</c>); the caller adds receipts/checkpoint indexes kept elsewhere
/// as <c>protect</c> (paths or names). Such backups are listed as <c>kept_referenced</c>. A sidecar JSON that cannot be
/// read refuses a delete (BACKUPS_REFERENCE_SCAN_FAILED).
/// </summary>
public static class BackupPrune
{
    private static readonly Regex Name = new(@"^(?<doc>.+)\.(?<stamp>\d{17})\.bak$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] ReferenceSidecars = { EtchSidecars.Backups, EtchSidecars.ChangeSets, EtchSidecars.LibraryTransactions, EtchSidecars.Staging };
    private const int ReferenceFileLimit = 20000;
    private const long ReferenceFileBytes = 64L * 1024 * 1024;

    /// <summary>Lists (or, with <paramref name="delete"/>, deletes) backups older than the newest <paramref name="keep"/>
    /// per document in <paramref name="target"/>'s .etch-backups folder; backups named by a sidecar JSON or by
    /// <paramref name="protect"/> are kept and listed as kept_referenced.</summary>
    /// <param name="target">Document or folder whose .etch-backups folder is scanned.</param>
    /// <param name="keep">Newest backups kept per document (at least 1).</param>
    /// <param name="delete">True deletes the listed older backups; false only lists them.</param>
    /// <param name="protect">Receipt/checkpoint paths or backup names that must never be deleted.</param>
    /// <returns>The prune report (per-document lists and totals).</returns>
    public static JsonObject Run(string target, int keep, bool delete, IEnumerable<string>? protect = null)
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
        var references = ReferencedNames(folder, protect, out var rawTexts, out var scanned, out var scanError);
        if (scanError is not null && delete)
            throw new BackupPruneRefused("BACKUPS_REFERENCE_SCAN_FAILED", "A receipt or journal could not be read, so no backup can be proven unreferenced: " + scanError, folder);
        result["reference_files_scanned"] = scanned;
        var keptReferenced = new JsonArray();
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
            var docReferenced = new JsonArray();
            foreach (var backup in ordered.Skip(keep))
            {
                if (references.Contains(backup.Name) || rawTexts.Any(t => t.IndexOf(backup.Name, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    docReferenced.Add((JsonNode?)backup.Name);
                    keptReferenced.Add((JsonNode?)backup.Name);
                    continue;
                }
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
            documents.Add((JsonNode?)new JsonObject { ["document"] = doc, ["kept"] = kept, ["kept_referenced"] = docReferenced, ["remove"] = remove });
        }
        result["kept_referenced"] = keptReferenced;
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

    /// <summary>File names of every backup a sidecar receipt/journal or a <c>protect</c> entry names. Strings are matched by
    /// their last path segment (either separator); a JSON file that does not parse is kept as raw text and matched by
    /// substring, so an odd file protects more, never less.</summary>
    private static HashSet<string> ReferencedNames(string folder, IEnumerable<string>? protect, out List<string> rawTexts, out int scanned, out string? error)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        rawTexts = new List<string>();
        scanned = 0;
        error = null;
        foreach (var entry in protect ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(entry)) names.Add(LastSegment(entry.Trim()));
        foreach (var sidecar in ReferenceSidecars)
        {
            var dir = System.IO.Path.Combine(folder, sidecar);
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.json", SearchOption.AllDirectories).ToList(); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { error = sidecar + ": " + failure.Message; continue; }
            foreach (var file in files)
            {
                if (++scanned > ReferenceFileLimit) { error = $"more than {ReferenceFileLimit} sidecar JSON files"; return names; }
                try
                {
                    if (new FileInfo(file).Length > ReferenceFileBytes) { error = file + ": larger than 64 MB"; continue; }
                    var text = File.ReadAllText(file);
                    JsonNode? node = null;
                    try { node = JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { rawTexts.Add(text); continue; }
                    Collect(node, names);
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { error = file + ": " + failure.Message; }
            }
        }
        return names;
    }

    private static void Collect(JsonNode? node, HashSet<string> names)
    {
        switch (node)
        {
            case JsonObject obj: foreach (var pair in obj) Collect(pair.Value, names); break;
            case JsonArray array: foreach (var item in array) Collect(item, names); break;
            case JsonValue value when value.TryGetValue<string>(out var text) && text.EndsWith(".bak", StringComparison.OrdinalIgnoreCase):
                names.Add(LastSegment(text)); break;
        }
    }

    private static string LastSegment(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        return cut < 0 ? trimmed : trimmed[(cut + 1)..];
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
}
