using System.Globalization;

namespace Etch.ProviderData;

/// <summary>
/// Pure rules of the assembly BOM report settings (Altium's BOM_PartType outputer parameters): the parameters etch
/// writes for one file format, which settings of an existing report differ, and the patched General value. The
/// plugin applies them to IWSM_Outputer; ProviderDataCli exposes them to the tests.
/// </summary>
public static class BomReportCore
{
    /// <summary>General.BatchMode per file format, read from Altium 26.12 output: 0 CSV, 1 text, 2 Excel (.xlsx),
    /// 3 HTML, 4 XML (+ .xsl), 6 PDF; 5 and 7 write no file without a template.</summary>
    public const int CsvBatchMode = 0;
    public const int XlsxBatchMode = 2;

    // Altium's stock "no filter" value of a BOM output.
    private const string Filter = "545046300E5446696C74657257726170706572000D46696C7465722E416374697665090F46696C7465722E43726974657269610A04000000000000000000";

    /// <summary>BOM columns in report order: designators, quantity, value (Comment), footprint, manufacturer and part
    /// number (component parameters and ActiveBOM's first part choice), description.</summary>
    public static readonly string[] Columns = ["Designator", "Quantity", "Comment", "Value", "Footprint", "Manufacturer", "Manufacturer Part Number", "Manufacturer 1", "Manufacturer Part 1", "Description"];

    /// <summary>One BOM line per value, footprint and part number.</summary>
    public static readonly string[] GroupColumns = ["Comment", "Footprint", "Manufacturer Part Number", "Manufacturer Part 1"];

    /// <summary>The General fields etch owns on an existing report: the format, and never open the file or show the
    /// export dialog. Other General fields and the column settings stay as the user left them.</summary>
    public static (string Field, string Value)[] OwnedGeneral(int batchMode) =>
        [("BatchMode", batchMode.ToString(CultureInfo.InvariantCulture)), ("OpenExported", "False"), ("ShowExportOptions", "False")];

    /// <summary>The named parameters of a new BOM_PartType outputer for one file format.</summary>
    public static (string Name, string Value)[] Parameters(int batchMode) =>
    [
        ("Filter", Filter),
        ("General", "OpenExported=False|AddToProject=False|ForceFit=False|NotFitted=False|Database=False|DatabasePriority=False|IncludePCBData=True|IncludeVaultData=False|ShowExportOptions=False|TemplateFilename=|BatchMode=" + batchMode.ToString(CultureInfo.InvariantCulture) + "|FormWidth=1200|FormHeight=700|SupplierProdQty=1|SupplierAutoQty=False|SupplierUseCachedPricing=False|SupplierCurrency=<none>"),
        ("GroupOrder", string.Join("|", GroupColumns.Select(column => column + "=True"))),
        ("SortOrder", "Designator=Up|Comment=Up|Footprint=Up"),
        ("VisibleOrder", string.Join("|", Columns.Select(column => column + "=100"))),
    ];

    /// <summary>One field of a "Key=Value|Key=Value" parameter value ("" when absent).</summary>
    public static string Field(string? value, string field) =>
        (value ?? "").Split('|').Select(item => item.Split('=', 2)).Where(pair => pair.Length == 2 && pair[0].Equals(field, StringComparison.OrdinalIgnoreCase)).Select(pair => pair[1]).FirstOrDefault() ?? "";

    /// <summary>The owned General fields whose value differs from the preset (field, expected, actual); empty when the
    /// report already writes the wanted format without opening or asking.</summary>
    public static (string Field, string Expected, string Actual)[] GeneralDrift(string? general, int batchMode) =>
        OwnedGeneral(batchMode).Select(owned => (owned.Field, owned.Value, Actual: Field(general, owned.Field)))
            .Where(row => !row.Actual.Equals(row.Value, StringComparison.OrdinalIgnoreCase)).ToArray();

    /// <summary>The General value with the owned fields set (others kept in order; a missing field is appended).</summary>
    public static string PatchGeneral(string? general, int batchMode)
    {
        var items = (general ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var (field, value) in OwnedGeneral(batchMode))
        {
            var index = items.FindIndex(item => item.Split('=', 2)[0].Equals(field, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) items[index] = field + "=" + value;
            else items.Add(field + "=" + value);
        }
        return string.Join("|", items);
    }
}

/// <summary>
/// Pure name and value rules of the SchLib writer: storage keys (symbol names, aliases) versus record values
/// (footprint model names), symbol aliases and IEEE glyph numbers. Each returns an error code or null.
/// </summary>
public static class SchLibNameRules
{
    private static readonly char[] Reserved = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>Highest TIeeeSymbol number in Altium 26 (eInternalPullDown).</summary>
    public const int MaxIeeeSymbol = 36;

    /// <summary>A storage key (symbol name, alias): not blank, no filesystem-reserved or control characters.</summary>
    public static bool IsStorageKey(string? value) => !string.IsNullOrWhiteSpace(value) && value.IndexOfAny(Reserved) < 0 && !value.Any(char.IsControl);

    /// <summary>A record value (footprint model or link name, e.g. Altium's own "RB8/3.5"): not blank, no control characters.</summary>
    public static bool IsRecordText(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    /// <summary>An IEEE glyph number Altium 26 knows (TIeeeSymbol 0..36).</summary>
    public static bool IsIeeeSymbol(int value) => value is >= 0 and <= MaxIeeeSymbol;

    /// <summary>The alias conflicts of one symbol: every alias must be a storage key and differ (ignoring case) from the
    /// symbol's own name, from its other aliases and from every other name in the library after the change (symbol
    /// names and their aliases), because Altium looks symbols up by name and alias alike.</summary>
    public static (string Alias, string Code)[] AliasConflicts(string name, IReadOnlyList<string> aliases, IEnumerable<string> otherNames)
    {
        var others = new HashSet<string>(otherNames, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<(string, string)>();
        foreach (var alias in aliases)
        {
            if (!IsStorageKey(alias)) conflicts.Add((alias, "NATIVE_STORAGE_KEY_INVALID"));
            else if (alias.Equals(name, StringComparison.OrdinalIgnoreCase)) conflicts.Add((alias, "SYMBOL_ALIAS_IS_OWN_NAME"));
            else if (!seen.Add(alias)) conflicts.Add((alias, "SYMBOL_ALIAS_DUPLICATE"));
            else if (others.Contains(alias)) conflicts.Add((alias, "SYMBOL_ALIAS_NAME_TAKEN"));
        }
        return [.. conflicts];
    }
}
