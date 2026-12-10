using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Deterministic designator placement on the silkscreen of each component's side (SDK-free, unit-tested through
/// ProviderDataCli silk-place). All geometry is axis-aligned in native board nanometres.
/// <para>Input: settings (text size, rotations and positions in preference order, gaps), the board outline contour,
/// the target components (side, extent = courtyard, body, unrotated text box at the target size) and the obstacles of
/// each side: solder mask openings, other silkscreen and other components' extents.</para>
/// <para>Order: smallest extent first (designator as the tie-break), so small parts that have no body to fall back on
/// pick first. Per component: every position outside the extent at the first rotation, then the next rotation, then
/// the body centre (dense parts). A candidate is accepted only with the silk-to-mask gap to every opening, the
/// silk-to-silk gap to every silk object and designator placed so far, no overlap with another component's extent and
/// the edge gap inside the board outline; otherwise the component is reported unplaceable, never placed overlapping.</para>
/// </summary>
public static class SilkPlacementCore
{
    public sealed record Box(long X1, long Y1, long X2, long Y2)
    {
        public long W => X2 - X1;
        public long H => Y2 - Y1;
        public long Cx => (X1 + X2) / 2;
        public long Cy => (Y1 + Y2) / 2;
        public Box Grow(long d) => new(X1 - d, Y1 - d, X2 + d, Y2 + d);
        /// <summary>Strict overlap: touching edges do not overlap.</summary>
        public bool Overlaps(Box o) => X1 < o.X2 && o.X1 < X2 && Y1 < o.Y2 && o.Y1 < Y2;
        public bool Inside(Box o) => X1 >= o.X1 && Y1 >= o.Y1 && X2 <= o.X2 && Y2 <= o.Y2;
        public static Box Centred(long cx, long cy, long w, long h) => new(cx - w / 2, cy - h / 2, cx - w / 2 + w, cy - h / 2 + h);
        public JsonArray Json() => new(X1, Y1, X2, Y2);
    }

    public sealed record Settings(long TextHeightNm, long StrokeWidthNm, int[] RotationsDeg, string[] Positions, long CourtyardGapNm,
        long SilkToSilkNm, long SilkToMaskNm, long BoardEdgeNm, bool InsideBodyFallback);

    public sealed record Component(string Designator, string Side, Box Extent, Box Body, long TextW, long TextH);
    public sealed record Obstacle(string Side, string Kind, Box Rect, string? Owner, string What);

    public static readonly string[] AllPositions = ["top", "bottom", "left", "right", "top-left", "top-right", "bottom-left", "bottom-right"];

    /// <summary>Altium's own DRC rule names, so etch rows line up with Altium's DRC report.</summary>
    public const string SilkToMaskRule = "Silk To Solder Mask Clearance";
    public const string SilkToSilkRule = "Silk To Silk Clearance";
    public const string OutsideBoard = "Silk Outside Board Outline";
    /// <summary>Placement keeps 10 µm more than each gap, so a re-measured text never lands a few nanometres short.</summary>
    public const long Margin = 10_000;

    public sealed class InputException(string code, string message) : Exception(message) { public string Code { get; } = code; }

