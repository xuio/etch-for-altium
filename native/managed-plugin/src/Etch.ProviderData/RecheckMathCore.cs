using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Etch.ProviderData;

/// <summary>Pure maths behind the recheck 2026-12-03 fixes (N4 routed length, D3 stable_id, N7 viewport suggestion, N10 composite
/// placement), SDK-free so ProviderDataCli tests can check the values.</summary>
public static class RecheckMathCore
{
    /// <summary>Centre-line length of an arc from counter-clockwise start/end angles in degrees (0 sweep = full circle).</summary>
    public static double ArcLength(double radius, double startDeg, double endDeg)
    {
        var sweep = Sweep(startDeg, endDeg);
        return radius * sweep * Math.PI / 180;
    }

    static double Mod360(double value) => (value % 360 + 360) % 360;

    static double Sweep(double startDeg, double endDeg)
    {
        var sweep = Mod360(endDeg - startDeg);
        return sweep == 0 ? 360 : sweep;
    }

    /// <summary>N4: Altium's routed length, or null with the reason when Altium reports 0 for a net that has free tracks/arcs.
    /// When some of the net's copper primitives could not be read, track_length_mm is null too (S8-R12), so the reason
    /// says that no length is available instead of pointing at track_length_mm (S8-R13).</summary>
    public static (double? Mm, string? Reason) RoutedLength(double nativeMm, int tracks, int arcs, int pours, bool haveCopper,
        int unreadable = 0)
    {
        if (nativeMm > 0 || !haveCopper || tracks + arcs == 0)
            return (nativeMm, null);
        var cause = pours > 0
            ? "altium-zero-with-pour: AD26 reports 0 for a net that touches a copper pour although it has tracks"
            : "altium-zero-with-tracks: AD26 reports 0 although the net has tracks";
        return (null, unreadable > 0
            ? $"{cause}; no length is available: {unreadable} copper primitive(s) could not be read, so track_length_mm is null too"
            : cause + "; use track_length_mm");
    }

    /// <summary>D3: "g1:" + the first 16 hex digits of SHA-256 over the parts joined by "|".</summary>
    public static string StableId(IEnumerable<string> parts) =>
        "g1:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts))))[..16].ToLowerInvariant();

    /// <summary>Culture-invariant, round-trip text for a stable_id field.</summary>
    public static string Num(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    public static string Num(long value) => value.ToString(CultureInfo.InvariantCulture);
    public static string Nums(IEnumerable<long> values) => string.Join(",", values.Select(Num));

    /// <summary>N7: the largest size with the requested aspect ratio inside the clamped size, or null when it would not be
    /// strictly smaller than the request (then a retry cannot help).</summary>
    public static (int Width, int Height)? ViewportSuggestion(int width, int height, int actualWidth, int actualHeight)
    {
        if (width <= 0 || height <= 0)
            return null;
        var scale = Math.Min(1.0, Math.Min(actualWidth > 0 ? actualWidth / (double)width : 1.0, actualHeight > 0 ? actualHeight / (double)height : 1.0));
        var w = Math.Max(1, (int)Math.Floor(width * scale));
        var h = Math.Max(1, (int)Math.Floor(height * scale));
        return w < width || h < height ? (w, h) : null;
    }

    /// <summary>N10: a board point (mm) through the affine [a, b, tx, c, d, ty] (px = a*x + b*y + tx, py = c*x + d*y + ty).</summary>
    public static (double X, double Y) Map(double[] affine, double x, double y) => (affine[0] * x + affine[1] * y + affine[2], affine[3] * x + affine[4] * y + affine[5]);

    /// <summary>N10: a board arc (centre, radius in mm, counter-clockwise start/end degrees) as a GDI+ arc in pixel space: centre,
    /// radius, start angle and positive (clockwise on screen) sweep. The start/mid/end points go through the affine, so any
    /// rotation or mirror of the view is honoured; the radius is the mapped start-point distance (a conformal view).</summary>
    public static (double Cx, double Cy, double R, double StartDeg, double SweepDeg) PixelArc(double[] affine, double cx, double cy, double radius, double startDeg, double endDeg)
    {
        var sweep = Sweep(startDeg, endDeg);
        (double X, double Y) At(double deg) => Map(affine, cx + radius * Math.Cos(deg * Math.PI / 180), cy + radius * Math.Sin(deg * Math.PI / 180));
        var c = Map(affine, cx, cy);
        var s = At(startDeg);
        var r = Math.Sqrt((s.X - c.X) * (s.X - c.X) + (s.Y - c.Y) * (s.Y - c.Y));
        double Angle((double X, double Y) p) => Mod360(Math.Atan2(p.Y - c.Y, p.X - c.X) * 180 / Math.PI);
        var a0 = Angle(s);
        if (sweep >= 360)
            return (c.X, c.Y, r, a0, 360);
        var a1 = Angle(At(startDeg + sweep));
        var am = Angle(At(startDeg + sweep / 2));
        var clockwise = Mod360(a1 - a0);
        return Mod360(am - a0) <= clockwise ? (c.X, c.Y, r, a0, clockwise) : (c.X, c.Y, r, a1, Mod360(a0 - a1));
    }
}
