using System.Reflection;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Pure parts of native outputer generation (no Altium types): which generation member an outputer interface
/// offers, and the per-run ExportSTEP configuration override. The plugin's OutputerGeneration applies them to
/// the IWSM_Outputer interface Altium has loaded; ProviderDataCli exposes them to the tests.
/// </summary>
public static class OutputerGenerationCore
{
    /// <summary>Altium 26.12+: <c>bool DM_Generate_OutputFilesToW(string outputDirectory, string parameterOverrides)</c>.</summary>
    public const string WideMember = "DM_Generate_OutputFilesToW";
    /// <summary>Altium 26.10: <c>bool DM_Generate_OutputFilesTo(string outputDirectory, StringBuilder parameterOverrides)</c>.</summary>
    public const string LegacyMember = "DM_Generate_OutputFilesTo";

    /// <summary>
    /// The wide generation member of an outputer interface type: public instance, exactly (string, string), returning
    /// bool. Null when the type predates it (or declares a member of that name with another shape), so the caller
    /// keeps the legacy member. Looked up on the loaded type, never by build number.
    /// </summary>
    public static MethodInfo? FindWide(Type outputerInterface)
    {
        var method = outputerInterface.GetMethod(WideMember, BindingFlags.Public | BindingFlags.Instance, null, [typeof(string), typeof(string)], null); // public-member-reflection
        return method is not null && method.ReturnType == typeof(bool) ? method : null;
    }

    /// <summary>The generation member name the interface type resolves to.</summary>
    public static string Route(Type outputerInterface) => FindWide(outputerInterface) is null ? LegacyMember : WideMember;

    /// <summary>Warning/error code when Altium's own IPC-2581 exporter cannot run on the installed Altium.</summary>
    public const string Ipc2581ExporterBroken = "IPC2581_EXPORTER_BROKEN";

    /// <summary>True for Altium's IPC-2581 generator (generator name <c>IPC2581</c>, any case/separator).</summary>
    public static bool IsIpc2581Generator(string? generatorName) =>
        generatorName is not null && generatorName.Replace("-", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal)
            .Equals("IPC2581", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a generation failure means the installed exporter itself is binary-incompatible with the running
    /// Altium (it references an API member or type that no longer exists): the generator throws
    /// <see cref="MissingMemberException"/> (missing method/field) or <see cref="TypeLoadException"/> before it writes
    /// anything. Decided only from the failure, never from a version number, so the output re-enables itself once
    /// Altium ships a working exporter. Only Altium's IPC-2581 generator is ever skipped this way.
    /// </summary>
    public static bool IsBrokenIpc2581Exporter(string? generatorName, Exception? failure)
    {
        if (!IsIpc2581Generator(generatorName) || failure is null)
            return false;
        for (var current = failure; current is not null; current = current.InnerException)
            if (current is MissingMemberException or TypeLoadException)
                return true;
        return false;
    }

    private static readonly Regex PadHoleFlags = new("(Include(?:Mechanical|Electrical|Free)PadHoles)=False", RegexOptions.CultureInvariant);

    /// <summary>The ExportSTEP configuration record (<c>Record=ExportSTEPView|...</c>) among an outputer's configured
    /// parameter values, or null.</summary>
    public static string? StepConfigurationRecord(IEnumerable<string?> configuredValues) =>
        configuredValues.FirstOrDefault(value => value is not null && value.StartsWith("Record=ExportSTEPView", StringComparison.Ordinal));

    /// <summary>
    /// The default per-run override of <c>pcb.mcad.export_step</c>: the outputer's own whole configuration record
    /// (a partial "Name=Value" list is ignored by Altium) with the three pad-hole flags switched on; every other
    /// field, its order and unknown fields of newer builds stay as configured.
    /// </summary>
    public static string AllPadHolesOverride(string configuredRecord) => PadHoleFlags.Replace(configuredRecord, "$1=True");

    /// <summary>First and last V7 layer id of the copper range (signal layers and bottom 0x0100xxxx, internal planes
    /// 0x0101xxxx).</summary>
    private const long CopperFirst = 0x01000000, CopperLast = 0x0101FFFF;

    /// <summary>
    /// A Gerber configuration record whose plot set (<c>Plot.Set=SerializeLayerHash...,&lt;V7 id&gt;~1,...</c>) carries
    /// exactly the board's own copper layers: every copper id of the stock record is dropped, the board's copper ids
    /// (in stack order) are added, and every non-copper entry (overlay, paste, mask, mechanical) and every other field
    /// stays as it was. Null when the record has no plot set.
    /// </summary>
    public static string? GerberRecordWithCopper(string record, IEnumerable<long> copperV7Ids)
    {
        var fields = record.Split('|');
        var index = Array.FindIndex(fields, field => field.StartsWith("Plot.Set=", StringComparison.Ordinal));
        if (index < 0)
            return null;
        var parts = fields[index]["Plot.Set=".Length..].Split(',').ToList();
        var header = parts.TakeWhile(part => !IsLayerEntry(part)).ToList();
        var kept = parts.Skip(header.Count).Where(part => !IsLayerEntry(part) || !IsCopper(LayerOf(part))).ToList();
        var copper = copperV7Ids.Where(IsCopper).Distinct().Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture) + "~1");
        fields[index] = "Plot.Set=" + string.Join(",", header.Concat(copper).Concat(kept));
        return string.Join("|", fields);
    }

    /// <summary>
    /// The plot-set id of one copper layer: the native V7 id when it lies in the copper range, else derived from the
    /// layer's V6 id the way Altium's stock records number copper (top 0x01000001, mid signal layer n 0x01000000+n,
    /// bottom 0x0100FFFF, internal plane k 0x01010000+k).
    /// </summary>
    public static long GerberLayerId(int v6, int top, int bottom, int plane1, long? native)
    {
        if (native is { } value && IsCopper(value))
            return value;
        if (v6 == bottom) return 0x0100FFFF;
        if (v6 >= top && v6 < bottom) return 0x01000000 + (v6 - top + 1);
        return 0x01010000 + (v6 - plane1 + 1);
    }

    /// <summary>True for a zero-byte file Altium's ODB generator writes by design: any file inside an <c>odb</c> folder
    /// (empty features/attribute files of an ODB++ tree) and the <c>*_netlist.rep</c> report next to it.</summary>
    public static bool IsOdbEmptyByDesign(string relativePath)
    {
        var parts = relativePath.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 && parts[..^1].Any(part => part.Equals("odb", StringComparison.OrdinalIgnoreCase))
            || (parts.Length > 0 && parts[^1].EndsWith("_netlist.rep", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The V7 layer ids a Gerber record plots (<c>~1</c> entries of its plot set).</summary>
    public static long[] GerberPlottedLayers(string record) =>
        record.Split('|').FirstOrDefault(field => field.StartsWith("Plot.Set=", StringComparison.Ordinal)) is { } set
            ? set["Plot.Set=".Length..].Split(',').Where(part => IsLayerEntry(part) && part.EndsWith("~1", StringComparison.Ordinal)).Select(LayerOf).ToArray()
            : [];

    private static bool IsLayerEntry(string part)
    {
        var tilde = part.IndexOf('~');
        return tilde > 0 && long.TryParse(part[..tilde], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _);
    }

    private static long LayerOf(string part) => long.Parse(part[..part.IndexOf('~')], System.Globalization.CultureInfo.InvariantCulture);
    private static bool IsCopper(long id) => id >= CopperFirst && id <= CopperLast;
}
