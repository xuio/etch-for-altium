namespace Etch;

/// <summary>
/// Names of the sidecar folders etch creates next to a user's design files.
/// Writers and readers (recovery, listing, cleanup) use these names only.
/// </summary>
public static class EtchSidecars
{
    public const string Backups = ".etch-backups";
    public const string Staging = ".etch-staging";
    public const string ChangeSets = ".etch-change-sets";
    public const string LibraryTransactions = ".etch-library-transactions";
    public const string PrimitiveKeys = ".etch-primitive-keys";

    private static readonly string[] Current = [Backups, Staging, ChangeSets, LibraryTransactions, PrimitiveKeys];

    /// <summary>Folder a writer creates: <c>directory/.etch-backups</c>.</summary>
    public static string BackupRoot(string directory) => Path.Combine(directory, Backups);

    public static string LibraryTransactionRootFor(string designPath) => Path.Combine(Path.GetDirectoryName(designPath)!, LibraryTransactions);

    /// <summary>Folders a reader searches: <c>directory/currentName</c> when it exists.</summary>
    public static IEnumerable<string> ReadRoots(string directory, string currentName)
    {
        var current = Path.Combine(directory, currentName);
        if (Directory.Exists(current))
            yield return current;
    }

    /// <summary>True when <paramref name="name"/> is a sidecar folder name.</summary>
    public static bool IsSidecarName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        return Current.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="name"/> is the backup folder name.</summary>
    public static bool IsBackupName(string? name) => string.Equals(name, Backups, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="path"/> lies inside a backup folder.</summary>
    public static bool IsInsideBackups(string path)
    {
        foreach (var name in new[] { Backups })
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
