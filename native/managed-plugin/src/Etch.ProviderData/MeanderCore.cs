using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Deterministic length-tuning geometry for pcb.routing.tuning.*, free of the Altium SDK so it runs under unit test.
/// One straight track A-B becomes a polyline A ... B with N equal single-sided bumps ("accordion" with 45-degree mitred
/// corners), centred on the track. All coordinates are integer nanometres in the board's absolute frame.
/// Length bookkeeping: a bump of amplitude h with mitre m adds exactly 2h - 4(2 - sqrt 2)m over the straight track; the
/// reported added length is re-measured from the rounded points, so it is the exact geometric length change.</summary>
public static class MeanderCore
{
    public const string Schema = "org.etch.pcb-meander";
    static readonly double MitreLoss = 4 * (2 - Math.Sqrt(2));

    /// <summary>An obstacle on the tuned layer. "segment" = a capsule (track, arc chord, or a via/round pad with equal
    /// ends) of half-width <c>HalfWidthNm</c>; "rect" = an axis-aligned box (pad, fill, region bounding box).</summary>
    public sealed record Obstacle(string Kind, long X1, long Y1, long X2, long Y2, long HalfWidthNm = 0, string? Label = null);

    public sealed record Request(
        long[] StartNm, long[] EndNm, long WidthNm, long ExtraNm, long GapNm, long MaxAmplitudeNm, long ClearanceNm,
        string Side = "auto", long EndMarginNm = 0, IReadOnlyList<Obstacle>? Obstacles = null, IReadOnlyList<long[]>? OutlineNm = null,
        long OutlineClearanceNm = 0);

    public sealed record Result(bool Ok, string? Reason, string? Side, int Bumps, long AmplitudeNm, long MitreNm, long[][] PointsNm,
        double AddedNm, string? BlockedBy);

    static Result Fail(string reason, string? blockedBy = null) => new(false, reason, null, 0, 0, 0, [], 0, blockedBy);

    /// <summary>Plans the meander. Tries, in order: fewest bumps whose amplitude fits MaxAmplitude, then more bumps (lower
    /// amplitude); for each count the bump block centred, then shifted along the track; for each position the requested side (auto = left first, then right). The first collision-free candidate
    /// wins, so the result is a pure function of the request.</summary>
    public static Result Plan(Request r)
    {
        if (r.StartNm.Length != 2 || r.EndNm.Length != 2)
            return Fail("point-invalid");
        if (r.WidthNm <= 0 || r.GapNm <= 0 || r.MaxAmplitudeNm <= 0)
            return Fail("parameter-invalid");
        if (r.ExtraNm <= 0)
            return Fail("nothing-to-add");
        if (r.GapNm < r.ClearanceNm)
            return Fail("gap-below-clearance");
        if (r.Side is not ("auto" or "left" or "right"))
            return Fail("side-invalid");
        double ax = r.StartNm[0], ay = r.StartNm[1], bx = r.EndNm[0], by = r.EndNm[1];
        var length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        var pitch = (double)(r.GapNm + r.WidthNm);   // centre spacing of neighbouring legs
        var margin = Math.Max(r.EndMarginNm, pitch);
        var usable = length - 2 * margin;
        if (usable < pitch)
            return Fail("track-too-short");
        var maxBumps = (int)Math.Floor((usable - pitch) / (2 * pitch)) + 1;
        var minBumps = Math.Max(1, (int)Math.Ceiling(r.ExtraNm / (2.0 * r.MaxAmplitudeNm)));
        if (minBumps > maxBumps)
            return Fail("track-too-short-for-amplitude");
        var sides = r.Side == "auto" ? new[] { "left", "right" } : new[] { r.Side };
        string? lastBlock = null;
        for (var bumps = minBumps; bumps <= maxBumps; bumps++)
        {
            var (amplitude, mitre) = Shape(r.ExtraNm, bumps, pitch);
            if (amplitude > r.MaxAmplitudeNm + 0.5)
                continue;
            foreach (var start in Starts(length, bumps, pitch, margin))
                foreach (var side in sides)
                {
                    var points = Points(ax, ay, bx, by, length, bumps, pitch, amplitude, mitre, side == "left" ? 1 : -1, start);
                    var block = Collision(points, r);
                    if (block is not null)
                    {
                        lastBlock = block;
                        continue;
                    }
                    return new(true, null, side, bumps, (long)Math.Round(amplitude), (long)Math.Round(mitre), points, Length(points) - Distance(points[0], points[^1]), null);
                }
        }
        return Fail("no-free-space", lastBlock);
    }

