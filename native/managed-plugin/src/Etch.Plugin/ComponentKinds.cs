using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>
/// The component type of a footprint or symbol (Altium's "Component Type": Standard, Net Tie, Jumper, ...) as the
/// library IR writes it: a token in <c>spec.component_kind</c>, left out for <c>standard</c>, so a library without
/// net ties or jumpers hashes exactly as before. Each token maps to a <c>TComponentKind</c> member by name, resolved
/// against the running Altium (<see cref="AltiumEnum"/>).
/// </summary>
internal static class ComponentKinds
{
    internal const string Field = "component_kind";
    internal const string Default = "standard";

    internal static readonly IReadOnlyDictionary<string, string> Members = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["standard"] = "eComponentKind_Standard",
        ["mechanical"] = "eComponentKind_Mechanical",
        ["graphical"] = "eComponentKind_Graphical",
        ["net_tie_bom"] = "eComponentKind_NetTie_BOM",
        ["net_tie"] = "eComponentKind_NetTie_NoBOM",
        ["standard_no_bom"] = "eComponentKind_Standard_NoBOM",
        ["jumper"] = "eComponentKind_Jumper",
    };

    /// <summary>The token for an Altium member name, or null for a member etch does not know.</summary>
    internal static string? TokenOf(string? member)
    {
        if (member is null)
            return null;
        foreach (var pair in Members)
            if (string.Equals(pair.Value, member, StringComparison.Ordinal))
                return pair.Key;
        return null;
    }

    /// <summary>The token a spec or operation asks for (<c>standard</c> when the field is left out).</summary>
    internal static string Requested(JsonElement value)
    {
        if (!value.TryGetProperty(Field, out var kind))
            return Default;
        var token = kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
        if (token is null || !Members.ContainsKey(token))
            throw new ApiException(422, "COMPONENT_KIND_INVALID", $"{Field} must be one of {string.Join(", ", Members.Keys)}", new { value = kind.ToString() });
        return token;
    }

    /// <summary>Copies a non-standard <c>component_kind</c> from a codec header into a spec.</summary>
    internal static void CopyInto(JsonObject header, JsonObject spec)
    {
        if (header[Field] is JsonValue value && value.TryGetValue<string>(out var token) && token != Default)
            spec[Field] = token;
    }

    /// <summary>The footprint's component type token (<c>standard</c> included).</summary>
    internal static string Token(PCB.IPCB_LibComponent component)
    {
        var raw = ((RT_PCB.IPCB_LibComponent)(object)component).GetState_ComponentKind();
        var member = AltiumEnum.NameOf(raw);
        return TokenOf(member) ?? throw Unknown(member, Convert.ToInt32(raw));
    }

    /// <summary>A placed PCB component's component type token (<c>standard</c> included).</summary>
    internal static string Token(PCB.IPCB_Component component)
    {
        var raw = component.Internal_GetState_ComponentKind();
        var member = AltiumEnum.KindName<RT_Workspace.TComponentKind>(raw);
        return TokenOf(member) ?? throw Unknown(member, raw);
    }

    /// <summary>A compiled schematic part's component type token, or null when Altium reports a type etch does not
    /// know (read-only reporting never fails on it).</summary>
    internal static string? TokenOrNull(EDP.IPart part)
    {
        try { return TokenOf(AltiumEnum.KindName<RT_Workspace.TComponentKind>(part.Internal_DM_ComponentKind())); }
        catch (COMException) { return null; }
    }

    /// <summary>Adds the footprint's component type to a codec header (left out when standard).</summary>
    internal static void Observe(PCB.IPCB_LibComponent component, JsonObject header)
    {
        var token = Token(component);
        if (token != Default)
            header[Field] = token;
    }

    /// <summary>The symbol's component type token (<c>standard</c> included).</summary>
    internal static string Token(SCH.ISch_Component component)
    {
        var raw = component.Internal_GetState_ComponentKind();
        var member = AltiumEnum.KindName<RT_Workspace.TComponentKind>(raw);
        return TokenOf(member) ?? throw Unknown(member, raw);
    }

    /// <summary>Adds the symbol's component type to a codec header (left out when standard).</summary>
    internal static void Observe(SCH.ISch_Component component, JsonObject header)
    {
        var raw = component.Internal_GetState_ComponentKind();
        Put(header, AltiumEnum.KindName<RT_Workspace.TComponentKind>(raw), raw);
    }

    private static void Put(JsonObject header, string? member, int raw)
    {
        var token = TokenOf(member) ?? throw Unknown(member, raw);
        if (token != Default)
            header[Field] = token;
    }

    private static ApiException Unknown(string? member, int raw)
        => new(422, "COMPONENT_KIND_UNKNOWN", "the component type read from Altium is not one etch knows", new { member, value = raw });

    internal static void Apply(PCB.IPCB_LibComponent component, string token)
        => ((RT_PCB.IPCB_LibComponent)(object)component).SetState_ComponentKind(Value(token));

    internal static void Apply(PCB.IPCB_Component component, string token)
        => ((RT_PCB.IPCB_Component)(object)component).SetState_ComponentKind(Value(token));

    internal static void Apply(SCH.ISch_Component component, string token)
        => component.SetState_ComponentKind(Convert.ToInt32(Value(token)));

    private static RT_Workspace.TComponentKind Value(string token) => token switch
    {
        // Literal member names so the surface manifest records each one (AltiumEnum contract).
        "standard" => AltiumEnum.Value<RT_Workspace.TComponentKind>("eComponentKind_Standard"),
        "mechanical" => AltiumEnum.Value<RT_Workspace.TComponentKind>("eComponentKind_Mechanical"),
        "graphical" => AltiumEnum.Value<RT_Workspace.TComponentKind>("eComponentKind_Graphical"),
        "net_tie_bom" => AltiumEnum.Value<RT_Workspace.TComponentKind>("eComponentKind_NetTie_BOM"),
        "net_tie" => AltiumEnum.Value<RT_Workspace.TComponentKind>("eComponentKind_NetTie_NoBOM"),
        "standard_no_bom" => AltiumEnum.Value<RT_Workspace.TComponentKind>("eComponentKind_Standard_NoBOM"),
        "jumper" => AltiumEnum.Value<RT_Workspace.TComponentKind>("eComponentKind_Jumper"),
        _ => throw new ApiException(422, "COMPONENT_KIND_INVALID", $"{Field} must be one of {string.Join(", ", Members.Keys)}", new { value = token })
    };
}