    public static Settings ParseSettings(JsonObject? raw)
    {
        raw ??= new JsonObject();
        foreach (var key in raw.Select(pair => pair.Key))
            if (key is not ("text_height_nm" or "stroke_width_nm" or "rotations_deg" or "positions" or "courtyard_gap_nm" or "silk_to_silk_nm"
                or "silk_to_mask_nm" or "board_edge_nm" or "inside_body_fallback"))
                throw new InputException("SILK_AUTO_FIELD_UNKNOWN", key);
        long L(string name, long fallback, long min, long max)
        {
            var value = raw[name] is { } node ? node.GetValue<long>() : fallback;
            return value < min || value > max ? throw new InputException("SILK_AUTO_VALUE_OUT_OF_RANGE", $"{name}={value} (allowed {min}..{max})") : value;
        }
        var rotations = raw["rotations_deg"] is JsonArray r ? r.Select(v => v!.GetValue<int>()).ToArray() : [0, 90];
        if (rotations.Length == 0 || rotations.Any(v => v is not (0 or 90 or 180 or 270)) || rotations.Distinct().Count() != rotations.Length)
            throw new InputException("SILK_AUTO_ROTATIONS_INVALID", "rotations_deg: distinct values from 0, 90, 180, 270");
        var positions = raw["positions"] is JsonArray p ? p.Select(v => v!.GetValue<string>()).ToArray() : AllPositions;
        if (positions.Length == 0 || positions.Any(v => !AllPositions.Contains(v)) || positions.Distinct().Count() != positions.Length)
            throw new InputException("SILK_AUTO_POSITIONS_INVALID", "positions: distinct values from " + string.Join(", ", AllPositions));
        return new Settings(L("text_height_nm", 1_000_000, MinTextHeightNm, MaxTextHeightNm), L("stroke_width_nm", 150_000, MinStrokeWidthNm, MaxStrokeWidthNm), rotations, positions,
            L("courtyard_gap_nm", 100_000, 0, 5_000_000), L("silk_to_silk_nm", 150_000, 0, 2_000_000), L("silk_to_mask_nm", 100_000, 0, 2_000_000),
            L("board_edge_nm", 200_000, 0, 5_000_000), raw["inside_body_fallback"]?.GetValue<bool>() ?? true);
    }

    public const long MinTextHeightNm = 300_000, MaxTextHeightNm = 5_000_000, MinStrokeWidthNm = 50_000, MaxStrokeWidthNm = 1_000_000;

    /// <summary>One auto-placer run: designators that share a text height and stroke, and the size changes it makes.</summary>
    public sealed record SizeClass(long TextHeightNm, long StrokeWidthNm, string[] Designators, JsonObject[] Changes);

    /// <summary>Keeps each part's current designator height and stroke for the auto placer: parts with the same size share
    /// one run. A size outside the placer's range is clamped to it and listed as a change (from/to), never silent.</summary>
    public static IReadOnlyList<SizeClass> SizeClasses(IEnumerable<(string Designator, long TextHeightNm, long StrokeWidthNm)> parts)
    {
        var classes = new List<(long H, long S, List<string> D, List<JsonObject> C)>();
        foreach (var (designator, height, stroke) in parts)
        {
            var h = Math.Clamp(height, MinTextHeightNm, MaxTextHeightNm);
            var s = Math.Clamp(stroke, MinStrokeWidthNm, MaxStrokeWidthNm);
            var index = classes.FindIndex(value => value.H == h && value.S == s);
            if (index < 0)
            {
                classes.Add((h, s, [], []));
                index = classes.Count - 1;
            }
            classes[index].D.Add(designator);
            if (h != height || s != stroke)
                classes[index].C.Add(new JsonObject
                {
                    ["designator"] = designator,
                    ["from"] = new JsonObject { ["text_height_nm"] = height, ["stroke_width_nm"] = stroke },
                    ["to"] = new JsonObject { ["text_height_nm"] = h, ["stroke_width_nm"] = s }
                });
        }
        return classes.Select(value => new SizeClass(value.H, value.S, [.. value.D], [.. value.C])).ToArray();
    }

    public static JsonObject SettingsJson(Settings s) => new()
    {
        ["text_height_nm"] = s.TextHeightNm, ["stroke_width_nm"] = s.StrokeWidthNm, ["rotations_deg"] = new JsonArray(s.RotationsDeg.Select(v => (JsonNode)v).ToArray()),
        ["positions"] = new JsonArray(s.Positions.Select(v => (JsonNode)v).ToArray()), ["courtyard_gap_nm"] = s.CourtyardGapNm, ["silk_to_silk_nm"] = s.SilkToSilkNm,
        ["silk_to_mask_nm"] = s.SilkToMaskNm, ["board_edge_nm"] = s.BoardEdgeNm, ["inside_body_fallback"] = s.InsideBodyFallback
    };

