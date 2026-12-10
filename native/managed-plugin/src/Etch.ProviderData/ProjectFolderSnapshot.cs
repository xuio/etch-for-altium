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
    public static Dictionary<string, string> Capture(string projectPath, IEnumerable<string>? ignore = null)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var skip = new HashSet<string>((ignore ?? []).Append(projectPath).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var files = Directory.GetFiles(folder).AsEnumerable();
        var history = Directory.GetDirectories(folder).FirstOrDefault(value => string.Equals(Path.GetFileName(value), HistoryFolder, StringComparison.OrdinalIgnoreCase));
        if (history is not null)
            files = files.Concat(Directory.GetFiles(history).Where(IsZip));
        return files.Where(file => !skip.Contains(Path.GetFullPath(file)))
            .ToDictionary(file => Relative(folder, file), Hash, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Compare the folder now with <paramref name="before"/>; allowed native-save files are declared, the rest reported.</summary>
    public static Outcome Compare(IReadOnlyDictionary<string, string> before, string projectPath, IEnumerable<string>? ignore = null)
    {
        var after = Capture(projectPath, ignore);
        var structure = Path.GetFileNameWithoutExtension(projectPath) + ".PrjPCBStructure";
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

    private static string Hash(string file) => "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
}
