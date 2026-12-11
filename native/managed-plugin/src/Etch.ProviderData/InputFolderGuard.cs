using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Byte-exact keep of an input folder tree around a transaction that may rewrite it (BATCH-FIX17 F23: a faulted
/// design.variant.apply re-pulled into its observed_bundle_path input). <see cref="Capture"/> keeps every file's bytes
/// and every directory; <see cref="Restore"/> rewrites changed or removed files from the kept bytes, deletes created
/// files and removes created directories, so a rolled-back transaction leaves the input exactly as it was.
/// </summary>
public sealed class InputFolderGuard
{
    private readonly Dictionary<string, byte[]> files;
    private readonly HashSet<string> directories;

    private InputFolderGuard(string root, bool existed, Dictionary<string, byte[]> files, HashSet<string> directories)
    {
        Root = root;
        Existed = existed;
        this.files = files;
        this.directories = directories;
    }

    public string Root { get; }
    public bool Existed { get; }
    public int FileCount => files.Count;

    public sealed record RestoreResult(IReadOnlyList<string> Restored, IReadOnlyList<string> Deleted, IReadOnlyList<string> RemovedDirectories)
    {
        public JsonObject ToJson() => new()
        {
            ["restored"] = new JsonArray(Restored.Select(value => (JsonNode?)value).ToArray()),
            ["deleted"] = new JsonArray(Deleted.Select(value => (JsonNode?)value).ToArray()),
            ["removed_directories"] = new JsonArray(RemovedDirectories.Select(value => (JsonNode?)value).ToArray())
        };
    }

    public static InputFolderGuard Capture(string root)
    {
        var full = Path.GetFullPath(root);
        var kept = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(full))
            return new InputFolderGuard(full, false, kept, dirs);
        foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            kept[Relative(full, file)] = File.ReadAllBytes(file);
        foreach (var dir in Directory.EnumerateDirectories(full, "*", SearchOption.AllDirectories))
            dirs.Add(Relative(full, dir));
        return new InputFolderGuard(full, true, kept, dirs);
    }

    /// <summary>True when the folder holds exactly the captured files with the captured bytes and directories.</summary>
    public bool Unchanged()
    {
        var now = Capture(Root);
        return now.Existed == Existed && now.directories.SetEquals(directories) && now.files.Count == files.Count &&
               files.All(pair => now.files.TryGetValue(pair.Key, out var bytes) && bytes.AsSpan().SequenceEqual(pair.Value));
    }

    public RestoreResult Restore()
    {
        var restored = new List<string>();
        var deleted = new List<string>();
        var removed = new List<string>();
        if (Directory.Exists(Root))
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories).ToArray())
            {
                var relative = Relative(Root, file);
                if (!files.ContainsKey(relative)) { File.Delete(file); deleted.Add(relative); }
            }
        }
        foreach (var (relative, bytes) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var target = Path.Combine(Root, relative);
            if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, bytes);
            restored.Add(relative);
        }
        foreach (var relative in directories.Order(StringComparer.Ordinal))
            Directory.CreateDirectory(Path.Combine(Root, relative));
        if (Directory.Exists(Root))
        {
            // Deepest first, so a created tree goes away completely.
            foreach (var dir in Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories).OrderByDescending(value => value.Length).ToArray())
            {
                var relative = Relative(Root, dir);
                if (!directories.Contains(relative)) { Directory.Delete(dir, false); removed.Add(relative); }
            }
            if (!Existed) { Directory.Delete(Root, false); removed.Add("."); }
        }
        restored.Sort(StringComparer.Ordinal);
        deleted.Sort(StringComparer.Ordinal);
        removed.Sort(StringComparer.Ordinal);
        return new RestoreResult(restored, deleted, removed);
    }

    private static string Relative(string folder, string path) => Path.GetRelativePath(folder, path).Replace('\\', '/');
}