    /// <summary>Candidate text box for one position around the extent (outside it by the gap), or the body centre.</summary>
    public static Box Candidate(string position, Box extent, Box body, long w, long h, long gap) => position switch
    {
        "top" => Box.Centred(extent.Cx, extent.Y2 + gap + h / 2, w, h),
        "bottom" => Box.Centred(extent.Cx, extent.Y1 - gap - h + h / 2, w, h),
        "left" => Box.Centred(extent.X1 - gap - w + w / 2, extent.Cy, w, h),
        "right" => Box.Centred(extent.X2 + gap + w / 2, extent.Cy, w, h),
        "top-left" => new Box(extent.X1, extent.Y2 + gap, extent.X1 + w, extent.Y2 + gap + h),
        "top-right" => new Box(extent.X2 - w, extent.Y2 + gap, extent.X2, extent.Y2 + gap + h),
        "bottom-left" => new Box(extent.X1, extent.Y1 - gap - h, extent.X1 + w, extent.Y1 - gap),
        "bottom-right" => new Box(extent.X2 - w, extent.Y1 - gap - h, extent.X2, extent.Y1 - gap),
        "body" => Box.Centred(body.Cx, body.Cy, w, h),
        _ => throw new InputException("SILK_AUTO_POSITIONS_INVALID", position)
    };

    /// <summary>Why a text box at this place is not acceptable (first reason), or null.</summary>
    public static string? Blocker(Box box, Component c, bool inside, IReadOnlyList<Obstacle> obstacles, IReadOnlyList<(string Designator, string Side, Box Box)> placed,
        IReadOnlyList<long[]> outline, Settings s)
    {
        if (inside && !box.Inside(c.Body))
            return "does not fit inside the body";
        if (outline.Count >= 3 && !RectInsidePolygon(box.Grow(s.BoardEdgeNm + Margin), outline))
            return OutsideBoard;
        foreach (var o in obstacles)
        {
            if (o.Side != c.Side)
                continue;
            switch (o.Kind)
            {
                case "mask" when box.Grow(s.SilkToMaskNm + Margin).Overlaps(o.Rect):
                    return $"{SilkToMaskRule}: {o.What}";
                case "silk" when box.Grow(s.SilkToSilkNm + Margin).Overlaps(o.Rect):
                    return $"{SilkToSilkRule}: {o.What}";
                case "extent" when o.Owner != c.Designator && box.Overlaps(o.Rect):
                    return $"over component {o.Owner}";
            }
        }
        foreach (var p in placed)
            if (p.Side == c.Side && box.Grow(s.SilkToSilkNm + Margin).Overlaps(p.Box))
                return $"{SilkToSilkRule}: designator {p.Designator}";
        return null;
    }

    public static JsonObject Place(JsonObject input)
    {
        var settings = ParseSettings(input["settings"]?.AsObject());
        var outline = Outline(input["outline_nm"]);
        var components = (input["components"]?.AsArray() ?? []).Select(node => ParseComponent(node!.AsObject())).ToList();
        var obstacles = (input["obstacles"]?.AsArray() ?? []).Select(node => ParseObstacle(node!.AsObject())).ToList();
        if (components.Select(c => c.Designator).Distinct(StringComparer.OrdinalIgnoreCase).Count() != components.Count)
            throw new InputException("SILK_AUTO_DUPLICATE_DESIGNATOR", "component designators must be unique");
        // Outside the extent by the largest gap, so the component's own outermost lands or silk never block every side.
        var offset = Math.Max(settings.CourtyardGapNm, Math.Max(settings.SilkToSilkNm, settings.SilkToMaskNm)) + Margin;
        var placed = new List<(string Designator, string Side, Box Box)>();
        var rows = new JsonArray();
        var unplaceable = new JsonArray();
        foreach (var c in components.OrderBy(c => (decimal)c.Extent.W * c.Extent.H).ThenBy(c => c.Designator, StringComparer.Ordinal))
        {
            var tried = new JsonArray();
            JsonObject? chosen = null;
            var candidates = settings.RotationsDeg.SelectMany(rotation => settings.Positions.Select(position => (rotation, position)))
                .Concat(settings.InsideBodyFallback ? settings.RotationsDeg.Select(rotation => (rotation, position: "body")) : []);
            foreach (var (rotation, position) in candidates)
            {
                var quarter = rotation is 90 or 270;
                long w = quarter ? c.TextH : c.TextW, h = quarter ? c.TextW : c.TextH;
                var box = Candidate(position, c.Extent, c.Body, w, h, offset);
                var why = Blocker(box, c, position == "body", obstacles, placed, outline, settings);
                if (why is null)
                {
                    placed.Add((c.Designator, c.Side, box));
                    chosen = new JsonObject
                    {
                        ["designator"] = c.Designator, ["side"] = c.Side, ["position"] = position, ["rotation_deg"] = rotation,
                        ["centre_nm"] = new JsonArray(box.Cx, box.Cy), ["box_nm"] = box.Json()
                    };
                    break;
                }
                tried.Add(new JsonObject { ["position"] = position, ["rotation_deg"] = rotation, ["blocked_by"] = why });
            }
            if (chosen is not null)
                rows.Add(chosen);
            else
                unplaceable.Add(new JsonObject { ["designator"] = c.Designator, ["side"] = c.Side, ["tried"] = tried });
        }
        return new JsonObject
        {
            ["settings"] = SettingsJson(settings),
            ["placements"] = new JsonArray(rows.OrderBy(n => n!["designator"]!.GetValue<string>(), StringComparer.Ordinal).Select(n => n!.DeepClone()).ToArray()),
            ["unplaceable"] = unplaceable,
            ["check"] = Check(new JsonObject
            {
                ["settings"] = SettingsJson(settings), ["outline_nm"] = input["outline_nm"]?.DeepClone(), ["obstacles"] = input["obstacles"]?.DeepClone(),
                ["texts"] = new JsonArray(placed.OrderBy(p => p.Designator, StringComparer.Ordinal)
                    .Select(p => (JsonNode)new JsonObject { ["designator"] = p.Designator, ["side"] = p.Side, ["box_nm"] = p.Box.Json() }).ToArray())
            })
        };
    }

