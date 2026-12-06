using System.Reflection;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// The 13 interactive-router advanced options of a board (increase spacing, diff-pair and single-ended amplitude and
/// spacing, meander percent, corner styles, selected pin swaps and match-length rules, pin-swap/tuning/gloss enabled).
/// <c>ActiveRouteOptions.Extensions</c> is a public class whose getters are public static methods taking the board
/// routing options; it lives in the ActiveRoute server assembly, which the SDK does not reference, so the class is found
/// among the loaded assemblies and only public static members are called. Default route (<see cref="PublicRoutes.RoutingOptions"/>);
/// <c>ETCH_RE_ROUTES=routing-options</c> resolves the same getters through the native-bindings table instead.
/// </summary>
internal static class RoutingOptionsReader
{
    internal const string AssemblyName = "ActiveRouteOptions";
    internal const string TypeName = "ActiveRouteOptions.Extensions";
    internal const string BindingOperation = "routing.options.read";

    internal static readonly string[] Getters =
    [
        "GetIncreaseSpacing", "GetDiffPairMaxAmplitude", "GetDiffPairMinSpace", "GetSingleEndedMaxAmplitude", "GetSingleEndedMinSpace",
        "GetMeanderControlPercent", "GetDiffPairCornerStyle", "GetSingleEndedCornerStyle", "GetSelectedPinSwaps",
        "GetSelectedMatchLengthRules", "GetIsPinSwapEnabled", "GetIsTuningEnabled", "GetIsGlossEnabled"
    ];

    internal sealed record Row(string Getter, MethodInfo? Method, string? Value);

    /// <summary>The public class, or null when the ActiveRoute server has not loaded it yet.</summary>
    internal static Type? PublicType() => AppDomain.CurrentDomain.GetAssemblies()
        .Where(assembly => assembly.GetName().Name == AssemblyName)
        .Select(assembly => assembly.GetType(TypeName, false)) // public-member-reflection: public class, public static getters
        .FirstOrDefault(type => type is { IsPublic: true });

    /// <summary>Reads every getter through the selected route. Values are JSON text (or "error: ..."). Only public
    /// static methods of the public class are bound, with the exact (IPCB_BoardRoutingOptions) signature.</summary>
    [AltiumSurface("ActiveRouteOptions.Extensions", "*Get*")]
    internal static Row[] Read(PCB.IPCB_BoardRoutingOptions options)
    {
        if (!PublicRoutes.Use(PublicRoutes.RoutingOptions))
        {
            var declared = NativeBindings.DeclaredMethods(BindingOperation);
            return declared.Select(value =>
            {
                var method = value.Type.GetMethod(value.Name, BindingFlags.Public | BindingFlags.Static, [typeof(PCB.IPCB_BoardRoutingOptions)]);
                return new Row(value.Name, method, Call(method, options));
            }).ToArray();
        }
        var type = PublicType();
        return Getters.Select(name =>
        {
            var method = type?.GetMethod(name, BindingFlags.Public | BindingFlags.Static, [typeof(PCB.IPCB_BoardRoutingOptions)]) is { IsPublic: true } found ? found : null;
            return new Row(name, method, Call(method, options));
        }).ToArray();
    }

    internal static string? Call(MethodInfo? method, object options)
    {
        if (method is null)
            return null;
        try { return JsonSerializer.Serialize(method.Invoke(null, [options]), JsonOptions.Default); }
        catch (Exception error) { return "error: " + (error.InnerException ?? error).GetType().Name + ": " + (error.InnerException ?? error).Message; }
    }
}
