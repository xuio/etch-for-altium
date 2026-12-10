using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// The unrelated-resource retention check of a PcbDoc board-state apply, without the Altium SDK: which observed
/// resources changed outside the operation set, which of those changes are only the moved components' own footprint
/// copper, and a bounded, property-level description of the rest for the caller.
/// </summary>
public static class DesignChurnCore
{
    /// <summary>Most changed resources described in full; the rest are counted.</summary>
    public const int MaxChanges = 16;
    /// <summary>Most changed JSON pointers listed per resource; the rest are counted.</summary>
    public const int MaxPointers = 8;
    /// <summary>Longest rendered before/after value (compact JSON), in characters.</summary>
    public const int MaxValueChars = 120;

    /// <summary>The correlation keys of the components the operation set touches (their own footprint primitives are
    /// tagged with this key: route segments and footprint keepouts).</summary>
    public static HashSet<string> OperationComponentKeys(IReadOnlyDictionary<string, JsonObject> observed, IEnumerable<string> operationAddresses)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var address in operationAddresses)
        {
            if (!address.StartsWith("pcb/component/", StringComparison.Ordinal) || !observed.TryGetValue(address, out var resource))
                continue;
            if (resource["spec"]?["source_link"]?["correlation_key"] is JsonValue value && value.TryGetValue<string>(out var key) && key.Length > 0)
                keys.Add(key);
        }
        return keys;
    }

    /// <summary>The placement fields of a component resource: a change to any of them moves the part (and Altium
    /// re-places it, dragging and splitting the board tracks connected to its pads).</summary>
    public static readonly string[] PlacementFields = ["at_nm", "rotation_udeg", "side"];

    /// <summary>True when the desired component spec places the part where the observed spec has it (same
    /// <see cref="PlacementFields"/>): such an operation only changes the lock flag and must not re-place the part or
    /// enter the moved set (a lock-only apply re-placing the part split connected tracks = UNRELATED_BOARD_CHURN).</summary>
    public static bool PlacementUnchanged(JsonObject? desired, JsonObject? observed)
        => desired is not null && observed is not null
           && PlacementFields.All(field => JsonNode.DeepEquals(desired[field], observed[field]));

    /// <summary>The component key of a route segment that is a footprint primitive, or null for board routing.</summary>
    public static string? SegmentComponentKey(JsonNode? segment)
        => segment?["altium"]?["component_key"] is JsonValue value && value.TryGetValue<string>(out var key) && key.Length > 0 ? key : null;

    /// <summary>The component key of a resource that is a footprint primitive (a footprint keepout), or null.</summary>
    public static string? ResourceComponentKey(JsonObject? resource)
        => resource?["altium"]?["component_key"] is JsonValue value && value.TryGetValue<string>(out var key) && key.Length > 0 ? key : null;

    /// <summary>True when every present side of a change is a footprint primitive of a moved component (it moves, or is
    /// re-minted under a new address, with its component).</summary>
    public static bool OwnedByMovedComponent(JsonObject? before, JsonObject? after, IReadOnlySet<string> componentKeys)
    {
        if (componentKeys.Count == 0 || (before is null && after is null))
            return false;
        return (before is null || ResourceComponentKey(before) is { } a && componentKeys.Contains(a))
               && (after is null || ResourceComponentKey(after) is { } b && componentKeys.Contains(b));
    }

    /// <summary>A clone of <paramref name="resource"/> without the route segments owned by <paramref name="componentKeys"/>
    /// (null in, null out; non-route resources come back unchanged).</summary>
    public static JsonObject? WithoutComponentSegments(JsonObject? resource, IReadOnlySet<string> componentKeys)
    {
        if (resource is null)
            return null;
        var copy = resource.DeepClone().AsObject();
        if (componentKeys.Count == 0 || copy["schema"]?.GetValue<string>() != "org.etch.pcb-route-geometry" || copy["segments"] is not JsonArray segments)
            return copy;
        for (var index = segments.Count - 1; index >= 0; index--)
            if (SegmentComponentKey(segments[index]) is { } key && componentKeys.Contains(key))
                segments.RemoveAt(index);
        return copy;
    }

    /// <summary>Split the resources whose retention hash changed outside <paramref name="affected"/> into the moved
    /// components' own footprint copper (expected) and real churn. <paramref name="hash"/> is the caller's retention
    /// hash (it removes <c>ignore_changes</c> paths).</summary>
    public static (string[] Expected, string[] Unrelated) Classify(IReadOnlyDictionary<string, JsonObject> before, IReadOnlyDictionary<string, JsonObject> after,
        IReadOnlySet<string> affected, IReadOnlySet<string> componentKeys, Func<JsonObject, string> hash)
    {
        var expected = new List<string>();
        var unrelated = new List<string>();
        foreach (var address in before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (affected.Contains(address))
                continue;
            var a = before.GetValueOrDefault(address);
            var b = after.GetValueOrDefault(address);
            if (a is not null && b is not null && hash(a) == hash(b))
                continue;
            if (a is not null && b is not null && hash(WithoutComponentSegments(a, componentKeys)!) == hash(WithoutComponentSegments(b, componentKeys)!))
                expected.Add(address);
            else if (OwnedByMovedComponent(a, b, componentKeys))
                expected.Add(address);
            else
                unrelated.Add(address);
        }
        return (expected.ToArray(), unrelated.ToArray());
    }

    /// <summary>The bounded error detail for <c>UNRELATED_BOARD_CHURN</c>: per resource its type, the kind of change
    /// and the changed JSON pointers with compact before/after values.</summary>
    public static JsonObject Describe(IReadOnlyList<string> addresses, IReadOnlyDictionary<string, JsonObject> before, IReadOnlyDictionary<string, JsonObject> after,
        Func<JsonObject, string> hash)
    {
        var changes = new JsonArray();
        foreach (var address in addresses.Take(MaxChanges))
        {
            var a = before.GetValueOrDefault(address);
            var b = after.GetValueOrDefault(address);
            var pointers = new List<JsonObject>();
            var total = 0;
            Diff(a, b, "", pointers, ref total);
            var row = new JsonObject
            {
                ["address"] = address,
                ["resource_type"] = Type(b ?? a),
                ["change"] = a is null ? "added" : b is null ? "removed" : "modified",
                ["before_hash"] = a is null ? null : hash(a),
                ["after_hash"] = b is null ? null : hash(b),
                ["pointers_total"] = total,
                ["pointers"] = new JsonArray(pointers.Select(item => (JsonNode?)item).ToArray())
            };
            if (total > pointers.Count)
                row["pointers_truncated"] = true;
            changes.Add(row);
        }
        var result = new JsonObject
        {
            ["changes_total"] = addresses.Count,
            ["changes"] = changes
        };
        if (addresses.Count > MaxChanges)
        {
            result["changes_truncated"] = true;
            result["more_addresses"] = new JsonArray(addresses.Skip(MaxChanges).Take(MaxChanges * 4).Select(value => (JsonNode?)value).ToArray());
        }
        return result;
    }

    private static string Type(JsonObject? resource)
        => resource?["resource_type"]?.GetValue<string>()
           ?? (resource?["schema"]?.GetValue<string>() == "org.etch.pcb-route-geometry" ? "route" : resource?["schema"]?.GetValue<string>() ?? "unknown");

    /// <summary>Changed leaves as JSON pointers. Arrays of objects that all carry a string <c>id</c> are matched by id
    /// (pointer segment <c>id=…</c>) so one moved segment does not shift every later index.</summary>
    internal static void Diff(JsonNode? a, JsonNode? b, string pointer, List<JsonObject> sink, ref int total)
    {
        if (JsonNode.DeepEquals(a, b))
            return;
        if (a is JsonObject objectA && b is JsonObject objectB)
        {
            foreach (var key in objectA.Select(pair => pair.Key).Union(objectB.Select(pair => pair.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Diff(objectA[key], objectB[key], pointer + "/" + Escape(key), sink, ref total);
            return;
        }
        if (a is JsonArray arrayA && b is JsonArray arrayB)
        {
            if (Ids(arrayA) is { } idsA && Ids(arrayB) is { } idsB)
            {
                foreach (var id in idsA.Keys.Union(idsB.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    Diff(idsA.GetValueOrDefault(id), idsB.GetValueOrDefault(id), pointer + "/id=" + Escape(id), sink, ref total);
                return;
            }
            for (var index = 0; index < Math.Max(arrayA.Count, arrayB.Count); index++)
                Diff(index < arrayA.Count ? arrayA[index] : null, index < arrayB.Count ? arrayB[index] : null, pointer + "/" + index, sink, ref total);
            return;
        }
        total++;
        if (sink.Count < MaxPointers)
            sink.Add(new JsonObject
            {
                ["pointer"] = pointer.Length == 0 ? "/" : pointer,
                ["before"] = Render(a),
                ["after"] = Render(b)
            });
    }

    private static Dictionary<string, JsonNode>? Ids(JsonArray array)
    {
        if (array.Count == 0)
            return null;
        var map = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            if (item is not JsonObject value || value["id"] is not JsonValue id || !id.TryGetValue<string>(out var text) || !map.TryAdd(text, value))
                return null;
        }
        return map;
    }

    private static JsonNode? Render(JsonNode? value)
    {
        if (value is null)
            return null;
        var text = value.ToJsonString();
        return text.Length <= MaxValueChars ? value.DeepClone() : JsonValue.Create(text[..MaxValueChars] + "…");
    }

    private static string Escape(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
