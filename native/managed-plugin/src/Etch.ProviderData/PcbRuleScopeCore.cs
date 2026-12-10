using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace Etch.ProviderData;

/// <summary>A rule scope refused before any Altium call: <paramref name="Code"/> is the ApiException code,
/// <paramref name="Position"/> the zero-based index of <paramref name="Token"/> in the input text.</summary>
public sealed record PcbRuleScopeFailure(string Code, int Position, string Token, string Message);

/// <summary>Stored text (null on failure: bare mil, Altium's query unit), the refusal, if any,
/// <paramref name="RoundingNm"/>: the largest |stored - input| in whole nanometres over all length literals
/// (LengthCore rounding rule), and <paramref name="Display"/>: the stored text with every converted length written
/// back in the board unit with its suffix (B17FIX3).</summary>
/// <paramref name="Warning"/> (B22-GUARD): set when the scope has more than one term or an InRegion* term; such scopes
/// matched in pcb.query yet DRC ignored them (B22-DIAG), so they are applied but flagged until a DRC count proves them.
public sealed record PcbRuleScopeResult(string? Stored, PcbRuleScopeFailure? Failure, decimal RoundingNm = 0m, string? Display = null,
    PcbRuleScopeWarning? Warning = null);

/// <summary>A non-refusing note on a rule scope (B22-GUARD): <paramref name="Code"/> is registered in etch_errors.</summary>
public sealed record PcbRuleScopeWarning(string Code, string Message);

/// <summary>Scope-literal normalizer for design-rule scopes (B17FIX, H169/H170). etch's input carries a unit on every
/// length (mm, mil, um, in); AD26 refuses a unit suffix inside InRegion ("Comma expected", B17) and its query language
/// reads bare numbers as MIL whatever the board unit (B21, BUILD5C1I). Every suffixed numeric literal is parsed to whole
/// nanometres (exact or refused: RULE_SCOPE_LENGTH_SYNTAX) and written as bare mil at Altium's resolution
/// (LengthCore.FormatForAltium: 1 coord = 0.0001 mil = 2.54 nm, nearest, ties away from zero; rounding rule), the error
/// is reported as RoundingNm and never refused; quoted strings and identifiers are untouched; a bare number
/// in a length position of a region function is refused (RULE_SCOPE_UNIT_REQUIRED). The units core (U2) replaces
/// the private unit table here.</summary>
public static class PcbRuleScopeCore
{
    /// <summary>Length in nanometres per unit (exact integers).</summary>
    private static readonly IReadOnlyDictionary<string, BigInteger> Nanometres = new Dictionary<string, BigInteger>(StringComparer.OrdinalIgnoreCase)
    {
        ["mm"] = 1_000_000,
        ["mil"] = 25_400,
        ["um"] = 1_000,
        ["in"] = 25_400_000,
    };

