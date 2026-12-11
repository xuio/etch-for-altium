using System.Globalization;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>pcb.readouts.inspect (H243 RO-BOARD), board section: Altium's own Board Information totals, hole counts and
/// minimum drill diameters, and per-polygon area. SDK-free: the plugin (PcbReadoutBoardNative) takes the native reads and
/// passes the raw values here; ReadoutsBoardTests drives it with fake boards.
/// Raw input: <c>totals</c> {&lt;field&gt; int | &lt;field&gt;_error}, <c>holes</c> {provider_error?, &lt;count field&gt; int,
/// &lt;present field&gt; bool, &lt;diameter field&gt;_coord int | &lt;field&gt;_error}, <c>polygons</c> [{name, unique_id, layer,
/// net, area_native (float64 internal^2) | area_error}]. A value that is not available is null with a &lt;field&gt;_reason,
/// never a silent zero; a native count of 0 is a real reading. Units per H170: *_nm (int) + *_mm, outline_area_mm2 (the polygon OUTLINE area, Altium AreaSize, not the poured copper; poured copper: copper.inspect). unique_id may be null (Altium returns none for polygons).</summary>
public static class ReadoutsBoardCore
{
    public const string Schema = "org.etch.pcb-readouts-board";
    public const string Version = "0.1.0";

    /// <summary>1 Altium coordinate = 1/10000 mil = 2.54 nm.</summary>
    public const double NmPerCoord = 2.54;

    public static readonly string[] TotalFields =
        ["pad_count", "via_count", "component_count", "net_count", "unrouted_connection_count"];

    /// <summary>Hole count field, the presence flag that goes with it, and its minimum diameter field.</summary>
    public static readonly (string Count, string Present, string MinDiameter)[] HoleKinds =
    [
        ("plated_through_hole_count", "plated_through_hole_present", "min_plated_through_hole_diameter"),
        ("non_plated_through_hole_count", "non_plated_through_hole_present", "min_non_plated_through_hole_diameter"),
        ("mechanical_drill_hole_count", "mechanical_drill_present", "min_mechanical_drill_diameter"),
        ("laser_drill_hole_count", "laser_drill_present", "min_laser_drill_diameter"),
    ];

    /// <summary>The native source of every reply value (census READOUT-CENSUS row RO-BOARD).</summary>
    public static JsonObject Sources() => new()
    {
        ["pad_count"] = "board iterator, ePadObject (IPCB_BoardHelper.BoardIterator_Create + AddFilter_ObjectSet)",
        ["via_count"] = "board iterator, eViaObject",
        ["component_count"] = "board iterator, eComponentObject",
        ["net_count"] = "board iterator, eNetObject",
        ["unrouted_connection_count"] = "board iterator, eConnectionObject (ratsnest lines after connectivity refresh)",
        ["holes"] = "IPCB_ManufacturingInfo_Holes via IPCB_ManufacturingInfoProviderHelper.GetManufacturingInfo + IPCB_ManufacturingInfoHelper.GetHolesInfo",
        ["min_drill"] = "etch arithmetic: smallest of the native min_mechanical_drill_diameter and min_laser_drill_diameter",
        ["polygon_area"] = "IPCB_Polygon.GetState_AreaSize (internal units squared)",
    };

    public static long CoordToNm(long coord) =>
        checked((long)Math.Round(coord * NmPerCoord, MidpointRounding.AwayFromZero));

