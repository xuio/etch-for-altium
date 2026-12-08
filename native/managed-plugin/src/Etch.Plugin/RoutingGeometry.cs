namespace Etch.Plugin;

/// <summary>
/// Plane geometry of the routing helpers (<c>pcb.routing.corridors</c>, <c>pcb.routing.vias.suggest</c>) in nanometres, with
/// no Altium types, so tests compile and run it on its own. Copper is a list of pieces: a capsule (segment A-B grown by
/// Radius; A == B is a disc) or a closed polygon whose inside is copper. The host turns board primitives into pieces, attaches
/// the clearance its rule engine gives for each pair and checks the answers again with Altium's own clearance check.
/// </summary>
internal static class RoutingGeometry
{
    /// <summary>Which signal layers a keepout blocks.</summary>
    internal enum KeepoutScope { None, AllLayers, OwnLayer }

    /// <summary>Routing reach of a track/arc/fill/region: a Keep-Out-layer object blocks every layer (Altium sets IsKeepout on
    /// it, the layer decides); a keepout-flagged object on Multi-Layer blocks every layer, on a copper layer only that layer;
    /// a keepout on any other layer (mechanical, overlay, ...) and every non-keepout object are no keepout here.</summary>
    /// <summary>Obstacle-table row of a keepout: kind "keepout &lt;family&gt;", layer "all" when it blocks every layer.</summary>
    internal static (string Kind, string? Layer) KeepoutRow(string family, KeepoutScope scope, string? layer) =>
        ("keepout " + family, scope == KeepoutScope.AllLayers ? "all" : layer);

    internal static KeepoutScope Keepout(bool isKeepout, int layerId, int keepOutLayerId, int multiLayerId, bool copperLayer)
    {
        if (layerId == keepOutLayerId)
            return KeepoutScope.AllLayers;
        if (!isKeepout)
            return KeepoutScope.None;
        if (layerId == multiLayerId)
            return KeepoutScope.AllLayers;
        return copperLayer ? KeepoutScope.OwnLayer : KeepoutScope.None;
    }

    internal sealed record Piece(double Ax, double Ay, double Bx, double By, double Radius, double[]? Polygon = null);

