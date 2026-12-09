using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Full caller keys of etch-placed free PCB primitives (pcb.primitives.apply), pure part. The native object carries only a
/// 16-bit ownership index (UnionIndex) that survives save/reopen; two keys can share an index. The ledger keeps the full key
/// per index in a sidecar file next to the board, so an apply only replaces or removes an existing owned object when the
/// ledger proves that the object was placed for exactly the requested key. Anything else is refused, never replaced.
/// </summary>
public static class PrimitiveKeyLedger
{
    public const int Version = 1;

    public sealed record Entry(string Key, string Kind);

    /// <summary>Ledger file of a board: <c>dir/.etch-primitive-keys/&lt;file name&gt;.json</c>.</summary>
    public static string PathFor(string boardPath)
        => Path.Combine(Path.GetDirectoryName(boardPath)!, EtchSidecars.PrimitiveKeys, Path.GetFileName(boardPath) + ".json");

    public static Dictionary<int, Entry> Parse(string? json)
    {
        var result = new Dictionary<int, Entry>();
        if (string.IsNullOrWhiteSpace(json))
            return result;
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("ledger is not a JSON object");
        if (root["version"]?.GetValue<int>() != Version)
            throw new InvalidDataException("unsupported ledger version");
        if (root["entries"] is JsonObject entries)
            foreach (var (index, value) in entries)
                if (int.TryParse(index, out var number) && value?["key"]?.GetValue<string>() is { } key)
                    result[number] = new Entry(key, value["kind"]?.GetValue<string>() ?? "");
        return result;
    }

    public static string Serialize(IReadOnlyDictionary<int, Entry> ledger)
    {
        var entries = new JsonObject();
        foreach (var (index, entry) in ledger.OrderBy(pair => pair.Key))
            entries[index.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonObject { ["key"] = entry.Key, ["kind"] = entry.Kind };
        return new JsonObject { ["version"] = Version, ["entries"] = entries }.ToJsonString(new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() });
    }

    /// <summary>
    /// Decision for a key whose ownership index already holds <paramref name="existingCount"/> owned objects:
    /// <c>free</c> (nothing there), <c>proven</c> (the ledger names exactly this key), <c>collision</c> (the ledger names
    /// another key) or <c>unproven</c> (no ledger entry; the stored key cannot be proven equal).
    /// </summary>
    public static string Check(IReadOnlyDictionary<int, Entry> ledger, int index, string key, int existingCount)
    {
        if (existingCount == 0)
            return "free";
        if (!ledger.TryGetValue(index, out var entry))
            return "unproven";
        return string.Equals(entry.Key, key, StringComparison.Ordinal) ? "proven" : "collision";
    }

    /// <summary>Ledger after an apply: placed keys set, removed indexes dropped.</summary>
    public static Dictionary<int, Entry> Update(IReadOnlyDictionary<int, Entry> ledger, IEnumerable<(int Index, string Key, string Kind)> placed, IEnumerable<int> removed)
    {
        var result = new Dictionary<int, Entry>(ledger);
        foreach (var index in removed)
            result.Remove(index);
        foreach (var (index, key, kind) in placed)
            result[index] = new Entry(key, kind);
        return result;
    }
}
