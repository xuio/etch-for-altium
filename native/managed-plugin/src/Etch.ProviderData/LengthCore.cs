using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>A refused length; <see cref="Code"/> is the etch error code (etch_errors.CODES).</summary>
public sealed class LengthException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Lengths with units (H170): twin of src/etch_for_altium/etch_lengths.py (the spec is its module docstring);
/// both read tests/data/length_vectors.json and give the same nm or the same code for every case.
/// Internal unit: integer nm. Units nm, um, mm, mil, in (ASCII case-insensitive); refusals BARE_LENGTH,
/// FLOAT_QUANTITY, LENGTH_UNIT_UNKNOWN, LENGTH_SYNTAX, QUANTITY_PRECISION, LENGTH_OUT_OF_RANGE,
/// COORD_UNREPRESENTABLE. Altium coordinates: 1 mil = 10000 coord, 1 coord = 2.54 nm. No Altium types here.
/// </summary>
public static class LengthCore
{
    public const long MaxNm = 1_000_000_000_000L;
    public const int MaxText = 64;
    public const long CoordsPerMil = 10_000;

    public static readonly IReadOnlyDictionary<string, long> UnitNm = new Dictionary<string, long>(StringComparer.Ordinal)
    {
        ["nm"] = 1, ["um"] = 1_000, ["mm"] = 1_000_000, ["mil"] = 25_400, ["in"] = 25_400_000,
    };

    static readonly string[] AltiumUnits = ["mm", "mil"];

    static readonly Regex Text = new(@"^[ \t]*([+-]?[0-9]+(?:\.[0-9]+)?)[ \t]*([A-Za-z]*)[ \t]*\z",
        RegexOptions.CultureInvariant);

    static long CheckRange(BigInteger nm, string what) =>
        BigInteger.Abs(nm) > MaxNm
            ? throw new LengthException("LENGTH_OUT_OF_RANGE", $"{what}: {nm} nm is beyond +-{MaxNm} nm")
            : (long)nm;

    /// <summary>"0.25mm" -> 250000 (integer nm), exact or <see cref="LengthException"/>.</summary>
    public static long ParseLength(string? value, string what = "length")
    {
        if (value is null)
            throw new LengthException("LENGTH_SYNTAX", $"{what}: null is not a length; give a string such as '0.25mm'");
        if (value.Length > MaxText)
            throw new LengthException("LENGTH_SYNTAX", $"{what}: text longer than {MaxText} characters");
        var m = Text.Match(value);
        if (!m.Success)
            throw new LengthException("LENGTH_SYNTAX", $"{what}: '{value}' is not <number><unit> (units nm, um, mm, mil, in)");
        var number = m.Groups[1].Value;
        var unit = m.Groups[2].Value.ToLowerInvariant();
        if (unit.Length == 0)
            throw new LengthException("BARE_LENGTH", $"{what}: '{value}' has no unit; write e.g. '{number}mm' or '{number}mil'");
        if (!UnitNm.TryGetValue(unit, out var factor))
            throw new LengthException("LENGTH_UNIT_UNKNOWN", $"{what}: unit '{m.Groups[2].Value}' is not one of nm, um, mm, mil, in");
        return CheckRange(Scaled(number, factor, value, what), what);
    }

    static BigInteger Scaled(string number, long factor, string text, string what)
    {
        var negative = number.StartsWith('-');
        var digits = number.TrimStart('+', '-');
        var dot = digits.IndexOf('.');
        var whole = dot < 0 ? digits : digits[..dot];
        var frac = dot < 0 ? "" : digits[(dot + 1)..];
        var scale = BigInteger.Pow(10, frac.Length);
        var numerator = BigInteger.Parse(whole + frac, NumberStyles.None, CultureInfo.InvariantCulture) * factor;
        if (!(numerator % scale).IsZero)
            throw new LengthException("QUANTITY_PRECISION", $"{what}: '{text}' is not a whole number of nm");
        var nm = numerator / scale;
        return negative ? -nm : nm;
    }

    /// <summary>A JSON value as a length: strings parse; integers are BARE_LENGTH; numbers with '.' or an exponent
    /// FLOAT_QUANTITY; anything else LENGTH_SYNTAX.</summary>
    public static long ParseLength(JsonNode? value, string what = "length")
    {
        if (value is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return ParseLength(s, what);
            if (IsNumber(v, out var isFloat))
                throw isFloat
                    ? new LengthException("FLOAT_QUANTITY", $"{what}: float {v.ToJsonString()} is not allowed; give a string with a unit such as '0.25mm'")
                    : new LengthException("BARE_LENGTH", $"{what}: {v.ToJsonString()} has no unit; give a string such as '0.25mm' or '10mil'");
        }
        throw new LengthException("LENGTH_SYNTAX", $"{what}: {value?.ToJsonString() ?? "null"} is not a length; give a string such as '0.25mm'");
    }

