using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Etch;

/// <summary>
/// Post-apply guard for library.state.apply/converge (LIBEDGE7). The native save writes the whole
/// library, so a resource the plan did not touch can still change (a legacy-format PcbLib is upgraded
/// on save and AD re-tessellates the arc outlines of extruded 3D bodies). Every resource the plan did
/// not create, update, move or delete must read back with the same semantic hash as before the apply.
/// </summary>
public static class LibraryApplyGuards
{
    /// <summary>Rows for untouched resources whose readback differs from the pre-apply observation,
    /// or that vanished or appeared. <paramref name="expectedHash"/>(before, after) is the hash the
    /// before-spec must have to count as equal (the planner's effective-spec hash);
    /// <paramref name="specHash"/>(spec) hashes the readback spec.</summary>
    public static JsonArray UntouchedChanges(IReadOnlyDictionary<string, JsonObject> before, IReadOnlyDictionary<string, JsonObject> after,
        IEnumerable<JsonNode?> changes, Func<JsonObject, JsonObject?, string> expectedHash, Func<JsonNode, string> specHash)
    {
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes)
        {
            if (change?["address"] is JsonValue address)
                touched.Add(address.GetValue<string>());
            if (change?["from_address"] is JsonValue from)
                touched.Add(from.GetValue<string>());
        }
        var rows = new JsonArray();
        foreach (var address in before.Keys.Union(after.Keys).Where(value => !touched.Contains(value)).OrderBy(value => value, StringComparer.Ordinal))
        {
            before.TryGetValue(address, out var a);
            after.TryGetValue(address, out var b);
            var ah = a is null ? null : expectedHash(a, b);
            var bh = b is null ? null : specHash(b["spec"]!);
            if (ah == bh)
                continue;
            var row = new JsonObject
            {
                ["address"] = address,
                ["name"] = (a ?? b)!["name"]?.DeepClone(),
                ["change"] = a is null ? "appeared" : b is null ? "vanished" : "changed",
                ["before_hash"] = ah is null ? null : "sha256:" + ah,
                ["after_hash"] = bh is null ? null : "sha256:" + bh
            };
            if (a is not null && b is not null)
                row["differing_kinds"] = DifferingKinds(a["spec"]?["primitives"] as JsonArray, b["spec"]?["primitives"] as JsonArray);
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>Primitive kinds whose multiset of primitives differs (order-insensitive), for the report.</summary>
    private static JsonArray DifferingKinds(JsonArray? before, JsonArray? after)
    {
        static Dictionary<string, List<string>> Group(JsonArray? primitives) => (primitives ?? new JsonArray())
            .OfType<JsonObject>()
            .GroupBy(value => value["kind"]?.GetValue<string>() ?? "?", StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(value => value.ToJsonString()).OrderBy(value => value, StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
        var a = Group(before);
        var b = Group(after);
        var kinds = new JsonArray();
        foreach (var kind in a.Keys.Union(b.Keys).OrderBy(value => value, StringComparer.Ordinal))
            if (!a.TryGetValue(kind, out var x) || !b.TryGetValue(kind, out var y) || !x.SequenceEqual(y, StringComparer.Ordinal))
                kinds.Add((JsonNode?)kind);
        return kinds;
    }
}
