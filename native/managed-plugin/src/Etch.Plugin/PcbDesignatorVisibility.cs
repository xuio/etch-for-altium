using System.Text.Json;

namespace Etch.Plugin;

/// <summary>H187 native side of <see cref="DesignatorVisibilityCore"/>: reads IPCB_Component.GetState_NameOn and
/// writes SetState_NameOn inside BeginModify/EndModify (public AD26 PCB API, no file edits). Callers save, close,
/// reopen and read back through their own transaction.</summary>
internal static class PcbDesignatorVisibility
{
    internal static PCB.IPCB_Component[] Components(PCB.IPCB_Board board) =>
        [.. PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>()];

    internal static string Designator(PCB.IPCB_Component component) => PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "";

    /// <summary>Stable key of a component for before/after snapshots around a native create (UniqueID, else designator).</summary>
    internal static string Key(PCB.IPCB_Component component)
    {
        var id = component.GetState_UniqueId();
        return string.IsNullOrEmpty(id) ? "designator:" + Designator(component) : "uid:" + id;
    }

    internal static string[] Keys(PCB.IPCB_Board board) => [.. Components(board).Select(Key)];

    /// <summary>Optional per-call opt-in <c>show_designators</c> (bool); absent = hidden (H187).</summary>
    internal static bool? ShowParameter(JsonElement parameters)
    {
        if (!parameters.TryGetProperty(DesignatorVisibilityCore.ShowParameter, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ApiException(400, "INVALID_FIELD_TYPE", "show_designators must be true or false.")
        };
    }

    /// <summary>Sets every given component's designator visibility; returns how many changed.</summary>
    internal static int Apply(IEnumerable<PCB.IPCB_Component> components, bool visible)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var changed = 0;
        server.PreProcess();
        try
        {
            foreach (var component in components)
            {
                if (component.GetState_NameOn() == visible)
                    continue;
                component.BeginModify();
                component.SetState_NameOn(visible);
                component.EndModify();
                ((PCB.IPCB_Primitive)component).GraphicallyInvalidate();
                changed++;
            }
        }
        finally { server.PostProcess(); }
        return changed;
    }

    /// <summary>After a native create (ECO): the components whose key was not in <paramref name="before"/> get the
    /// placement default; returns their designators and the changed count.</summary>
    internal static (string[] Designators, int Changed) HideAdded(PCB.IPCB_Board board, IEnumerable<string> before, bool? show)
    {
        var all = Components(board);
        var added = DesignatorVisibilityCore.Added(before, all.Select(Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = all.Where(value => added.Contains(Key(value))).ToArray();
        return ([.. targets.Select(Designator).Order(StringComparer.Ordinal)], Apply(targets, DesignatorVisibilityCore.PlacedVisible(show)));
    }

    /// <summary>pcb.silkscreen designator_visibility rows; 404 when a named component is missing.</summary>
    internal static DesignatorVisibilityCore.Row[] Rows(PCB.IPCB_Board board, HashSet<string>? targets, bool desired)
    {
        var rows = DesignatorVisibilityCore.Plan(Components(board).Select(value => (Designator(value), value.GetState_NameOn())), targets, desired, out var missing);
        if (missing.Length > 0)
            throw new ApiException(404, "TARGET_COMPONENT_NOT_FOUND", string.Join(",", missing), new { missing });
        return rows;
    }
}
