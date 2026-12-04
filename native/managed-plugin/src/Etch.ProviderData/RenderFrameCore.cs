namespace Etch.ProviderData;

/// <summary>F9 (recheck 2026-12-03): the reference zone of a sheet point. Altium numbers zone columns 1..N from the left and
/// letters zone rows A.. from the top; the zone grid spans the sheet inside the margin (border) width.</summary>
public static class SchZoneMath
{
    public static (string? Zone, string? Reason) Zone(double xMils, double yMils, double widthMils, double heightMils, int columns, int rows, double marginMils)
    {
        if (columns <= 0 || rows <= 0 || rows > 26 || widthMils <= 2 * marginMils || heightMils <= 2 * marginMils)
            return (null, $"zone grid unusable ({columns} x {rows}, margin {marginMils} mil, sheet {widthMils} x {heightMils} mil)");
        var innerX = xMils - marginMils;
        var innerTop = heightMils - marginMils - yMils;
        var spanX = widthMils - 2 * marginMils;
        var spanY = heightMils - 2 * marginMils;
        if (innerX < 0 || innerTop < 0 || innerX > spanX || innerTop > spanY)
            return (null, "location lies outside the sheet's zone grid (in the border or off the sheet)");
        var column = Math.Min(columns, (int)Math.Floor(innerX / (spanX / columns)) + 1);
        var row = Math.Min(rows - 1, (int)Math.Floor(innerTop / (spanY / rows)));
        return ($"{(char)('A' + row)}{column}", null);
    }
}

/// <summary>D9 (recheck 2026-12-03): a board-frame region (offset by the board origin) that misses the board while the same
/// numbers read as absolute coordinates hit it is almost certainly an absolute region given without --region-absolute.</summary>
public static class RegionFrameCore
{
    static bool Overlaps(long[] a, long[] b) =>
        Math.Min(a[0], a[2]) <= Math.Max(b[0], b[2]) && Math.Max(a[0], a[2]) >= Math.Min(b[0], b[2])
        && Math.Min(a[1], a[3]) <= Math.Max(b[1], b[3]) && Math.Max(a[1], a[3]) >= Math.Min(b[1], b[3]);

    /// <summary>True when the board-frame reading of <paramref name="regionNm"/> misses <paramref name="boardBoundsNm"/>
    /// (absolute) but the absolute reading overlaps it.</summary>
    public static bool LooksAbsolute(long[] regionNm, long[] originNm, long[] boardBoundsNm)
    {
        long[] relative = [regionNm[0] + originNm[0], regionNm[1] + originNm[1], regionNm[2] + originNm[0], regionNm[3] + originNm[1]];
        return !Overlaps(relative, boardBoundsNm) && Overlaps(regionNm, boardBoundsNm);
    }
}
