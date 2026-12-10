using System.Text.Json;

namespace Etch.Plugin;

/// <summary>Altium-free core of the per-layer Width values of pcb.rules.apply (RULES-LAYERWIDTH): a width rule's
/// <c>properties.layers</c> is a non-empty array of <c>{layer, min, preferred, max}</c>; <c>layer</c> is a board layer
/// name or TOPLAYER/BOTTOMLAYER/MIDLAYERn (resolved by the caller's stack lookup), the lengths are unit strings (H170,
/// a bare number is BARE_LENGTH), each optional (an absent one keeps the layer's value). Layers not named keep their
/// values. Resolution and the order check run before the backup, so a refusal changes nothing.</summary>
internal static class RuleLayerWidthPlan
{
    internal sealed record Entry(string Layer, long? MinNm, long? PreferredNm, long? MaxNm);
    /// <summary>A stack layer the lookup found: native layer id, board name, stack kind ("signal", "plane", "other").</summary>
    internal sealed record Target(int LayerId, string Name, string Kind);
    internal sealed record Resolved(Entry Entry, Target Target);

    internal static readonly string[] EntryFields = ["layer", "min", "preferred", "max"];

    /// <summary>The entries of properties.layers; empty when absent (the rule keeps the all-layer behavior).</summary>
    internal static Entry[] Parse(JsonElement properties)
    {
        if (properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty("layers", out var value))
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            throw new ApiException(400, "WIDTH_LAYERS_INVALID", "width properties.layers must be a non-empty array of {layer, min, preferred, max}.");
        var result = new List<Entry>();
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            var at = $"layers[{index++}]";
            if (item.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "WIDTH_LAYERS_INVALID", $"{at} must be an object {{layer, min, preferred, max}}.");
            JsonFields.Only(item, $"width rule {at}", EntryFields);
            var layer = item.TryGetProperty("layer", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString())
                ? name.GetString()!.Trim()
                : throw new ApiException(400, "WIDTH_LAYERS_INVALID", $"{at}.layer must be a board layer name or MIDLAYERn.");
            var min = Length(item, "min", at);
            var preferred = Length(item, "preferred", at);
            var max = Length(item, "max", at);
            if (min is null && preferred is null && max is null)
                throw new ApiException(400, "WIDTH_LAYERS_INVALID", $"{at} ({layer}) names no value: give min, preferred and/or max.");
            result.Add(new(layer, min, preferred, max));
        }
        return [.. result];
    }

    static long? Length(JsonElement item, string field, string at)
    {
        var value = JsonFields.LengthString(item, field)?.Nm;
        return value is < 0 ? throw new ApiException(400, "RULE_VALUE_OUT_OF_RANGE", $"{at}.{field} must not be negative.", new { field, nm = value }) : value;
    }

    /// <summary>Each entry's stack layer: unknown = PCB_LAYER_NOT_FOUND (message lists the board copper layers),
    /// a plane or non-copper layer = WIDTH_LAYER_NOT_SIGNAL, two entries for one layer = DUPLICATE_LAYER.</summary>
    internal static Resolved[] Resolve(IReadOnlyList<Entry> entries, Func<string, Target?> lookup, Func<string, string> notFound, IReadOnlyList<string> signalLayers)
    {
        var result = new List<Resolved>();
        var seen = new Dictionary<int, string>();
        foreach (var entry in entries)
        {
            var target = lookup(entry.Layer) ?? throw new ApiException(400, "PCB_LAYER_NOT_FOUND", notFound(entry.Layer));
            if (target.Kind != "signal")
                throw new ApiException(400, "WIDTH_LAYER_NOT_SIGNAL", $"{entry.Layer} ({target.Name}) is not a signal layer; a Width rule has values only for signal layers.", new { layer = entry.Layer, signal_layers = signalLayers });
            if (seen.TryGetValue(target.LayerId, out var first))
                throw new ApiException(400, "DUPLICATE_LAYER", $"{first} and {entry.Layer} both name {target.Name}.", new { layer = target.Name, requested = new[] { first, entry.Layer } });
            seen[target.LayerId] = entry.Layer;
            result.Add(new(entry, target));
        }
        return [.. result];
    }

    /// <summary>A layer's final values: the entry's values over the layer's current ones.</summary>
    internal static (long Min, long Preferred, long Max) Merge(Entry entry, long currentMin, long currentPreferred, long currentMax) =>
        (entry.MinNm ?? currentMin, entry.PreferredNm ?? currentPreferred, entry.MaxNm ?? currentMax);

    /// <summary>min &lt;= preferred &lt;= max on one layer, else RULE_VALUE_OUT_OF_RANGE.</summary>
    internal static void CheckOrder(string layer, long min, long preferred, long max)
    {
        if (min > preferred || preferred > max)
            throw new ApiException(400, "RULE_VALUE_OUT_OF_RANGE", $"width on {layer}: need min <= preferred <= max.", new { layer, min_nm = min, preferred_nm = preferred, max_nm = max });
    }

    /// <summary>Readback equality per layer within the rule readback tolerance (10 nm, as the scalar fields).</summary>
    internal static bool Same((long Min, long Preferred, long Max) expected, (long Min, long Preferred, long Max) actual) =>
        Math.Abs(expected.Min - actual.Min) <= 10 && Math.Abs(expected.Preferred - actual.Preferred) <= 10 && Math.Abs(expected.Max - actual.Max) <= 10;
}
