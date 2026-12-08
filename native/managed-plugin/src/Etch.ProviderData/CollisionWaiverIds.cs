using System.Text;
using System.Text.Json;

namespace Etch.ProviderData;

/// <summary>
/// The collision ids a waiver may name: those reported by the last multiboard.assembly.validate of the same MbaDoc
/// (bound to its sha256). Validate records them in the instance state folder (hash-named file, ids only); waivers.apply
/// refuses an id that run did not report, and refuses every waiver when no run of that exact MbaDoc is recorded.
/// </summary>
public static class CollisionWaiverIds
{
    public const string UnknownCode = "COLLISION_ID_UNKNOWN";
    public const string ValidationRequiredCode = "COLLISION_VALIDATION_REQUIRED";
    const string Schema = "org.etch.multiboard-collision-ids";
    /// <summary>Records kept (newest by write time); older MbaDoc revisions need a fresh validation.</summary>
    public const int Retained = 64;

    static string RecordPath(string stateRoot, string mbaHash)
    {
        if (mbaHash.Length != 64 || !mbaHash.All(Uri.IsHexDigit))
            throw new ArgumentException("MbaDoc sha256 must be 64 hex digits.", nameof(mbaHash));
        return Path.Combine(stateRoot, "multiboard-collisions", mbaHash.ToLowerInvariant() + ".json");
    }

    /// <summary>Record the ids one validation reported for this MbaDoc hash (replaces the previous record).</summary>
    public static void Record(string stateRoot, string mbaHash, IEnumerable<string> collisionIds)
    {
        var path = RecordPath(stateRoot, mbaHash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var body = JsonSerializer.Serialize(new
        {
            schema = Schema,
            mbadoc_sha256 = mbaHash.ToLowerInvariant(),
            collision_ids = collisionIds.Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray()
        });
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, body, new UTF8Encoding(false));
        File.Move(temporary, path, true);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        foreach (var old in new DirectoryInfo(Path.GetDirectoryName(path)!).GetFiles("*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal).Skip(Retained))
            try { old.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>Null when no validation of this MbaDoc hash is recorded, else the indexes of the requested ids it did not report.</summary>
    public static int[]? UnknownIndexes(string stateRoot, string mbaHash, IReadOnlyList<string> requested)
    {
        var path = RecordPath(stateRoot, mbaHash);
        if (!File.Exists(path))
            return null;
        JsonDocument document;
        try { document = JsonDocument.Parse(File.ReadAllBytes(path)); }
        catch (JsonException) { return null; }      // a corrupt record counts as no validation
        using var _ = document;
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) || schema.GetString() != Schema ||
            !root.TryGetProperty("collision_ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
            return null;
        if (ids.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String))
            return null;
        var known = ids.EnumerateArray().Select(id => id.GetString() ?? "").ToHashSet(StringComparer.Ordinal);
        return [.. Enumerable.Range(0, requested.Count).Where(index => !known.Contains(requested[index]))];
    }
}