    /// <summary>JSON form of a request (snake_case, nanometres), as the unit-test CLI and the host plan use it.</summary>
    public static Request FromJson(JsonObject o)
    {
        static long[] Point(JsonNode? node) => node?.AsArray().Select(v => v!.GetValue<long>()).ToArray() ?? [];
        long L(JsonObject o, string name, long fallback = 0) => o[name]?.GetValue<long>() ?? fallback;
        var obstacles = o["obstacles"]?.AsArray().Select(n => n!.AsObject()).Select(n => new Obstacle(n["kind"]?.GetValue<string>() ?? "segment",
            L(n, "x1"), L(n, "y1"), L(n, "x2"), L(n, "y2"), L(n, "half_width_nm"), n["label"]?.GetValue<string>())).ToArray();
        var outline = o["outline_nm"]?.AsArray().Select(Point).ToArray();
        return new(Point(o["start_nm"]), Point(o["end_nm"]), L(o, "width_nm"), L(o, "extra_nm"), L(o, "gap_nm"), L(o, "max_amplitude_nm"),
            L(o, "clearance_nm"), o["side"]?.GetValue<string>() ?? "auto", L(o, "end_margin_nm"), obstacles, outline, L(o, "outline_clearance_nm"));
    }

    public static JsonObject ToJson(Result r) => new()
    {
        ["ok"] = r.Ok, ["reason"] = r.Reason, ["blocked_by"] = r.BlockedBy, ["side"] = r.Side, ["bumps"] = r.Bumps,
        ["amplitude_nm"] = r.AmplitudeNm, ["mitre_nm"] = r.MitreNm, ["added_nm"] = Math.Round(r.AddedNm, 1),
        ["points_nm"] = new JsonArray(r.PointsNm.Select(p => (JsonNode?)new JsonArray(p[0], p[1])).ToArray())
    };

    /// <summary>Equal-bump amplitude and mitre for <paramref name="bumps"/> bumps adding <paramref name="extra"/>.</summary>
    internal static (double Amplitude, double Mitre) Shape(double extra, int bumps, double pitch)
    {
        var plain = extra / (2.0 * bumps);
        var mitre = Math.Min(pitch, plain) / 4;
        return (plain + MitreLoss * mitre / 2, mitre);
    }

    /// <summary>Where the first bump may start along the track: centred first, then shifted by half a pitch at a time,
    /// alternately towards the end and the start, while the bumps stay inside the end margins.</summary>
    internal static IEnumerable<double> Starts(double length, int bumps, double pitch, double margin)
    {
        var centre = (length - (2 * bumps - 1) * pitch) / 2;
        var low = margin; var high = length - margin - (2 * bumps - 1) * pitch;
        yield return centre;
        for (var k = 1; ; k++)
        {
            var later = centre + k * pitch / 2; var earlier = centre - k * pitch / 2;
            if (later > high + 0.5 && earlier < low - 0.5)
                yield break;
            if (later <= high + 0.5)
                yield return later;
            if (earlier >= low - 0.5)
                yield return earlier;
        }
    }

    static long[][] Points(double ax, double ay, double bx, double by, double length, int bumps, double pitch, double h, double m, int sign, double start)
    {
        var ux = (bx - ax) / length; var uy = (by - ay) / length;
        var vx = -uy * sign; var vy = ux * sign;
        var local = new List<(double T, double N)> { (0, 0) };
        for (var i = 0; i < bumps; i++)
        {
            var t = start + 2 * pitch * i;
            local.Add((t - m, 0)); local.Add((t, m));
            local.Add((t, h - m)); local.Add((t + m, h));
            local.Add((t + pitch - m, h)); local.Add((t + pitch, h - m));
            local.Add((t + pitch, m)); local.Add((t + pitch + m, 0));
        }
        local.Add((length, 0));
        var points = new List<long[]>();
        foreach (var (t, n) in local)
        {
            long[] p = t == 0 && n == 0 ? [(long)ax, (long)ay] : t == length && n == 0 ? [(long)bx, (long)by]
                : [(long)Math.Round(ax + ux * t + vx * n), (long)Math.Round(ay + uy * t + vy * n)];
            if (points.Count == 0 || points[^1][0] != p[0] || points[^1][1] != p[1])
                points.Add(p);
        }
        return points.ToArray();
    }

