using System;
using System.Collections.Generic;
using System.Linq;

namespace Etch.Plugin;

/// <summary>Decision H187: PCB component designators are hidden by default wherever etch creates or places PCB
/// components (pcb.eco_from_schematic, design.snippet.place.apply, design.pcb.apply overlays). A call opts in with
/// <c>show_designators: true</c> (design.pcb: <c>overlay.designator.visible: true</c>). Existing components are
/// hidden or shown with <c>pcb.silkscreen.plan/apply designator_visibility</c> (all, or the <c>components</c> list).
/// Altium-free: the plugin feeds native <c>IPCB_Component.GetState_NameOn</c> values in and writes
/// <c>SetState_NameOn</c> from the rows. Schematic designators are not affected (H185).</summary>
internal static class DesignatorVisibilityCore
{
    internal const string ShowParameter = "show_designators";
    internal const string VisibilityParameter = "designator_visibility";
    internal static readonly string[] Allowed = ["hidden", "shown"];

    /// <summary>Visibility for a component etch creates or places: hidden unless the call opts in.</summary>
    internal static bool PlacedVisible(bool? showDesignators) => showDesignators ?? false;

    /// <summary>pcb.room overlay default when <c>visible</c> is omitted: the designator follows <c>show_designators</c>
    /// (H188: the bridge fills it from the drawing profile's <c>board.designator.visible</c>; absent = hidden), the
    /// comment is shown. pcb.room.apply and pcb.room.verify take the same parameter, so they agree.</summary>
    internal static bool OverlayDefault(string text, bool? showDesignators) => text != "designator" || PlacedVisible(showDesignators);

    /// <summary>null when absent; (null, false) for an unknown value.</summary>
    internal static (bool? Visible, bool Valid) Parse(string? value) => value switch
    {
        null => (null, true),
        "hidden" => (false, true),
        "shown" => (true, true),
        _ => (null, false)
    };

    /// <summary>Keys present after a native create that were not there before (new components), in input order.</summary>
    internal static string[] Added(IEnumerable<string> before, IEnumerable<string> after)
    {
        var known = new HashSet<string>(before, StringComparer.OrdinalIgnoreCase);
        return [.. after.Where(key => !known.Contains(key)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    internal sealed record Row(string Designator, bool Current, bool Desired, string Op);

    /// <summary>One row per targeted component (all when <paramref name="targets"/> is null), sorted by designator;
    /// <paramref name="missing"/> lists targets that name no component.</summary>
    internal static Row[] Plan(IEnumerable<(string Designator, bool Visible)> components, IReadOnlyCollection<string>? targets, bool desired, out string[] missing)
    {
        var all = components.ToArray();
        var names = new HashSet<string>(all.Select(value => value.Designator), StringComparer.OrdinalIgnoreCase);
        var wanted = targets is null ? null : new HashSet<string>(targets, StringComparer.OrdinalIgnoreCase);
        missing = wanted is null ? [] : [.. wanted.Where(name => !names.Contains(name)).Order(StringComparer.Ordinal)];
        return [.. all.Where(value => wanted is null || wanted.Contains(value.Designator))
            .OrderBy(value => value.Designator, StringComparer.Ordinal)
            .Select(value => new Row(value.Designator, value.Visible, desired, value.Visible == desired ? "noop" : desired ? "show" : "hide"))];
    }
}
