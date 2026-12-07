using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// pcb.connectivity assign-primitive-net refusal: does copper on a pad's old net touch the pad? Pure: no Altium. The plugin
/// feeds native coordinates (any one unit): the pad's bounding rectangle, and per copper primitive a track centre line and
/// width, a via centre and diameter, or (arcs, fills, regions) a bounding rectangle. Contact is inclusive: copper that ends
/// exactly on the pad edge touches it.
/// </summary>
public static class PadCopperContactCore
{
    /// <summary>Distance from a point to an axis-aligned rectangle (0 inside or on the edge). Corners in any order.</summary>
    public static double PointRectDistance(double px, double py, double x1, double y1, double x2, double y2)
    {
        var dx = Math.Max(0, Math.Max(Math.Min(x1, x2) - px, px - Math.Max(x1, x2)));
        var dy = Math.Max(0, Math.Max(Math.Min(y1, y2) - py, py - Math.Max(y1, y2)));
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Shortest distance between a segment and an axis-aligned rectangle (0 when the segment enters or touches it).</summary>
    public static double SegmentRectDistance(double ax, double ay, double bx, double by, double x1, double y1, double x2, double y2)
    {
        var (left, right) = (Math.Min(x1, x2), Math.Max(x1, x2));
        var (bottom, top) = (Math.Min(y1, y2), Math.Max(y1, y2));
        if (PointRectDistance(ax, ay, left, bottom, right, top) == 0 || PointRectDistance(bx, by, left, bottom, right, top) == 0)
            return 0;
        (double X, double Y)[] corners = [(left, bottom), (right, bottom), (right, top), (left, top)];
        for (var i = 0; i < 4; i++)
            if (SegmentsIntersect(ax, ay, bx, by, corners[i].X, corners[i].Y, corners[(i + 1) % 4].X, corners[(i + 1) % 4].Y))
                return 0;
        var best = Math.Min(PointRectDistance(ax, ay, left, bottom, right, top), PointRectDistance(bx, by, left, bottom, right, top));
        foreach (var (cx, cy) in corners)
            best = Math.Min(best, PointSegmentDistance(cx, cy, ax, ay, bx, by));
        return best;
    }

    /// <summary>A track (centre line + width) touches the pad rectangle.</summary>
    public static bool TrackTouches(double ax, double ay, double bx, double by, double width, double x1, double y1, double x2, double y2)
        => SegmentRectDistance(ax, ay, bx, by, x1, y1, x2, y2) <= width / 2;

    /// <summary>A via (centre + diameter) touches the pad rectangle.</summary>
    public static bool ViaTouches(double cx, double cy, double diameter, double x1, double y1, double x2, double y2)
        => PointRectDistance(cx, cy, x1, y1, x2, y2) <= diameter / 2;

    /// <summary>Two axis-aligned rectangles overlap or share an edge (arcs, fills, regions: bounding-rectangle contact).</summary>
    public static bool RectsTouch(double ax1, double ay1, double ax2, double ay2, double bx1, double by1, double bx2, double by2)
        => Math.Max(Math.Min(ax1, ax2), Math.Min(bx1, bx2)) <= Math.Min(Math.Max(ax1, ax2), Math.Max(bx1, bx2))
           && Math.Max(Math.Min(ay1, ay2), Math.Min(by1, by2)) <= Math.Min(Math.Max(ay1, ay2), Math.Max(by1, by2));

    /// <summary>Copper on <paramref name="copperLayer"/> can touch a pad on <paramref name="padLayer"/>: same layer, or either is
    /// the multi-layer (through-hole pads and vias reach every copper layer).</summary>
    public static bool LayersShare(int padLayer, int copperLayer, int multiLayer)
        => padLayer == multiLayer || copperLayer == multiLayer || padLayer == copperLayer;

    /// <summary>Refusal details: count, count per kind and the layers (sorted, distinct) of the touching copper.</summary>
    public static JsonObject Summary(IEnumerable<(string Kind, string? Layer)> hits)
    {
        var list = hits.ToList();
        var byKind = new JsonObject();
        foreach (var group in list.GroupBy(hit => hit.Kind, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
            byKind[group.Key] = group.Count();
        var layers = list.Select(hit => hit.Layer).Where(layer => !string.IsNullOrEmpty(layer)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        return new JsonObject
        {
            ["count"] = list.Count,
            ["by_kind"] = byKind,
            ["layers"] = new JsonArray(layers.Select(layer => (JsonNode?)layer).ToArray())
        };
    }

    static double PointSegmentDistance(double px, double py, double ax, double ay, double bx, double by)
    {
        var (dx, dy) = (bx - ax, by - ay);
        var length = dx * dx + dy * dy;
        var t = length == 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / length, 0, 1);
        var (qx, qy) = (ax + t * dx - px, ay + t * dy - py);
        return Math.Sqrt(qx * qx + qy * qy);
    }

    static bool SegmentsIntersect(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        var d1 = Cross(cx, cy, dx, dy, ax, ay);
        var d2 = Cross(cx, cy, dx, dy, bx, by);
        var d3 = Cross(ax, ay, bx, by, cx, cy);
        var d4 = Cross(ax, ay, bx, by, dx, dy);
        if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)))
            return true;
        return (d1 == 0 && OnSegment(cx, cy, dx, dy, ax, ay)) || (d2 == 0 && OnSegment(cx, cy, dx, dy, bx, by))
            || (d3 == 0 && OnSegment(ax, ay, bx, by, cx, cy)) || (d4 == 0 && OnSegment(ax, ay, bx, by, dx, dy));
    }

    static double Cross(double ax, double ay, double bx, double by, double px, double py) => (bx - ax) * (py - ay) - (by - ay) * (px - ax);

    static bool OnSegment(double ax, double ay, double bx, double by, double px, double py)
        => px >= Math.Min(ax, bx) && px <= Math.Max(ax, bx) && py >= Math.Min(ay, by) && py <= Math.Max(ay, by);
}
