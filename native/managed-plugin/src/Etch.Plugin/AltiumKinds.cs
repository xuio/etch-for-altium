using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>
/// Altium enum values that leave the plugin (files, responses) carry the member name in a <c>*_kind</c> field next to
/// the number: <c>layer_id</c> + <c>layer_kind</c> (<c>PCB.TV6_Layer</c>), <c>object_id</c> + <c>object_kind</c>
/// (<c>PCB.TObjectId</c> or <c>SCH.TObjectId</c>). Readers use <see cref="AltiumEnum.ReadKind{TEnum}"/> rules: the
/// name wins, the number is a fallback for inputs without a name, an unknown name is a 422.
/// </summary>
internal static class AltiumKinds
{
    internal static string? Layer(long id) => AltiumEnum.KindName<PCB.TV6_Layer>(id);
    internal static string? PcbObject(long id) => AltiumEnum.KindName<PCB.TObjectId>(id);
    internal static string? SchObject(long id) => AltiumEnum.KindName<SCH.TObjectId>(id);

    /// <summary>Reads <paramref name="nameField"/> (preferred) or <paramref name="numberField"/> from a JSON row.</summary>
    internal static TEnum Read<TEnum>(JsonElement row, string nameField, string numberField) where TEnum : struct, Enum
    {
        string? name = null;
        long? number = null;
        if (row.ValueKind == JsonValueKind.Object)
        {
            if (row.TryGetProperty(nameField, out var n) && n.ValueKind == JsonValueKind.String)
                name = n.GetString();
            if (row.TryGetProperty(numberField, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var raw))
                number = raw;
        }
        return Wrap(() => AltiumEnum.ReadKind<TEnum>(new AltiumKindInput(name, number, nameField)));
    }

    /// <summary>Reads <paramref name="nameField"/> (preferred) or <paramref name="numberField"/> from a JSON object.</summary>
    internal static TEnum Read<TEnum>(JsonObject row, string nameField, string numberField) where TEnum : struct, Enum
    {
        var name = row[nameField] is JsonValue n && n.TryGetValue<string>(out var s) ? s : null;
        var number = row[numberField] is JsonValue v && v.TryGetValue<long>(out var raw) ? raw : (long?)null;
        return Wrap(() => AltiumEnum.ReadKind<TEnum>(new AltiumKindInput(name, number, nameField)));
    }

    /// <summary>True when the row carries a name or a number for this field.</summary>
    internal static bool Has(JsonElement row, string nameField, string numberField)
        => row.ValueKind == JsonValueKind.Object
           && (row.TryGetProperty(nameField, out var n) && n.ValueKind == JsonValueKind.String
               || row.TryGetProperty(numberField, out var v) && v.ValueKind == JsonValueKind.Number);

    private static TEnum Wrap<TEnum>(Func<TEnum> read)
    {
        try { return read(); }
        catch (AltiumKindException error) { throw new ApiException(AltiumKindException.HttpStatus, error.Code, error.Message, new { field = error.Field }); }
    }
}
