namespace Etch.ProviderData;

/// <summary>
/// Geometry guard around IPCB_Board.AnalyzeNet (REANALYZE1). AnalyzeNet rebuilds a net's connection lines, but it also
/// re-fits track and arc joints across the whole net and splits tracks at T-junctions (live: a 142 nm track-end shift
/// next to a moved part, arc angles changed 21 mm away from it). A write must leave every primitive it does not own
/// unchanged, so the plugin reads the copper of the analysed nets before AnalyzeNet and puts it back after.
/// Pure: no Altium. The plugin feeds one row per copper primitive, before and after: a group (kind, net and layer) and
/// the exact state values. <see cref="Match"/> says which after-row to restore to which before-row, which after-rows
/// AnalyzeNet added (remove them) and which before-rows it removed (create them again).
/// </summary>
public static class AnalyzeNetGeometryCore
{
    /// <summary>One copper primitive: <paramref name="Kind"/> "track" (x1, y1, x2, y2, width), "arc" (cx, cy, radius,
    /// width, start angle, end angle) or "via" (x, y, size, hole); <paramref name="Group"/> = kind, net and layer.</summary>
    public sealed record Row(string Kind, string Group, double[] State);

    /// <summary>Restore = (after index, before index) pairs whose state differs; Remove = after indices with no before row;
    /// Recreate = before indices with no after row. Rows that match exactly are left alone.</summary>
    public sealed record Plan((int After, int Before)[] Restore, int[] Remove, int[] Recreate)
    {
        public bool Unchanged => Restore.Length == 0 && Remove.Length == 0 && Recreate.Length == 0;
    }

    /// <summary>Exact matches first (same group, same state, consumed one to one), then the closest remaining rows of
    /// one group are paired, cheapest first (ties by index). A split track keeps the piece closest to its old shape
    /// and the other piece is removed; a re-fitted joint pairs with its old values.</summary>
    public static Plan Match(IReadOnlyList<Row> before, IReadOnlyList<Row> after)
    {
        var freeBefore = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < before.Count; i++)
        {
            var key = Key(before[i]);
            if (!freeBefore.TryGetValue(key, out var list))
                freeBefore[key] = list = [];
            list.Add(i);
        }
        var usedBefore = new bool[before.Count];
        var openAfter = new List<int>();
        for (var j = 0; j < after.Count; j++)
        {
            if (freeBefore.TryGetValue(Key(after[j]), out var list) && list.Count != 0)
            {
                usedBefore[list[0]] = true;
                list.RemoveAt(0);
            }
            else
                openAfter.Add(j);
        }
        var openBefore = Enumerable.Range(0, before.Count).Where(i => !usedBefore[i]).ToList();
        var candidates = new List<(double Cost, int After, int Before)>();
        foreach (var j in openAfter)
            foreach (var i in openBefore)
                if (string.Equals(after[j].Group, before[i].Group, StringComparison.Ordinal) && after[j].State.Length == before[i].State.Length)
                    candidates.Add((Distance(after[j], before[i]), j, i));
        var restore = new List<(int, int)>();
        var pairedAfter = new HashSet<int>();
        var pairedBefore = new HashSet<int>();
        foreach (var (_, j, i) in candidates.OrderBy(c => c.Cost).ThenBy(c => c.After).ThenBy(c => c.Before))
        {
            if (pairedAfter.Contains(j) || pairedBefore.Contains(i))
                continue;
            pairedAfter.Add(j);
            pairedBefore.Add(i);
            restore.Add((j, i));
        }
        return new Plan(
            [.. restore.OrderBy(p => p.Item1)],
            [.. openAfter.Where(j => !pairedAfter.Contains(j))],
            [.. openBefore.Where(i => !pairedBefore.Contains(i))]);
    }

    /// <summary>Sum of absolute state differences; a track also compares with its end points swapped.</summary>
    public static double Distance(Row a, Row b)
    {
        double Sum(int[] order)
        {
            var total = 0.0;
            for (var k = 0; k < a.State.Length; k++)
                total += Math.Abs(a.State[k] - b.State[order[k]]);
            return total;
        }
        var straight = Sum([.. Enumerable.Range(0, a.State.Length)]);
        return a.Kind == "track" && a.State.Length == 5 ? Math.Min(straight, Sum([2, 3, 0, 1, 4])) : straight;
    }

    /// <summary>Warning code of a reply whose re-analysis left copper it could not put back (REANALYZE1B): vias that
    /// AnalyzeNet removed are reported, never created again, and a track/arc whose re-creation failed is reported the
    /// same way. Never ok-silent.</summary>
    public const string UnrestoredWarning = "REANALYZE_COPPER_NOT_RESTORED";

    /// <summary>Only tracks and arcs are created again; a via AnalyzeNet removed is reported (net + location).</summary>
    public static bool Recreatable(Row row) => row.Kind is "track" or "arc";

    /// <summary>A copper row AnalyzeNet removed and the guard did not put back: kind, net and layer (from the group) and
    /// its location in board units (via: centre; track: start; arc: centre).</summary>
    public sealed record Unrestored(string Kind, string Net, string Layer, double X, double Y);

    public static Unrestored Describe(Row row)
    {
        var parts = row.Group.Split('|');
        return new(row.Kind, parts.Length > 1 ? parts[1] : "", parts.Length > 2 ? string.Join("|", parts[2..]) : "",
            row.State.Length > 0 ? row.State[0] : 0, row.State.Length > 1 ? row.State[1] : 0);
    }

    private static string Key(Row row) => row.Group + "\u001f" + string.Join(",", row.State.Select(v => BitConverter.DoubleToInt64Bits(v).ToString(System.Globalization.CultureInfo.InvariantCulture)));
}
