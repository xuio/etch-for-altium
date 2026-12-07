namespace Etch.ProviderData;

/// <summary>The one spelling rule for a PCB layer name: spaces and '-' ignored, case-insensitive ('_' is significant), so
/// "Multi Layer", "Multi-Layer" and "multilayer" are one layer. Writers use it for the input lookup, the readback compare
/// and the board plan compare (a desired layer_name spelled differently from the native readback is no change); results
/// keep Altium's own spelling. The Python twin is design_plan._same_layer_name.</summary>
public static class PcbLayerNames
{
    public static string Key(string layer) => layer.Replace(" ", "").Replace("-", "").ToLowerInvariant();

    public static bool Same(string? requested, string? actual) =>
        requested is not null && actual is not null && Key(requested) == Key(actual);
}