    /// <summary>Query functions whose top-level numeric arguments are all board coordinates.</summary>
    public static readonly IReadOnlySet<string> RegionFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "InRegion",
        "InRegionAbsolute",
    };

    /// <param name="boardUnit">mm or mil: drives only <see cref="PcbRuleScopeResult.Display"/>; the stored text is mil.</param>
    /// <param name="bareIsMil">Compare mode (plan drift, B17FIX2/B17FIX3): a bare number is read as already stored
    /// (mil, Altium's query unit) and written in canonical form (nearest 0.0001 mil) instead of being refused.</param>
    public const string NotDrcProven = "RULE_SCOPE_NOT_DRC_PROVEN";

    /// <summary>Words that join scope terms in Altium's query language (outside quotes).</summary>
    private static readonly IReadOnlySet<string> Joiners = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "And", "Or", "Xor", "Not" };

    /// <summary>The pull form of a stored scope (B24): region coordinates (bare mil in Altium) carry an explicit
    /// <c>mil</c> suffix at Altium's resolution (at most 4 decimals), so pcb.rules.apply accepts the text as it is and
    /// stores the same text again. Anything that does not parse is returned unchanged.</summary>
    public static string? PullText(string? stored) =>
        stored is null ? null : Normalize(stored, "mil", bareIsMil: true, pull: true) is { Failure: null, Display: { } text } ? text : stored;

    /// <param name="pull">With <paramref name="bareIsMil"/>: <see cref="PcbRuleScopeResult.Display"/> is the pull form
    /// (<see cref="PullText"/>).</param>
    public static PcbRuleScopeResult Normalize(string? scope, string? boardUnit, bool bareIsMil = false, bool pull = false)
    {
        var joined = false;
        var inRegionTerm = false;
        var text = scope ?? "";
        if (boardUnit is not ("mm" or "mil"))
            return Fail("RULE_SCOPE_BOARD_UNIT_UNKNOWN", 0, boardUnit ?? "", "The board unit must be mm or mil.");
        var output = new StringBuilder(text.Length);
        var display = new StringBuilder(text.Length);
        // Paren depth of each open region-function argument list (its top-level numbers are lengths).
        var regions = new Stack<int>();
        var rounding = 0m;
        var depth = 0;
        var pendingRegion = false;
        var index = 0;
        while (index < text.Length)
        {
            var c = text[index];
            if (c is '\'' or '"')
            {
                var end = index + 1;
                while (end < text.Length)
                {
                    if (text[end] == c)
                    {
                        if (end + 1 < text.Length && text[end + 1] == c) { end += 2; continue; }
                        break;
                    }
                    end++;
                }
                end = Math.Min(end + 1, text.Length);   // an unterminated quote is left to the lexical precheck
                output.Append(text, index, end - index);
                display.Append(text, index, end - index);
                index = end;
                pendingRegion = false;
                continue;
            }
            if (char.IsLetter(c) || c == '_')
            {
                var end = index + 1;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
                    end++;
                var word = text[index..end];
                joined |= Joiners.Contains(word);
                inRegionTerm |= word.StartsWith("InRegion", StringComparison.OrdinalIgnoreCase);
                output.Append(word);
                display.Append(word);
                pendingRegion = RegionFunctions.Contains(word);
                index = end;
                continue;
            }
            if (char.IsDigit(c) || (c == '.' && index + 1 < text.Length && char.IsDigit(text[index + 1])))
            {
                var end = index;
                while (end < text.Length && char.IsDigit(text[end]))
                    end++;
                if (end < text.Length && text[end] == '.')
                {
                    end++;
                    while (end < text.Length && char.IsDigit(text[end]))
                        end++;
                }
                var number = text[index..end];
                var suffixEnd = end;
                while (suffixEnd < text.Length && (char.IsLetterOrDigit(text[suffixEnd]) || text[suffixEnd] == '_'))
                    suffixEnd++;
                var suffix = text[end..suffixEnd];
                var token = text[index..suffixEnd];
                var inRegion = regions.Count > 0 && regions.Peek() == depth;
                if (suffix.Length == 0)
                {
                    if (inRegion && !bareIsMil)
                        return Fail("RULE_SCOPE_UNIT_REQUIRED", index, token,
                            $"'{token}' is a region coordinate without a unit; give it as e.g. {token}mm or {token}mil (H170).");
                    var bare = bareIsMil ? MilText(RoundDiv(Scaled(number, 4))) : number;
                    output.Append(bare);
                    display.Append(pull && inRegion ? bare + "mil" : bare);
                }
                else if (!Nanometres.TryGetValue(suffix, out var from))
                    return Fail("RULE_SCOPE_UNIT_UNKNOWN", index, token, $"'{token}': unit '{suffix}' is not one of mm, mil, um, in.");
                else if (string.Equals(suffix, "mil", StringComparison.OrdinalIgnoreCase) && ExactCoord(number) is { } coord)
                {
                    // B24: a mil literal with at most 4 decimals is an exact Altium coordinate (1/10000 mil): stored as it
                    // is (rounding 0), never refused for not being a whole nanometre.
                    if (BigInteger.Abs(coord) * 254 > LengthCore.MaxNm * 100)
                        return Fail("RULE_SCOPE_LENGTH_SYNTAX", index, token, $"'{token}' is beyond Altium's coordinate range.");
                    output.Append(MilText(coord));
                    display.Append(boardUnit == "mm"
                        ? LengthCore.FormatForAltium(LengthCore.CoordToNm((long)coord), "mm").Text
                        : MilText(coord) + "mil");
                }
                else
                {
                    var nm = ToNanometres(number, from);
                    if (nm is not { } whole)
                        return Fail("RULE_SCOPE_LENGTH_SYNTAX", index, token,
                            $"'{token}' is finer than 1 nm; give at most nanometre precision.");
                    if (BigInteger.Abs(whole) > LengthCore.MaxNm)
                        return Fail("RULE_SCOPE_LENGTH_SYNTAX", index, token, $"'{token}' is beyond Altium's coordinate range.");
                    AltiumText stored;
                    try
                    {
                        stored = LengthCore.FormatForAltium((long)whole, "mil");
                    }
                    catch (LengthException)
                    {
                        return Fail("RULE_SCOPE_LENGTH_SYNTAX", index, token, $"'{token}' is beyond Altium's coordinate range.");
                    }
                    rounding = Math.Max(rounding, Math.Abs(stored.RoundingNm));
                    output.Append(MilText(stored.Coord));
                    display.Append(boardUnit == "mm"
                        ? LengthCore.FormatForAltium(LengthCore.CoordToNm(stored.Coord), "mm").Text
                        : MilText(stored.Coord) + "mil");
                }
                index = suffixEnd;
                pendingRegion = false;
                continue;
            }
            if (c == '(')
            {
                depth++;
                if (pendingRegion)
                    regions.Push(depth);
            }
            else if (c == ')')
            {
                if (regions.Count > 0 && regions.Peek() == depth)
                    regions.Pop();
                depth--;
            }
            if (!char.IsWhiteSpace(c))
                pendingRegion = false;
            output.Append(c);
            display.Append(c);
            index++;
        }
        var warning = joined || inRegionTerm
            ? new PcbRuleScopeWarning(NotDrcProven, (joined ? "multi-term scope" : "InRegion scope")
                + " not DRC-proven; prove with a DRC count on a copy (SCOPE-DRC)")
            : null;
        return new PcbRuleScopeResult(output.ToString(), null, rounding, display.ToString(), warning);
    }

    /// <summary>Altium coordinates (1/10000 mil) of a mil literal with at most 4 decimals; null when finer.</summary>
    private static BigInteger? ExactCoord(string number)
    {
        var point = number.IndexOf('.');
        var places = point < 0 ? 0 : number.Length - point - 1;
        if (places > 4)
            return null;
        var digits = point < 0 ? number : number.Remove(point, 1);
        return BigInteger.Parse(digits.Length == 0 ? "0" : digits, CultureInfo.InvariantCulture) * BigInteger.Pow(10, 4 - places);
    }

    /// <summary>Whole nanometres of <paramref name="number"/> (digits with an optional point) times nmPerUnit, or null
    /// when the value is not a whole number of nanometres (user text -> nm is exact or refused).</summary>
    private static BigInteger? ToNanometres(string number, BigInteger nmPerUnit)
    {
        var point = number.IndexOf('.');
        var digits = point < 0 ? number : number.Remove(point, 1);
        var scale = point < 0 ? 0 : number.Length - point - 1;
        var numerator = BigInteger.Parse(digits.Length == 0 ? "0" : digits, CultureInfo.InvariantCulture) * nmPerUnit;
        var denominator = BigInteger.Pow(10, scale);
        return numerator % denominator == 0 ? numerator / denominator : null;
    }

    /// <summary><paramref name="number"/> (digits with an optional point) times 10^places as numerator / denominator.</summary>
    private static (BigInteger Numerator, BigInteger Denominator) Scaled(string number, int places)
    {
        var point = number.IndexOf('.');
        var digits = point < 0 ? number : number.Remove(point, 1);
        var scale = point < 0 ? 0 : number.Length - point - 1;
        return (BigInteger.Parse(digits.Length == 0 ? "0" : digits, CultureInfo.InvariantCulture) * BigInteger.Pow(10, places),
            BigInteger.Pow(10, scale));
    }

    /// <summary>Non-negative numerator / denominator rounded to nearest, ties away from zero.</summary>
    private static BigInteger RoundDiv((BigInteger Numerator, BigInteger Denominator) value)
    {
        var quotient = BigInteger.DivRem(value.Numerator, value.Denominator, out var rest);
        return rest * 2 >= value.Denominator ? quotient + 1 : quotient;
    }

    /// <summary>Bare mil text of an Altium coordinate (1 mil = 10000): at most 4 decimals, trailing zeros stripped.</summary>
    public static string MilText(BigInteger coord) => DecimalText(coord, 4);

    /// <summary><paramref name="value"/> / 10^places as invariant decimal text, trailing zeros stripped.</summary>
    private static string DecimalText(BigInteger value, int places)
    {
        var sign = value.Sign < 0 ? "-" : "";
        var text = BigInteger.Abs(value).ToString(CultureInfo.InvariantCulture).PadLeft(places + 1, '0');
        var result = (text[..^places] + "." + text[^places..]).TrimEnd('0').TrimEnd('.');
        return sign + result;
    }

    private static PcbRuleScopeResult Fail(string code, int position, string token, string message) =>
        new(null, new PcbRuleScopeFailure(code, position, token, message));
}
