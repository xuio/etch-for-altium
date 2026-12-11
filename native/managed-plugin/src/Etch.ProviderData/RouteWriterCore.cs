using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Etch.ProviderData;

/// <summary>
/// H256 route writer, plan half (twin of src/etch_for_altium/route_writer.py): a pcb/route/* resource plans as
/// resource_type "route"; its change is the member delta of canonical segments (every field except the provider-owned
/// id and altium). The native writer removes what a removed member covers and creates the added members.
/// </summary>
public static class RouteWriterCore
{
    public const string RouteSchema = "org.etch.pcb-route-geometry";
    public const string ResourceType = "route";
    private static readonly string[] Kinds = ["track", "arc", "via"];

    // Python twin: json.dumps(sort_keys=True, separators=(",", ":"), ensure_ascii=False); "+3V3" must stay "+", not \u002B.
    private static readonly JsonSerializerOptions Compact = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static bool IsRoute(JsonObject? resource) => resource?["schema"]?.GetValue<string>() == RouteSchema;

    public static string TypeOf(JsonObject resource) =>
        IsRoute(resource) ? ResourceType : resource["resource_type"]?.GetValue<string>() ?? "";

    /// <summary>Canonical member text: sorted keys at every level, compact, id/altium dropped (Python json.dumps sort_keys twin).</summary>
    public static string SegmentKey(JsonObject segment)
    {
        var kind = segment["kind"]?.GetValue<string>();
        if (kind is null || !Kinds.Contains(kind))
            throw new InvalidDataException($"ROUTE_SEGMENT_KIND_INVALID: segment kind must be track, arc or via: {kind}");
        var member = new JsonObject();
        foreach (var (key, value) in segment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            if (key is not ("id" or "altium"))
                member[key] = Sorted(value);
        return member.ToJsonString(Compact);
    }

    private static JsonNode? Sorted(JsonNode? value) => value switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, Sorted(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Sorted).ToArray()),
        _ => value?.DeepClone()
    };

    private static JsonObject[] Segments(JsonObject? route) =>
        route?["segments"] is JsonArray rows ? rows.OfType<JsonObject>().ToArray() : [];

    public static JsonObject Delta(JsonObject? before, JsonObject? after)
    {
        var have = Count(Segments(before));
        var want = Count(Segments(after));
        var oldIds = Ids(Segments(before));
        var newIds = Ids(Segments(after));
        return new JsonObject
        {
            ["remove_members"] = Members(Minus(have, want)),
            ["add_members"] = Members(Minus(want, have)),
            ["modified"] = new JsonArray(oldIds.Keys.Intersect(newIds.Keys).Where(id => oldIds[id] != newIds[id])
                .Order(StringComparer.Ordinal).Select(id => (JsonNode?)id).ToArray())
        };
    }

    public static JsonArray Changes(JsonObject? before, JsonObject after)
    {
        var delta = Delta(before, after);
        var removed = delta["remove_members"]!.AsArray().Count;
        var added = delta["add_members"]!.AsArray().Count;
        if (removed == 0 && added == 0)
            return [];
        return [new JsonObject
        {
            ["path"] = "/segments", ["before"] = Segments(before).Length, ["after"] = Segments(after).Length,
            ["removed"] = removed, ["added"] = added
        }];
    }

    private static Dictionary<string, int> Count(IEnumerable<JsonObject> segments)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var segment in segments)
            counts[SegmentKey(segment)] = counts.GetValueOrDefault(SegmentKey(segment)) + 1;
        return counts;
    }

    private static Dictionary<string, string> Ids(IEnumerable<JsonObject> segments) =>
        segments.Where(segment => segment["id"]?.GetValue<string>() is { Length: > 0 })
            .GroupBy(segment => segment["id"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => SegmentKey(group.Last()), StringComparer.Ordinal);

    private static List<string> Minus(Dictionary<string, int> left, Dictionary<string, int> right) =>
        left.SelectMany(pair => Enumerable.Repeat(pair.Key, Math.Max(0, pair.Value - right.GetValueOrDefault(pair.Key))))
            .Order(StringComparer.Ordinal).ToList();

    private static JsonArray Members(IEnumerable<string> keys) =>
        new(keys.Select(key => JsonNode.Parse(key)).ToArray());
}
