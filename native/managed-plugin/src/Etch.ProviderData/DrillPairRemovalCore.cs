namespace Etch.ProviderData;

/// <summary>Plan-time check for pcb.drill_pairs.apply replace mode, kept free of Altium types so it is testable: which
/// existing drill pairs the replace would drop while vias still use their span. AD26 re-creates the pair of every used
/// span on save, so such a removal can never persist and is refused before the backup.</summary>
public static class DrillPairRemovalCore
{
    /// <summary>An existing drill pair: its layer names, kind (regular, microvia, backdrill, counterhole) and whether
    /// replace keeps it anyway (the platform Top-Bottom regular pair).</summary>
    public sealed record Pair(string StartLayer, string StopLayer, string Kind, bool PlatformRequired);

    /// <summary>A pair the replace would drop and the number of vias that still use its span.</summary>
    public sealed record Blocked(string StartLayer, string StopLayer, string Kind, int ViaCount);

    /// <summary>Order-independent, case-insensitive span key of two layer names (the via_types span key).</summary>
    public static string Span(string start, string stop) =>
        (string.Compare(start, stop, StringComparison.OrdinalIgnoreCase) <= 0 ? $"{start}~{stop}" : $"{stop}~{start}").ToLowerInvariant();

    /// <summary>Vias only use regular and microvia pairs; backdrill and counterhole pairs never hold a via span.</summary>
    public static bool ViaCapable(string kind) => kind.Equals("regular", StringComparison.OrdinalIgnoreCase) || kind.Equals("microvia", StringComparison.OrdinalIgnoreCase);

    /// <summary>Existing via-capable pairs, not platform-kept, whose span vias use (<paramref name="usedSpans"/>: span
    /// key or layer pair in any order -> via count) and that no requested via-capable pair still covers.</summary>
    public static Blocked[] UsedRemovals(IEnumerable<Pair> existing, IEnumerable<(string Start, string Stop, string Kind)> requested, IReadOnlyDictionary<string, int> usedSpans)
    {
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, count) in usedSpans)
        {
            var parts = key.Split('~', 2);
            var span = parts.Length == 2 ? Span(parts[0], parts[1]) : key.ToLowerInvariant();
            used[span] = used.GetValueOrDefault(span) + count;
        }
        var kept = requested.Where(item => ViaCapable(item.Kind)).Select(item => Span(item.Start, item.Stop)).ToHashSet(StringComparer.Ordinal);
        return existing
            .Where(pair => !pair.PlatformRequired && ViaCapable(pair.Kind))
            .Select(pair => (pair, span: Span(pair.StartLayer, pair.StopLayer)))
            .Where(item => !kept.Contains(item.span) && used.GetValueOrDefault(item.span) > 0)
            .Select(item => new Blocked(item.pair.StartLayer, item.pair.StopLayer, item.pair.Kind.ToLowerInvariant(), used[item.span]))
            .ToArray();
    }
}
