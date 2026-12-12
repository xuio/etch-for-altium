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
    /// width, start angle, end angle) or "via" (x, y, size, hole); <paramref name="Group"/> = kind, net and layer;
    /// <paramref name="Id"/> = the primitive's unique id when it has one (pairing prefers it, REANALYZE1D M2).</summary>
    public sealed record Row(string Kind, string Group, double[] State, string? Id = null);

    /// <summary>Restore = (after index, before index) pairs whose state differs; Remove = after indices with no before row;
    /// Recreate = before indices with no after row. Rows that match exactly are left alone.</summary>
    public sealed record Plan((int After, int Before)[] Restore, int[] Remove, int[] Recreate)
    {
        public bool Unchanged => Restore.Length == 0 && Remove.Length == 0 && Recreate.Length == 0;
    }

    /// <summary>Identity first: an id found exactly once before and once after, in the same group, pairs those rows
    /// (left alone when the state is equal, else restored), so the original object is kept when AnalyzeNet shortens it
    /// and adds a tail piece. Then exact matches (same group, same state, one to one), then the closest remaining rows
    /// of one group, cheapest first (ties by index). A split track without ids keeps the piece closest to its old
    /// shape and the other piece is removed; a re-fitted joint pairs with its old values.</summary>
    public static Plan Match(IReadOnlyList<Row> before, IReadOnlyList<Row> after)
    {
        var usedBefore = new bool[before.Count];
        var usedAfter = new bool[after.Count];
        var restore = new List<(int, int)>();
        var beforeIds = UniqueIds(before);
        foreach (var (id, j) in UniqueIdList(after))
        {
            if (!beforeIds.TryGetValue(id, out var i) || !string.Equals(after[j].Group, before[i].Group, StringComparison.Ordinal) || after[j].State.Length != before[i].State.Length)
                continue;
            usedBefore[i] = usedAfter[j] = true;
            if (Key(after[j]) != Key(before[i]))
                restore.Add((j, i));
        }
        var freeBefore = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < before.Count; i++)
        {
            if (usedBefore[i])
                continue;
            var key = Key(before[i]);
            if (!freeBefore.TryGetValue(key, out var list))
                freeBefore[key] = list = [];
            list.Add(i);
        }
        var openAfter = new List<int>();
        for (var j = 0; j < after.Count; j++)
        {
            if (usedAfter[j])
                continue;
            if (freeBefore.TryGetValue(Key(after[j]), out var list) && list.Count != 0)
            {
                usedBefore[list[0]] = true;
                list.RemoveAt(0);
            }
            else
                openAfter.Add(j);
        }
        var openBefore = Enumerable.Range(0, before.Count).Where(i => !usedBefore[i]).ToList();
        // Candidates only inside one group (bucketed first: no all-pairs walk over every net, review L5).
        var byGroup = openBefore.GroupBy(i => before[i].Group, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var candidates = new List<(double Cost, int After, int Before)>();
        foreach (var j in openAfter)
            if (byGroup.TryGetValue(after[j].Group, out var group))
                foreach (var i in group)
                    if (after[j].State.Length == before[i].State.Length)
                        candidates.Add((Distance(after[j], before[i]), j, i));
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

    /// <summary>Ids that occur exactly once in the rows (empty ids ignored), with their index, in index order.</summary>
    private static List<(string Id, int Index)> UniqueIdList(IReadOnlyList<Row> rows)
    {
        var count = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (row.Id is { Length: > 0 } id)
                count[id] = count.GetValueOrDefault(id) + 1;
        var list = new List<(string, int)>();
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Id is { Length: > 0 } id && count[id] == 1)
                list.Add((id, i));
        return list;
    }

    private static Dictionary<string, int> UniqueIds(IReadOnlyList<Row> rows) => UniqueIdList(rows).ToDictionary(p => p.Id, p => p.Index, StringComparer.Ordinal);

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

    /// <summary>A copper row the guard did not put back: kind, net and layer (from the group), its location in board
    /// units (via: centre; track: start; arc: centre) and why: "via_removed" (vias are never created again),
    /// "recreate_failed", "not_verified" (the re-read after the guard still differs from the snapshot) or "extra_piece"
    /// (a piece AnalyzeNet added is still there).</summary>
    public sealed record Unrestored(string Kind, string Net, string Layer, double X, double Y, string Reason = "");

    public static Unrestored Describe(Row row, string reason = "")
    {
        var parts = row.Group.Split('|');
        return new(row.Kind, parts.Length > 1 ? parts[1] : "", parts.Length > 2 ? string.Join("|", parts[2..]) : "",
            row.State.Length > 0 ? row.State[0] : 0, row.State.Length > 1 ? row.State[1] : 0, reason);
    }

    /// <summary>What one guarded AnalyzeNet call reports (REANALYZE1D M3/M5). Counts are verified results, not actions:
    /// a restore, removal or re-creation counts only when the re-read after the guard (<c>final</c>) agrees with the
    /// snapshot for it. <see cref="Warning"/> is <see cref="UnrestoredWarning"/> whenever anything is unrestored.</summary>
    public sealed record Outcome(int Checked, int Restored, int RemovedAdded, int Recreated, Unrestored[] Lost)
    {
        public string? Warning => Lost.Length > 0 ? UnrestoredWarning : null;
    }

    /// <summary>The one report step, shared by the plugin (final = a fresh copper read after the guard) and the CLI
    /// (final = <see cref="Simulate"/>): <paramref name="notRecreated"/> = before indices the guard did not create again
    /// (vias, or a failed re-creation). Final is matched against the snapshot; every before row it does not hold
    /// unchanged and every extra final row is unrestored.</summary>
    public static Outcome Report(IReadOnlyList<Row> before, Plan plan, IReadOnlyCollection<int> notRecreated, IReadOnlyList<Row> final)
    {
        var verify = Match(before, final);
        var bad = new HashSet<int>(verify.Restore.Select(p => p.Before).Concat(verify.Recreate));
        var lost = new List<Unrestored>();
        foreach (var i in bad.Order())
            lost.Add(Describe(before[i], !notRecreated.Contains(i) ? "not_verified" : Recreatable(before[i]) ? "recreate_failed" : "via_removed"));
        foreach (var j in verify.Remove)
            lost.Add(Describe(final[j], "extra_piece"));
        return new Outcome(before.Count,
            plan.Restore.Count(p => !bad.Contains(p.Before)),
            Math.Max(0, plan.Remove.Length - verify.Remove.Length),
            plan.Recreate.Count(i => !notRecreated.Contains(i) && !bad.Contains(i)),
            [.. lost]);
    }

    /// <summary>The copper the guard leaves when every step does what it should: after rows with restored ones set to
    /// their before state, removed ones dropped, re-created before rows appended (pure twin of the plugin's guard).</summary>
    public static Row[] Simulate(IReadOnlyList<Row> before, IReadOnlyList<Row> after, Plan plan, IReadOnlyCollection<int> notRecreated)
    {
        var rows = after.ToArray();
        foreach (var (a, b) in plan.Restore)
            rows[a] = rows[a] with { State = before[b].State };
        var removed = new HashSet<int>(plan.Remove);
        return [.. rows.Where((_, j) => !removed.Contains(j)), .. plan.Recreate.Where(i => !notRecreated.Contains(i)).Select(i => before[i] with { Id = null })];
    }

    private static string Key(Row row) => row.Group + "\u001f" + string.Join(",", row.State.Select(v => BitConverter.DoubleToInt64Bits(v).ToString(System.Globalization.CultureInfo.InvariantCulture)));
}
