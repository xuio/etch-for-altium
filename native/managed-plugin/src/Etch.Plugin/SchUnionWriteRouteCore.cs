using System;
using System.Collections.Generic;

namespace Etch.Plugin;

// Picks the typed UnionIndex setter for one native schematic object (schematic.unions.apply, gap S14).
// The SDK iterator hands out COM RCWs (System.__ComObject on 26.12.2.9), so a class cast alone never
// matches live; the caller lists typed interface/class tests in order and the first binder that answers
// wins. A binder that fails with "interface not supported" counts as no match; any other error propagates.
// No reflection, no Altium types here, so tools/AltiumCastTests exercises it with __ComObject-shaped fakes.
internal static class SchUnionWriteRouteCore
{
    internal sealed record Route(string Name, Func<object, Action<int>?> Bind);

    internal sealed record Binding(string Route, Action<int> Set);

    internal static Binding? Resolve(object native, IReadOnlyList<Route> routes)
    {
        foreach (var route in routes)
        {
            Action<int>? set;
            try { set = route.Bind(native); }
            catch (Exception error) when (AltiumKindMatch.IsOtherKind(error)) { set = null; }
            if (set is not null)
                return new Binding(route.Name, set);
        }
        return null;
    }
}
