namespace Etch.ProviderData;

/// <summary>
/// pcb.maintenance.run selection policy. Pure: no Altium. The plugin remembers the user's selection by UniqueId
/// (never by primitive reference) and restores it on the live board before the save; repour-all never touches
/// the selection, because the native repour does not use it.
/// </summary>
public static class MaintenanceSelection
{
    /// <summary>True when the operation acts on an exact native selection.</summary>
    public static bool Needed(string operation) => operation is not ("repour-all" or "reanalyze-nets" or "reset-error-markers");

    /// <summary>The requested UniqueIds the board walk did not find, in request order, without duplicates.</summary>
    public static string[] Missing(IEnumerable<string> requested, IReadOnlySet<string> found) =>
        requested.Where(value => !found.Contains(value)).Distinct(StringComparer.Ordinal).ToArray();
}
