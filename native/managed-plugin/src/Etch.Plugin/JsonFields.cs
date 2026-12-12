using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class JsonFields
{
    internal static void Only(JsonElement value, string context, params string[] allowed)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_FIELD_TYPE", $"{context} must be an object.");
        var names = new HashSet<string>(allowed, StringComparer.Ordinal);
        var unknown = value.EnumerateObject().Select(property => property.Name).Where(name => !names.Contains(name)).Distinct(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw UnknownFields(context, unknown, allowed);
    }

    /// <summary>One UNKNOWN_FIELD error naming every unsupported field and listing the valid field names.</summary>
    internal static ApiException UnknownFields(string context, IReadOnlyCollection<string> unknown, IEnumerable<string> allowed)
    {
        var valid = allowed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new ApiException(400, "UNKNOWN_FIELD", $"{context} contains unsupported field {string.Join(", ", unknown)}. Valid fields: {(valid.Length == 0 ? "(none)" : string.Join(", ", valid))}.", new
        {
            unknown_fields = unknown,
            valid_fields = valid
        });
    }

    /// <summary>RULESKIND1: an enum-like string value. An exact match wins; else the one value equal ignoring case is
    /// returned in its canonical spelling; values that differ only by case refuse with <paramref name="ambiguousCode"/>
    /// naming them; no match refuses with <paramref name="unknownCode"/> listing every valid value.</summary>
    internal static string Canonical(string value, IEnumerable<string> valid, string field, string unknownCode, string ambiguousCode)
    {
        var values = valid.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (values.Contains(value, StringComparer.Ordinal))
            return value;
        var matches = values.Where(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 1)
            return matches[0];
        if (matches.Length > 1)
            throw new ApiException(400, ambiguousCode, $"{field} '{value}' matches {string.Join(" and ", matches)} ignoring case; give the exact spelling.", new
            {
                field,
                value,
                matches
            });
        throw new ApiException(400, unknownCode, $"{field} '{value}' is not supported. Valid values: {(values.Length == 0 ? "(none)" : string.Join(", ", values))}.", new
        {
            field,
            value,
            valid_values = values
        });
    }

    /// <summary>One FIELD_REQUIRED error; the message stays the comma-joined field names (a single field keeps the old message).</summary>
    internal static ApiException Missing(params string[] names) => new(400, "FIELD_REQUIRED", string.Join(", ", names), new { missing_fields = names });

    /// <summary>Checks every listed required field (absent, null or blank string) and reports all missing ones in one FIELD_REQUIRED.</summary>
    internal static void Require(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_FIELD_TYPE", "params must be an object.");
        var missing = names.Where(name => !value.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null || (item.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(item.GetString()))).ToArray();
        if (missing.Length > 0)
            throw Missing(missing);
    }

    internal static int Int(JsonElement value, string name, int? fallback = null)
    {
        if (!value.TryGetProperty(name, out var item))
            return fallback ?? throw Missing(name);
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var result))
            throw Type(name, "integer");
        return result;
    }

    internal static long Long(JsonElement value, string name, long? fallback = null)
    {
        if (!value.TryGetProperty(name, out var item))
            return fallback ?? throw Missing(name);
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var result))
            throw Type(name, "64-bit integer");
        return result;
    }

    internal static double Double(JsonElement value, string name, double fallback)
    {
        if (!value.TryGetProperty(name, out var item))
            return fallback;
        if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var result) || !double.IsFinite(result))
            throw Type(name, "finite number");
        return result;
    }

    /// <summary>An array of minCount..maxCount finite numbers, or null when the field is absent; a wrong type, length or entry is a
    /// 400 with <paramref name="code"/> that names the field (and the entry index).</summary>
    internal static double[]? Numbers(JsonElement value, string name, int minCount, int maxCount, string code)
    {
        if (!value.TryGetProperty(name, out var item))
            return null;
        var count = minCount == maxCount ? $"{minCount}" : $"{minCount}..{maxCount}";
        if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() < minCount || item.GetArrayLength() > maxCount)
            throw new ApiException(400, code, $"{name} is an array of {count} finite numbers.");
        var result = new double[item.GetArrayLength()];
        var index = 0;
        foreach (var entry in item.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Number || !entry.TryGetDouble(out var number) || !double.IsFinite(number))
                throw new ApiException(400, code, $"{name}[{index}] must be a finite number.");
            result[index++] = number;
        }
        return result;
    }

    internal static bool Bool(JsonElement value, string name, bool fallback)
    {
        if (!value.TryGetProperty(name, out var item))
            return fallback;
        return item.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw Type(name, "boolean")
        };
    }

    internal static string[] Strings(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item))
            return [];
        if (item.ValueKind != JsonValueKind.Array)
            throw Type(name, "string array");
        var result = new List<string>();
        var index = 0;
        foreach (var entry in item.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
                throw Type($"{name}[{index}]", "string");
            var text = entry.GetString();
            if (string.IsNullOrWhiteSpace(text))
                throw new ApiException(400, "EMPTY_STRING", $"{name}[{index}] must not be blank.");
            result.Add(text);
            index++;
        }
        return [.. result];
    }

    internal static string? String(JsonElement value, string name, string? fallback = null)
    {
        if (!value.TryGetProperty(name, out var item))
            return fallback;
        if (item.ValueKind != JsonValueKind.String)
            throw Type(name, "string");
        return item.GetString();
    }

    /// <summary>A length param with its unit (H170): a string such as "0.25mm" or "100mil", parsed by the shared
    /// <see cref="LengthCore"/> into integer nm; null when absent. A bare number is 400 BARE_LENGTH (no default unit);
    /// other refusals carry the LengthCore codes (LENGTH_SYNTAX, LENGTH_UNIT_UNKNOWN, QUANTITY_PRECISION, ...).</summary>
    internal static LengthValue? LengthString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item))
            return null;
        if (item.ValueKind == JsonValueKind.Number)      // any JSON number has no unit, int or float (U3 ruling a)
            throw new ApiException(400, "BARE_LENGTH", $"{name}: {item.GetRawText()} has no unit; write e.g. '{item.GetRawText()}mm' or '{item.GetRawText()}mil'");
        try
        {
            return new LengthValue(LengthCore.ParseLength(JsonNode.Parse(item.GetRawText()), name));
        }
        catch (LengthException error)
        {
            throw new ApiException(400, error.Code, error.Message);
        }
    }

    private static ApiException Type(string name, string expected) => new(400, "INVALID_FIELD_TYPE", $"{name} must be a {expected}.");
}

/// <summary>A parsed length param in integer nm (see <see cref="JsonFields.LengthString"/>).</summary>
internal readonly record struct LengthValue(long Nm);
