using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>A panel spec that cannot be laid out (the plugin maps it to HTTP 400 with the same code).</summary>
public sealed class PanelLayoutException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// pcb.panel layout. Pure: no Altium. From a panel spec and the source board's outline size it computes the panel
/// outline, the embedded board array placement, the rails and the plain panel objects (fiducial pads, tooling holes,
/// V-score lines or routed slots with tabs). All lengths are nanometres; the panel origin is its bottom-left corner.
/// Separation follows the gaps: no gap anywhere = V-score (lines on a mechanical layer), gaps everywhere = routed
/// (board cutouts with one breakaway tab per board edge). A mix of the two is refused.
/// </summary>
public static class PanelLayoutCore
{
    public const long Mm = 1_000_000;
    static readonly string[] SpecFields = ["source_path", "columns", "rows", "gap_nm", "rotation_deg", "rails", "rail_gap_nm", "fiducials", "tooling_holes", "tab_width_nm", "score_layer", "score_width_nm"];
    static readonly string[] Sides = ["bottom", "top", "left", "right"];

    public sealed record Rect(long X1, long Y1, long X2, long Y2)
    {
        public long[][] Ring() => [[X1, Y1], [X2, Y1], [X2, Y2], [X1, Y2], [X1, Y1]];
    }

    public sealed record Pad(string Kind, string Name, long X, long Y, long Diameter, long MaskOpening);
    public sealed record Line(long X1, long Y1, long X2, long Y2);

    public sealed record Layout(
        string SourcePath, int Columns, int Rows, long Gap, long RailGap, int Rotation, string Separation,
        long BoardWidth, long BoardHeight, long PitchX, long PitchY, Rect Array, Rect Outline, Rect[] Rails,
        Pad[] Pads, Line[] ScoreLines, string ScoreLayer, long ScoreWidth, Rect[] Cutouts);

