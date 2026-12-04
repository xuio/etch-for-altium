using System.Text.Json;

namespace Etch.Plugin;

// AD26 remains the authority for PCB/schematic coordinate scaling.  Do not
// duplicate the historical 1/10000-mil constant in action implementations.
internal static class NativeUnits
{
    // Use a large safe span because AD26's return precision is effectively
    // fixed-decimal; relative scale error falls as the sampled span grows.
    private const int ScaleSampleCoordinates = 1_000_000_000;
    private static readonly double MillimetersPerCoordinate = EDP.Utils.CoordToMMs(ScaleSampleCoordinates) / ScaleSampleCoordinates;
    internal const long WireGridNanometers = 2_540_000;

    internal static long SnapToWireGrid(long nanometers)
    {
        var grid = WireGridNanometers;
        return (long)Math.Round(nanometers / (double)grid, MidpointRounding.AwayFromZero) * grid;
    }

    internal static int SnapNanometersToCoord(long nanometers) => NanometersToCoord(SnapToWireGrid(nanometers));

    internal static int NanometersToCoord(long nanometers)
    {
        var minimum = CoordToNanometers(int.MinValue);
        var maximum = CoordToNanometers(int.MaxValue);
        if (nanometers < minimum || nanometers > maximum)
            throw new ApiException(400, "COORDINATE_OUT_OF_RANGE", "Nanometre value exceeds AD26's signed 32-bit coordinate range.", new
            {
                nanometers,
                minimum_nm = minimum,
                maximum_nm = maximum
            });
        var coordinate = EDP.Utils.MMsToCoord(nanometers / 1_000_000.0);
        var roundTrip = CoordToNanometers(coordinate);
        if (Math.Abs(roundTrip - nanometers) > 2)
            throw new ApiException(400, "COORDINATE_NOT_REPRESENTABLE", "Nanometre value cannot be represented by the AD26 coordinate grid.", new
            {
                nanometers,
                coordinate,
                round_trip_nm = roundTrip
            });
        return coordinate;
    }

    internal static int NanometersToCoord(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var nanometers))
            throw new ApiException(400, "INTEGER_NANOMETERS_REQUIRED", $"{field} must be an integer nanometre value.");
        return NanometersToCoord(nanometers);
    }

    internal static long CoordToNanometers(int coordinate) => checked((long)Math.Round(CoordToMillimeters((long)coordinate) * 1_000_000.0, MidpointRounding.AwayFromZero));
    internal static double CoordToMillimeters(int coordinate) => CoordToMillimeters((long)coordinate);
    internal static double CoordToMillimeters(long coordinate)
    {
        // AD26 rounds small CoordToMMs results. Derive the scale from a large
        // exact native span once, then apply it to the full signed coordinate;
        // converting a small remainder through the API would lose nanometres.
        return coordinate * MillimetersPerCoordinate;
    }
    internal static double CoordToMils(int coordinate) => CoordToMillimeters((long)coordinate) / 0.0254;
    internal static double CoordAreaToSquareMillimeters(long coordinateArea)
    {
        return coordinateArea * MillimetersPerCoordinate * MillimetersPerCoordinate;
    }

    internal static object Contract() => new
    {
        authority = "AD26 EDP.Utils",
        coordinate_per_mm = EDP.Utils.MMsToCoord(1.0),
        coordinate_per_100_mil = EDP.Utils.MMsToCoord(2.54),
        scale_sample_coordinates = ScaleSampleCoordinates,
        scale_sample_mm = EDP.Utils.CoordToMMs(ScaleSampleCoordinates),
        millimeters_per_coordinate = MillimetersPerCoordinate,
        one_mm_roundtrip_mm = EDP.Utils.CoordToMMs(EDP.Utils.MMsToCoord(1.0)),
        hundred_mil_roundtrip_mil = EDP.Utils.CoordToMMs(EDP.Utils.MMsToCoord(2.54)) / 0.0254
    };
}
