using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// CLOSEAUDIT6D (CLOSELIVE12 Flag 1 ruling, pattern BOOKFIX1 CleanupAfterVerifiedRollback): what happens to the byte
/// backups a writing action took once its own rollback has run. A VERIFIED rollback deletes each backup it made (file, or
/// folder recursively); a failure to delete does not undo the verified rollback, it is listed in cleanup_errors. An
/// UNVERIFIED rollback keeps every backup and the reply names them (<see cref="KeptPath"/> = backup_path).
/// </summary>
public static class RollbackBackupCleanup
{
    public static JsonObject AfterRollback(bool verified, string? backup) => AfterRollback(verified, new[] { backup });

    public static JsonObject AfterRollback(bool verified, IEnumerable<string?> backups)
    {
        var paths = backups.Where(path => !string.IsNullOrEmpty(path)).Select(path => path!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (!verified)
            return new JsonObject { ["verified"] = false, ["kept"] = new JsonArray(paths.Select(path => (JsonNode?)path).ToArray()) };
        var removed = new JsonArray();
        var errors = new JsonArray();
        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                else if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                removed.Add(path);
            }
            catch (Exception error) { errors.Add(path + ": " + error.Message); }
        }
        RemoveEmptyBackupFolders(paths);
        return new JsonObject { ["verified"] = true, ["removed"] = removed, ["cleanup_errors"] = errors };
    }

    /// <summary>CLOSEAUDIT7: after a verified cleanup, a <c>.etch-backups</c> folder that held one of the removed backups
    /// and is now empty is removed too; a folder that still holds anything (other backups, other jobs) stays. Best effort:
    /// a folder that cannot be removed stays and the reply shape is unchanged.</summary>
    static void RemoveEmptyBackupFolders(IEnumerable<string> paths)
    {
        var folders = paths
            .Select(path => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)))
            .Where(folder => !string.IsNullOrEmpty(folder) && string.Equals(Path.GetFileName(folder), EtchSidecars.Backups, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder!).Any())
                    Directory.Delete(folder!, recursive: false);
            }
            catch (Exception) { /* stays; not a cleanup error */ }
        }
    }

    /// <summary>backup_path for the reply: null after a verified rollback (nothing kept), the path when one backup was
    /// kept, the list when several were.</summary>
    public static object? KeptPath(JsonObject cleanup)
    {
        if (cleanup["kept"] is not JsonArray kept || kept.Count == 0)
            return null;
        var paths = kept.Select(node => node!.GetValue<string>()).ToArray();
        return paths.Length == 1 ? paths[0] : paths;
    }
}
