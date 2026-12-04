namespace Etch;

/// <summary>
/// Names of the sidecar folders etch creates next to a user's design files.
/// Writers use only the current names; readers (recovery, listing, cleanup) must also
/// accept the legacy names that designs created by earlier etch builds still carry.
/// </summary>
public static class EtchSidecars
{
    public const string Backups = ".etch-backups";
    public const string Staging = ".etch-staging";
    public const string ChangeSets = ".etch-change-sets";
    public const string LibraryTransactions = ".etch-library-transactions";

    private static readonly string[] Current = [Backups, Staging, ChangeSets, LibraryTransactions];

    /// <summary>Folder a writer creates: <c>directory/.etch-backups</c>.</summary>
    public static string BackupRoot(string directory) => Path.Combine(directory, Backups);

    /// <summary>Backup root next to <paramref name="designPath"/>.</summary>
    public static string BackupRootFor(string designPath) => BackupRoot(Path.GetDirectoryName(designPath)!);

    public static string StagingRootFor(string designPath) => Path.Combine(Path.GetDirectoryName(designPath)!, Staging);

    public static string ChangeSetRootFor(string designPath) => Path.Combine(Path.GetDirectoryName(designPath)!, ChangeSets);

    public static string LibraryTransactionRootFor(string designPath) => Path.Combine(Path.GetDirectoryName(designPath)!, LibraryTransactions);

    /// <summary>Legacy twin of a current sidecar name, or null when the name is not a sidecar.</summary>
    public static string? LegacyNameOf(string currentName)
    {
        return LegacyNames.Sidecars.TryGetValue(currentName, out var legacy) ? legacy : null;
    }

    /// <summary>
    /// Folders a reader must search, current first: <c>directory/currentName</c> and its legacy twin.
    /// Only folders that exist are returned.
    /// </summary>
    public static IEnumerable<string> ReadRoots(string directory, string currentName)
    {
        var current = Path.Combine(directory, currentName);
        if (Directory.Exists(current))
            yield return current;
        var legacyName = LegacyNameOf(currentName);
        if (legacyName is null)
            yield break;
        var legacy = Path.Combine(directory, legacyName);
        if (Directory.Exists(legacy))
            yield return legacy;
    }

    /// <summary>True when <paramref name="name"/> is a current or legacy sidecar folder name.</summary>
    public static bool IsSidecarName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        return Current.Concat(LegacyNames.Sidecars.Values).Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="name"/> is the current or legacy backup folder name.</summary>
    public static bool IsBackupName(string? name)
        => string.Equals(name, Backups, StringComparison.OrdinalIgnoreCase) || (name is not null && string.Equals(name, LegacyNameOf(Backups), StringComparison.OrdinalIgnoreCase));

    /// <summary>True when <paramref name="path"/> lies inside a current or legacy backup folder.</summary>
    public static bool IsInsideBackups(string path)
    {
        foreach (var name in new[] { Backups, LegacyNameOf(Backups) }.OfType<string>())
        {
            var segment = Path.DirectorySeparatorChar + name + Path.DirectorySeparatorChar;
            if (path.Contains(segment, StringComparison.OrdinalIgnoreCase))
                return true;
            if (Path.DirectorySeparatorChar != '\\' && path.Contains('\\' + name + '\\', StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
