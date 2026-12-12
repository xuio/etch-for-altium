using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Etch.Plugin;

/// <summary>Byte guard for read-only project actions (project.documents.compare). Guarded files (documents,
/// project files) must keep their bytes; the project side files that Altium rewrites on compile
/// (&lt;stem&gt;.PrjPcbStructure/.PrjPcbVariants/.PrjPcbSettings, RECOVER1: c\B Bench1R.PrjPcbStructure changed) are
/// snapshotted and put back byte for byte, or deleted when the action created them. Altium-free (PluginCoreTests).</summary>
internal sealed class ProjectFileGuard
{
    internal static readonly string[] SidecarSuffixes = [".PrjPcbStructure", ".PrjPcbVariants", ".PrjPcbSettings"];

    internal sealed record Outcome(string[] Changed, string[] Restored, string[] Removed, string[] Unrestorable)
    {
        internal bool Clean => Changed.Length == 0 && Unrestorable.Length == 0;
    }

    private readonly Dictionary<string, string> hashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]?> sidecars = new(StringComparer.OrdinalIgnoreCase);

    internal static IEnumerable<string> Sidecars(string projectPath)
    {
        var root = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var stem = Path.GetFileNameWithoutExtension(projectPath);
        return SidecarSuffixes.Select(suffix => Path.Combine(root, stem + suffix));
    }

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>RECOVER1C: the requested projects that were not registered in the workspace before the action, i.e. the
    /// ones the action loads itself and must close unsaved itself (distinct, full paths, case-insensitive). A project
    /// registered before the action is never in the list, so the action never closes or saves it.</summary>
    internal static string[] OpenedByAction(IEnumerable<string> requested, IEnumerable<string> registeredBefore)
    {
        var before = new HashSet<string>(registeredBefore.Where(path => !string.IsNullOrWhiteSpace(path)).Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        return requested.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).Where(path => !before.Contains(path)).ToArray();
    }

    /// <summary>Hashes every guarded file and snapshots each project's side files (absent = null).</summary>
    internal static ProjectFileGuard Capture(IEnumerable<string> guarded, IEnumerable<string> projectPaths)
    {
        var guard = new ProjectFileGuard();
        guard.Guard(guarded);
        foreach (var path in projectPaths.SelectMany(Sidecars))
            if (!guard.sidecars.ContainsKey(path))
                guard.sidecars[path] = File.Exists(path) ? File.ReadAllBytes(path) : null;
        return guard;
    }

    /// <summary>Adds files whose bytes must not change (call before anything native writes).</summary>
    internal void Guard(IEnumerable<string> paths)
    {
        foreach (var path in paths)
            if (!hashes.ContainsKey(path) && !sidecars.ContainsKey(path) && File.Exists(path))
                hashes[path] = Hash(path);
    }

    internal string HashBefore(string path) => hashes[path];

    internal IReadOnlyCollection<string> Files => hashes.Keys.Concat(sidecars.Keys).ToArray();

    /// <summary>Puts every side file back to its snapshot (deletes the ones that did not exist), re-reads it,
    /// and lists every guarded file whose bytes changed (deleted = changed).</summary>
    internal Outcome Settle()
    {
        var restored = new List<string>();
        var removed = new List<string>();
        var unrestorable = new List<string>();
        foreach (var (path, bytes) in sidecars)
        {
            try
            {
                if (bytes is null)
                {
                    if (!File.Exists(path))
                        continue;
                    File.Delete(path);
                    if (File.Exists(path)) unrestorable.Add(path); else removed.Add(path);
                    continue;
                }
                if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    continue;
                File.WriteAllBytes(path, bytes);
                if (File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) restored.Add(path); else unrestorable.Add(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                unrestorable.Add(path);
            }
        }
        var changed = hashes.Where(entry => !File.Exists(entry.Key) || Hash(entry.Key) != entry.Value).Select(entry => entry.Key).ToArray();
        return new Outcome(changed, restored.ToArray(), removed.ToArray(), unrestorable.ToArray());
    }
}
