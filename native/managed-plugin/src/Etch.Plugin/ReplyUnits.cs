using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>H170 point 4 (U7A): replies give the board unit plus integer nm. Every existing field stays byte-identical;
/// added are a top-level <c>board_unit</c> ("mm"/"mil") and a <c>&lt;base&gt;_nm</c> sibling for every <c>&lt;base&gt;_mm</c>
/// number (or array of numbers), and with <c>internal</c> for every <c>&lt;base&gt;_internal</c> Altium coordinate
/// (plus <c>internal_unit = "altium_coord"</c>); keys containing "area" or "_per_" and <c>units</c> subtrees are skipped and an existing <c>*_nm</c> is never
/// overwritten. Twin of <c>etch_lengths.add_nm</c> in Python.</summary>
internal static class ReplyUnits
{
    /// <summary>The board's display unit, "mm" or "mil".</summary>
    internal static string BoardUnit(PCB.IPCB_Board board)
        => board.Internal_GetState_DisplayUnit() == (int)AltiumEnum.Value<PCB.TUnit>("eMetric") ? "mm" : "mil";

    /// <summary>A reply's mm number -> integer nm: the shortest decimal of the value x 10^6, ties away from zero (a
    /// coordinate shown in mm gives the same nm as <see cref="LengthCore.CoordToNm"/>).</summary>
    internal static long MmToNm(double mm)
    {
        var shown = decimal.Parse(mm.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);
        return (long)Math.Round(shown * 1_000_000m, MidpointRounding.AwayFromZero);
    }

    /// <summary>Serialize <paramref name="reply"/> and add the unit fields (see the class summary).</summary>
    internal static JsonNode WithNm(object reply, string? boardUnit, bool internalCoords = false)
    {
        var node = reply as JsonNode ?? JsonSerializer.SerializeToNode(reply, JsonOptions.Default)!;
        Walk(node, internalCoords);
        if (node is JsonObject root)
        {
            if (internalCoords && !root.ContainsKey("internal_unit"))
                root["internal_unit"] = "altium_coord";
            if (!root.ContainsKey("board_unit") && (boardUnit is not null || !internalCoords))
                root["board_unit"] = boardUnit;
        }
        return node;
    }

    private static void Walk(JsonNode? node, bool internalCoords)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array)
                Walk(item, internalCoords);
            return;
        }
        if (node is not JsonObject obj)
            return;
        foreach (var (key, value) in obj.ToList())
        {
            if (key == "units")
                continue;   // unit contracts (NativeUnits.Contract: coordinate_per_mm ...) are ratios, not lengths
            if (!key.Contains("area", StringComparison.Ordinal) && !key.Contains("_per_", StringComparison.Ordinal))
            {
                if (key.EndsWith("_mm", StringComparison.Ordinal))
                    AddSibling(obj, key[..^"_mm".Length] + "_nm", value, static v => MmToNm(double.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)));
                else if (internalCoords && key.EndsWith("_internal", StringComparison.Ordinal))
                    AddSibling(obj, key[..^"_internal".Length] + "_nm", value, static v =>
                        long.TryParse(v.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var coord) ? LengthCore.CoordToNm(coord) : null);
            }
            if (value is JsonObject or JsonArray)
                Walk(value, internalCoords);
        }
    }

    private static void AddSibling(JsonObject obj, string target, JsonNode? value, Func<JsonValue, long?> convert)
    {
        if (obj.ContainsKey(target) || !TryConvert(value, convert, out var nm))
            return;
        obj[target] = nm;
    }

    private static bool TryConvert(JsonNode? value, Func<JsonValue, long?> convert, out JsonNode? result)
    {
        result = null;
        switch (value)
        {
            case null:
                return true;
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.Number:
                var nm = convert(scalar);
                result = nm is { } n ? JsonValue.Create(n) : null;
                return true;
            case JsonArray array:
                var output = new JsonArray();
                foreach (var item in array)
                {
                    if (!TryConvert(item, convert, out var converted))
                        return false;
                    output.Add(converted);
                }
                result = output;
                return true;
            default:
                return false;
        }
    }
}