    internal static double PointSegment(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay, len2 = dx * dx + dy * dy;
        var t = len2 <= 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len2, 0, 1);
        double ex = px - ax - t * dx, ey = py - ay - t * dy;
        return Math.Sqrt(ex * ex + ey * ey);
    }

    static double Cross(double ax, double ay, double bx, double by, double cx, double cy) => (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);

    internal static double SegmentSegment(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        double d1 = Cross(cx, cy, dx, dy, ax, ay), d2 = Cross(cx, cy, dx, dy, bx, by), d3 = Cross(ax, ay, bx, by, cx, cy), d4 = Cross(ax, ay, bx, by, dx, dy);
        if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)))
            return 0;
        return Math.Min(Math.Min(PointSegment(ax, ay, cx, cy, dx, dy), PointSegment(bx, by, cx, cy, dx, dy)),
            Math.Min(PointSegment(cx, cy, ax, ay, bx, by), PointSegment(dx, dy, ax, ay, bx, by)));
    }

    /// <summary>Even-odd point-in-polygon test (polygon as x0,y0,x1,y1,...).</summary>
    internal static bool Inside(double[] polygon, double x, double y)
    {
        var inside = false;
        for (int i = 0, n = polygon.Length / 2, j = n - 1; i < n; j = i++)
        {
            double xi = polygon[2 * i], yi = polygon[2 * i + 1], xj = polygon[2 * j], yj = polygon[2 * j + 1];
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>Gap between segment A-B (a point when A == B) and the piece's copper edge; 0 when they touch or overlap.</summary>
    internal static double Distance(Piece p, double ax, double ay, double bx, double by)
    {
        if (p.Polygon is { } poly)
        {
            if (Inside(poly, ax, ay) || Inside(poly, bx, by))
                return 0;
            var best = double.MaxValue;
            for (int i = 0, n = poly.Length / 2; i < n; i++)
            {
                var j = (i + 1) % n;
                best = Math.Min(best, SegmentSegment(ax, ay, bx, by, poly[2 * i], poly[2 * i + 1], poly[2 * j], poly[2 * j + 1]));
                if (best <= 0)
                    return 0;
            }
            return Math.Max(0, best - p.Radius);
        }
        return Math.Max(0, SegmentSegment(ax, ay, bx, by, p.Ax, p.Ay, p.Bx, p.By) - p.Radius);
    }

    /// <summary>Rotated rectangle (centre, full sizes, degrees) as a polygon.</summary>
    internal static double[] Rectangle(double cx, double cy, double sx, double sy, double degrees)
    {
        double a = degrees * Math.PI / 180, c = Math.Cos(a), s = Math.Sin(a), hx = sx / 2, hy = sy / 2;
        var corners = new[] { (-hx, -hy), (hx, -hy), (hx, hy), (-hx, hy) };
        return corners.SelectMany(k => new[] { cx + k.Item1 * c - k.Item2 * s, cy + k.Item1 * s + k.Item2 * c }).ToArray();
    }

    /// <summary>A pad: disc when round with equal sizes, a capsule along the long axis when round (oval), else its rotated
    /// rectangle (rounded rectangles and octagons as the full rectangle: conservative).</summary>
    internal static Piece Pad(double cx, double cy, double sx, double sy, double degrees, bool round)
    {
        if (!round)
            return new(cx, cy, cx, cy, 0, Rectangle(cx, cy, sx, sy, degrees));
        double a = degrees * Math.PI / 180, half = Math.Abs(sx - sy) / 2;
        double ux = sx >= sy ? Math.Cos(a) : -Math.Sin(a), uy = sx >= sy ? Math.Sin(a) : Math.Cos(a);
        return new(cx - ux * half, cy - uy * half, cx + ux * half, cy + uy * half, Math.Min(sx, sy) / 2);
    }

    /// <summary>Copper extent of a (rotated) pad along the board axes: exact for multiples of 90 degrees, else the bounding box.</summary>
    internal static (double X, double Y) Extent(double sx, double sy, double degrees)
    {
        double a = degrees * Math.PI / 180, c = Math.Abs(Math.Cos(a)), s = Math.Abs(Math.Sin(a));
        if (c < 1e-9) c = 0;
        if (s < 1e-9) s = 0;
        return (sx * c + sy * s, sx * s + sy * c);
    }

    /// <summary>Distance from the pad centre to its edge along direction degrees (rectangle model; disc for equal round pads).</summary>
    internal static double PadReach(double sx, double sy, double padDegrees, bool round, double directionDegrees)
    {
        if (round && Math.Abs(sx - sy) < 1)
            return sx / 2;
        var a = (directionDegrees - padDegrees) * Math.PI / 180;
        double dx = Math.Abs(Math.Cos(a)), dy = Math.Abs(Math.Sin(a));
        return Math.Min(dx < 1e-12 ? double.MaxValue : sx / 2 / dx, dy < 1e-12 ? double.MaxValue : sy / 2 / dy);
    }

    // ------------------------------------------------------------------------------------------- free corridors

    /// <summary>Frame of a corridor query: u along A->B (0..Length), v the offset to the left of travel.</summary>
    internal sealed record Frame(double Ax, double Ay, double Ux, double Uy, double Length)
    {
        internal static Frame Of(double ax, double ay, double bx, double by)
        {
            var length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
            if (length < 1)
                throw new ArgumentException("from and to are the same point");
            return new(ax, ay, (bx - ax) / length, (by - ay) / length, length);
        }
        internal (double U, double V) ToUV(double x, double y) => ((x - Ax) * Ux + (y - Ay) * Uy, -(x - Ax) * Uy + (y - Ay) * Ux);
        internal (double X, double Y) ToXY(double u, double v) => (Ax + u * Ux - v * Uy, Ay + u * Uy + v * Ux);
    }

    /// <summary>The open interval of offsets v at which the straight track (0,v)-(L,v) comes closer than reach to the capsule
    /// p-q of radius r (convex in v: ternary search for the closest offset, bisection for both edges); null when never.</summary>
    internal static (double Lo, double Hi)? BlockedByCapsule(double length, double pu, double pv, double qu, double qv, double radius, double reach)
    {
        var need = reach + radius;
        double F(double v) => SegmentSegment(0, v, length, v, pu, pv, qu, qv);
        double a = Math.Min(pv, qv), b = Math.Max(pv, qv);
        for (var i = 0; i < 200 && b - a > 0.01; i++)
        {
            double m1 = a + (b - a) / 3, m2 = b - (b - a) / 3;
            if (F(m1) <= F(m2)) b = m2; else a = m1;
        }
        var best = (a + b) / 2;
        if (F(best) >= need)
            return null;
        double Edge(double inside, double outside)
        {
            for (var i = 0; i < 100 && Math.Abs(outside - inside) > 0.01; i++)
            {
                var mid = (inside + outside) / 2;
                if (F(mid) < need) inside = mid; else outside = mid;
            }
            return outside;
        }
        return (Edge(best, Math.Min(pv, qv) - need - 1), Edge(best, Math.Max(pv, qv) + need + 1));
    }

    /// <summary>Offsets blocked by a piece for a track of half width plus clearance = reach (capsule: one interval; polygon:
    /// every edge plus the stretches where the track would lie wholly inside).</summary>
    internal static List<(double Lo, double Hi)> Blocked(Frame frame, Piece piece, double reach)
    {
        var result = new List<(double, double)>();
        if (piece.Polygon is { } poly)
        {
            var n = poly.Length / 2;
            var uv = Enumerable.Range(0, n).Select(i => frame.ToUV(poly[2 * i], poly[2 * i + 1])).ToArray();
            for (var i = 0; i < n; i++)
            {
                var j = (i + 1) % n;
                if (BlockedByCapsule(frame.Length, uv[i].U, uv[i].V, uv[j].U, uv[j].V, piece.Radius, reach) is { } edge)
                    result.Add(edge);
            }
            // Scan line at mid-span: between edge crossings the track is inside (no edge crossing means wholly inside or outside).
            var mid = frame.Length / 2;
            var crossings = new List<double>();
            for (var i = 0; i < n; i++)
            {
                var j = (i + 1) % n;
                if ((uv[i].U > mid) != (uv[j].U > mid))
                    crossings.Add(uv[i].V + (mid - uv[i].U) * (uv[j].V - uv[i].V) / (uv[j].U - uv[i].U));
            }
            crossings.Sort();
            for (var i = 0; i + 1 < crossings.Count; i += 2)
                result.Add((crossings[i], crossings[i + 1]));
            return result;
        }
        var (pu, pv) = frame.ToUV(piece.Ax, piece.Ay);
        var (qu, qv) = frame.ToUV(piece.Bx, piece.By);
        if (BlockedByCapsule(frame.Length, pu, pv, qu, qv, piece.Radius, reach) is { } one)
            result.Add(one);
        return result;
    }

    /// <summary>A free band of centreline offsets [Lo, Hi]; LoBy/HiBy name the obstacle index that bounds it (-1: the window).</summary>
    internal sealed record Band(double Lo, double Hi, int LoBy, int HiBy);

    /// <summary>The complement of the blocked intervals inside [-window, window], rounded inward to the grid (nm) so that a
    /// rounded centreline keeps its clearance; bands narrower than zero after rounding are dropped.</summary>
    internal static List<Band> FreeBands(IEnumerable<(double Lo, double Hi, int Owner)> blocked, double window, double grid = 100)
    {
        var bands = new List<Band>();
        double cursor = -window;
        var cursorBy = -1;
        void Add(double lo, double hi, int loBy, int hiBy)
        {
            double l = Math.Ceiling(lo / grid) * grid, h = Math.Floor(hi / grid) * grid;
            if (loBy >= 0 && l <= lo) l += grid;   // the blocked interval is open: its edge itself is legal, but keep a grid step
            if (hiBy >= 0 && h >= hi) h -= grid;
            if (h >= l)
                bands.Add(new(l, h, loBy, hiBy));
        }
        foreach (var b in blocked.OrderBy(b => b.Lo))
        {
            if (b.Hi <= cursor)
                continue;
            if (b.Lo > cursor)
                Add(cursor, Math.Min(b.Lo, window), cursorBy, b.Lo >= window ? -1 : b.Owner);
            if (b.Hi > cursor)
                (cursor, cursorBy) = (b.Hi, b.Owner);
            if (cursor >= window)
                return bands;
        }
        if (cursor < window)
            Add(cursor, window, cursorBy, -1);
        return bands;
    }

    /// <summary>The offset inside the band closest to the A-B line, and how many parallel tracks at pitch fit in the band.</summary>
    internal static (double Offset, int Fits) Suggest(Band band, double pitch) =>
        (Math.Clamp(0, band.Lo, band.Hi), pitch <= 0 ? 1 : (int)Math.Floor((band.Hi - band.Lo) / pitch + 1e-9) + 1);

    // ------------------------------------------------------------------------------------------- via sites

    /// <summary>Copper (and optionally a solder mask opening) a via site must keep clear of. ViaGap: clearance of the via;
    /// TrackGap: clearance of the escape track when the piece is on the pad's layer (negative: not on that layer);
    /// Mask: the piece's mask opening growth beyond its copper (negative: no opening, e.g. tented or not on an outer layer).</summary>
    internal sealed record Obstacle(Piece Piece, double ViaGap, double TrackGap, double Mask, bool OnViaLayers = true);

    internal sealed record Site(double X, double Y, double Escape, double Direction, int Limit, double Margin, bool MaskMerged);

    /// <summary>Along each direction from the pad centre, the first via centre (step from the pad edge) whose disc keeps its
    /// clearance to every obstacle, whose escape track (pad centre to via, half width trackHalf) keeps the track clearance, and
    /// whose mask opening is either merged with or at least sliver away from every other opening. Sorted by escape length.</summary>
    internal static List<Site> ViaSites(double cx, double cy, Func<double, double> reach, IEnumerable<double> directions, double viaRadius,
        double trackHalf, double viaMask, double sliver, double step, double maxEscape, IReadOnlyList<Obstacle> obstacles, int[]? failures = null)
    {
        var sites = new List<Site>();
        foreach (var direction in directions)
        {
            var a = direction * Math.PI / 180;
            double ux = Math.Cos(a), uy = Math.Sin(a), edge = reach(direction);
            for (var escape = viaRadius; escape <= maxEscape + viaRadius + 1e-6; escape += step)
            {
                double x = Math.Round(cx + ux * (edge + escape)), y = Math.Round(cy + uy * (edge + escape));
                if (Check(cx, cy, x, y, viaRadius, trackHalf, viaMask, sliver, obstacles, failures) is { } ok)
                {
                    sites.Add(new(x, y, Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) - edge, direction, ok.Limit, ok.Margin, ok.Merged));
                    break;
                }
            }
        }
        return sites.OrderBy(s => Math.Round(s.Escape / 1000)).ThenBy(s => s.Direction % 90 == 0 ? 0 : 1).ThenBy(s => s.Direction).ToList();
    }

    /// <summary>Null when the site breaks a clearance or makes a mask sliver; else the tightest obstacle and its margin.</summary>
    internal static (int Limit, double Margin, bool Merged)? Check(double cx, double cy, double x, double y, double viaRadius, double trackHalf,
        double viaMask, double sliver, IReadOnlyList<Obstacle> obstacles, int[]? failures = null)
    {
        (int, double, bool)? Fail(int i)
        {
            if (failures is not null)
                failures[i]++;
            return null;
        }
        int limit = -1;
        double margin = double.MaxValue;
        var merged = false;
        for (var i = 0; i < obstacles.Count; i++)
        {
            var o = obstacles[i];
            if (o.OnViaLayers)
            {
                var gap = Distance(o.Piece, x, y, x, y) - viaRadius;
                if (gap < o.ViaGap)
                    return Fail(i);
                if (gap - o.ViaGap < margin)
                    (limit, margin) = (i, gap - o.ViaGap);
                if (viaMask >= 0 && o.Mask >= 0)
                {
                    var maskGap = gap - viaMask - o.Mask;
                    if (maskGap > 0 && maskGap < sliver)
                        return Fail(i);
                    merged |= maskGap <= 0;
                }
            }
            if (o.TrackGap >= 0 && trackHalf > 0)
            {
                var gap = Distance(o.Piece, cx, cy, x, y) - trackHalf;
                if (gap < o.TrackGap)
                    return Fail(i);
                if (gap - o.TrackGap < margin)
                    (limit, margin) = (i, gap - o.TrackGap);
            }
        }
        return (limit, margin, merged);
    }
}