    public static JsonObject Build(JsonObject spec)
    {
        var totals = Totals(spec["totals"] as JsonObject ?? new JsonObject());
        var holes = Holes(spec["holes"] as JsonObject ?? new JsonObject());
        var polygons = new JsonArray();
        foreach (var raw in (spec["polygons"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            polygons.Add(PolygonRow(raw));
        return new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["sources"] = Sources(),
            ["totals"] = totals,
            ["holes"] = holes,
            ["polygon_count"] = polygons.Count,
            ["polygons"] = polygons,
            ["unavailable_fields"] = Histogram(totals, holes, polygons)
        };
    }

    public static JsonObject Totals(JsonObject raw)
    {
        var row = new JsonObject();
        foreach (var field in TotalFields)
            Count(row, raw, field, null);
        return row;
    }

    public static JsonObject Holes(JsonObject raw)
    {
        var row = new JsonObject();
        var provider = raw["provider_error"] is { } error ? "manufacturing info unavailable: " + error.GetValue<string>() : null;
        foreach (var (count, present, diameter) in HoleKinds)
        {
            Count(row, raw, count, provider);
            Flag(row, raw, present, provider);
            Diameter(row, raw, diameter, provider, row[count]?.GetValue<int>(), row[present]?.GetValue<bool>());
        }
        MinDrill(row);
        return row;
    }

    public static JsonObject PolygonRow(JsonObject raw)
    {
        var row = new JsonObject
        {
            ["name"] = raw["name"]?.DeepClone(),
            ["unique_id"] = raw["unique_id"]?.DeepClone(),
            ["layer"] = raw["layer"]?.DeepClone(),
            ["net"] = raw["net"]?.DeepClone()
        };
        string? reason = raw["area_error"] is { } error ? "native read failed: " + error.GetValue<string>()
            : !raw.ContainsKey("area_native") ? "not read"
            : raw["area_native"] is null ? "native value null" : null;
        double? native = null;
        if (reason is null)
        {
            native = Native(raw["area_native"]!);
            if (!double.IsFinite(native.Value))
                reason = "native value not finite";
            else if (native < 0)
                reason = "native value negative (" + native.Value.ToString("R", CultureInfo.InvariantCulture) + ")";
            else if (native == 0)
                reason = "altium-zero-area: AreaSize reports 0 (polygon shelved, not poured or empty outline)";
        }
        row["outline_area_mm2"] = reason is null ? Math.Round(native!.Value * NmPerCoord * NmPerCoord / 1e12, 6) : null;
        row["area_native"] = native is { } v && double.IsFinite(v) ? v : null;
        if (reason is not null)
            row["outline_area_reason"] = reason;
        return row;
    }

    static void Count(JsonObject row, JsonObject raw, string field, string? provider)
    {
        string? reason = provider ?? (raw[field + "_error"] is { } error ? "native read failed: " + error.GetValue<string>()
            : !raw.ContainsKey(field) ? "not read"
            : raw[field] is null ? "native value null" : null);
        int? value = null;
        if (reason is null)
        {
            var native = Long(raw[field]!);
            if (native < 0)
                reason = $"native value negative ({native.ToString(CultureInfo.InvariantCulture)})";
            else if (native > int.MaxValue)
                reason = "native value out of range";
            else
                value = (int)native;
        }
        row[field] = value;
        if (reason is not null)
            row[field + "_reason"] = reason;
    }

    static void Flag(JsonObject row, JsonObject raw, string field, string? provider)
    {
        string? reason = provider ?? (raw[field + "_error"] is { } error ? "native read failed: " + error.GetValue<string>()
            : raw[field] is null ? "not read" : null);
        row[field] = reason is null ? raw[field]!.GetValue<bool>() : null;
        if (reason is not null)
            row[field + "_reason"] = reason;
    }

    static void Diameter(JsonObject row, JsonObject raw, string field, string? provider, int? count, bool? present)
    {
        string? reason = provider ?? (raw[field + "_error"] is { } error ? "native read failed: " + error.GetValue<string>()
            : !raw.ContainsKey(field + "_coord") ? "not read"
            : raw[field + "_coord"] is null ? "native value null" : null);
        long? nm = null;
        if (reason is null)
        {
            var coord = Long(raw[field + "_coord"]!);
            if (coord < 0)
                reason = $"native value negative ({coord.ToString(CultureInfo.InvariantCulture)})";
            else if (count == 0 || present == false)
                reason = "no such holes on the board";
            else if (coord == 0)
                reason = "altium-zero-with-holes: AD26 reports 0 although the board has such holes";
            else
                nm = CoordToNm(coord);
        }
        row[field + "_nm"] = nm;
        row[field + "_mm"] = nm is null ? null : Mm(nm.Value);
        if (reason is not null)
            row[field + "_reason"] = reason;
    }

    /// <summary>Board Information "min drill": the smaller of the two native drill minima (mechanical, laser) that are
    /// available; null with a reason when neither is.</summary>
    static void MinDrill(JsonObject row)
    {
        var candidates = new[] { ("mechanical", row["min_mechanical_drill_diameter_nm"]), ("laser", row["min_laser_drill_diameter_nm"]) }
            .Where(c => c.Item2 is not null)
            .Select(c => (Kind: c.Item1, Nm: c.Item2!.GetValue<long>()))
            .OrderBy(c => c.Nm).ThenBy(c => c.Kind, StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
        {
            row["min_drill_nm"] = null;
            row["min_drill_mm"] = null;
            row["min_drill_from"] = null;
            row["min_drill_reason"] = "mechanical: " + row["min_mechanical_drill_diameter_reason"] + "; laser: " + row["min_laser_drill_diameter_reason"];
            return;
        }
        row["min_drill_nm"] = candidates[0].Nm;
        row["min_drill_mm"] = Mm(candidates[0].Nm);
        row["min_drill_from"] = candidates[0].Kind;
    }

    /// <summary>A float64 as a JSON number, or a non-finite double in its string form ("NaN", "Infinity").</summary>
    static double Native(JsonNode value) =>
        value is JsonValue v && v.TryGetValue<string>(out var text)
            ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            : value.GetValue<double>();

    /// <summary>A native integer as long, whatever CLR type the JSON node holds (int from the plugin, long from a parse).</summary>
    static long Long(JsonNode value) =>
        value is JsonValue v && v.TryGetValue<int>(out var i) ? i : value.GetValue<long>();

    static double Mm(long nm) => Math.Round(nm / 1_000_000.0, 6);

    static JsonObject Histogram(JsonObject totals, JsonObject holes, JsonArray polygons)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        void Add(JsonObject row)
        {
            foreach (var (key, _) in row)
                if (key.EndsWith("_reason", StringComparison.Ordinal))
                    counts[key[..^"_reason".Length]] = counts.GetValueOrDefault(key[..^"_reason".Length]) + 1;
        }
        Add(totals);
        Add(holes);
        foreach (var row in polygons.OfType<JsonObject>())
            Add(row);
        var result = new JsonObject();
        foreach (var (key, count) in counts)
            result[key] = count;
        return result;
    }
}
