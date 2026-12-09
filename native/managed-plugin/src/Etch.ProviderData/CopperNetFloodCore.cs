using System;
using System.Collections.Generic;
using System.Linq;

namespace Etch.ProviderData;

/// <summary>Netlist from connected copper (pure): free copper without a net takes the net of the netted copper it touches,
/// through chains of other free copper. Shapes: a segment with a half width (tracks, arc chords, vias as a zero-length
/// segment) or a rectangle (pads, fills). Two shapes touch when they share a layer (a multi-layer shape shares every layer)
/// and their geometry overlaps. Contact is only followed through free copper: two netted shapes of different nets that touch
/// do not join their nets. A group of free copper that reaches two or more nets is a conflict and stays unassigned.</summary>
public static class CopperNetFloodCore
{
    public sealed record Shape(string Id, string Kind, int Layer, bool MultiLayer, string? Net,
        double X1, double Y1, double X2, double Y2, double HalfWidth, bool IsRect);

    public sealed record Result(IReadOnlyList<(string Id, string Net)> Assignments, IReadOnlyList<(string[] Ids, string[] Nets)> Conflicts, int FreeUnreached);

    public static Result Flood(IReadOnlyList<Shape> shapes, ISet<string>? onlyNets = null)
    {
        var n = shapes.Count;
        var parent = Enumerable.Range(0, n).ToArray();
        int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        var first = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < n; i++)
            if (!first.TryAdd(shapes[i].Id, i))
                parent[Find(i)] = Find(first[shapes[i].Id]);
        var boxes = shapes.Select(Box).ToArray();
        var order = Enumerable.Range(0, n).OrderBy(i => boxes[i].X1).ToArray();
        for (var a = 0; a < n; a++)
        {
            var i = order[a];
            for (var b = a + 1; b < n; b++)
            {
                var j = order[b];
                if (boxes[j].X1 > boxes[i].X2)
                    break;
                if (shapes[i].Net is not null && shapes[j].Net is not null)
                    continue;
                if (boxes[j].Y1 > boxes[i].Y2 || boxes[j].Y2 < boxes[i].Y1)
                    continue;
                if (Touch(shapes[i], shapes[j]))
                    parent[Find(i)] = Find(j);
            }
        }
        var assignments = new List<(string, string)>();
        var conflicts = new List<(string[], string[])>();
        var unreached = 0;
        foreach (var group in Enumerable.Range(0, n).GroupBy(Find))
        {
            var free = group.Where(i => shapes[i].Net is null).Select(i => shapes[i].Id).Distinct(StringComparer.Ordinal).ToArray();
            if (free.Length == 0)
                continue;
            var nets = group.Select(i => shapes[i].Net).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();
            if (nets.Length == 0)
                unreached += free.Length;
            else if (nets.Length > 1)
                conflicts.Add((free.Order(StringComparer.Ordinal).ToArray(), nets));
            else if (onlyNets is null || onlyNets.Contains(nets[0]))
                assignments.AddRange(free.Select(id => (id, nets[0])));
        }
        return new Result(assignments.OrderBy(v => v.Item1, StringComparer.Ordinal).ToArray(), conflicts.OrderBy(v => v.Item1[0], StringComparer.Ordinal).ToArray(), unreached);
    }

    public static bool Touch(Shape a, Shape b)
    {
        if (!(a.MultiLayer || b.MultiLayer || a.Layer == b.Layer))
            return false;
        if (a.IsRect && b.IsRect)
            return PadCopperContactCore.RectsTouch(a.X1, a.Y1, a.X2, a.Y2, b.X1, b.Y1, b.X2, b.Y2);
        if (a.IsRect || b.IsRect)
        {
            var (rect, seg) = a.IsRect ? (a, b) : (b, a);
            return PadCopperContactCore.SegmentRectDistance(seg.X1, seg.Y1, seg.X2, seg.Y2, rect.X1, rect.Y1, rect.X2, rect.Y2) <= seg.HalfWidth;
        }
        return SegmentDistance(a.X1, a.Y1, a.X2, a.Y2, b.X1, b.Y1, b.X2, b.Y2) <= a.HalfWidth + b.HalfWidth;
    }

    public static double SegmentDistance(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        if (SegmentsCross(ax, ay, bx, by, cx, cy, dx, dy))
            return 0;
        return Math.Min(Math.Min(PointSegment(ax, ay, cx, cy, dx, dy), PointSegment(bx, by, cx, cy, dx, dy)),
            Math.Min(PointSegment(cx, cy, ax, ay, bx, by), PointSegment(dx, dy, ax, ay, bx, by)));
    }

    private static double PointSegment(double px, double py, double ax, double ay, double bx, double by)
    {
        double vx = bx - ax, vy = by - ay, len = vx * vx + vy * vy;
        var t = len == 0 ? 0 : Math.Clamp(((px - ax) * vx + (py - ay) * vy) / len, 0, 1);
        double qx = ax + t * vx - px, qy = ay + t * vy - py;
        return Math.Sqrt(qx * qx + qy * qy);
    }

    private static bool SegmentsCross(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        static double Cross(double ox, double oy, double px, double py, double qx, double qy) => (px - ox) * (qy - oy) - (py - oy) * (qx - ox);
        double d1 = Cross(cx, cy, dx, dy, ax, ay), d2 = Cross(cx, cy, dx, dy, bx, by), d3 = Cross(ax, ay, bx, by, cx, cy), d4 = Cross(ax, ay, bx, by, dx, dy);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static (double X1, double Y1, double X2, double Y2) Box(Shape s)
    {
        var r = s.IsRect ? 0 : s.HalfWidth;
        return (Math.Min(s.X1, s.X2) - r, Math.Min(s.Y1, s.Y2) - r, Math.Max(s.X1, s.X2) + r, Math.Max(s.Y1, s.Y2) + r);
    }
}