    /// <summary>Lays out <paramref name="spec"/> for a source board of <paramref name="boardWidth"/> x
    /// <paramref name="boardHeight"/> (its unrotated outline bounding box).</summary>
    public static Layout Compute(JsonObject spec, long boardWidth, long boardHeight)
    {
        Only(spec, "panel", SpecFields);
        var source = spec["source_path"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(source))
            throw new PanelLayoutException("FIELD_REQUIRED", "panel.source_path");
        var columns = Int(spec, "columns", null, 1, 50);
        var rows = Int(spec, "rows", null, 1, 50);
        var gap = Long(spec, "gap_nm", 0, 0, 50 * Mm);
        var rotation = Int(spec, "rotation_deg", 0, 0, 270);
        if (rotation is not (0 or 90 or 180 or 270))
            throw new PanelLayoutException("PANEL_ROTATION_INVALID", "panel.rotation_deg must be 0, 90, 180 or 270.");
        if (boardWidth <= 0 || boardHeight <= 0)
            throw new PanelLayoutException("PANEL_SOURCE_OUTLINE_EMPTY", "The source board has no outline.");
        var (w, h) = rotation is 90 or 270 ? (boardHeight, boardWidth) : (boardWidth, boardHeight);

        var railsNode = spec["rails"];
        var railSides = new HashSet<string>(StringComparer.Ordinal);
        long railWidth = 0;
        if (railsNode is JsonObject rails)
        {
            Only(rails, "panel.rails", ["width_nm", "sides"]);
            railWidth = Long(rails, "width_nm", 5 * Mm, 2 * Mm, 50 * Mm);
            foreach (var side in rails["sides"] is JsonArray list ? list.Select(item => item?.GetValue<string>() ?? "") : ["bottom", "top"])
            {
                if (!Sides.Contains(side))
                    throw new PanelLayoutException("PANEL_RAIL_SIDE_INVALID", $"panel.rails.sides: {side}");
                railSides.Add(side);
            }
        }
        else if (railsNode is not null)
            throw new PanelLayoutException("INVALID_PARAMS", "panel.rails must be an object or omitted.");
        long Rail(string side) => railSides.Contains(side) ? railWidth : 0;
        var railGap = railSides.Count == 0 ? gap : Long(spec, "rail_gap_nm", gap, 0, 50 * Mm);

        var separation = (gap, railSides.Count == 0 ? gap : railGap) switch
        {
            (0, 0) => "v-score",
            ( > 0, > 0) => "routed",
            _ => throw new PanelLayoutException("PANEL_SEPARATION_MIXED", "gap_nm and rail_gap_nm must both be 0 (V-score) or both be positive (routed).")
        };
        var tab = Long(spec, "tab_width_nm", 3 * Mm, Mm, 20 * Mm);
        if (separation == "routed")
        {
            if (gap < Mm || (railSides.Count > 0 && railGap < Mm))
                throw new PanelLayoutException("PANEL_GAP_TOO_SMALL", "A routed panel needs gaps of at least 1 mm (the router bit).");
            if (w < 2 * tab || h < 2 * tab)
                throw new PanelLayoutException("PANEL_TAB_TOO_WIDE", "Each board edge must be at least twice the tab width.");
        }

        var left = Rail("left"); var right = Rail("right"); var bottom = Rail("bottom"); var top = Rail("top");
        long RailGapOn(string side) => railSides.Contains(side) ? railGap : 0;
        var x0 = left + RailGapOn("left");
        var y0 = bottom + RailGapOn("bottom");
        var arrayW = columns * w + (columns - 1) * gap;
        var arrayH = rows * h + (rows - 1) * gap;
        var array = new Rect(x0, y0, x0 + arrayW, y0 + arrayH);
        var outline = new Rect(0, 0, array.X2 + RailGapOn("right") + right, array.Y2 + RailGapOn("top") + top);
        if (outline.X2 > 1000 * Mm || outline.Y2 > 1000 * Mm)
            throw new PanelLayoutException("PANEL_TOO_LARGE", "The panel exceeds 1000 mm.");
        var railRects = new List<Rect>();
        if (bottom > 0) railRects.Add(new Rect(0, 0, outline.X2, bottom));
        if (top > 0) railRects.Add(new Rect(0, outline.Y2 - top, outline.X2, outline.Y2));
        if (left > 0) railRects.Add(new Rect(0, 0, left, outline.Y2));
        if (right > 0) railRects.Add(new Rect(outline.X2 - right, 0, outline.X2, outline.Y2));

        var pads = new List<Pad>();
        pads.AddRange(Corners(spec["fiducials"], "fiducials", "fiducial", "FID", railSides, railWidth, outline,
            [10 * Mm, 10 * Mm, 10 * Mm, 15 * Mm], 3, Mm, 2 * Mm));
        pads.AddRange(Corners(spec["tooling_holes"], "tooling_holes", "tooling_hole", "TH", railSides, railWidth, outline,
            [4 * Mm, 4 * Mm, 4 * Mm, 4 * Mm], 4, 1_152_000, 0));
        CheckClear(pads);

        var scoreLayer = spec["score_layer"]?.GetValue<string>() ?? "Mechanical 1";
        var scoreWidth = Long(spec, "score_width_nm", 100_000, 10_000, Mm);
        var lines = new List<Line>();
        var cutouts = new List<Rect>();
        if (separation == "v-score")
        {
            // A V-score runs edge to edge across the whole panel at every board edge that is not the panel edge.
            var xs = Enumerable.Range(0, columns + 1).Select(c => x0 + c * w).Where(x => x > 0 && x < outline.X2).Distinct();
            var ys = Enumerable.Range(0, rows + 1).Select(r => y0 + r * h).Where(y => y > 0 && y < outline.Y2).Distinct();
            lines.AddRange(xs.Select(x => new Line(x, 0, x, outline.Y2)));
            lines.AddRange(ys.Select(y => new Line(0, y, outline.X2, y)));
        }
        else
        {
            // Vertical channels run the full array height (they also cut the channel crossings); horizontal channels
            // run along each board's width only. Each channel piece next to a board edge keeps one tab in its middle.
            var vx = new List<(long X1, long X2)>();
            if (left > 0) vx.Add((left, x0));
            for (var c = 1; c < columns; c++) vx.Add((x0 + c * w + (c - 1) * gap, x0 + c * (w + gap)));
            if (right > 0) vx.Add((array.X2, array.X2 + railGap));
            var hy = new List<(long Y1, long Y2)>();
            if (bottom > 0) hy.Add((bottom, y0));
            for (var r = 1; r < rows; r++) hy.Add((y0 + r * h + (r - 1) * gap, y0 + r * (h + gap)));
            if (top > 0) hy.Add((array.Y2, array.Y2 + railGap));
            var yLo = bottom > 0 ? bottom : y0;
            var yHi = top > 0 ? array.Y2 + railGap : array.Y2;
            foreach (var (cx1, cx2) in vx)
            {
                var cursor = yLo;
                for (var r = 0; r < rows; r++)
                {
                    var mid = y0 + r * (h + gap) + h / 2;
                    cutouts.Add(new Rect(cx1, cursor, cx2, mid - tab / 2));
                    cursor = mid + tab / 2;
                }
                cutouts.Add(new Rect(cx1, cursor, cx2, yHi));
            }
            foreach (var (cy1, cy2) in hy)
                for (var c = 0; c < columns; c++)
                {
                    var bx = x0 + c * (w + gap);
                    var mid = bx + w / 2;
                    cutouts.Add(new Rect(bx, cy1, mid - tab / 2, cy2));
                    cutouts.Add(new Rect(mid + tab / 2, cy1, bx + w, cy2));
                }
        }
        return new Layout(source!, columns, rows, gap, railSides.Count == 0 ? 0 : railGap, rotation, separation, boardWidth, boardHeight,
            w + gap, h + gap, array, outline, [.. railRects], [.. pads], [.. lines], scoreLayer, scoreWidth, [.. cutouts]);
    }