    /// <summary>A field value in nm: *_nm/*_um/*_mm/*_mil/*_in take a JSON integer in that unit; other names take
    /// a string with a unit.</summary>
    public static long ParseLengthField(string name, JsonNode? value)
    {
        var unit = UnitOfField(name);
        if (unit is null) return ParseLength(value, name);
        return CheckRange(JsonInteger(value, name) * UnitNm[unit], name);
    }

    /// <summary>The unit a field name states (width_mm -> mm), else null.</summary>
    public static string? UnitOfField(string name)
    {
        var i = name.LastIndexOf('_');
        if (i < 0) return null;
        var suffix = name[(i + 1)..];
        return UnitNm.ContainsKey(suffix) ? suffix : null;
    }

    static bool IsNumber(JsonValue v, out bool isFloat)
    {
        isFloat = false;
        if (v.GetValueKind() != System.Text.Json.JsonValueKind.Number) return false;
        var raw = v.ToJsonString();
        isFloat = raw.IndexOfAny(['.', 'e', 'E']) >= 0;
        return true;
    }

    static BigInteger JsonInteger(JsonNode? value, string what)
    {
        if (value is JsonValue v && IsNumber(v, out var isFloat))
        {
            if (isFloat) throw new LengthException("FLOAT_QUANTITY", $"{what}: float {v.ToJsonString()} is not allowed; give a string with a unit");
            return BigInteger.Parse(v.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        }
        throw new LengthException("LENGTH_SYNTAX", $"{what}: {value?.ToJsonString() ?? "null"} is not an integer");
    }

    /// <summary>Integer nm -> the shortest exact decimal in <paramref name="unit"/> with its suffix (250000, "mm" -> "0.25mm").</summary>
    public static string FormatLength(long nm, string unit)
    {
        CheckRange(nm, "nm");
        if (!UnitNm.TryGetValue(unit, out var factor))
            throw new LengthException("LENGTH_UNIT_UNKNOWN", $"unit '{unit}' is not one of nm, um, mm, mil, in");
        var magnitude = Math.Abs(nm);
        var whole = magnitude / factor;
        var rest = magnitude % factor;
        var frac = new StringBuilder();
        var seen = 0;
        while (rest != 0)
        {
            if (seen > 12) throw new LengthException("QUANTITY_PRECISION", $"{nm} nm is not an exact decimal in {unit}");
            rest *= 10;
            frac.Append((char)('0' + rest / factor));
            rest %= factor;
            seen++;
        }
        var text = whole.ToString(CultureInfo.InvariantCulture) + (frac.Length > 0 ? "." + frac : "");
        return (nm < 0 ? "-" : "") + text + unit;
    }

    /// <summary>Integer nm -> Altium internal coordinate (1 mil = 10000), exact or COORD_UNREPRESENTABLE.</summary>
    public static int NmToCoord(long nm)
    {
        CheckRange(nm, "nm");
        if (nm % 127 != 0)
            throw new LengthException("COORD_UNREPRESENTABLE", $"{nm} nm is not a whole Altium coordinate (2.54 nm); use a multiple of 127 nm");
        var coord = nm * 50 / 127;
        if (Math.Abs(coord) > int.MaxValue)
            throw new LengthException("LENGTH_OUT_OF_RANGE", $"{nm} nm is beyond Altium's coordinate range");
        return (int)coord;
    }

    /// <summary>Altium internal coordinate -> integer nm, exact or QUANTITY_PRECISION (coord not divisible by 50).</summary>
    public static long CoordToNm(long coord)
    {
        if (coord > int.MaxValue || coord < -int.MaxValue)
            throw new LengthException("LENGTH_OUT_OF_RANGE", $"coordinate {coord} is beyond Altium's int32 range");
        if (coord % 50 != 0)
            throw new LengthException("QUANTITY_PRECISION", $"coordinate {coord} is not a whole number of nm");
        return coord * 127 / 50;
    }

    /// <summary>The text for an Altium rule or query: coord-exact nm in the board unit (mm or mil).</summary>
    public static string FormatForAltium(long nm, string boardUnit)
    {
        if (Array.IndexOf(AltiumUnits, boardUnit) < 0)
            throw new LengthException("LENGTH_UNIT_UNKNOWN", $"board unit '{boardUnit}' is not mm or mil");
        NmToCoord(nm);
        return FormatLength(nm, boardUnit);
    }
}
