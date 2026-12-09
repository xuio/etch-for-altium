namespace Etch.ProviderData;

/// <summary>
/// Which post-PCB native differences block Update Schematics under <c>sync_preflight=keep-unrelated</c>
/// (host-independent core of <c>PcbEcoActions.ApplyCompiledAllToSchematic</c>). A difference without a
/// schematic-side action blocks only when it affects connectivity AND its stable difference ID was not
/// already present in the caller's preflight (a board-only pad such as a mounting hole on GND that existed
/// before the swap is unrelated to it). Swap-created differences never carry a preflight ID, so they still block.
/// </summary>
public static class ReverseSyncKeepCore
{
    /// <summary>One native difference after the PCB-side change.</summary>
    public readonly record struct Row(string DifferenceId, bool Unsupported, bool Connectivity);

    /// <summary>Stable IDs of preflight differences without a schematic-side action (target-only rows).</summary>
    public static HashSet<string> PreexistingTargetOnly(IEnumerable<(string DifferenceId, bool ValidUpdateSource)> preflight) =>
        preflight.Where(row => !row.ValidUpdateSource && row.DifferenceId.Length > 0).Select(row => row.DifferenceId).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Indices of rows that refuse the reverse sync.</summary>
    public static int[] Blocking(IReadOnlyList<Row> rows, IReadOnlySet<string>? preexisting) =>
        Enumerable.Range(0, rows.Count).Where(index => rows[index].Unsupported && rows[index].Connectivity
            && !(preexisting is not null && rows[index].DifferenceId.Length > 0 && preexisting.Contains(rows[index].DifferenceId))).ToArray();
}
