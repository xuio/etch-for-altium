using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Filter, unit and shaping rules of pcb.copper.inspect, kept free of the Altium SDK so they run under unit test.
/// Input rows carry nanometres (null where the native value was unavailable or a sentinel); output is millimetres relative
/// to the board origin. Nothing is invented: a missing value stays null and names its reason in <c>unavailable</c>.</summary>
public static class CopperGeometryCore
{
    public const string Schema = "org.etch.pcb-copper";
    public const string Version = "1.5.0";
    /// <summary>A board-cutout region whose bounding box matches the board outline within this tolerance is a phantom candidate (pre-filter).</summary>
    public const long OutlineToleranceNm = 10_000;
    /// <summary>A phantom candidate is excluded only if its main contour also covers at least this share of the outline's outer-contour area.</summary>
    public const double PhantomAreaShare = 0.99;
    public const int DefaultLimit = 20000;
    public const int MaxLimit = 200000;
    public const int MaxContourPointsCap = 1_000_000;
    static readonly string[] Kinds = ["pads", "vias", "outline", "polygons", "regions", "fills", "tracks", "arcs", "components"];
    /// <summary>Default include (U7 behaviour): new kinds are opt-in so existing callers get the same result.</summary>
    static readonly string[] DefaultKinds = ["pads", "vias", "outline"];
    static readonly string[] Frames = ["board", "absolute"];

