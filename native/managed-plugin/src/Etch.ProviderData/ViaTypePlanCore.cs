namespace Etch.ProviderData;

/// <summary>Plan-time create matching for pcb.via_types, kept free of Altium types so it is testable: a requested via
/// type matches an existing drill pair by the board's own layer names (the caller's <c>boardName</c> lookup, e.g.
/// TopLayer -> "Top Layer"), in either layer order and any case. Without that, a request for a type the board already
/// has planned a create that can never read back (VIA-TYPE-NAME-MATCH).</summary>
public static class ViaTypePlanCore
{
    /// <summary>A via type to create: board layer names, lower-case kind, and its span key (board names, sorted).</summary>
    public sealed record Create(string StartLayer, string StopLayer, string Kind, string Key);

    /// <summary>Order-independent span key of two board layer names (case kept; compared case-insensitively).</summary>
    public static string Span(string start, string stop) =>
        string.Compare(start, stop, StringComparison.OrdinalIgnoreCase) <= 0 ? $"{start}~{stop}" : $"{stop}~{start}";

    /// <summary>The requested types that no existing pair (same span and kind) covers, each once, with board names.</summary>
    public static Create[] Creates(IEnumerable<(string Start, string Stop, string Kind)> existing,
        IEnumerable<(string Start, string Stop, string Kind)> requested, Func<string, string> boardName)
    {
        string TypeKey(string start, string stop, string kind) => Span(boardName(start), boardName(stop)) + "|" + kind.ToLowerInvariant();
        var seen = existing.Select(pair => TypeKey(pair.Start, pair.Stop, pair.Kind)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var creates = new List<Create>();
        foreach (var (start, stop, kind) in requested)
        {
            if (!seen.Add(TypeKey(start, stop, kind)))
                continue;
            var (boardStart, boardStop) = (boardName(start), boardName(stop));
            creates.Add(new(boardStart, boardStop, kind.ToLowerInvariant(), Span(boardStart, boardStop)));
        }
        return [.. creates];
    }
}
