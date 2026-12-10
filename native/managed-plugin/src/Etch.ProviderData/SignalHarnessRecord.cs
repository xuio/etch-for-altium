namespace Etch.ProviderData;

/// <summary>INSPECT-DIRTY2: the harness type a signal harness STORES, read from its ExportToParameters record.
/// ISchSignalHarness.GetState_HarnessType infers a missing type from the connector and stores it in memory, which
/// sets the document's modified flag (INSPECT-DIRTY, par6), so read-only paths never call it; a record without the
/// field reports the type as not stored.</summary>
public static class SignalHarnessRecord
{
    public const string Source = "ExportToParameters record field HarnessType";
    public const string NotStored = "not stored: the record has no HarnessType field (Altium infers it from the connector on compile; the getter is not called because it stores the inferred type and dirties the sheet)";

    public static (string? Type, string? Source, string? Absent) StoredType(string? record)
    {
        if (string.IsNullOrEmpty(record))
            return (null, null, "not stored: ExportToParameters returned no record");
        foreach (var field in record.Split('|'))
        {
            var eq = field.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = field[..eq];
            if (key.StartsWith("%UTF8%", StringComparison.Ordinal))
                key = key[6..];
            if (!key.Equals("HarnessType", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = field[(eq + 1)..];
            return value.Length > 0 ? (value, Source, null) : (null, null, NotStored);
        }
        return (null, null, NotStored);
    }
}