    public sealed record Filter(HashSet<string>? Layers, HashSet<string>? Nets, HashSet<string>? Designators, double[]? RegionMm, HashSet<string> Include, int Limit, string Frame = "board", double? SimplifyMm = null, int? MaxContourPoints = null)
    {
        public JsonObject ToJson() => new()
        {
            ["layers"] = Sorted(Layers), ["nets"] = Sorted(Nets), ["designators"] = Sorted(Designators),
            ["region_mm"] = RegionMm is null ? null : new JsonArray(RegionMm.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
            ["include"] = new JsonArray(Kinds.Where(Include.Contains).Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()), ["limit"] = Limit, ["frame"] = Frame,
            ["simplify_mm"] = SimplifyMm, ["max_contour_points"] = MaxContourPoints
        };
        static JsonArray? Sorted(HashSet<string>? values) => values is null ? null : new JsonArray(values.Order(StringComparer.OrdinalIgnoreCase).Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
    }

    public sealed class FilterException(string code, string message) : Exception(message) { public string Code { get; } = code; }

    /// <summary>Native coordinates that mean "no value" rather than a position.</summary>
    public static bool IsSentinel(long raw) => raw is int.MaxValue or int.MinValue or (long)int.MaxValue + 1 or -(long)int.MaxValue;

    public static double Mm(long nm) => Math.Round(nm / 1_000_000.0, 6);

    public static Filter ParseFilter(JsonObject parameters)
    {
        HashSet<string>? Set(string name)
        {
            if (parameters[name] is not { } node) return null;
            if (node is not JsonArray array || array.Count == 0) throw new FilterException("FILTER_ARRAY_REQUIRED", name + " must be a non-empty array of strings.");
            return array.Select(v => v is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : throw new FilterException("FILTER_ARRAY_REQUIRED", name + " must contain only non-empty strings.")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        double[]? region = null;
        if (parameters["region_mm"] is { } regionNode)
        {
            if (regionNode is not JsonArray box || box.Count != 4) throw new FilterException("REGION_INVALID", "region_mm must be [x1, y1, x2, y2] in mm, in the frame named by frame (default board).");
            var v = box.Select(item => item is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : throw new FilterException("REGION_INVALID", "region_mm values must be finite numbers.")).ToArray();
            region = [Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3])];
        }
        var include = Set("include") ?? [.. DefaultKinds];
        if (include.FirstOrDefault(kind => !Kinds.Contains(kind, StringComparer.OrdinalIgnoreCase)) is { } unknown) throw new FilterException("INCLUDE_UNKNOWN", unknown + " is not one of " + string.Join(", ", Kinds) + ".");
        include = include.Select(kind => kind.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var limit = DefaultLimit;
        if (parameters["limit"] is { } limitNode && !(limitNode is JsonValue lv && lv.TryGetValue<int>(out limit) && limit is >= 1 and <= MaxLimit))
            throw new FilterException("LIMIT_INVALID", $"limit must be an integer 1..{MaxLimit}.");
        var frame = "board";
        if (parameters["frame"] is { } frameNode && !(frameNode is JsonValue fv && fv.TryGetValue<string>(out frame!) && Frames.Contains(frame)))
            throw new FilterException("FRAME_INVALID", "frame must be \"board\" (mm from the board origin, default) or \"absolute\" (mm from the native PCB origin, as pcb.query bounds).");
        double? simplify = null;
        if (parameters["simplify_mm"] is { } simplifyNode)
            simplify = simplifyNode is JsonValue sv && sv.TryGetValue<double>(out var tolerance) && double.IsFinite(tolerance) && tolerance > 0 && tolerance <= 10 ? tolerance
                : throw new FilterException("SIMPLIFY_INVALID", "simplify_mm must be a number > 0 and <= 10 (Ramer-Douglas-Peucker tolerance in mm for polygon/region/fill contours).");
        int? cap = null;
        if (parameters["max_contour_points"] is { } capNode)
            cap = capNode is JsonValue cv && cv.TryGetValue<int>(out var points) && points is >= 4 and <= MaxContourPointsCap ? points
                : throw new FilterException("MAX_CONTOUR_POINTS_INVALID", $"max_contour_points must be an integer 4..{MaxContourPointsCap}.");
        return new(Set("layers"), Set("nets"), Set("designators"), region, include, limit, frame, simplify, cap);
    }

    /// <summary>Shape the native rows: convert to mm in the requested frame (board origin or absolute), filter, order, page.</summary>
    public static JsonObject Build(JsonObject raw, Filter filter)
    {
        var origin = raw["board_origin_nm"] as JsonArray ?? throw new InvalidDataException("board_origin_nm is required");
        long bx = origin[0]!.GetValue<long>(), by = origin[1]!.GetValue<long>();
        var absolute = filter.Frame == "absolute";
        long ox = absolute ? 0 : bx, oy = absolute ? 0 : by;
        var planes = (raw["layer_stack"] as JsonArray ?? []).Where(layer => (string?)layer?["kind"] == "plane").Select(layer => (string)layer!["name"]!).ToList();
        var order = (raw["layer_stack"] as JsonArray ?? []).Select(layer => (string?)layer?["name"]).ToList();
        double? X(JsonNode? nm) => nm is null ? null : Mm(nm.GetValue<long>() - ox);
        double? Y(JsonNode? nm) => nm is null ? null : Mm(nm.GetValue<long>() - oy);
        double? Len(JsonNode? nm) => nm is null ? null : Mm(nm.GetValue<long>());

        var pads = filter.Include.Contains("pads") ? (raw["pads"] as JsonArray ?? []).Select(node => Pad(node!.AsObject(), X, Y, Len, planes, order)).ToList() : [];
        var vias = filter.Include.Contains("vias") ? (raw["vias"] as JsonArray ?? []).Select(node => Via(node!.AsObject(), X, Y, Len, planes)).ToList() : [];
        var padTotal = (raw["pads"] as JsonArray)?.Count ?? 0;
        var viaTotal = (raw["vias"] as JsonArray)?.Count ?? 0;
        var padMatches = pads.Where(row => Matches(filter, row, true)).OrderBy(row => (string?)row["designator"] ?? "￿", StringComparer.Ordinal)
            .ThenBy(row => PinKey((string?)row["pin"]), StringComparer.Ordinal).ThenBy(row => (double?)row["x_mm"] ?? double.MaxValue).ThenBy(row => (double?)row["y_mm"] ?? double.MaxValue).ToList();
        var viaMatches = vias.Where(row => Matches(filter, row, false)).OrderBy(row => (double?)row["x_mm"] ?? double.MaxValue)
            .ThenBy(row => (double?)row["y_mm"] ?? double.MaxValue).ThenBy(row => (string?)row["unique_id"] ?? "", StringComparer.Ordinal).ToList();
        var outline = filter.Include.Contains("outline") && raw["outline"] is JsonObject source ? Outline(source, X, Y, Len) : null;
        var histogram = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var rowsWithUnavailable = 0;
        void Tally(string kind, JsonNode? row)
        {
            if (row?["unavailable"] is not JsonArray { Count: > 0 } list) return;
            rowsWithUnavailable++;
            foreach (var entry in list)
                if (((string?)entry?["field"] ?? "unknown").Split(':')[0] is var prefix)
                    histogram[kind + "." + prefix] = histogram.GetValueOrDefault(kind + "." + prefix) + 1;
        }
        // Tallied over every row read (before filters), so a failure outside the filter is still visible.
        foreach (var row in pads) Tally("pads", row);
        foreach (var row in vias) Tally("vias", row);
        if (outline is not null)
        {
            Tally("outline", outline);
            foreach (var row in (outline["cutouts"] as JsonArray ?? []).Concat(outline["excluded_cutouts"] as JsonArray ?? [])) Tally("cutouts", row);
        }
        var simplification = new Simplification(filter);
        JsonArray ShapeContours(JsonNode? source) => ShapedContours(source, X, Y, simplification);
        var layerRank = (string? name) => order.IndexOf(name) is var i && i < 0 ? int.MaxValue : i;
        var polygonRows = filter.Include.Contains("polygons") ? (raw["polygons"] as JsonArray ?? []).Select(node => Polygon(node!.AsObject(), X, Y, Len, ShapeContours)).ToList() : [];
        var regionRaw = filter.Include.Contains("regions") ? (raw["regions"] as JsonArray ?? []).Select(node => node!.AsObject()).ToList() : [];
        var fillRaw = filter.Include.Contains("fills") ? (raw["fills"] as JsonArray ?? []).Select(node => node!.AsObject()).ToList() : [];
        var regionRows = regionRaw.Where(row => row["skipped"] is null).Select(row => Area(row, "region", ShapeContours, X, Y, planes)).ToList();
        var fillRows = fillRaw.Where(row => row["skipped"] is null).Select(row => Area(row, "fill", ShapeContours, X, Y, planes)).ToList();
        foreach (var row in polygonRows) Tally("polygons", row);
        foreach (var row in regionRaw) Tally("regions", row);
        foreach (var row in fillRaw) Tally("fills", row);
        var polygonMatches = polygonRows.Where(row => AreaMatches(filter, row)).OrderBy(row => layerRank((string?)row["layer"])).ThenBy(row => (int?)row["pour_index"] ?? int.MaxValue)
            .ThenBy(row => (string?)row["name"] ?? "", StringComparer.Ordinal).ToList();
        List<JsonObject> SortAreas(IEnumerable<JsonObject> rows) => rows.Where(row => AreaMatches(filter, row)).OrderBy(row => layerRank((string?)row["layer"]))
            .ThenBy(row => (string?)row["net"] ?? "￿", StringComparer.Ordinal).ThenBy(row => (double?)row["bbox_mm"]?[0] ?? double.MaxValue)
            .ThenBy(row => (double?)row["bbox_mm"]?[1] ?? double.MaxValue).ThenBy(row => (string?)row["unique_id"] ?? "", StringComparer.Ordinal).ToList();
        var regionMatches = SortAreas(regionRows);
        var fillMatches = SortAreas(fillRows);
        JsonObject Skipped(List<JsonObject> rows) => new(rows.Where(row => row["skipped"] is not null).GroupBy(row => (string)row["skipped"]!).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count())));
        JsonObject SkippedLayers(List<JsonObject> rows) => new(rows.Where(row => (string?)row["skipped"] == "non_copper_layer").GroupBy(row => (string?)row["layer"] ?? "unknown")
            .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count())));
        var padTruncated = padMatches.Count > filter.Limit;
        var viaTruncated = viaMatches.Count > filter.Limit;
        var polygonTruncated = polygonMatches.Count > filter.Limit;
        var regionTruncated = regionMatches.Count > filter.Limit;
        var fillTruncated = fillMatches.Count > filter.Limit;
        var result = new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["units"] = "mm",
            ["frame"] = filter.Frame,
            ["coordinate_frame"] = (absolute ? "absolute: x_mm/y_mm and region_mm = native PCB coordinate (same frame as pcb.query bounds)" : "board: x_mm/y_mm and region_mm = native coordinate minus board origin (IPCB_Board XOrigin/YOrigin)")
                + ", millimetres, 1 nm resolution; layer names are board layer names (IPCB_Board.LayerName)",
            ["board_origin_nm"] = new JsonArray(bx, by),
            ["filter"] = filter.ToJson(),
            ["layer_stack"] = raw["layer_stack"]?.DeepClone(),
            ["counts"] = new JsonObject
            {
                ["pads_on_board"] = padTotal, ["pads_matching"] = padMatches.Count, ["pads_returned"] = Math.Min(padMatches.Count, filter.Limit),
                ["vias_on_board"] = viaTotal, ["vias_matching"] = viaMatches.Count, ["vias_returned"] = Math.Min(viaMatches.Count, filter.Limit),
                ["rows_with_unavailable"] = rowsWithUnavailable
            },
            ["new_kinds_note"] = "polygons/regions/fills are returned only when named in include; region_mm keeps a polygon/region/fill whose contour bounding box intersects the box (contours are not clipped); layers matches the object's own layer, designators its owning component (polygons never match)",
            ["unavailable_fields"] = new JsonObject(histogram.Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value))),
            ["truncated"] = padTruncated || viaTruncated || polygonTruncated || regionTruncated || fillTruncated,
            ["truncated_kinds"] = new JsonArray(new[] { padTruncated ? "pads" : null, viaTruncated ? "vias" : null, polygonTruncated ? "polygons" : null, regionTruncated ? "regions" : null, fillTruncated ? "fills" : null }
                .Where(v => v is not null).Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
            ["pads"] = new JsonArray(padMatches.Take(filter.Limit).Cast<JsonNode?>().ToArray()),
            ["vias"] = new JsonArray(viaMatches.Take(filter.Limit).Cast<JsonNode?>().ToArray()),
            ["outline"] = outline
        };
        if (filter.Include.Contains("polygons"))
        {
            result["counts"]!["polygons_on_board"] = (raw["polygons"] as JsonArray)?.Count ?? 0;
            result["counts"]!["polygons_matching"] = polygonMatches.Count;
            result["counts"]!["polygons_returned"] = Math.Min(polygonMatches.Count, filter.Limit);
            result["counts"]!["polygons_not_up_to_date"] = polygonRows.Count(row => (string?)row["pour_state"] != "poured");
            result["polygons"] = new JsonArray(polygonMatches.Take(filter.Limit).Cast<JsonNode?>().ToArray());
        }
        if (filter.Include.Contains("regions"))
        {
            result["counts"]!["regions_on_board"] = regionRaw.Count;
            result["counts"]!["regions_skipped"] = Skipped(regionRaw);
            result["counts"]!["regions_non_copper_layers"] = SkippedLayers(regionRaw);
            result["counts"]!["regions_matching"] = regionMatches.Count;
            result["counts"]!["regions_returned"] = Math.Min(regionMatches.Count, filter.Limit);
            result["regions_note"] = "regions on copper layers that are not part of a polygon pour and not board cutouts; skipped: polygon_owned = poured copper, returned inside polygons[].pieces; board_cutout = see outline.cutouts; non_copper_layer = mask/paste/mechanical/overlay layers; layer_unavailable = the layer getter failed (could be copper: treat the board as incomplete). On a plane layer (layer_stack kind plane) regions/fills are voids of the negative plane: copper=false with copper_note. copper=false for keepouts and non-copper kinds (polygon cutouts, named regions, cavities): never count them as copper";
            result["regions"] = new JsonArray(regionMatches.Take(filter.Limit).Cast<JsonNode?>().ToArray());
        }
        if (filter.Include.Contains("fills"))
        {
            result["counts"]!["fills_on_board"] = fillRaw.Count;
            result["counts"]!["fills_skipped"] = Skipped(fillRaw);
            result["counts"]!["fills_non_copper_layers"] = SkippedLayers(fillRaw);
            result["counts"]!["fills_matching"] = fillMatches.Count;
            result["counts"]!["fills_returned"] = Math.Min(fillMatches.Count, filter.Limit);
            result["fills"] = new JsonArray(fillMatches.Take(filter.Limit).Cast<JsonNode?>().ToArray());
        }
        if (filter.Include.Contains("polygons") || filter.Include.Contains("regions") || filter.Include.Contains("fills"))
            result["simplification"] = simplification.ToJson();
        var truncatedKinds = result["truncated_kinds"]!.AsArray();
        foreach (var kind in new[] { "tracks", "arcs" })
        {
            if (!filter.Include.Contains(kind)) continue;
            var lineRaw = (raw[kind] as JsonArray ?? []).Select(node => node!.AsObject()).ToList();
            foreach (var row in lineRaw) Tally(kind, row);
            var matches = lineRaw.Where(row => row["skipped"] is null).Select(row => Line(row, kind, X, Y, Len, planes)).Where(row => LineMatches(filter, row))
                .OrderBy(row => layerRank((string?)row["layer"])).ThenBy(row => (string?)row["net"] ?? "\uffff", StringComparer.Ordinal)
                .ThenBy(row => (double?)row["bbox_mm"]?[0] ?? double.MaxValue).ThenBy(row => (double?)row["bbox_mm"]?[1] ?? double.MaxValue)
                .ThenBy(row => (string?)row["unique_id"] ?? "", StringComparer.Ordinal).ToList();
            result["counts"]![kind + "_on_board"] = lineRaw.Count;
            result["counts"]![kind + "_skipped"] = Skipped(lineRaw);
            result["counts"]![kind + "_matching"] = matches.Count;
            result["counts"]![kind + "_returned"] = Math.Min(matches.Count, filter.Limit);
            if (matches.Count > filter.Limit) { truncatedKinds.Add(kind); result["truncated"] = true; }
            result[kind] = new JsonArray(matches.Take(filter.Limit).Cast<JsonNode?>().ToArray());
        }
        if (filter.Include.Contains("tracks") || filter.Include.Contains("arcs"))
            result["lines_note"] = "tracks/arcs on electrical layers; skipped: polygon_owned = strokes of a hatched pour (the polygon row counts them in child_counts), non_copper_layer = overlay/mechanical/mask/keepout-layer lines, layer_unavailable = layer getter failed (could be copper). copper=false for keepout-flagged lines and for lines on a plane layer (negative: a line there is a split/void, not copper). region_mm keeps a line whose bounding box (including half the width) intersects the box";
        if (filter.Include.Contains("components"))
        {
            var componentRaw = (raw["components"] as JsonArray ?? []).Select(node => node!.AsObject()).ToList();
            foreach (var row in componentRaw) Tally("components", row);
            var matches = componentRaw.Select(row => Component(row, X, Y)).Where(row => ComponentMatches(filter, row))
                .OrderBy(row => (string?)row["designator"] ?? "\uffff", StringComparer.Ordinal).ToList();
            result["counts"]!["components_on_board"] = componentRaw.Count;
            result["counts"]!["components_matching"] = matches.Count;
            result["counts"]!["components_returned"] = Math.Min(matches.Count, filter.Limit);
            if (matches.Count > filter.Limit) { truncatedKinds.Add("components"); result["truncated"] = true; }
            result["components"] = new JsonArray(matches.Take(filter.Limit).Cast<JsonNode?>().ToArray());
            result["components_note"] = "bounds_mm = IPCB_PrimitiveHelper.BoundingRectangle of the component (axis-aligned; all its primitives, so silkscreen/courtyard/assembly lines widen it); the nets filter does not apply to components";
        }
        return result;
    }

    /// <summary>Contour simplification state for polygons/regions/fills (never silent: every applied change is counted and stated).</summary>
    sealed class Simplification(Filter filter)
    {
        public double? ToleranceMm { get; } = filter.SimplifyMm;
        public int? Cap { get; } = filter.MaxContourPoints;
        public int Contours, Simplified, PointsBefore, PointsAfter, OverCap, TopologyViolations;
        public double MaxToleranceUsedMm;
        public JsonObject ToJson() => new()
        {
            ["applied"] = Simplified > 0,
            ["method"] = "Ramer-Douglas-Peucker on each closed contour (points kept are original vertices); areas and bbox_mm are computed from the unsimplified contours; topology is checked, not guaranteed: after simplification every hole must keep area > 0 and every vertex inside an outer contour of the same piece/region, else it is flagged topology_violation and counted in topology_violations (never repaired)",
            ["simplify_mm"] = ToleranceMm, ["max_contour_points"] = Cap,
            ["contours"] = Contours, ["contours_simplified"] = Simplified, ["points_before"] = PointsBefore, ["points_after"] = PointsAfter,
            ["max_tolerance_used_mm"] = Simplified > 0 ? Math.Round(MaxToleranceUsedMm, 6) : null,
            ["contours_still_over_cap"] = OverCap, ["topology_violations"] = TopologyViolations
        };
    }

    static JsonArray ShapedContours(JsonNode? source, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y, Simplification simplification)
    {
        var shaped = new List<(bool Hole, List<(long X, long Y)> Kept, JsonObject Row, bool Changed)>();
        foreach (var node in source as JsonArray ?? [])
        {
            var points = Points(node).ToList();
            simplification.Contours++;
            simplification.PointsBefore += points.Count;
            var kept = points;
            double used = 0;
            if (simplification.ToleranceMm is { } tolerance && points.Count > 4)
            {
                used = tolerance;
                kept = SimplifyRing(points, tolerance * 1_000_000);
            }
            if (simplification.Cap is { } cap && kept.Count > cap)
            {
                // Doubling tolerance from 1 um (or twice simplify_mm) until the contour fits the cap; capped at 10 mm, then stated as over cap.
                var step = used > 0 ? Math.Min(used * 2, 10) : 0.001;
                while (true)
                {
                    kept = SimplifyRing(points, step * 1_000_000);
                    used = step;
                    if (kept.Count <= cap || step >= 10) break;
                    step = Math.Min(step * 2, 10);
                }
                if (kept.Count > cap) simplification.OverCap++;
            }
            simplification.PointsAfter += kept.Count;
            var hole = (bool?)node!["is_hole"] ?? false;
            var row = new JsonObject
            {
                ["hole"] = hole,
                ["points_mm"] = new JsonArray(kept.Select(p => (JsonNode?)new JsonArray(x(JsonValue.Create(p.X)), y(JsonValue.Create(p.Y)))).ToArray())
            };
            if (kept.Count != points.Count)
            {
                simplification.Simplified++;
                simplification.MaxToleranceUsedMm = Math.Max(simplification.MaxToleranceUsedMm, used);
                row["simplified_from_points"] = points.Count;
                row["simplify_tolerance_mm"] = Math.Round(used, 6);
            }
            shaped.Add((hole, kept, row, kept.Count != points.Count));
        }
        if (shaped.Any(c => c.Changed))
        {
            var outers = shaped.Where(c => !c.Hole).Select(c => c.Kept).ToList();
            foreach (var contour in shaped.Where(c => c.Hole))
                if (!HoleTopologyOk(contour.Kept, outers))
                {
                    simplification.TopologyViolations++;
                    contour.Row["topology_violation"] = true;
                }
        }
        return new JsonArray(shaped.Select(c => (JsonNode?)c.Row).ToArray());
    }

    /// <summary>A hole is valid when it has area and every vertex lies inside one of the outer contours (even-odd ray cast, nm).</summary>
    public static bool HoleTopologyOk(List<(long X, long Y)> hole, List<List<(long X, long Y)>> outers) =>
        hole.Count >= 3 && Math.Abs(AreaNm2(hole)) > 0 && hole.All(p => outers.Any(outer => InsideRing(p, outer)));

    static bool InsideRing((long X, long Y) point, List<(long X, long Y)> ring)
    {
        var inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            double x1 = ring[i].X, y1 = ring[i].Y, x2 = ring[j].X, y2 = ring[j].Y;
            if ((y1 > point.Y) != (y2 > point.Y) && point.X < (x2 - x1) * (point.Y - y1) / (y2 - y1) + x1)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>Bounding box of the unsimplified native contours (simplification never shrinks the reported extent).</summary>
    static JsonArray? RawBboxMm(IEnumerable<JsonNode?> rawContourArrays, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y)
    {
        var points = rawContourArrays.SelectMany(a => a as JsonArray ?? []).SelectMany(Points).ToList();
        return points.Count == 0 ? null : new JsonArray(x(JsonValue.Create(points.Min(p => p.X))), y(JsonValue.Create(points.Min(p => p.Y))),
            x(JsonValue.Create(points.Max(p => p.X))), y(JsonValue.Create(points.Max(p => p.Y))));
    }

    /// <summary>Ramer-Douglas-Peucker on a closed ring: split at the vertex farthest from vertex 0, simplify both chains, keep >= 3 points.</summary>
    public static List<(long X, long Y)> SimplifyRing(List<(long X, long Y)> ring, double toleranceNm)
    {
        if (ring.Count <= 4) return ring;
        var far = 1;
        double best = -1;
        for (var i = 1; i < ring.Count; i++)
            if (Dist2(ring[i], ring[0]) is var d && d > best) { best = d; far = i; }
        var first = Chain(ring.GetRange(0, far + 1), toleranceNm);
        var second = Chain([.. ring.GetRange(far, ring.Count - far), ring[0]], toleranceNm);
        var result = first.Take(first.Count - 1).Concat(second.Take(second.Count - 1)).ToList();
        return result.Count >= 3 ? result : ring;
    }

    static double Dist2((long X, long Y) a, (long X, long Y) b) => Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2);

    static List<(long X, long Y)> Chain(List<(long X, long Y)> points, double tolerance)
    {
        if (points.Count <= 2) return points;
        var (a, b) = (points[0], points[^1]);
        double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
        var index = -1;
        double max = -1;
        for (var i = 1; i < points.Count - 1; i++)
        {
            var distance = length == 0 ? Math.Sqrt(Dist2(points[i], a)) : Math.Abs(dy * (points[i].X - a.X) - dx * (points[i].Y - a.Y)) / length;
            if (distance > max) { max = distance; index = i; }
        }
        if (max <= tolerance) return [a, b];
        var left = Chain(points.GetRange(0, index + 1), tolerance);
        var right = Chain(points.GetRange(index, points.Count - index), tolerance);
        return [.. left.Take(left.Count - 1), .. right];
    }

    /// <summary>Area in mm^2 of contour groups: outer contours minus holes (shoelace on the unsimplified nm points).</summary>
    static double AreaMm2(JsonNode? contours) => Math.Round((contours as JsonArray ?? []).Sum(c => Math.Abs(AreaNm2(Points(c))) * ((bool?)c?["is_hole"] == true ? -1 : 1)) / 1e12, 6);

    static string? HatchName(string? native) => native switch
    {
        "ePolySolid" => "solid", "ePolyHatch90" => "hatch-90", "ePolyHatch45" => "hatch-45", "ePolyVHatch" => "hatch-vertical", "ePolyHHatch" => "hatch-horizontal",
        "ePolyNoHatch" => "none", null => null, _ => ShapeName(native)
    };

    static JsonObject Polygon(JsonObject raw, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y, Func<JsonNode?, double?> len, Func<JsonNode?, JsonArray> contours)
    {
        var unavailable = Unavailable(raw);
        var shelved = (bool?)raw["shelved"];
        var poured = (bool?)raw["poured"];
        var invalid = (bool?)raw["copper_pour_invalid"];
        // Shelved first (no copper by design), then anything that says the copper does not match the outline/rules, else poured.
        // Shelved getter failed and Poured false: it could be shelved (no copper) or stale; never guessed.
        var state = shelved == true ? "shelved" : shelved is null && poured == false ? "unknown"
            : poured == false || invalid == true || (bool?)raw["in_repour"] == true ? "needs_repour"
            : shelved is null || poured is null || invalid is null ? "unknown" : "poured";
        var pieces = new JsonArray((raw["pieces"] as JsonArray ?? []).Select(node => (JsonNode?)new JsonObject
        {
            ["unique_id"] = (string?)node?["unique_id"],
            ["area_mm2"] = AreaMm2(node?["contours"]),
            ["contours"] = contours(node?["contours"])
        }).ToArray());
        var children = raw["child_counts"] as JsonObject;
        var strokes = ((int?)children?["tracks"] ?? 0) + ((int?)children?["arcs"] ?? 0);
        if (strokes > 0)
            Add(unavailable, "poured.strokes", $"{strokes} poured tracks/arcs (hatched pour or hatch fill) are not converted to contours; pieces hold only region copper");
        var hatch = HatchName((string?)raw["hatch_style"]);
        var row = new JsonObject
        {
            ["kind"] = "polygon",
            ["name"] = (string?)raw["name"], ["unique_id"] = (string?)raw["unique_id"], ["layer"] = (string?)raw["layer"], ["net"] = (string?)raw["net"],
            ["pour_index"] = raw["pour_index"]?.DeepClone(),
            ["polygon_type"] = (string?)raw["polygon_type"] switch { "eSignalLayerPolygon" => "signal", "eSplitPlanePolygon" => "split-plane", "eCoverlayOutlinePolygon" => "coverlay-outline", var other => ShapeName(other) },
            ["hatch_style"] = hatch,
            ["pour_state"] = state,
            ["pour_state_note"] = state switch
            {
                "poured" => "native Poured true, CopperPourInvalid false, not shelved: pieces are Altium's current poured copper. needs_repour detection depends on Altium's own CopperPourInvalid/Poured flags; etch does not re-check the pour geometry against the outline or rules",
                "shelved" => "shelved polygon: it has no poured copper on the board until unshelved and repoured",
                "needs_repour" => "pieces are the copper as last poured; it may differ from the outline/rules until Altium repours (etch never repours); state from the native Poured/CopperPourInvalid/InRepour flags",
                _ => shelved is null && poured == false ? "shelved getter unavailable and Poured false: shelved (no copper) or stale cannot be told apart"
                    : "pour state getters unavailable; pieces are whatever copper the polygon currently owns"
            },
            ["poured"] = poured, ["copper_pour_invalid"] = invalid, ["in_repour"] = raw["in_repour"]?.DeepClone(), ["shelved"] = shelved,
            ["outline"] = new JsonObject
            {
                ["segments"] = new JsonArray((raw["segments"] as JsonArray ?? []).Select(node => (JsonNode?)SegmentRow(node!.AsObject(), x, y, len)).ToArray())
            },
            ["pieces"] = pieces,
            ["piece_count"] = pieces.Count,
            ["poured_area_mm2"] = Math.Round(pieces.Sum(p => (double?)p?["area_mm2"] ?? 0), 6),
            ["bbox_mm"] = RawBboxMm((raw["pieces"] as JsonArray ?? []).Select(p => p?["contours"]), x, y),
            ["outline_bbox_mm"] = OutlineExtentMm(raw["segments"], x, y),
            ["child_counts"] = children?.DeepClone()
        };
        if (unavailable.Count > 0) row["unavailable"] = unavailable;
        return row;
    }

    /// <summary>Extent of a polygon's drawn outline (line vertices + true arc extent): region_mm matching for polygons without poured pieces.</summary>
    static JsonArray? OutlineExtentMm(JsonNode? segments, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y)
    {
        var points = (segments as JsonArray ?? []).SelectMany(node => SegmentExtent(node!.AsObject())).Select(p => (X: x(p.X), Y: y(p.Y)))
            .Where(p => p.X is not null && p.Y is not null).ToList();
        return points.Count == 0 ? null : new JsonArray(points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
    }

    static JsonObject Area(JsonObject raw, string kind, Func<JsonNode?, JsonArray> contours, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y, List<string> planes)
    {
        var unavailable = Unavailable(raw);
        var keepout = (bool?)raw["keepout"];
        var regionKind = (string?)raw["region_kind"];
        var name = kind == "fill" ? "fill" : regionKind switch
        {
            "eRegionKind_Copper" => "region", "eRegionKind_Cutout" => "polygon-cutout", "eRegionKind_NamedRegion" => "named-region", "eRegionKind_Cavity" => "cavity",
            null => "region-unknown-kind", var other => ShapeName(other)
        };
        var shaped = contours(raw["contours"]);
        // A negative plane layer draws voids: a region/fill there removes plane copper, it is never copper itself.
        var plane = (string?)raw["layer"] is { } layerName && planes.Contains(layerName);
        var row = new JsonObject
        {
            ["kind"] = name,
            ["copper"] = keepout == false && !plane && (name is "region" or "fill"),
            ["keepout"] = keepout,
            ["unique_id"] = (string?)raw["unique_id"], ["layer"] = (string?)raw["layer"], ["net"] = (string?)raw["net"],
            ["owner"] = (string?)raw["owner"], ["designator"] = (string?)raw["designator"],
            ["area_mm2"] = AreaMm2(raw["contours"]),
            ["bbox_mm"] = RawBboxMm([raw["contours"]], x, y),
            ["contours"] = shaped
        };
        if (plane) row["copper_note"] = "plane layer (negative): this " + kind + " is a void in the plane copper, not copper";
        if (raw["name"] is { } regionName) row["name"] = (string?)regionName;
        if (raw["rotation_deg"] is { } rotation) row["rotation_deg"] = rotation.DeepClone();
        if (keepout is null) Add(unavailable, "copper", "keepout flag unavailable; copper=false (never assumed)");
        if (unavailable.Count > 0) row["unavailable"] = unavailable;
        return row;
    }

    /// <summary>Filters for polygons/regions/fills: own layer, net, owning designator, region_mm = contour bounding-box intersection.</summary>
    static bool AreaMatches(Filter filter, JsonObject row)
    {
        if (filter.Designators is { } designators && (row["designator"] is null || !designators.Contains((string)row["designator"]!))) return false;
        if (filter.Nets is { } nets && (row["net"] is null || !nets.Contains((string)row["net"]!))) return false;
        if (filter.Layers is { } layers && (row["layer"] is null || !layers.Contains((string)row["layer"]!))) return false;
        if (filter.RegionMm is { } r)
        {
            // Polygons without poured pieces (shelved/unpoured) match on their drawn outline extent.
            if ((row["bbox_mm"] ?? row["outline_bbox_mm"]) is not JsonArray box) return false;
            if ((double)box[2]! < r[0] || (double)box[0]! > r[2] || (double)box[3]! < r[1] || (double)box[1]! > r[3]) return false;
        }
        return true;
    }

    static JsonObject SegmentRow(JsonObject segment, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y, Func<JsonNode?, double?> len)
    {
        JsonArray Point(JsonNode? point) => new(x(point?[0]), y(point?[1]));
        var row = new JsonObject { ["kind"] = (string?)segment["kind"], ["vertex_mm"] = Point(segment["vertex_nm"]) };
        if ((string?)segment["kind"] == "arc")
        {
            row["center_mm"] = Point(segment["center_nm"]); row["radius_mm"] = len(segment["radius_nm"]);
            row["start_angle_deg"] = segment["start_angle_deg"]?.DeepClone(); row["end_angle_deg"] = segment["end_angle_deg"]?.DeepClone();
        }
        return row;
    }

    static JsonObject Pad(JsonObject raw, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y, Func<JsonNode?, double?> len, List<string> planes, List<string?> order)
    {
        var unavailable = Unavailable(raw);
        var resolved = (raw["copper"] as JsonArray ?? []).Select(node => node!.AsObject()).ToList();
        // No copper on a layer: the native removed-unused-pad flag is set, or the size there is zero by zero (NPTH).
        static bool Empty(JsonObject layer) => (bool?)layer["removed"] == true || ((long?)layer["x_nm"] == 0 && (long?)layer["y_nm"] == 0);
        // Copper state unknown: the removed-pad getter failed (removed_unknown) or the per-layer size is unavailable. Never read as copper.
        static bool Unknown(JsonObject layer) => !Empty(layer) && ((bool?)layer["removed_unknown"] == true || layer["x_nm"] is null || layer["y_nm"] is null);
        var unknown = resolved.Where(Unknown).ToList();
        var copper = resolved.Where(layer => !Empty(layer) && !Unknown(layer)).ToList();
        var primary = copper.FirstOrDefault();
        JsonArray? Size(JsonObject? layer) => layer is null || layer["x_nm"] is null || layer["y_nm"] is null ? null : new JsonArray(len(layer["x_nm"]), len(layer["y_nm"]));
        // Copper offset from the hole in the pad's own frame (rotates with the pad); only stated when non-zero.
        JsonArray? Offset(JsonObject? layer) => layer is null || ((long?)layer["offset_x_nm"] ?? 0) == 0 && ((long?)layer["offset_y_nm"] ?? 0) == 0 ? null
            : new JsonArray(len(layer["offset_x_nm"]) ?? 0, len(layer["offset_y_nm"]) ?? 0);
        var overrides = new JsonArray();
        foreach (var layer in copper.Skip(1))
            if ((string?)layer["shape"] != (string?)primary!["shape"] || (long?)layer["x_nm"] != (long?)primary["x_nm"] || (long?)layer["y_nm"] != (long?)primary["y_nm"]
                || (long?)layer["offset_x_nm"] != (long?)primary["offset_x_nm"] || (long?)layer["offset_y_nm"] != (long?)primary["offset_y_nm"])
            {
                var entry = new JsonObject { ["layer"] = (string?)layer["layer"], ["shape"] = ShapeName((string?)layer["shape"]), ["size_mm"] = Size(layer) };
                if (Offset(layer) is { } layerOffset) entry["offset_mm"] = layerOffset;
                ShapeDetail(layer, entry);
                overrides.Add(entry);
            }
        if (resolved.Count == 0) Add(unavailable, "layers", "no copper layer resolved for this pad");
        // A plated hole passes through every plane layer; connection (thermal/direct) vs antipad is plane/rule state, not determined here,
        // so planes go to plane_layers only, never to layers.
        var padPlanes = (string?)raw["side"] == "multilayer" && (bool?)raw["hole"]?["plated"] == true && copper.Count + unknown.Count > 0 ? planes : [];
        var layerNames = copper.Select(layer => (string?)layer["layer"]).OrderBy(name => order.IndexOf(name) is var i && i < 0 ? int.MaxValue : i).ToList();
        var row = new JsonObject
        {
            ["designator"] = (string?)raw["designator"], ["pin"] = (string?)raw["pin"], ["net"] = (string?)raw["net"], ["unique_id"] = (string?)raw["unique_id"],
            ["x_mm"] = x(raw["x_nm"]), ["y_mm"] = y(raw["y_nm"]), ["rotation_deg"] = raw["rotation_deg"]?.DeepClone(),
            ["layer"] = (string?)raw["layer"], ["side"] = (string?)raw["side"], ["mode"] = raw["mode"]?.DeepClone(),
            ["mode_name"] = (int?)raw["mode"] switch { 0 => "simple", 1 => "local-stack", 2 => "external-stack", _ => null },
            ["layers"] = new JsonArray(layerNames.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
            ["plane_layers"] = new JsonArray(padPlanes.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
            ["shape"] = ShapeName((string?)primary?["shape"]), ["size_mm"] = Size(primary),
            ["hole"] = Hole(raw["hole"] as JsonObject, len, unavailable)
        };
        if (Offset(primary) is { } offset) row["offset_mm"] = offset;
        if (primary is not null) ShapeDetail(primary, row);
        if (overrides.Count > 0) row["layer_overrides"] = overrides;
        if (unknown.Count > 0) row["unknown_copper_layers"] = new JsonArray(unknown.Select(layer => (JsonNode?)JsonValue.Create((string?)layer["layer"])).ToArray());
        if (resolved.Any(Empty)) row["no_copper_layers"] = new JsonArray(resolved.Where(Empty).Select(layer => (JsonNode?)JsonValue.Create((string?)layer["layer"])).ToArray());
        if (resolved.Any(layer => (bool?)layer["removed"] == true)) row["removed_pad_layers"] = new JsonArray(resolved.Where(layer => (bool?)layer["removed"] == true).Select(layer => (JsonNode?)JsonValue.Create((string?)layer["layer"])).ToArray());
        if (unavailable.Count > 0) row["unavailable"] = unavailable;
        return row;

        // N11/F1 (recheck 2026-12-03): rounded-rectangle corner radius and the true custom-pad outline (same frame as x_mm/y_mm),
        // only where the native layer row carries them.
        void ShapeDetail(JsonObject layer, JsonObject target)
        {
            if (layer["corner_radius_percent"] is { } percent) target["corner_radius_percent"] = percent.DeepClone();
            if (layer["corner_radius_nm"] is { } radius) target["corner_radius_mm"] = len(radius);
            // The native custom-shape region is in the pad's local frame (test machine 2026-12-04, test-board ANT300.2: points within +-size/2 of
            // 0,0): placed at the pad location, rotated by the pad rotation.
            // outline_frame "pad-local" (the native row says so) is placed; any other frame is taken as absolute board coordinates.
            var padLocal = (string?)layer["outline_frame"] == "pad-local";
            if (layer["outline"] is JsonArray absoluteOutline && !padLocal)
                target["outline"] = new JsonArray(absoluteOutline.Select(contour => (JsonNode?)new JsonObject
                {
                    ["hole"] = (bool?)contour?["is_hole"] ?? false,
                    ["points_mm"] = new JsonArray((contour?["points_nm"] as JsonArray ?? []).Select(point => point?[0] is null || point[1] is null ? null : (JsonNode?)new JsonArray(x(point[0]!.DeepClone()), y(point[1]!.DeepClone()))).ToArray())
                }).ToArray());
            if (layer["outline"] is JsonArray outline && padLocal && raw["x_nm"] is { } px && raw["y_nm"] is { } py)
            {
                var angle = ((double?)raw["rotation_deg"] ?? 0) * Math.PI / 180;
                var (cos, sin) = (Math.Cos(angle), Math.Sin(angle));
                JsonNode? Place(JsonNode? point)
                {
                    if (point?[0] is null || point[1] is null) return null;
                    double lx = point[0]!.GetValue<long>(), ly = point[1]!.GetValue<long>();
                    return new JsonArray(x(JsonValue.Create((long)Math.Round(px.GetValue<long>() + lx * cos - ly * sin))), y(JsonValue.Create((long)Math.Round(py.GetValue<long>() + lx * sin + ly * cos))));
                }
                target["outline"] = new JsonArray(outline.Select(contour => (JsonNode?)new JsonObject
                {
                    ["hole"] = (bool?)contour?["is_hole"] ?? false,
                    ["points_mm"] = new JsonArray((contour?["points_nm"] as JsonArray ?? []).Select(Place).ToArray())
                }).ToArray());
            }
        }
    }

    static JsonObject? Hole(JsonObject? raw, Func<JsonNode?, double?> len, JsonArray unavailable)
    {
        if (raw is null) return null;
        var type = (int?)raw["type"];
        string? shape = type switch { 0 => "round", 1 => "square", 2 => "slot", _ => null };
        if (shape is null) Add(unavailable, "hole.shape", type is null ? "native hole type unavailable" : $"unknown native hole type {type}");
        return new JsonObject
        {
            ["diameter_mm"] = len(raw["size_nm"]), ["slot_length_mm"] = shape == "slot" ? len(raw["slot_nm"]) : null, ["shape"] = shape,
            ["plated"] = raw["plated"]?.DeepClone(), ["rotation_deg"] = raw["rotation_deg"]?.DeepClone()
        };
    }

    static JsonObject Line(JsonObject raw, string kind, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y, Func<JsonNode?, double?> len, List<string> planes)
    {
        var unavailable = Unavailable(raw);
        var keepout = (bool?)raw["keepout"];
        var plane = (string?)raw["layer"] is { } layerName && planes.Contains(layerName);
        var width = len(raw["width_nm"]);
        var row = new JsonObject
        {
            ["kind"] = kind == "tracks" ? "track" : "arc",
            ["copper"] = keepout == false && !plane,
            ["keepout"] = keepout,
            ["unique_id"] = (string?)raw["unique_id"], ["layer"] = (string?)raw["layer"], ["net"] = (string?)raw["net"],
            ["owner"] = (string?)raw["owner"], ["designator"] = (string?)raw["designator"],
            ["width_mm"] = width
        };
        double? half = width / 2;
        if (kind == "tracks")
        {
            double? x1 = x(raw["start_nm"]?[0]), y1 = y(raw["start_nm"]?[1]), x2 = x(raw["end_nm"]?[0]), y2 = y(raw["end_nm"]?[1]);
            row["start_mm"] = new JsonArray(x1, y1);
            row["end_mm"] = new JsonArray(x2, y2);
            if (x1 is not null && y1 is not null && x2 is not null && y2 is not null)
            {
                row["length_mm"] = Math.Round(Math.Sqrt(Math.Pow(x2.Value - x1.Value, 2) + Math.Pow(y2.Value - y1.Value, 2)), 6);
                if (half is not null)
                    row["bbox_mm"] = new JsonArray(Math.Round(Math.Min(x1.Value, x2.Value) - half.Value, 6), Math.Round(Math.Min(y1.Value, y2.Value) - half.Value, 6), Math.Round(Math.Max(x1.Value, x2.Value) + half.Value, 6), Math.Round(Math.Max(y1.Value, y2.Value) + half.Value, 6));
            }
        }
        else
        {
            double? cx = x(raw["center_nm"]?[0]), cy = y(raw["center_nm"]?[1]), r = len(raw["radius_nm"]);
            double? a1 = (double?)raw["start_deg"], a2 = (double?)raw["end_deg"];
            row["center_mm"] = new JsonArray(cx, cy);
            row["radius_mm"] = r;
            row["start_deg"] = a1;
            row["end_deg"] = a2;
            if (cx is not null && cy is not null && r is not null && a1 is not null && a2 is not null)
            {
                var sweep = ((a2.Value - a1.Value) % 360 + 360) % 360;
                if (sweep == 0) sweep = 360;
                row["sweep_deg"] = Math.Round(sweep, 6);
                row["length_mm"] = Math.Round(r.Value * sweep * Math.PI / 180, 6);
                // Conservative bbox: the full circle (+ half width); region filters must never drop a line that reaches the box.
                var reach = r.Value + (half ?? 0);
                row["bbox_mm"] = new JsonArray(Math.Round(cx.Value - reach, 6), Math.Round(cy.Value - reach, 6), Math.Round(cx.Value + reach, 6), Math.Round(cy.Value + reach, 6));
            }
        }
        if (plane) row["copper_note"] = "plane layer (negative): this " + row["kind"] + " is a split/void line in the plane copper, not copper";
        if (keepout is null) Add(unavailable, "copper", "keepout flag unavailable; copper=false (never assumed)");
        if (unavailable.Count > 0) row["unavailable"] = unavailable;
        return row;
    }

    static JsonObject Component(JsonObject raw, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y)
    {
        var unavailable = Unavailable(raw);
        var bounds = raw["bounds_nm"] as JsonArray;
        var row = new JsonObject
        {
            ["designator"] = (string?)raw["designator"], ["unique_id"] = (string?)raw["unique_id"], ["layer"] = (string?)raw["layer"],
            ["x_mm"] = x(raw["x_nm"]), ["y_mm"] = y(raw["y_nm"]), ["rotation_deg"] = raw["rotation_deg"]?.DeepClone(), ["pattern"] = (string?)raw["pattern"],
            ["bounds_mm"] = bounds is { Count: 4 } && bounds.All(v => v is not null) ? new JsonArray(x(bounds[0]), y(bounds[1]), x(bounds[2]), y(bounds[3])) : null
        };
        if (unavailable.Count > 0) row["unavailable"] = unavailable;
        return row;
    }

    static bool BoxIntersects(double[] r, JsonNode? box) =>
        box is JsonArray { Count: 4 } b && b.All(v => v is not null) && (double)b[0]! <= r[2] && (double)b[2]! >= r[0] && (double)b[1]! <= r[3] && (double)b[3]! >= r[1];

    static bool LineMatches(Filter filter, JsonObject row)
    {
        if (filter.Designators is { } designators && (row["designator"] is null || !designators.Contains((string)row["designator"]!))) return false;
        if (filter.Nets is { } nets && (row["net"] is null || !nets.Contains((string)row["net"]!))) return false;
        if (filter.Layers is { } layers && (row["layer"] is null || !layers.Contains((string)row["layer"]!))) return false;
        return filter.RegionMm is not { } r || BoxIntersects(r, row["bbox_mm"]);
    }

    static bool ComponentMatches(Filter filter, JsonObject row)
    {
        if (filter.Designators is { } designators && (row["designator"] is null || !designators.Contains((string)row["designator"]!))) return false;
        if (filter.Layers is { } layers && (row["layer"] is null || !layers.Contains((string)row["layer"]!))) return false;
        return filter.RegionMm is not { } r || BoxIntersects(r, row["bounds_mm"]);
    }

    static JsonObject Via(JsonObject raw, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y, Func<JsonNode?, double?> len, List<string> planes)
    {
        var unavailable = Unavailable(raw);
        var removed = (raw["removed_layers"] as JsonArray ?? []).Select(node => (string?)node).Where(name => name is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = (raw["unknown_layers"] as JsonArray ?? []).Select(node => (string?)node).Where(name => name is not null && !removed.Contains(name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var span = raw["layers"] is JsonArray spanned ? spanned.Select(node => (string?)node).ToList() : null;
        var row = new JsonObject
        {
            ["unique_id"] = (string?)raw["unique_id"], ["net"] = (string?)raw["net"], ["x_mm"] = x(raw["x_nm"]), ["y_mm"] = y(raw["y_nm"]),
            ["diameter_mm"] = len(raw["diameter_nm"]), ["hole_mm"] = len(raw["hole_nm"]),
            ["high_layer"] = (string?)raw["high_layer"], ["low_layer"] = (string?)raw["low_layer"],
            ["layers"] = span is null ? null : new JsonArray(span.Where(name => name is not null && !removed.Contains(name) && !unknown.Contains(name) && !planes.Contains(name)).Select(name => (JsonNode?)JsonValue.Create(name)).ToArray()),
            ["plane_layers"] = span is null ? null : new JsonArray(span.Where(name => name is not null && planes.Contains(name)).Select(name => (JsonNode?)JsonValue.Create(name)).ToArray())
        };
        if (unknown.Count > 0 && span is not null)
            row["unknown_copper_layers"] = new JsonArray(span.Where(name => name is not null && unknown.Contains(name)).Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
        if (removed.Count > 0 && span is not null)
        {
            row["no_copper_layers"] = new JsonArray(span!.Where(name => name is not null && removed.Contains(name)).Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
            row["removed_pad_layers"] = row["no_copper_layers"]!.DeepClone();
        }
        if (unavailable.Count > 0) row["unavailable"] = unavailable;
        return row;
    }

    static JsonObject Outline(JsonObject raw, Func<JsonNode?, double?> x, Func<JsonNode?, double?> y, Func<JsonNode?, double?> len)
    {
        JsonArray Point(JsonNode? point) => new(x(point?[0]), y(point?[1]));
        JsonArray Contours(JsonNode? source) => new((source as JsonArray ?? []).Select(node => (JsonNode?)new JsonObject
        {
            ["hole"] = (bool?)node!["is_hole"] ?? false,
            ["points_mm"] = new JsonArray((node["points_nm"] as JsonArray ?? []).Select(p => (JsonNode?)Point(p)).ToArray())
        }).ToArray());
        var segments = new JsonArray((raw["segments"] as JsonArray ?? []).Select(node =>
        {
            var segment = node!.AsObject();
            var arc = (string?)segment["kind"] == "arc";
            var row = new JsonObject { ["kind"] = (string?)segment["kind"], ["vertex_mm"] = Point(segment["vertex_nm"]) };
            if (arc)
            {
                row["center_mm"] = Point(segment["center_nm"]); row["radius_mm"] = len(segment["radius_nm"]);
                row["start_angle_deg"] = segment["start_angle_deg"]?.DeepClone(); row["end_angle_deg"] = segment["end_angle_deg"]?.DeepClone();
            }
            return (JsonNode?)row;
        }).ToArray());
        var contours = Contours(raw["contours"]);
        var extent = contours.Where(c => !(bool)c!["hole"]!).SelectMany(c => c!["points_mm"]!.AsArray()).Select(p => ((double?)p![0], (double?)p[1])).ToList();
        var bboxSource = "contours";
        if (extent.Count == 0)
        {
            // Fallback: line vertices plus the true extent of each arc (endpoints and axis crossings); an arc segment's vertex is not used.
            bboxSource = "segments";
            extent = (raw["segments"] as JsonArray ?? []).SelectMany(node => SegmentExtent(node!.AsObject())).Select(p => (x(p.X), y(p.Y))).ToList();
        }
        var xs = extent.Where(p => p.Item1 is not null && p.Item2 is not null).Select(p => p.Item1!.Value).ToList();
        var ys = extent.Where(p => p.Item1 is not null && p.Item2 is not null).Select(p => p.Item2!.Value).ToList();
        var kept = new JsonArray();
        var excluded = new JsonArray();
        foreach (var node in raw["cutouts"] as JsonArray ?? [])
        {
            var cutout = node!.AsObject();
            var (bboxEqual, _) = PhantomTest(cutout, raw);
            var reason = PhantomCutoutReason(cutout, raw);
            var shaped = new JsonObject { ["unique_id"] = (string?)cutout["unique_id"], ["contours"] = Contours(cutout["contours"]) };
            if (reason is null && bboxEqual) shaped["outline_sized_bbox"] = true;
            foreach (var key in new[] { "layer", "owner", "object_id", "object_kind", "point_count", "supports_board_region_interface", "unavailable" })
                if (cutout[key] is { } value) shaped[key] = value.DeepClone();
            if (reason is null) kept.Add(shaped);
            else { shaped["reason"] = reason; excluded.Add(shaped); }
        }
        var result = new JsonObject
        {
            ["closed"] = segments.Count >= 2 || contours.Count > 0,
            ["segments"] = segments,
            ["contours"] = contours,
            ["bbox_mm"] = xs.Count == 0 ? null : new JsonArray(xs.Min(), ys.Min(), xs.Max(), ys.Max()),
            ["size_mm"] = xs.Count == 0 ? null : new JsonArray(Math.Round(xs.Max() - xs.Min(), 6), Math.Round(ys.Max() - ys.Min(), 6)),
            ["bbox_source"] = xs.Count == 0 ? null : bboxSource,
            ["cutouts"] = kept,
            ["excluded_cutouts"] = excluded
        };
        var unavailable = Unavailable(raw);
        if (unavailable.Count > 0) result["unavailable"] = unavailable;
        return result;
    }

    /// <summary>The one phantom-cutout predicate shared by pcb.copper.inspect, pcb.mcad.inspect and ObjectRecords: why a board-cutout-kind
    /// region is the board shape itself (not a hole), or null for a real cutout. Raw inputs in native nm: cutout {is_board_region, contours},
    /// outline {contours, segments}. Identity (one of the board's planning regions) OR bbox equal to the outline within OutlineToleranceNm
    /// AND main contour minus the cutout's holes covering >= PhantomAreaShare of the outline's outer area (a frame cutout with holes
    /// is real); without outline contours only identity can exclude.</summary>
    public static string? PhantomCutoutReason(JsonObject cutout, JsonObject outline)
    {
        if ((bool?)cutout["is_board_region"] == true) return "IPCB_BoardRegion: one of the board's planning regions (board shape), not a cutout";
        var (_, share) = PhantomTest(cutout, outline);
        return share >= PhantomAreaShare
            ? $"main contour bounding box equals the board outline within {OutlineToleranceNm} nm and covers {Math.Round(share.Value * 100, 3)} % of its area (would remove the whole board)" : null;
    }

    static (bool BboxEqual, double? Share) PhantomTest(JsonObject cutout, JsonObject outline)
    {
        // Bounding box equal to the outline is only a pre-filter: an edge-touching real cutout has it too.
        var outlineBox = OutlineBoxNm(outline);
        var outlineArea = (outline["contours"] as JsonArray ?? []).Where(c => (bool?)c?["is_hole"] != true).Sum(c => Math.Abs(AreaNm2(Points(c))));
        var main = MainContour(cutout["contours"]);
        var bboxEqual = outlineBox is { } box && Box(main) is { } c && Math.Abs(c.MinX - box.MinX) <= OutlineToleranceNm && Math.Abs(c.MinY - box.MinY) <= OutlineToleranceNm
            && Math.Abs(c.MaxX - box.MaxX) <= OutlineToleranceNm && Math.Abs(c.MaxY - box.MaxY) <= OutlineToleranceNm;
        // Net area: a frame-shaped cutout (outline-sized main contour with holes) removes only the ring, not the board.
        var holes = (cutout["contours"] as JsonArray ?? []).Where(c => (bool?)c?["is_hole"] == true).Sum(c => Math.Abs(AreaNm2(Points(c))));
        return (bboxEqual, bboxEqual && outlineArea > 0 ? Math.Max(0, Math.Abs(AreaNm2(main)) - holes) / outlineArea : null);
    }

    readonly record struct BoxNm(long MinX, long MinY, long MaxX, long MaxY);

    static BoxNm? Box(IEnumerable<(long X, long Y)> points)
    {
        var list = points.ToList();
        return list.Count == 0 ? null : new BoxNm(list.Min(p => p.X), list.Min(p => p.Y), list.Max(p => p.X), list.Max(p => p.Y));
    }

    static IEnumerable<(long X, long Y)> Points(JsonNode? contour) => (contour?["points_nm"] as JsonArray ?? [])
        .Where(p => p?[0] is not null && p[1] is not null).Select(p => (p![0]!.GetValue<long>(), p[1]!.GetValue<long>()));

    /// <summary>Board outline extent in native nm: outer contours, else the segment extent.</summary>
    static BoxNm? OutlineBoxNm(JsonObject raw) =>
        Box((raw["contours"] as JsonArray ?? []).Where(c => (bool?)c?["is_hole"] != true).SelectMany(Points))
        ?? Box((raw["segments"] as JsonArray ?? []).SelectMany(node => SegmentExtent(node!.AsObject())).Where(p => p.X is not null && p.Y is not null).Select(p => (p.X!.GetValue<long>(), p.Y!.GetValue<long>())));

    static List<(long X, long Y)> MainContour(JsonNode? contours) => (contours as JsonArray ?? []).Where(c => (bool?)c?["is_hole"] != true).Take(1).SelectMany(Points).ToList();

    /// <summary>Signed shoelace area of a closed point list in nm^2 (double: board-sized areas overflow long).</summary>
    public static double AreaNm2(IEnumerable<(long X, long Y)> points)
    {
        var list = points.ToList();
        double sum = 0;
        for (var i = 0; i < list.Count; i++)
        {
            var (x1, y1) = list[i];
            var (x2, y2) = list[(i + 1) % list.Count];
            sum += (double)x1 * y2 - (double)x2 * y1;
        }
        return sum / 2;
    }

    /// <summary>Points that bound one outline segment in native nm: the vertex of a line; for an arc its two endpoints
    /// and every axis crossing (0/90/180/270 degrees) inside the counter-clockwise sweep start..end.</summary>
    public static IEnumerable<(JsonNode? X, JsonNode? Y)> SegmentExtent(JsonObject segment)
    {
        if ((string?)segment["kind"] != "arc")
        {
            yield return (segment["vertex_nm"]?[0], segment["vertex_nm"]?[1]);
            yield break;
        }
        if (segment["center_nm"]?[0] is not { } cxNode || segment["center_nm"]?[1] is not { } cyNode || segment["radius_nm"] is not { } rNode
            || (double?)segment["start_angle_deg"] is not { } a1 || (double?)segment["end_angle_deg"] is not { } a2)
            yield break;
        double cx = cxNode.GetValue<long>(), cy = cyNode.GetValue<long>(), r = rNode.GetValue<long>();
        var start = ((a1 % 360) + 360) % 360;
        var sweep = ((a2 - a1) % 360 + 360) % 360;
        if (sweep == 0 && a2 != a1) sweep = 360;
        (JsonNode?, JsonNode?) At(double degrees) => (JsonValue.Create((long)Math.Round(cx + r * Math.Cos(degrees * Math.PI / 180))), JsonValue.Create((long)Math.Round(cy + r * Math.Sin(degrees * Math.PI / 180))));
        yield return At(start);
        yield return At(start + sweep);
        for (var axis = 0; axis < 360; axis += 90)
            if (((axis - start) % 360 + 360) % 360 is var offset && offset > 0 && offset < sweep)
                yield return At(axis);
    }

    static bool Matches(Filter filter, JsonObject row, bool pad)
    {
        if (filter.Designators is { } designators && (!pad || row["designator"] is null || !designators.Contains((string)row["designator"]!))) return false;
        if (filter.Nets is { } nets && (row["net"] is null || !nets.Contains((string)row["net"]!))) return false;
        if (filter.Layers is { } layers && !(row["layers"] as JsonArray ?? []).Any(layer => layer is not null && layers.Contains((string)layer!))) return false;
        if (filter.RegionMm is { } r)
        {
            var (x, y) = ((double?)row["x_mm"], (double?)row["y_mm"]);
            if (x is null || y is null || x < r[0] || x > r[2] || y < r[1] || y > r[3]) return false;
        }
        return true;
    }

    /// <summary>"eRoundedRectangular" -> "rounded-rectangular"; null stays null.</summary>
    public static string? ShapeName(string? native)
    {
        if (string.IsNullOrEmpty(native)) return null;
        var name = native.Length > 1 && native[0] == 'e' && char.IsUpper(native[1]) ? native[1..] : native;
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0 && name[i - 1] != '_') text.Append('-');
            text.Append(name[i] == '_' ? '-' : char.ToLowerInvariant(name[i]));
        }
        return text.ToString();
    }

    static string PinKey(string? pin) => pin is null ? "￿" : string.Concat(System.Text.RegularExpressions.Regex.Split(pin, "(\\d+)").Select(part => part.Length > 0 && char.IsDigit(part[0]) ? part.PadLeft(10, '0') : part));
    static JsonArray Unavailable(JsonObject raw) => raw["unavailable"] is JsonArray list ? (JsonArray)list.DeepClone() : [];
    static void Add(JsonArray unavailable, string field, string reason) => unavailable.Add(new JsonObject { ["field"] = field, ["reason"] = reason });
}