    /// <summary>Lint: one row per designator text that breaks the silk-to-mask or silk-to-silk gap (Altium rule names) or
    /// leaves the board outline. Texts are checked against the obstacles and against each other (each pair once).</summary>
    public static JsonArray Check(JsonObject input)
    {
        var settings = ParseSettings(input["settings"]?.AsObject());
        var outline = Outline(input["outline_nm"]);
        var obstacles = (input["obstacles"]?.AsArray() ?? []).Select(node => ParseObstacle(node!.AsObject())).ToList();
        var texts = (input["texts"]?.AsArray() ?? []).Select(node => (Designator: node!["designator"]!.GetValue<string>(), Side: node["side"]!.GetValue<string>(),
            Box: ParseBox(node["box_nm"], "texts[].box_nm"))).OrderBy(t => t.Designator, StringComparer.Ordinal).ToList();
        var rows = new List<JsonObject>();
        JsonObject Row(string rule, string designator, string other, long gap, long actual) => new()
        {
            ["rule"] = rule, ["designator"] = designator, ["against"] = other, ["required_nm"] = gap, ["actual_nm"] = actual
        };
        for (var i = 0; i < texts.Count; i++)
        {
            var t = texts[i];
            if (outline.Count >= 3 && !RectInsidePolygon(t.Box.Grow(settings.BoardEdgeNm), outline))
                rows.Add(Row(OutsideBoard, t.Designator, "board outline", settings.BoardEdgeNm, -1));
            foreach (var o in obstacles.Where(o => o.Side == t.Side))
            {
                if (o.Kind == "mask" && Gap(t.Box, o.Rect) < settings.SilkToMaskNm)
                    rows.Add(Row(SilkToMaskRule, t.Designator, o.What, settings.SilkToMaskNm, Gap(t.Box, o.Rect)));
                else if (o.Kind == "silk" && Gap(t.Box, o.Rect) < settings.SilkToSilkNm)
                    rows.Add(Row(SilkToSilkRule, t.Designator, o.What, settings.SilkToSilkNm, Gap(t.Box, o.Rect)));
            }
            for (var j = i + 1; j < texts.Count; j++)
                if (texts[j].Side == t.Side && Gap(t.Box, texts[j].Box) < settings.SilkToSilkNm)
                    rows.Add(Row(SilkToSilkRule, t.Designator, "designator " + texts[j].Designator, settings.SilkToSilkNm, Gap(t.Box, texts[j].Box)));
        }
        return new JsonArray(rows.Select(r => (JsonNode)r).ToArray());
    }

    /// <summary>Axis-aligned gap between two boxes (Chebyshev: the larger of the x and y gaps); 0 when they overlap or touch.</summary>
    public static long Gap(Box a, Box b) => Math.Max(0, Math.Max(Math.Max(a.X1 - b.X2, b.X1 - a.X2), Math.Max(a.Y1 - b.Y2, b.Y1 - a.Y2)));

