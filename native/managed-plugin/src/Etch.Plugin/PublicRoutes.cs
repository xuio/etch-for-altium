namespace Etch.Plugin;

/// <summary>
/// Typed public-API routes and the optional overlay routes they replace. The proven routes (<see cref="DefaultOn"/>)
/// are the default; a process started with <c>ETCH_RE_ROUTES</c> naming a route (comma list, or <c>all</c>) takes the
/// overlay route for it again where the overlay is present. Routes not yet proven live stay off unless
/// <c>ETCH_PUBLIC_ROUTES</c> names them. Every default-on route also works in a build without the overlay.
/// </summary>
internal static class PublicRoutes
{
    internal const string EnvironmentKey = "ETCH_PUBLIC_ROUTES";
    internal const string ReEnvironmentKey = "ETCH_RE_ROUTES";

    /// <summary>Schematic vector export through typed calls to metadata-public members (RenderActions).</summary>
    internal const string SchSvg = "sch-svg";

    /// <summary>PCB iterator object and layer filters through the typed SDK helpers.</summary>
    internal const string IteratorFilters = "iterator-filters";

    /// <summary>Interactive-router advanced options through the public static getters of the public options class
    /// (RoutingOptionsReader) instead of the binding-table resolution.</summary>
    internal const string RoutingOptions = "routing-options";

    /// <summary>Selected-difference ECO execution through the public per-difference ECO action instead of the overlay's
    /// single change-manager transaction. Not live-proven yet, so off by default.</summary>
    internal const string EcoDifferences = "eco-differences";

    internal static readonly string[] Known = [SchSvg, IteratorFilters, RoutingOptions, EcoDifferences];

    /// <summary>Routes proven identical live (same output) and therefore the default.</summary>
    internal static readonly string[] DefaultOn = [SchSvg, IteratorFilters, RoutingOptions];

    internal static readonly IReadOnlySet<string> Selected = Resolve(
        Environment.GetEnvironmentVariable(EnvironmentKey), Environment.GetEnvironmentVariable(ReEnvironmentKey));

    private static readonly AsyncLocal<IReadOnlySet<string>?> Scoped = new();

    internal static bool Use(string route) => (Scoped.Value ?? Selected).Contains(route);

    /// <summary>Selects exactly <paramref name="routes"/> for the current call flow until disposed (side-by-side proofs
    /// run both routes in one job).</summary>
    internal static IDisposable Scope(IEnumerable<string> routes)
    {
        var previous = Scoped.Value;
        Scoped.Value = routes.Where(Known.Contains).ToHashSet(StringComparer.Ordinal);
        return new Restore(() => Scoped.Value = previous);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>The default-on routes plus those named by <paramref name="publicValue"/>, minus those named by
    /// <paramref name="reValue"/> (the overlay route wins when a route is named in both).</summary>
    internal static IReadOnlySet<string> Resolve(string? publicValue, string? reValue)
    {
        var selected = DefaultOn.Concat(Parse(publicValue)).ToHashSet(StringComparer.Ordinal);
        selected.ExceptWith(Parse(reValue));
        return selected;
    }

    internal static IReadOnlySet<string> Parse(string? value)
    {
        var words = (value ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(word => word.ToLowerInvariant()).ToArray();
        return words.Contains("all") ? Known.ToHashSet(StringComparer.Ordinal) : words.Where(Known.Contains).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Report shape for status payloads.</summary>
    internal static object Status => new
    {
        selected = Known.Where(Selected.Contains).ToArray(),
        known = Known,
        default_on = DefaultOn,
        environment = EnvironmentKey,
        re_environment = ReEnvironmentKey
    };
}
