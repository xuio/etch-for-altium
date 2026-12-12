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

    private static readonly Dictionary<string, string[]> MemberFields = new(StringComparer.Ordinal)
    {
        ["track"] = ["start_nm", "end_nm", "width_nm"],
        ["arc"] = ["center_nm", "radius_nm", "start_angle_udeg", "end_angle_udeg", "width_nm"],
        ["via"] = ["at_nm", "diameter_nm", "hole_diameter_nm", "start_layer", "stop_layer"]
    };
    private static readonly string[] CommonFields = ["kind", "layer", "net_address"];
    private static readonly string[] OptionalFields = ["id", "altium", "profile_address", "union_id", "tent_top", "tent_bottom"];
    private static readonly string[] PointFields = ["start_nm", "end_nm", "center_nm", "at_nm"];

    /// <summary>The pcb/net/* address a pcb/route/* address carries copper for (twin of route_writer.net_of).</summary>
    public static string NetOf(string address) =>
        "pcb/net/" + (address.StartsWith("pcb/route/", StringComparison.Ordinal) ? address["pcb/route/".Length..] : address);

    /// <summary>ROUTEW1G: why the native writer would refuse this member (null when it can write it): an object of a
    /// known kind with exactly the per-kind fields, integer *_nm/*_udeg values, [x, y] points, boolean tenting, on
    /// <paramref name="netAddress"/>. Twin of route_writer.member_problem (codes agree, wording may differ).</summary>
    public static string? MemberProblem(JsonNode? segment, string netAddress)
    {
        if (segment is not JsonObject member)
            return "a member must be an object";
        var kind = member["kind"] is JsonValue kindValue && kindValue.GetValueKind() == JsonValueKind.String ? kindValue.GetValue<string>() : null;
        if (kind is null || !MemberFields.TryGetValue(kind, out var fields))
            return $"member kind must be one of track, arc, via: {kind}";
        var required = CommonFields.Concat(fields).ToArray();
        var missing = required.Where(key => !member.ContainsKey(key)).ToArray();
        if (missing.Length > 0)
            return $"{kind} member lacks {string.Join(", ", missing)}";
        var unknown = member.Select(pair => pair.Key).Where(key => !required.Contains(key) && !OptionalFields.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            return $"{kind} member has unknown fields {string.Join(", ", unknown)} (lengths need the _nm suffix)";
        static bool Integer(JsonNode? value) => value is JsonValue number && number.GetValueKind() == JsonValueKind.Number && number.TryGetValue<long>(out _);
        static bool Text(JsonNode? value) => value is JsonValue text && text.GetValueKind() == JsonValueKind.String;
        foreach (var (key, value) in member)
        {
            var ok = PointFields.Contains(key) ? value is JsonArray xy && xy.Count == 2 && xy.All(Integer)
                : key.EndsWith("_nm", StringComparison.Ordinal) || key.EndsWith("_udeg", StringComparison.Ordinal) ? Integer(value)
                : key is "tent_top" or "tent_bottom" ? value is JsonValue flag && flag.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                : key is "layer" or "net_address" or "start_layer" or "stop_layer" or "id" ? Text(value)
                : key is "profile_address" or "union_id" ? value is null || Text(value)
                : true;
            if (!ok)
                return $"{kind} member field {key} has an invalid value {value?.ToJsonString() ?? "null"}";
        }
        var net = member["net_address"]!.GetValue<string>();
        return net == netAddress ? null : $"member net_address '{net}' is not the route's net '{netAddress}'";
    }

    /// <summary>ROUTEW1G: (code, reason) of a route operation the native writer would refuse, so the plan blocks it
    /// (plan clean => apply can succeed). Twin of route_writer.unwritable.</summary>
    /// <remarks>ROUTEW1H: <paramref name="nets"/> are the pcb/net/* addresses of the desired bundle; none = the net check
    /// is skipped (apply still refuses ROUTE_MEMBER_NET_UNKNOWN).</remarks>
    public static (string Code, string Reason)? Unwritable(string address, JsonObject? before, JsonObject after,
        IReadOnlySet<string>? nets = null)
    {
        if (before is null)
            return ("ROUTE_OPERATION_UNSUPPORTED", $"{address}: a route create is not written (a route applies only as an update of observed copper with its member delta)");
        var net = NetOf(address);
        var delta = Delta(before, after);
        foreach (var member in delta["remove_members"]!.AsArray().Concat(delta["add_members"]!.AsArray()))
            if (MemberProblem(member, net) is string problem)
                return ("ROUTE_MEMBER_INVALID", $"{address}: {problem}");
        if (nets is { Count: > 0 } && !nets.Contains(net))
            return ("ROUTE_MEMBER_NET_UNKNOWN", $"{address}: the route's net '{net}' is no net resource of the desired bundle");
        return null;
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