    /// <summary>Fiducials or tooling holes at the panel corners on the rails, in the order bottom-left, top-left,
    /// top-right, bottom-right; the fourth fiducial sits further in so the pattern has no symmetry.</summary>
    static IEnumerable<Pad> Corners(JsonNode? node, string field, string kind, string prefix, HashSet<string> railSides, long railWidth, Rect outline,
        long[] insets, int defaultCount, long defaultDiameter, long defaultOpening)
    {
        if (node is null)
            yield break;
        if (node is not JsonObject spec)
            throw new PanelLayoutException("INVALID_PARAMS", $"panel.{field} must be an object or omitted.");
        Only(spec, $"panel.{field}", kind == "fiducial" ? ["count", "diameter_nm", "mask_opening_nm"] : ["count", "diameter_nm"]);
        var count = Int(spec, "count", defaultCount, 0, 4);
        var diameter = Long(spec, "diameter_nm", defaultDiameter, 200_000, 6 * Mm);
        var opening = kind == "fiducial" ? Long(spec, "mask_opening_nm", defaultOpening, diameter, 10 * Mm) : 0;
        if (count == 0)
            yield break;
        if (railSides.Count == 0)
            throw new PanelLayoutException("PANEL_RAILS_REQUIRED", $"panel.{field} sit on the rails; add rails.");
        var size = Math.Max(diameter, opening);
        if (railWidth < size + Mm)
            throw new PanelLayoutException("PANEL_RAIL_TOO_NARROW", $"The rails must be at least {size + Mm} nm wide for the {field}.");
        (bool Left, bool Bottom)[] corners = [(true, true), (true, false), (false, false), (false, true)];
        for (var i = 0; i < count; i++)
        {
            var (isLeft, isBottom) = corners[i];
            var horizontal = isBottom ? "bottom" : "top";
            var vertical = isLeft ? "left" : "right";
            long x, y;
            if (railSides.Contains(horizontal))
            {
                y = isBottom ? railWidth / 2 : outline.Y2 - railWidth / 2;
                x = isLeft ? insets[i] : outline.X2 - insets[i];
            }
            else if (railSides.Contains(vertical))
            {
                x = isLeft ? railWidth / 2 : outline.X2 - railWidth / 2;
                y = isBottom ? insets[i] : outline.Y2 - insets[i];
            }
            else
                throw new PanelLayoutException("PANEL_RAILS_REQUIRED", $"panel.{field} #{i + 1} needs a {horizontal} or {vertical} rail.");
            yield return new Pad(kind, $"{prefix}{i + 1}", x, y, diameter, opening);
        }
    }

