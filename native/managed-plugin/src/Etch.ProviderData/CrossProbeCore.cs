using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Portable, exact-key resolver for M-E3 sync cross-probing.</summary>
public static class CrossProbeCore
{
    public const string Schema = "org.etch.design-cross-probe";
    public const string Version = "1.0.0";

    public static JsonObject Build(JsonObject syncArtifact, string differenceId, JsonArray schematicObjects, JsonArray pcbObjects)
    {
        var sync = SyncResultCore.Verify(syncArtifact);
        var syncCanonical = sync["canonical"]!.AsObject();
        var difference = syncCanonical["differences"]!.AsArray().OfType<JsonObject>()
            .SingleOrDefault(value => Text(value, "difference_id") == differenceId)
            ?? throw new InvalidDataException("Sync difference was not found: " + differenceId);
        var fields = difference["fields"]!.AsObject();
        var selectors = Selectors(fields["values"]!.AsObject(), Text(fields, "object_kind"));
        var schematic = Resolve("schematic", schematicObjects, selectors);
        var pcb = Resolve("pcb", pcbObjects, selectors);
        var status = CombinedStatus(schematic, pcb, selectors.Count);
        var canonical = new JsonObject
        {
            ["sync_content_hash"] = sync["content_hash"]!.DeepClone(),
            ["difference_id"] = differenceId,
            ["difference_kind"] = difference["kind"]!.DeepClone(),
            ["object_kind"] = fields["object_kind"]!.DeepClone(),
            ["selectors"] = new JsonObject(selectors.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, new JsonArray(pair.Value.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray())))),
            ["resolution_status"] = status,
            ["schematic"] = schematic,
            ["pcb"] = pcb,
            ["reason"] = selectors.Count == 0 ? "CROSS_PROBE_SEMANTIC_IDENTITY_ABSENT" :
                status == "ambiguous" ? "CROSS_PROBE_IDENTITY_AMBIGUOUS" :
                status == "impossible" ? "CROSS_PROBE_IDENTITY_NOT_FOUND" : null
        };
        return new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["canonical"] = canonical,
            ["content_hash"] = DesignMerkle.QualifiedHash(canonical),
            ["advisory"] = new JsonObject()
        };
    }

    private static SortedDictionary<string, HashSet<string>> Selectors(JsonObject values, string objectKind)
    {
        var result = new SortedDictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var pair in values)
        {
            if (pair.Value is not JsonValue scalar || !scalar.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value))
                continue;
            var key = pair.Key.ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
            if (key.StartsWith("object1_", StringComparison.Ordinal) || key.StartsWith("object2_", StringComparison.Ordinal))
                key = key[8..];
            var target = key switch
            {
                "unique_id" or "native_unique_id" or "object_unique_id" => value.StartsWith("\\", StringComparison.Ordinal) ? "compiled_unique_id" : "unique_id",
                "source_unique_id" or "component_unique_id" => "source_unique_id",
                "designator" or "component_designator" or "source_designator" or "old_designator" or "new_designator" => "designator",
                "terminal" or "pin" or "pin_name" or "pin_designator" or "pad" or "pad_name" or "pad_designator" => "terminal",
                "net" or "net_name" or "old_net" or "new_net" => "net_name",
                "sheet_unique_id" => "sheet_unique_id",
                "name" when objectKind.Contains("Net", StringComparison.OrdinalIgnoreCase) => "net_name",
                "name" when objectKind.Contains("Component", StringComparison.OrdinalIgnoreCase) => "designator",
                _ => null
            };
            if (target is null)
                continue;
            if (!result.TryGetValue(target, out var bucket))
                result[target] = bucket = new(StringComparer.OrdinalIgnoreCase);
            bucket.Add(value.Trim());
        }
        return result;
    }

    private static JsonObject Resolve(string side, JsonArray source, IReadOnlyDictionary<string, HashSet<string>> selectors)
    {
        if (selectors.Count == 0)
            return new()
            {
                ["status"] = "impossible",
                ["matches"] = new JsonArray(),
                ["reason"] = "semantic identity absent"
            };
        var pool = source.OfType<JsonObject>().Where(candidate => !selectors.ContainsKey("terminal") || !string.IsNullOrWhiteSpace(candidate["terminal"]?.GetValue<string>())).ToArray();
        var usable = selectors.Where(selector => pool.Any(candidate => !string.IsNullOrWhiteSpace(candidate[selector.Key]?.GetValue<string>())))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (usable.Count == 0)
            return new()
            {
                ["side"] = side,
                ["status"] = "impossible",
                ["matches"] = new JsonArray(),
                ["used_selectors"] = new JsonArray(),
                ["unavailable_selectors"] = new JsonArray(selectors.Keys.Select(value => (JsonNode?)value).ToArray()),
                ["reason"] = "no native object vocabulary for supplied semantic identity"
            };
        var matches = pool.Where(candidate => usable.All(selector =>
        {
            var actual = candidate[selector.Key]?.GetValue<string>();
            return actual is not null && selector.Value.Contains(actual);
        })).OrderBy(candidate => Text(candidate, "stable_address"), StringComparer.Ordinal).ToArray();
        var status = matches.Length switch
        {
            0 => "impossible",
            1 => "resolved",
            _ => "ambiguous"
        };
        return new JsonObject
        {
            ["side"] = side,
            ["status"] = status,
            ["matches"] = new JsonArray(matches.Select(value => (JsonNode?)Portable(value)).ToArray()),
            ["used_selectors"] = new JsonArray(usable.Keys.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()),
            ["unavailable_selectors"] = new JsonArray(selectors.Keys.Except(usable.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()),
            ["reason"] = status == "resolved" ? null : status == "ambiguous" ? "multiple exact semantic matches" : "no exact semantic match"
        };
    }

    private static JsonObject Portable(JsonObject value)
    {
        var copy = value.DeepClone().AsObject();
        copy.Remove("native_path");
        return copy;
    }

    private static string CombinedStatus(JsonObject schematic, JsonObject pcb, int selectorCount)
    {
        if (selectorCount == 0)
            return "impossible";
        var left = Text(schematic, "status");
        var right = Text(pcb, "status");
        if (left == "ambiguous" || right == "ambiguous")
            return "ambiguous";
        if (left == "resolved" && right == "resolved")
            return "resolved";
        if (left == "resolved" || right == "resolved")
            return "partial";
        return "impossible";
    }

    private static string Text(JsonObject value, string key) => value[key]?.GetValue<string>() ?? throw new InvalidDataException("Required string missing: " + key);
}
