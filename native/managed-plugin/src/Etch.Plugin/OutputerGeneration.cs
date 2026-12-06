using System.IO;
using System.Reflection;
using System.Text;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// File generation through one native <c>IWSM_Outputer</c>, independent of the Altium build.
/// Altium 26.12 added <c>DM_Generate_OutputFilesToW(string, string)</c> (BSTR parameter overrides) to
/// <c>IWSM_Outputer</c>; on 26.12 the older <c>DM_Generate_OutputFilesTo(string, StringBuilder)</c> returns
/// false and writes nothing for file outputers (ExportSTEP, Pick Place). The wide member is looked up once, by
/// name and exact signature, on the interface Altium has loaded (the plugin compiles against 26.10 references,
/// which lack it): a build that has it uses it, an older build keeps the original call. No build number is compared.
/// </summary>
internal static class OutputerGeneration
{
    private static readonly MethodInfo? Wide = OutputerGenerationCore.FindWide(typeof(WS_Interfaces.IWSM_Outputer));

    /// <summary>The native member this Altium build generates through (recorded in job results).</summary>
    internal static string Route => Wide is null ? OutputerGenerationCore.LegacyMember : OutputerGenerationCore.WideMember;

    /// <summary>Where Altium's IPC-2581 exporter module was loaded from and its file date (null when not loaded).</summary>
    internal static object? Ipc2581ExporterModule()
    {
        var assembly = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(value => string.Equals(value.GetName().Name, "Altium.Ipc2581", StringComparison.OrdinalIgnoreCase));
        var location = assembly is null || assembly.IsDynamic ? null : assembly.Location;
        if (string.IsNullOrEmpty(location))
            return null;
        return new
        {
            path = location,
            file_date_utc = File.Exists(location) ? File.GetLastWriteTimeUtc(location).ToString("O") : null,
            assembly_version = assembly!.GetName().Version?.ToString()
        };
    }

    /// <summary>
    /// Generate the outputer's files into <paramref name="outputDirectory"/> with optional per-run parameter
    /// overrides (the outputer's whole configuration record; empty = the configured parameters). The legacy
    /// member may write generated paths back into <paramref name="overrides"/>; the wide member does not.
    /// </summary>
    internal static bool DM_Generate_OutputFilesTo(WS_Interfaces.IWSM_Outputer outputer, string outputDirectory, StringBuilder overrides)
    {
        if (Wide is null)
            return outputer.DM_Generate_OutputFilesTo(outputDirectory, overrides);
        try
        {
            return Wide.Invoke(outputer, [outputDirectory, overrides.ToString()]) is true;
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}
