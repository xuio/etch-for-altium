using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Before/after snapshot of a project folder around a native project save (variant apply/delete): every
/// top-level file except the project itself, plus <c>History\*.Zip</c>. A native save may create or change
/// <c>&lt;stem&gt;.PrjPCBStructure</c> and may create new <c>History\*.Zip</c> files; those are declared
/// (path, sha256, rule) for the receipt. Any other created, changed or removed file is unrelated.
/// </summary>
public static class ProjectFolderSnapshot
{
    public const string StructureRule = "native-save-project-structure";
    public const string HistoryRule = "native-save-history-zip";
    public const string HistoryFolder = "History";

    public sealed record Entry(string Path, string Sha256, string Rule, string Change);

    /// <summary>Relative path to <c>sha256:&lt;hex&gt;</c>, plus the kept bytes of allowed native-save files that existed before
    /// and the folder's top-level directory names (a rollback removes the empty ones the operation created, e.g. History).</summary>
    public sealed class Snapshot : Dictionary<string, string>
    {
        public Snapshot() : base(StringComparer.OrdinalIgnoreCase) { }
        public Dictionary<string, byte[]> Kept { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed record RestoreResult(IReadOnlyList<string> Restored, IReadOnlyList<string> Deleted, IReadOnlyList<string> RemovedDirectories, Outcome Outcome)
    {
        public JsonObject ToJson() => new()
        {
            ["restored"] = new JsonArray(Restored.Select(value => (JsonNode?)value).ToArray()),
            ["deleted"] = new JsonArray(Deleted.Select(value => (JsonNode?)value).ToArray()),
            ["removed_directories"] = new JsonArray(RemovedDirectories.Select(value => (JsonNode?)value).ToArray()),
            ["unrelated_clean"] = Outcome.Clean
        };
    }

    public sealed record Outcome(IReadOnlyList<Entry> Declared, IReadOnlyList<string> Changed, IReadOnlyList<string> Created, IReadOnlyList<string> Removed)
    {
        public bool Clean => Changed.Count == 0 && Created.Count == 0 && Removed.Count == 0;

        public JsonArray DeclaredJson() => new(Declared.Select(entry => (JsonNode?)new JsonObject
        {
            ["path"] = entry.Path,
            ["sha256"] = entry.Sha256,
            ["rule"] = entry.Rule,
            ["change"] = entry.Change
        }).ToArray());
    }

    /// <summary>Folder-relative path ('/' separators) to <c>sha256:&lt;hex&gt;</c>. <paramref name="ignore"/>: absolute paths etch itself writes (journal, receipt, backup).</summary>
    public static Snapshot Capture(string projectPath, IEnumerable<string>? ignore = null)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var skip = new HashSet<string>((ignore ?? []).Append(projectPath).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var files = Directory.GetFiles(folder).AsEnumerable();
        var history = Directory.GetDirectories(folder).FirstOrDefault(value => string.Equals(Path.GetFileName(value), HistoryFolder, StringComparison.OrdinalIgnoreCase));
        if (history is not null)
            files = files.Concat(Directory.GetFiles(history).Where(IsZip));
        var snapshot = new Snapshot();
        foreach (var directory in Directory.GetDirectories(folder))
            snapshot.Directories.Add(Path.GetFileName(directory));
        foreach (var file in files.Where(file => !skip.Contains(Path.GetFullPath(file))))
        {
            var relative = Relative(folder, file);
            var bytes = File.ReadAllBytes(file);
            snapshot[relative] = Hash(bytes);
            // Keep the bytes of an allowed native-save file that may be changed (the structure file; small) for rollback.
            if (string.Equals(relative, StructureName(projectPath), StringComparison.OrdinalIgnoreCase))
                snapshot.Kept[relative] = bytes;
        }
        return snapshot;
    }

    /// <summary>
    /// Rollback: return every allowed native-save file to <paramref name="before"/> (restore a changed structure file from
    /// the kept bytes, delete created ones), then remove top-level directories the operation created that are empty now
    /// (VARIANT-DELETE-HISTORY-DIR: a faulted save leaves an empty History). Unrelated changes and non-empty or pre-existing
    /// directories are never touched; unrelated changes stay in <see cref="RestoreResult.Outcome"/>.
    /// Throws when an allowed native-save file is still not back to the pre snapshot.
    /// </summary>
    public static RestoreResult Restore(Snapshot before, string projectPath, IEnumerable<string>? ignore = null)
    {
        var ignored = (ignore ?? []).ToArray();
        var folder = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var restored = new List<string>();
        var deleted = new List<string>();
        foreach (var entry in Compare(before, projectPath, ignored).Declared)
        {
            var file = Path.Combine(folder, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            if (entry.Change == "created")
            {
                File.Delete(file);
                deleted.Add(entry.Path);
            }
            else if (before.Kept.TryGetValue(entry.Path, out var bytes))
            {
                File.WriteAllBytes(file, bytes);
                restored.Add(entry.Path);
            }
        }
        var removedDirectories = new List<string>();
        foreach (var directory in Directory.GetDirectories(folder).OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(directory);
            if (before.Directories.Contains(name) || Directory.EnumerateFileSystemEntries(directory).Any())
                continue;
            Directory.Delete(directory);
            removedDirectories.Add(name);
        }
        var after = Compare(before, projectPath, ignored);
        if (after.Declared.Count != 0)
            throw new IOException("Native-save rollback incomplete: " + string.Join(",", after.Declared.Select(entry => entry.Path)));
        return new RestoreResult(restored, deleted, removedDirectories, after);
    }

    /// <summary>Compare the folder now with <paramref name="before"/>; allowed native-save files are declared, the rest reported.</summary>
    public static Outcome Compare(IReadOnlyDictionary<string, string> before, string projectPath, IEnumerable<string>? ignore = null)
    {
        var after = Capture(projectPath, ignore);
        var structure = StructureName(projectPath);
        var declared = new List<Entry>();
        var changed = new List<string>();
        var created = new List<string>();
        foreach (var (path, hash) in after.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var existed = before.TryGetValue(path, out var old);
            if (existed && string.Equals(old, hash, StringComparison.Ordinal))
                continue;
            var change = existed ? "changed" : "created";
            if (string.Equals(path, structure, StringComparison.OrdinalIgnoreCase))
                declared.Add(new Entry(path, hash, StructureRule, change));
            else if (!existed && IsHistoryZip(path))
                declared.Add(new Entry(path, hash, HistoryRule, change));
            else
                (existed ? changed : created).Add(path);
        }
        var removed = before.Keys.Where(path => !after.ContainsKey(path)).Order(StringComparer.Ordinal).ToList();
        return new Outcome(declared, changed, created, removed);
    }

    private static bool IsZip(string file) => file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    private static bool IsHistoryZip(string relative) =>
        relative.StartsWith(HistoryFolder + "/", StringComparison.OrdinalIgnoreCase) && relative.IndexOf('/', HistoryFolder.Length + 1) < 0 && IsZip(relative);

    private static string Relative(string folder, string file) => Path.GetRelativePath(folder, file).Replace('\\', '/');

    private static string StructureName(string projectPath) => Path.GetFileNameWithoutExtension(projectPath) + ".PrjPCBStructure";

    private static string Hash(byte[] bytes) => "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
