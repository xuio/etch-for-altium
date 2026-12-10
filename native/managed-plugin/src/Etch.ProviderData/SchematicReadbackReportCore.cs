using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>The SCHEMATIC_READBACK_MISMATCH report of schematic.apply (B8): every operation whose reopened sheet does not
/// read back as planned, each with the native id and the object the sheet actually holds there. "There" is the
/// primitive with the planned UniqueId when the sheet still has one (<c>found_by = "unique_id"</c>), else the primitive at
/// the planned <c>at_internal</c> location, preferring the planned kind (<c>found_by = "location"</c>), else nothing.
/// The list is capped at <see cref="Cap"/> entries in operation order; <c>mismatches_omitted</c> counts the rest.</summary>
public static class SchematicReadbackReportCore
{
    public const int Cap = 20;

    /// <summary>One failed operation: planned id, kind, action and properties, plus the read-back primitive that
    /// carries the planned id (null when the reopened sheet has none).</summary>
    public sealed record Mismatch(string Id, string Kind, string Action, JsonNode? Expected, JsonNode? FoundById);

    public static JsonObject Report(IReadOnlyList<Mismatch> mismatches, IReadOnlyList<JsonNode?> readback)
    {
        var entries = new JsonArray();
        foreach (var mismatch in mismatches.Take(Cap))
        {
            var (found, foundBy) = mismatch.FoundById is not null
                ? (mismatch.FoundById, "unique_id")
                : AtExpectedPlace(mismatch, readback) is { } placed ? (placed, "location") : ((JsonNode?)null, (string?)null);
            entries.Add(new JsonObject
            {
                ["id"] = mismatch.Id,
                ["kind"] = mismatch.Kind,
                ["action"] = mismatch.Action,
                ["expected"] = mismatch.Expected?.DeepClone(),
                ["found_native_id"] = found?["unique_id"]?.DeepClone(),
                ["found_object"] = found?.DeepClone(),
                ["found_by"] = foundBy
            });
        }
        return new JsonObject
        {
            ["mismatch_count"] = mismatches.Count,
            ["mismatches"] = entries,
            ["mismatches_omitted"] = Math.Max(0, mismatches.Count - Cap)
        };
    }

    static JsonNode? AtExpectedPlace(Mismatch mismatch, IReadOnlyList<JsonNode?> readback)
    {
        if (mismatch.Expected?["at_internal"] is not JsonArray { Count: 2 } at)
            return null;
        var x = at[0]!.GetValue<int>();
        var y = at[1]!.GetValue<int>();
        var here = readback.Where(primitive => primitive?["location"] is JsonObject location
            && Coordinate(location, "x", "X") == x && Coordinate(location, "y", "Y") == y).ToList();
        var wanted = Normalize(mismatch.Kind);
        return here.FirstOrDefault(primitive => Normalize(primitive?["specific"]?["kind"]?.GetValue<string>()) == wanted) ?? here.FirstOrDefault();
    }

    static int? Coordinate(JsonObject point, string lower, string upper) =>
        (point[lower] ?? point[upper]) is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    static string Normalize(string? kind) => (kind ?? "").Replace('_', '-').ToLowerInvariant();
}
