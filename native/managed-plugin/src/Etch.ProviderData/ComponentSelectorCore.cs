using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Resolves schematic.component_links operation selectors (OWN-2, H165: designators are never keys).
/// An operation names its component by <c>stable_id</c> (native UniqueID) or by <c>designator</c>, never both.
/// A designator resolves to exactly one UniqueID; the canonical operation carries only <c>stable_id</c>, so plans and
/// plan hashes stay keyed by UniqueID. Altium-free; the plugin and ProviderDataCli share it.</summary>
public static class ComponentSelectorCore
{
    public sealed record Candidate(string StableId, string Designator);

    /// <summary>Result of one resolution: the canonical operation and match, or an error code with candidate uids.</summary>
    public sealed record Resolution(JsonObject? Operation, Candidate? Match, string Selector, string? ErrorCode, string Message, string[] Candidates);

    public static Resolution Resolve(JsonObject operation, IReadOnlyList<Candidate> components)
    {
        var stableId = Text(operation, "stable_id");
        var designator = Text(operation, "designator");
        if ((stableId is null) == (designator is null) || (stableId ?? designator)!.Length == 0)
            return new(null, null, "", "COMPONENT_SELECTOR_INVALID", "Each operation needs exactly one nonempty selector: stable_id or designator.", []);
        if (stableId is not null)
        {
            var byId = components.FirstOrDefault(value => string.Equals(value.StableId, stableId, StringComparison.OrdinalIgnoreCase));
            return byId is null
                ? new(null, null, "stable_id", "SCHEMATIC_COMPONENT_NOT_FOUND", stableId, [])
                : new(operation, byId, "stable_id", null, "", []);
        }
        var matches = components.Where(value => string.Equals(value.Designator, designator, StringComparison.Ordinal))
            .OrderBy(value => value.StableId, StringComparer.Ordinal).ToArray();
        if (matches.Length == 0)
            return new(null, null, "designator", "SCHEMATIC_COMPONENT_NOT_FOUND", "No component has designator " + designator + ".", []);
        if (matches.Length > 1)
            return new(null, null, "designator", "SCHEMATIC_DESIGNATOR_AMBIGUOUS",
                $"Designator {designator} names {matches.Length} components; select by stable_id.", [.. matches.Select(value => value.StableId)]);
        var canonical = new JsonObject { ["stable_id"] = matches[0].StableId };
        foreach (var (name, value) in operation)
            if (name is not ("stable_id" or "designator"))
                canonical[name] = value?.DeepClone();
        return new(canonical, matches[0], "designator", null, "", []);
    }

    /// <summary>Reply row naming the resolved component: uid + designator + which selector the caller used.</summary>
    public static JsonObject Resolved(Resolution resolution) => new()
    {
        ["stable_id"] = resolution.Match!.StableId,
        ["designator"] = resolution.Match.Designator,
        ["selector"] = resolution.Selector
    };

    private static string? Text(JsonObject value, string name) => value[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
}