    static void CheckClear(List<Pad> pads)
    {
        for (var i = 0; i < pads.Count; i++)
            for (var j = i + 1; j < pads.Count; j++)
            {
                var a = pads[i]; var b = pads[j];
                var reach = (Math.Max(a.Diameter, a.MaskOpening) + Math.Max(b.Diameter, b.MaskOpening)) / 2 + 500_000;
                var dx = (double)(a.X - b.X); var dy = (double)(a.Y - b.Y);
                if (dx * dx + dy * dy < (double)reach * reach)
                    throw new PanelLayoutException("PANEL_RAIL_OBJECTS_OVERLAP", $"{a.Name} and {b.Name} are too close; widen the panel or move the rails.");
            }
    }

    /// <summary>The layout as JSON (the plan's desired state and the ProviderDataCli output).</summary>
    public static JsonObject ToJson(Layout layout) => new()
    {
        ["source_path"] = layout.SourcePath,
        ["columns"] = layout.Columns,
        ["rows"] = layout.Rows,
        ["gap_nm"] = layout.Gap,
        ["rail_gap_nm"] = layout.RailGap,
        ["rotation_deg"] = layout.Rotation,
        ["separation"] = layout.Separation,
        ["board_size_nm"] = new JsonArray(layout.BoardWidth, layout.BoardHeight),
        ["pitch_nm"] = new JsonArray(layout.PitchX, layout.PitchY),
        ["array_nm"] = RectJson(layout.Array),
        ["outline_nm"] = RectJson(layout.Outline),
        ["rails_nm"] = new JsonArray(layout.Rails.Select(rect => (JsonNode?)RectJson(rect)).ToArray()),
        ["pads"] = new JsonArray(layout.Pads.Select(pad => (JsonNode?)new JsonObject
        {
            ["kind"] = pad.Kind, ["name"] = pad.Name, ["at_nm"] = new JsonArray(pad.X, pad.Y),
            ["diameter_nm"] = pad.Diameter, ["mask_opening_nm"] = pad.Kind == "fiducial" ? pad.MaskOpening : null
        }).ToArray()),
        ["score_layer"] = layout.ScoreLines.Length == 0 ? null : layout.ScoreLayer,
        ["score_lines_nm"] = new JsonArray(layout.ScoreLines.Select(line => (JsonNode?)new JsonArray(line.X1, line.Y1, line.X2, line.Y2)).ToArray()),
        ["score_width_nm"] = layout.ScoreLines.Length == 0 ? null : layout.ScoreWidth,
        ["cutouts_nm"] = new JsonArray(layout.Cutouts.Select(rect => (JsonNode?)RectJson(rect)).ToArray())
    };

    static JsonArray RectJson(Rect rect) => new(rect.X1, rect.Y1, rect.X2, rect.Y2);

    static void Only(JsonObject value, string where, string[] allowed)
    {
        foreach (var (key, _) in value)
            if (!allowed.Contains(key))
                throw new PanelLayoutException("UNKNOWN_FIELD", $"{where}.{key}");
    }

    static int Int(JsonObject value, string name, int? fallback, int min, int max) => (int)Long(value, name, fallback, min, max);

    static long Long(JsonObject value, string name, long? fallback, long min, long max)
    {
        var node = value[name];
        long result;
        if (node is null)
            result = fallback ?? throw new PanelLayoutException("FIELD_REQUIRED", name);
        else if (node is JsonValue item && item.TryGetValue<long>(out var number))
            result = number;
        else if (node is JsonValue other && other.TryGetValue<double>(out var real) && real == Math.Floor(real))
            result = (long)real;
        else
            throw new PanelLayoutException("INVALID_INTEGER", name);
        if (result < min || result > max)
            throw new PanelLayoutException("VALUE_OUT_OF_RANGE", $"{name} must be {min}..{max}.");
        return result;
    }
}
