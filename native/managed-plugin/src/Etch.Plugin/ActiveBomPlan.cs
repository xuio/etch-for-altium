using System.Text.Json;

namespace Etch.Plugin;

/// <summary>Altium-free core of the ActiveBOM plan (bom.activebom.plan/apply): desired-state parsing, the diff against a
/// native readback, the hash-bound plan document, readback comparison and the option-string formats. Kept free of
/// Altium types so tools/ActiveBomPlanTests runs it without a host.</summary>
internal static class ActiveBomPlan
{
    /// <summary>The typed option strings (custom columns, visible order, name/value pairs) use "|" (live 26.12; the BomDoc
    /// file record itself uses "!").</summary>
    internal const string Separator = "|";

    internal sealed record DesiredLine(string[] Designators, string? LineNumber, SortedDictionary<string, string?> Values);
    internal sealed record Desired(string[]? CustomColumns, List<DesiredLine> Lines, object Canonical);
    internal sealed record NativeLine(string[] Designators, string? LineNumber, IReadOnlyDictionary<string, string?> Values, bool HasCatalogItem);
    internal sealed record Change(string Kind, string Line, string? Column, string? Before, string? After);

    internal static Desired ParseDesired(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("desired", out var desired) || desired.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "ACTIVEBOM_DESIRED_REQUIRED", "desired");
        JsonFields.Only(desired, "activebom desired", "custom_columns", "lines");
        string[]? columns = null;
        if (desired.TryGetProperty("custom_columns", out _))
        {
            columns = JsonFields.Strings(desired, "custom_columns").Select(c => c.Trim()).ToArray();
            if (columns.Any(c => c.Length == 0 || c.Contains(Separator) || c.Contains('=') || c.Contains('!') || c.StartsWith('%')) || columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
                throw new ApiException(400, "ACTIVEBOM_CUSTOM_COLUMN_INVALID", "custom_columns", new { columns });
        }
        var lines = new List<DesiredLine>();
        if (desired.TryGetProperty("lines", out var values))
        {
            if (values.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "lines");
            foreach (var value in values.EnumerateArray())
            {
                JsonFields.Only(value, "activebom line", "designators", "line_number", "values");
                var designators = JsonFields.Strings(value, "designators");
                if (designators.Length == 0)
                    throw new ApiException(400, "FIELD_REQUIRED", "designators");
                var map = new SortedDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                if (value.TryGetProperty("values", out var v))
                {
                    if (v.ValueKind != JsonValueKind.Object)
                        throw new ApiException(400, "INVALID_FIELD_TYPE", "values");
                    foreach (var pair in v.EnumerateObject())
                        map[pair.Name] = pair.Value.ValueKind switch
                        {
                            JsonValueKind.String => pair.Value.GetString(),
                            JsonValueKind.Null => null,
                            _ => throw new ApiException(400, "INVALID_PARAMETER_VALUE", pair.Name)
                        };
                }
                lines.Add(new(designators, JsonFields.String(value, "line_number"), map));
            }
        }
        if (lines.Select(l => LineKey(l.Designators)).Distinct().Count() != lines.Count)
            throw new ApiException(400, "ACTIVEBOM_LINE_DUPLICATE", "lines");
        var ordered = lines.OrderBy(l => LineKey(l.Designators), StringComparer.Ordinal).ToList();
        return new(columns, ordered, new
        {
            custom_columns = columns,
            lines = ordered.Select(l => new { designators = l.Designators.Select(d => d.Trim().ToUpperInvariant()).OrderBy(d => d, StringComparer.Ordinal).ToArray(), line_number = l.LineNumber, values = l.Values }).ToArray()
        });
    }

    /// <summary>Changes that make the native readback match the desired state; empty when it already does. A value of
    /// null clears the cell; null and "" are the same cell content.</summary>
    internal static List<Change> Diff(Desired desired, string[] customColumns, IReadOnlyList<NativeLine> native)
    {
        var changes = new List<Change>();
        if (desired.CustomColumns is { } columns && !columns.SequenceEqual(customColumns, StringComparer.Ordinal))
            changes.Add(new("custom_columns", "", null, string.Join(Separator, customColumns), string.Join(Separator, columns)));
        var allowed = new HashSet<string>(desired.CustomColumns ?? customColumns, StringComparer.OrdinalIgnoreCase);
        foreach (var line in desired.Lines)
        {
            var key = LineKey(line.Designators);
            var match = native.Where(l => LineKey(l.Designators) == key).ToArray();
            if (match.Length != 1)
                throw new ApiException(404, "ACTIVEBOM_LINE_NOT_FOUND", key, new { available = native.Select(l => LineKey(l.Designators)).ToArray() });
            var current = match[0];
            if (!current.HasCatalogItem)
                throw new ApiException(422, "ACTIVEBOM_CATALOG_ITEM_UNRESOLVED", key);
            if (line.LineNumber is { } number && number != (current.LineNumber ?? ""))
                changes.Add(new("line_number", key, null, current.LineNumber, number));
            foreach (var pair in line.Values)
            {
                if (!allowed.Contains(pair.Key))
                    throw new ApiException(400, "ACTIVEBOM_COLUMN_NOT_CUSTOM", pair.Key, new { custom_columns = allowed.Order(StringComparer.OrdinalIgnoreCase).ToArray() });
                var before = current.Values.TryGetValue(pair.Key, out var value) ? value : null;
                if ((before ?? "") != (pair.Value ?? ""))
                    changes.Add(new("value", key, pair.Key, before, pair.Value));
            }
        }
        return changes;
    }

