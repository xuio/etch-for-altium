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
        return new JsonObject { ["verified"] = true, ["removed"] = removed, ["cleanup_errors"] = errors };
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
