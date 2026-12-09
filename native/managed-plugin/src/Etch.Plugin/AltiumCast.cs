namespace Etch.Plugin;

/// <summary>
/// Kind-checked casts for Altium objects. Altium's COM objects answer every .NET type test (<c>is</c>, <c>as</c>,
/// type patterns) with "yes", whatever the object really is. Only a later member call on the wrong kind fails, with
/// a COM error "Interface not supported". So a type test cannot tell a pad from a track or a parameter from a pin.
/// These helpers read Altium's own object id first and cast only when the kind matches; otherwise they return null
/// or false, which is what the type test was meant to do. tests/test_altium_type_tests.py bans new unguarded type
/// tests on Altium interfaces.
/// </summary>
internal static class AltiumCast
{
    internal static string? SchKind(SCH.ISch_BasicContainer? value) =>
        value is null ? null : AltiumKinds.SchObject(value.Internal_GetState_ObjectId());

    internal static string? PcbKind(PCB.IPCB_Primitive? value) =>
        value is null ? null : AltiumKinds.PcbObject(value.Internal_GetState_ObjectID());

    internal static string? TemplateKind(PCB.IPCB_PadViaTemplate? value) =>
        value is null ? null : AltiumKinds.PcbObject(value.Internal_GetState_ObjectID());

    /// <summary>True when the schematic object is one of <paramref name="kinds"/> (<c>SCH.TObjectId</c> names).</summary>
    internal static bool IsSch(SCH.ISch_BasicContainer? value, params string[] kinds) => AltiumKindMatch.Matches(SchKind(value), kinds);

    /// <summary>True when the PCB object is one of <paramref name="kinds"/> (<c>PCB.TObjectId</c> names).</summary>
    internal static bool IsPcb(PCB.IPCB_Primitive? value, params string[] kinds) => AltiumKindMatch.Matches(PcbKind(value), kinds);

    /// <summary>The object as <typeparamref name="T"/> when its schematic kind is one of <paramref name="kinds"/>, else null.</summary>
    internal static T? Sch<T>(SCH.ISch_BasicContainer? value, params string[] kinds) where T : class =>
        IsSch(value, kinds) ? (T)(object)value! : null;

    /// <summary>The object as <typeparamref name="T"/> when its PCB kind is one of <paramref name="kinds"/>, else null.</summary>
    internal static T? Pcb<T>(PCB.IPCB_Primitive? value, params string[] kinds) where T : class =>
        IsPcb(value, kinds) ? (T)(object)value! : null;

    /// <summary>The design rule as <typeparamref name="T"/> when its rule kind is <paramref name="kind"/>,
    /// else null. Every rule has the object id eRuleObject, so the rule kind is what tells the rule interfaces apart.</summary>
    internal static T? Rule<T>(PCB.IPCB_Rule? value, PCB.TRuleKind kind) where T : class =>
        value is not null && PCB.IPCB_RuleHelper.GetState_RuleKind(value) == kind ? (T)(object)value : null;

    /// <summary>A pad/via library template as a via template, or null for a pad template.</summary>
    internal static PCB.IPCB_ViaTemplate? ViaTemplate(PCB.IPCB_PadViaTemplate? value) =>
        AltiumKindMatch.Matches(TemplateKind(value), ["eViaObject"]) ? (PCB.IPCB_ViaTemplate)(object)value! : null;

    /// <summary>
    /// For objects without an object id (data-model objects): runs a typed read that starts with a hard cast and reports
    /// false when the cast or Altium says the object is of another kind. Other errors propagate.
    /// </summary>
    internal static bool TryTyped(Action read)
    {
        try
        {
            read();
            return true;
        }
        catch (Exception error) when (AltiumKindMatch.IsOtherKind(error))
        {
            return false;
        }
    }
}
