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
}