    /// <summary>True when the rectangle lies inside a simple polygon: every corner inside, no polygon vertex strictly
    /// inside the rectangle and no polygon edge crossing a rectangle edge.</summary>
    public static bool RectInsidePolygon(Box r, IReadOnlyList<long[]> poly)
    {
        long[][] corners = [[r.X1, r.Y1], [r.X2, r.Y1], [r.X2, r.Y2], [r.X1, r.Y2]];
        if (!corners.All(p => PointInPolygon(p[0], p[1], poly)))
            return false;
        if (poly.Any(v => v[0] > r.X1 && v[0] < r.X2 && v[1] > r.Y1 && v[1] < r.Y2))
            return false;
        for (var i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            for (var k = 0; k < 4; k++)
                if (SegmentsCross(a, b, corners[k], corners[(k + 1) % 4]))
                    return false;
        }
        return true;
    }

    private static bool PointInPolygon(long x, long y, IReadOnlyList<long[]> poly)
    {
        var inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            double xi = poly[i][0], yi = poly[i][1], xj = poly[j][0], yj = poly[j][1];
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
                inside = !inside;
        }
        return inside;
    }

    private static int Orient(long[] a, long[] b, long[] c)
    {
        var v = (decimal)(b[0] - a[0]) * (c[1] - a[1]) - (decimal)(b[1] - a[1]) * (c[0] - a[0]);
        return Math.Sign(v);
    }

    /// <summary>Proper crossing only (endpoints touching or collinear overlap do not count).</summary>
    private static bool SegmentsCross(long[] a, long[] b, long[] c, long[] d)
        => Orient(a, b, c) * Orient(a, b, d) < 0 && Orient(c, d, a) * Orient(c, d, b) < 0;

    private static List<long[]> Outline(JsonNode? node)
    {
        var points = (node as JsonArray ?? []).Select(p => new[] { p![0]!.GetValue<long>(), p[1]!.GetValue<long>() }).ToList();
        if (points.Count > 1 && points[0][0] == points[^1][0] && points[0][1] == points[^1][1])
            points.RemoveAt(points.Count - 1);
        return points;
    }

    private static Box ParseBox(JsonNode? node, string field)
    {
        if (node is not JsonArray a || a.Count != 4)
            throw new InputException("SILK_AUTO_BOX_INVALID", field + " must be [x1, y1, x2, y2] nm");
        long x1 = a[0]!.GetValue<long>(), y1 = a[1]!.GetValue<long>(), x2 = a[2]!.GetValue<long>(), y2 = a[3]!.GetValue<long>();
        return new Box(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
    }

    private static string Side(JsonNode? node) => node?.GetValue<string>() is "top" or "bottom" ? node.GetValue<string>()
        : throw new InputException("SILK_AUTO_SIDE_INVALID", "side must be top or bottom");

    private static Component ParseComponent(JsonObject o)
    {
        var extent = ParseBox(o["extent_nm"], "components[].extent_nm");
        var text = o["text_nm"] as JsonArray ?? throw new InputException("SILK_AUTO_TEXT_INVALID", "components[].text_nm must be [w, h] nm at rotation 0");
        long w = text[0]!.GetValue<long>(), h = text[1]!.GetValue<long>();
        if (w <= 0 || h <= 0)
            throw new InputException("SILK_AUTO_TEXT_INVALID", "components[].text_nm must be positive");
        return new Component(o["designator"]?.GetValue<string>() ?? throw new InputException("SILK_AUTO_DESIGNATOR_MISSING", "components[].designator"),
            Side(o["side"]), extent, o["body_nm"] is null ? extent : ParseBox(o["body_nm"], "components[].body_nm"), w, h);
    }

    private static Obstacle ParseObstacle(JsonObject o)
    {
        var kind = o["kind"]?.GetValue<string>();
        if (kind is not ("mask" or "silk" or "extent"))
            throw new InputException("SILK_AUTO_OBSTACLE_INVALID", "obstacles[].kind must be mask, silk or extent");
        return new Obstacle(Side(o["side"]), kind, ParseBox(o["box_nm"], "obstacles[].box_nm"), o["owner"]?.GetValue<string>(), o["what"]?.GetValue<string>() ?? kind);
    }
}