    /// <summary>The hash-bound plan document: bound to the BomDoc bytes, the canonical desired state and the changes.</summary>
    internal static (object Plan, string Hash) Document(string projectPath, string bomPath, string bomSha256, Desired desired, IEnumerable<Change> changes)
    {
        var plan = new
        {
            schema = "org.etch.activebom-plan",
            version = "1.0.0",
            project_path = projectPath,
            bom_path = bomPath,
            bom_sha256 = bomSha256,
            desired = desired.Canonical,
            changes = changes.Select(c => new { kind = c.Kind, line = c.Line, column = c.Column, before = c.Before, after = c.After }).ToArray(),
            supplier_data = "not requested",
            preserves_unowned = true
        };
        return (plan, CanonicalJson.Hash(plan));
    }

    /// <summary>Desired facts the readback after reopen does not show (empty = converged).</summary>
    internal static List<object> Mismatches(Desired desired, string[] customColumns, IReadOnlyList<NativeLine> after)
    {
        var result = new List<object>();
        if (desired.CustomColumns is { } columns && !columns.SequenceEqual(customColumns, StringComparer.Ordinal))
            result.Add(new { kind = "custom_columns", expected = columns, actual = customColumns });
        foreach (var line in desired.Lines)
        {
            var key = LineKey(line.Designators);
            var native = after.FirstOrDefault(l => LineKey(l.Designators) == key);
            if (native is null) { result.Add(new { kind = "line", line = key }); continue; }
            if (line.LineNumber is { } n && n != (native.LineNumber ?? ""))
                result.Add(new { kind = "line_number", line = key, expected = n, actual = native.LineNumber });
            foreach (var pair in line.Values)
            {
                var actual = native.Values.TryGetValue(pair.Key, out var v) ? v : null;
                if ((actual ?? "") != (pair.Value ?? ""))
                    result.Add(new { kind = "value", line = key, column = pair.Key, expected = pair.Value, actual });
            }
        }
        return result;
    }

    /// <summary>Order-, case- and space-insensitive key of a BOM line from its designators.</summary>
    internal static string LineKey(IEnumerable<string> designators) => string.Join(",", designators.Select(d => d.Trim().ToUpperInvariant()).Where(d => d.Length > 0).OrderBy(d => d, StringComparer.Ordinal));

    /// <summary>The designators of a BOM line from its native "Designator" value ("C1, C2").</summary>
    internal static string[] Designators(string? value) => (value ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();

    /// <summary>"Name=Value|Name=Value" entries (custom columns "Name=-1", visible order "Name=100") with the raw text.</summary>
    internal static List<(string Name, string Raw)> Entries(string? value) =>
        (value ?? "").Split(Separator, StringSplitOptions.RemoveEmptyEntries).Select(v => v.Trim()).Where(v => v.Length > 0).Select(raw => (raw.Split('=')[0].Trim(), raw)).ToList();

    /// <summary>The custom-columns option for the desired columns: existing entries keep their native text; a new one is
    /// "Name=0" (a bare name fails with FormatException, live 26.12).</summary>
    internal static string CustomColumnsOption(string? current, IEnumerable<string> columns)
    {
        var existing = Entries(current).GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Raw, StringComparer.OrdinalIgnoreCase);
        return string.Join(Separator, columns.Select(c => existing.TryGetValue(c, out var raw) ? raw : c + "=0"));
    }

    /// <summary>The visible order with every given column appended (width 100), or null when all are visible.</summary>
    internal static string? VisibleWith(string? visibleOrder, IEnumerable<string> columns)
    {
        var visible = Entries(visibleOrder);
        var missing = columns.Where(c => !visible.Any(v => v.Name.Equals(c, StringComparison.OrdinalIgnoreCase))).ToArray();
        return missing.Length == 0 ? null : string.Join(Separator, visible.Select(v => v.Raw).Concat(missing.Select(m => m + "=100")));
    }

    /// <summary>IBomParameterDictionary.GetNameValuePairs text ("Name=Value|Name=Value|...", live 26.12) as a map.</summary>
    internal static SortedDictionary<string, string> Pairs(string? value)
    {
        var result = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (value ?? "").Split(Separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var at = entry.IndexOf('=');
            if (at > 0)
                result[entry[..at].Trim()] = entry[(at + 1)..];
        }
        return result;
    }
}
