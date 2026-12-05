using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch;

/// <summary>
/// Altium 26 never keeps a SchLib without components: a new or cleared SchLib reopens with one
/// default symbol (<c>Component_1</c>: one part, no pins, no graphics, no description, no
/// implementations; only the designator and Comment registration objects Altium owns).
/// library.initialize accepts exactly that state as "initialized" and reports it as
/// <c>placeholder_component</c>; the first library-state apply that creates a symbol deletes it.
/// Anything else (another name, a pin, a line, a description, a model link) is user content.
/// </summary>
public static class SchLibPlaceholderCore
{
    public const string PlanReason = "Altium's default symbol in a new SchLib (replaced by the first created symbol)";
    private static readonly Regex DefaultName = new("^Component_[0-9]+$", RegexOptions.CultureInvariant);

    /// <summary>True for Altium's default symbol, given its name and the library-state spec
    /// (LibraryStateActions.SchSpec: description, part_count, implementations, primitives).</summary>
    public static bool IsPlaceholder(string? name, JsonObject? spec)
    {
        if (name is null || !DefaultName.IsMatch(name) || spec is null)
            return false;
        if ((spec["description"]?.GetValue<string>() ?? "").Length != 0)
            return false;
        if ((spec["part_count"]?.GetValue<int>() ?? 0) != 1)
            return false;
        if (spec["implementations"] is not JsonArray implementations || implementations.Count != 0)
            return false;
        if (spec["primitives"] is not JsonArray primitives)
            return false;
        foreach (var node in primitives)
        {
            var kind = node?["kind"]?.GetValue<string>();
            if (kind == "designator")
                continue;
            if (kind == "parameter" && string.Equals(node!["name"]?.GetValue<string>(), "Comment", StringComparison.OrdinalIgnoreCase))
                continue;
            return false;
        }
        return true;
    }

    /// <summary>Readback rule for a freshly initialized SchLib. <paramref name="components"/> is
    /// <c>[{name, spec}]</c>. Initialized = no component, or exactly Altium's placeholder (returned).</summary>
    public static (bool Initialized, string? Placeholder) Initialized(JsonArray components)
    {
        if (components.Count == 0)
            return (true, null);
        if (components.Count == 1 && components[0] is JsonObject only)
        {
            var name = only["name"]?.GetValue<string>();
            if (IsPlaceholder(name, only["spec"] as JsonObject))
                return (true, name);
        }
        return (false, null);
    }

    /// <summary>Plan rule: delete the native placeholder (no allow_delete, no approval) only when it was
    /// never managed (<paramref name="before"/> is null), it is the library's only native resource, and
    /// the desired state creates at least one symbol (AD26 refuses an empty SchLib, so it stays otherwise).</summary>
    public static bool ReplaceOnApply(JsonObject have, JsonObject? before, int nativeResourceCount, bool desiredCreatesSymbol)
        => before is null
           && nativeResourceCount == 1
           && desiredCreatesSymbol
           && have["kind"]?.GetValue<string>() == "symbol"
           && IsPlaceholder(have["name"]?.GetValue<string>(), have["spec"] as JsonObject);
}
