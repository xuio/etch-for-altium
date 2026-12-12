namespace Etch.ProviderData;

/// <summary>design.show: the document kind of a path and the target kinds it accepts.</summary>
public static class ShowTargetKinds
{
    public static readonly string[] Pcb = ["net", "pad", "component", "primitive", "drc-violation"];
    public static readonly string[] Sch = ["schematic-pin", "schematic-component"];

    /// <summary>The Altium native kind of a Harness Design wiring diagram (schematic server, Advsch EditorWindowKind).</summary>
    public const string WiringNativeKind = "HarnessWiringDiagram";

    /// <summary>"pcb", "sch", "pcblib", "schlib", "wir" (Harness wiring diagram, focus only) or null (unsupported).</summary>
    public static string? DocumentKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pcbdoc" => "pcb", ".schdoc" => "sch", ".pcblib" => "pcblib", ".schlib" => "schlib", ".wirdoc" => "wir", _ => null
    };

    /// <summary>The extensions design.show accepts (the UNSUPPORTED_DOCUMENT_KIND details).</summary>
    public static readonly string[] Extensions = [".PcbDoc", ".SchDoc", ".PcbLib", ".SchLib", ".WirDoc"];

    /// <summary>workspace.show_document: the native kind for a path etch does not otherwise open by path
    /// (SHOWWIR1: .WirDoc), or null (still UNSUPPORTED_DOCUMENT_KIND).</summary>
    public static string? ShowDocumentNativeKind(string path) =>
        Path.GetExtension(path).Equals(".wirdoc", StringComparison.OrdinalIgnoreCase) ? WiringNativeKind : null;

    public static string[] Allowed(string documentKind) => documentKind switch
    {
        "pcblib" => ["footprint"], "schlib" => ["symbol"], "pcb" => [.. Pcb, "locator"], "sch" => [.. Sch, "locator"],
        "wir" => ["document"], _ => []
    };
}
