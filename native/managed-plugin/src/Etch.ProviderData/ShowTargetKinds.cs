namespace Etch.ProviderData;

/// <summary>design.show: the document kind of a path and the target kinds it accepts.</summary>
public static class ShowTargetKinds
{
    public static readonly string[] Pcb = ["net", "pad", "component", "primitive", "drc-violation"];
    public static readonly string[] Sch = ["schematic-pin", "schematic-component"];

    /// <summary>"pcb", "sch", "pcblib", "schlib" or null (unsupported).</summary>
    public static string? DocumentKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pcbdoc" => "pcb", ".schdoc" => "sch", ".pcblib" => "pcblib", ".schlib" => "schlib", _ => null
    };

    public static string[] Allowed(string documentKind) => documentKind switch
    {
        "pcblib" => ["footprint"], "schlib" => ["symbol"], "pcb" => [.. Pcb, "locator"], "sch" => [.. Sch, "locator"],
        _ => []
    };
}
