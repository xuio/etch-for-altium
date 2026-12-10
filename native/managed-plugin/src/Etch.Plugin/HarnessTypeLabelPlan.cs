using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>HARNESS-TYPE-LOC1: where schematic.apply puts a harness connector's type label (the harness
/// type text, eHarnessConnectorType). Altium-free; SchematicActions writes the result through the label's
/// native interface (SetState_Location + SetState_Autoposition). Units: schematic internal (1 mil = 10 000).
/// Order: an explicit IR <c>type_label_at_internal</c> (autoposition off); on update the placed label's
/// offset from the connector (autoposition as placed); else the default above the connector's top-left
/// corner (connector <c>at_internal</c> is its top-left corner) with native autoposition on.</summary>
internal static class HarnessTypeLabelPlan
{
    internal const int MilInternal = 10_000;

    /// <summary>Gap between the connector's top edge and the label anchor (bottom-left text): 100 mil, the
    /// offset native AD26 example sheets use (HARNESS-GAP1, measured by HARNESS-TYPE-LIVE1).</summary>
    internal const int DefaultGapInternal = 100 * MilInternal;

    /// <summary>The label and connector locations read from the placed connector before an update.</summary>
    internal readonly record struct Kept(int ConnectorX, int ConnectorY, int LabelX, int LabelY, bool Autoposition);

    internal readonly record struct Placement(int X, int Y, bool Autoposition, string Source);

    internal static Placement Resolve(int connectorX, int connectorY, (int X, int Y)? explicitAt, Kept? kept)
    {
        if (explicitAt is { } at)
            return new(at.X, at.Y, false, "ir");
        if (kept is { } placed && !FactoryOrigin(placed))
            return new(connectorX + placed.LabelX - placed.ConnectorX, connectorY + placed.LabelY - placed.ConnectorY, placed.Autoposition, "kept");
        return new(connectorX, connectorY + DefaultGapInternal, true, "default");
    }

    /// <summary>A label still at the factory origin (0,0) under a connector placed elsewhere was never
    /// placed (the writer before HARNESS-TYPE-LOC1 set only its text); an update re-places it.</summary>
    internal static bool FactoryOrigin(Kept placed) =>
        placed.LabelX == 0 && placed.LabelY == 0 && (placed.ConnectorX != 0 || placed.ConnectorY != 0);

    /// <summary>The update properties plus the placed connector location when the update names none.</summary>
    internal static JsonElement WithLocation(JsonElement properties, int x, int y)
    {
        if (properties.TryGetProperty("at_internal", out _))
            return properties;
        var node = JsonNode.Parse(properties.GetRawText())!.AsObject();
        node["at_internal"] = new JsonArray(x, y);
        return JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
    }
}