    internal static double Distance(long[] a, long[] b) => Math.Sqrt((double)(b[0] - a[0]) * (b[0] - a[0]) + (double)(b[1] - a[1]) * (b[1] - a[1]));
    public static double Length(long[][] points)
    {
        var total = 0.0;
        for (var i = 1; i < points.Length; i++)
            total += Distance(points[i - 1], points[i]);
        return total;
    }

    /// <summary>First violated obstacle (label or kind) for the polyline, or null when every new segment keeps the
    /// clearance. The first and last segments lie on the replaced track and touch its own end copper, so only the
    /// bump segments (index 1 .. n-2) are checked against obstacles; all segments are checked against the outline.</summary>
    internal static string? Collision(long[][] points, Request r)
    {
        var half = r.WidthNm / 2.0;
        for (var i = 1; i < points.Length; i++)
        {
            var a = points[i - 1]; var b = points[i];
            var onTrack = i == 1 || i == points.Length - 1;
            if (!onTrack)
                foreach (var obstacle in r.Obstacles ?? [])
                {
                    var need = half + r.ClearanceNm;
                    var distance = obstacle.Kind == "rect"
                        ? SegmentRectDistance(a, b, Math.Min(obstacle.X1, obstacle.X2), Math.Min(obstacle.Y1, obstacle.Y2), Math.Max(obstacle.X1, obstacle.X2), Math.Max(obstacle.Y1, obstacle.Y2))
                        : SegmentSegmentDistance(a, b, [obstacle.X1, obstacle.Y1], [obstacle.X2, obstacle.Y2]) - obstacle.HalfWidthNm;
                    if (distance < need - 0.5)
                        return obstacle.Label ?? obstacle.Kind;
                }
            if (r.OutlineNm is { Count: >= 3 } outline)
            {
                if (!Inside(outline, a) || !Inside(outline, b))
                    return "board-outline";
                for (var j = 0; j < outline.Count; j++)
                    if (SegmentSegmentDistance(a, b, outline[j], outline[(j + 1) % outline.Count]) < half + r.OutlineClearanceNm - 0.5)
                        return "board-outline";
            }
        }
        return null;
    }

    static bool Inside(IReadOnlyList<long[]> polygon, long[] p)
    {
        var inside = false;
        for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
        {
            var a = polygon[i]; var b = polygon[j];
            if ((a[1] > p[1]) != (b[1] > p[1]) && p[0] < (double)(b[0] - a[0]) * (p[1] - a[1]) / (b[1] - a[1]) + a[0])
                inside = !inside;
        }
        return inside;
    }

    static double PointSegmentDistance(double px, double py, long[] a, long[] b)
    {
        double dx = b[0] - a[0], dy = b[1] - a[1];
        var lengthSquared = dx * dx + dy * dy;
        var t = lengthSquared == 0 ? 0 : Math.Clamp(((px - a[0]) * dx + (py - a[1]) * dy) / lengthSquared, 0, 1);
        double cx = a[0] + t * dx - px, cy = a[1] + t * dy - py;
        return Math.Sqrt(cx * cx + cy * cy);
    }

    static double Cross(long[] o, long[] a, long[] b) => (double)(a[0] - o[0]) * (b[1] - o[1]) - (double)(a[1] - o[1]) * (b[0] - o[0]);

    internal static double SegmentSegmentDistance(long[] a, long[] b, long[] c, long[] d)
    {
        var d1 = Cross(c, d, a); var d2 = Cross(c, d, b); var d3 = Cross(a, b, c); var d4 = Cross(a, b, d);
        if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0)))
            return 0;
        return Math.Min(Math.Min(PointSegmentDistance(a[0], a[1], c, d), PointSegmentDistance(b[0], b[1], c, d)),
            Math.Min(PointSegmentDistance(c[0], c[1], a, b), PointSegmentDistance(d[0], d[1], a, b)));
    }

    internal static double SegmentRectDistance(long[] a, long[] b, long left, long bottom, long right, long top)
    {
        bool In(long[] p) => p[0] >= left && p[0] <= right && p[1] >= bottom && p[1] <= top;
        if (In(a) || In(b))
            return 0;
        long[][] corners = [[left, bottom], [right, bottom], [right, top], [left, top]];
        var best = double.MaxValue;
        for (var i = 0; i < 4; i++)
            best = Math.Min(best, SegmentSegmentDistance(a, b, corners[i], corners[(i + 1) % 4]));
        return best;
    }
}
