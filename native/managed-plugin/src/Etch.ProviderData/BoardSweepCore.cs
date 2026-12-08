namespace Etch.ProviderData;

/// <summary>Pure decision rules behind board-side inspect/export actions, kept free of Altium types so they are testable:
/// the reopen-stable locator geometry-key match, fresh DXF/DWG detection, DXF content readback and the native-teardrop
/// set (TearDrop flag minus etch-managed teardrops).</summary>
public static class BoardSweepCore
{
    /// <summary>Outcome of a geometry-key match: exactly one candidate resolves, several are ambiguous, none is not found.</summary>
    public static string KeyMatchOutcome(int matches) => matches switch { 0 => "not_found", 1 => "resolved", _ => "ambiguous" };

    /// <summary>Indexes of candidates whose fingerprint equals the key and whose kind matches (any kind when <paramref name="kind"/> is null).</summary>
    public static int[] KeyMatches(IReadOnlyList<(string Kind, string Fingerprint)> candidates, string? kind, string key) =>
        Enumerable.Range(0, candidates.Count).Where(index => (kind is null || candidates[index].Kind == kind)
            && string.Equals(candidates[index].Fingerprint, key, StringComparison.Ordinal)).ToArray();

    public static bool IsDxfOutput(string path) => Path.GetExtension(path).ToLowerInvariant() is ".dxf" or ".dwg";

    /// <summary>DXF/DWG files an export wrote: new paths, or existing ones whose bytes or write time changed (an identical
    /// rewrite still counts through its write time).</summary>
    public static string[] FreshDxfFiles(IReadOnlyDictionary<string, (string Sha256, long WriteTicks)> before, IEnumerable<(string Path, string Sha256, long WriteTicks)> after) =>
        after.Where(file => IsDxfOutput(file.Path) && (!before.TryGetValue(file.Path, out var old) || old.Sha256 != file.Sha256 || old.WriteTicks != file.WriteTicks))
            .Select(file => file.Path).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>A DXF/DWG has drawn content when its model space holds an entity or it carries a layer other than the
    /// default "0" (every DXF has layer 0, so "has layers" alone proves nothing).</summary>
    public static bool DxfHasContent(IReadOnlyCollection<string> layers, int modelSpaceEntities) =>
        modelSpaceEntities > 0 || layers.Any(layer => !string.IsNullOrEmpty(layer) && layer != "0");

    /// <summary>Indexes of primitives with the native TearDrop flag that are not etch-managed teardrops.</summary>
    public static int[] NativeTeardrops(IReadOnlyList<bool> tearDropFlags, IReadOnlySet<int> managedIndexes) =>
        Enumerable.Range(0, tearDropFlags.Count).Where(index => tearDropFlags[index] && !managedIndexes.Contains(index)).ToArray();
}
