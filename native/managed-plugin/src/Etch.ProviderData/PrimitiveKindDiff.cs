using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Etch;

/// <summary>
/// Per-kind primitive count comparison for library transfer readback. A bare count mismatch
/// (29 -> 9) does not say what was lost; the verify error lists every kind whose count differs
/// between the source component and the reopened copy, compact, sorted by kind.
/// </summary>
public static class PrimitiveKindDiff
{
    /// <summary>Counts per kind name (unknown or empty names count as "unknown").</summary>
    public static SortedDictionary<string, int> Count(IEnumerable<string?> kinds)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var kind in kinds)
        {
            var key = string.IsNullOrWhiteSpace(kind) ? "unknown" : kind!;
            counts[key] = counts.TryGetValue(key, out var value) ? value + 1 : 1;
        }
        return counts;
    }

    /// <summary>Rows [kind, expected, actual] for kinds whose counts differ; empty when equal.</summary>
    public static JsonArray Diff(IReadOnlyDictionary<string, int> expected, IReadOnlyDictionary<string, int> actual)
    {
        var rows = new JsonArray();
        foreach (var kind in expected.Keys.Union(actual.Keys).OrderBy(key => key, StringComparer.Ordinal))
        {
            var before = expected.TryGetValue(kind, out var e) ? e : 0;
            var after = actual.TryGetValue(kind, out var a) ? a : 0;
            if (before != after)
                rows.Add(new JsonArray(kind, before, after));
        }
        return rows;
    }
}
