namespace Etch.ProviderData;

/// <summary>
/// Assembly-designator sizing (pcb.assembly_designators.apply), pure part. The designator text sits centred on the
/// component body on the assembly mechanical layer; its height fits the body: at most half the short side, and the
/// string (about 0.8 x height per character) uses at most 90 % of the long side; clamped to 0.2 .. 1.0 mm.
/// All values are nanometres.
/// </summary>
public static class AssemblyDesignatorFit
{
    public const long MinHeightNm = 200_000;
    public const long MaxHeightNm = 1_000_000;
    public const long MinStrokeNm = 50_000;
    public const long CentreToleranceNm = 50_000;
    public const long HeightToleranceNm = 10;

    /// <summary>Text height for a body of <paramref name="longNm"/> x <paramref name="shortNm"/> and a designator of <paramref name="chars"/> characters.</summary>
    public static long Height(long longNm, long shortNm, int chars)
    {
        var count = Math.Max(1, chars);
        var byShort = Math.Max(0, shortNm) / 2.0;
        var byLong = 0.9 * Math.Max(0, longNm) / (0.8 * count);
        var height = (long)Math.Floor(Math.Min(byShort, byLong));
        return Math.Clamp(height, MinHeightNm, MaxHeightNm);
    }

    /// <summary>Stroke width for a text height: a tenth of the height, at least 0.05 mm.</summary>
    public static long Stroke(long heightNm) => Math.Max(heightNm / 10, MinStrokeNm);

    /// <summary>True when an existing text (actual centre, height, rotation) matches the expected fit.</summary>
    public static bool Matches(long expectedX, long expectedY, long expectedHeight, double expectedRotation, long actualX, long actualY, long actualHeight, double actualRotation)
        => Math.Abs(expectedX - actualX) <= CentreToleranceNm
           && Math.Abs(expectedY - actualY) <= CentreToleranceNm
           && Math.Abs(expectedHeight - actualHeight) <= HeightToleranceNm
           && SameRotation(expectedRotation, actualRotation);

    static bool SameRotation(double a, double b)
    {
        var d = Math.Abs(Normalize(a) - Normalize(b));
        return d <= 0.01 || Math.Abs(d - 360) <= 0.01;
    }

    static double Normalize(double degrees) => ((degrees % 360) + 360) % 360;
}
