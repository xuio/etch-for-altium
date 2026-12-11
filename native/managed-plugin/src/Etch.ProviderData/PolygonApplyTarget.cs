using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Which native polygon a design.pcb apply writes for a desired polygon resource (POUR-MOVED4). Polygons carry no
/// native id in the mirror; their identity is the unique native name correlated from the prior observation. An update
/// therefore finds its polygon by the OBSERVED (pre-apply) name: a renamed pour (moved block, GND_TA -> GND_TOP) is
/// then renamed in place instead of becoming a second polygon. A create (nothing observed) uses the desired name.
/// </summary>
public static class PolygonApplyTarget
{
    public static (string UniqueId, string Name) Resolve(JsonObject desired, JsonObject? observed)
    {
        var address = desired["address"]!.GetValue<string>();
        var name = observed?["spec"]?["name"] is JsonValue seen && seen.TryGetValue<string>(out var text) && text.Length != 0
            ? text : desired["spec"]!["name"]!.GetValue<string>();
        return ("etch:" + address, name);
    }
}
