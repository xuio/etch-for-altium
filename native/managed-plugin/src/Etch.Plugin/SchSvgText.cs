using System.Globalization;
using System.Text.RegularExpressions;

namespace Etch.Plugin;

// Altium-free fix-up of the native schematic SVG export. Altium draws schematic text that is
// rotated by a half turn (180 degrees) right-reading: same box, flipped justification (screen,
// print and PDF all show it upright). The native vector export instead writes it literally as
// rotate(-180 x y), which every SVG renderer draws upside down and back to front. Rewrite exactly
// those text elements to the upright form Altium shows: same anchor point, opposite horizontal
// anchor, baseline moved so the glyph box stays where the rotated box was. Nothing else changes.
internal static class SchSvgText
{
    // Baseline shift in em: the rotated box spans [y - descent, y + ascent]; upright text with its
    // baseline at y + (ascent - descent) occupies the same span. 0.68 em is the ascent-minus-descent of
    // the usual schematic fonts (Times New Roman 0.675, Arial 0.693) to well under a pixel at sheet scale.
    internal const double HalfTurnBaselineEm = 0.68;

    private static readonly Regex TextOpen = new(@"<text\b[^>]*>", RegexOptions.CultureInvariant);
    private static readonly Regex HalfTurn = new(
        @"\s*transform\s*=\s*""\s*rotate\(\s*(?<a>[-+]?180(?:\.0+)?)[\s,]+(?<cx>[-+]?[\d.]+(?:[eE][-+]?\d+)?)[\s,]+(?<cy>[-+]?[\d.]+(?:[eE][-+]?\d+)?)\s*\)\s*""",
        RegexOptions.CultureInvariant);

    internal static string UprightHalfTurnText(string svg, out int rewritten)
    {
        var count = 0;
        var result = TextOpen.Replace(svg, match =>
        {
            var tag = match.Value;
            var turn = HalfTurn.Match(tag);
            if (!turn.Success)
                return tag;
            if (Number(Attribute(tag, "x")) is not { } x || Number(Attribute(tag, "y")) is not { } y
                || Number(turn.Groups["cx"].Value) is not { } cx || Number(turn.Groups["cy"].Value) is not { } cy
                || Math.Abs(cx - x) > 1e-6 || Math.Abs(cy - y) > 1e-6
                || FontSize(Attribute(tag, "font-size")) is not { } size)
                return tag;   // only the native form: rotation about the text's own anchor
            var anchor = Attribute(tag, "text-anchor") switch
            {
                "middle" => "middle",
                "end" => "start",
                _ => "end"
            };
            var upright = tag.Remove(turn.Index, turn.Length);
            upright = SetAttribute(upright, "y", Format(y + HalfTurnBaselineEm * size));
            upright = SetAttribute(upright, "text-anchor", anchor);
            count++;
            return upright;
        });
        rewritten = count;
        return result;
    }

    private static Regex AttributePattern(string name) =>
        new(@"(?<=\s)" + Regex.Escape(name) + @"\s*=\s*""(?<v>[^""]*)""", RegexOptions.CultureInvariant);

    private static string? Attribute(string tag, string name)
    {
        var match = AttributePattern(name).Match(tag);
        return match.Success ? match.Groups["v"].Value : null;
    }

    private static string SetAttribute(string tag, string name, string value)
    {
        var pattern = AttributePattern(name);
        if (pattern.IsMatch(tag))
            return pattern.Replace(tag, name + "=\"" + value + "\"", 1);
        var close = tag.EndsWith("/>", StringComparison.Ordinal) ? tag.Length - 2 : tag.Length - 1;
        return tag.Substring(0, close) + " " + name + "=\"" + value + "\"" + tag.Substring(close);
    }

    private static double? Number(string? text) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

    private static double? FontSize(string? text) =>
        text is null ? null : Number(text.Trim().EndsWith("px", StringComparison.Ordinal) ? text.Trim()[..^2] : text) is { } size && size > 0 ? size : null;

    private static string Format(double value) => Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);
}
