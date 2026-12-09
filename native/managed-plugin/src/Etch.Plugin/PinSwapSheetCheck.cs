using System;
using System.Collections.Generic;
using System.Linq;

namespace Etch.Plugin;

/// <summary>Sheet-readback check of the "pin" schematic update method (swaps whose Update Schematics runs with
/// PinSwapBy_Pin): Altium swaps the schematic pin objects of the swapped component. A changed pin is accepted only
/// when it belongs to a declared pin pair of the plan and the pair's change is exactly the swap: the two pin
/// identities (number, name, electrical type) are exchanged across the two pin positions (owner, part, location,
/// orientation, length unchanged per position), whether Altium relabels the objects in place or moves them.
/// Pure (no Altium types) so the exact rule runs in tests; every other pin change stays refused.</summary>
internal static class PinSwapSheetCheck
{
    internal sealed record PinFacts(string? OwnerUid, int PartId, string Number, string Name, string Electrical, string Geometry);

    internal sealed record DeclaredPair(string ComponentUid, int PartId, string Left, string Right);

    internal sealed record Outcome(HashSet<string> Allowed, List<string> Notes);

    internal static Outcome Evaluate(IReadOnlyDictionary<string, PinFacts> before, IReadOnlyDictionary<string, PinFacts> after, IEnumerable<DeclaredPair> pairs)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var notes = new List<string>();
        foreach (var pair in pairs)
        {
            var label = pair.ComponentUid + "/" + pair.PartId + ":" + pair.Left + "<->" + pair.Right;
            var left = Single(before, pair, pair.Left);
            var right = Single(before, pair, pair.Right);
            if (left is null || right is null)
            {
                notes.Add(label + ": declared pin not found exactly once on the sheet before the apply");
                continue;
            }
            if (!after.TryGetValue(left.Value.Key, out var leftAfter) || !after.TryGetValue(right.Value.Key, out var rightAfter))
            {
                notes.Add(label + ": declared pin object missing after the apply");
                continue;
            }
            var l = left.Value.Value;
            var r = right.Value.Value;
            var relabeled = Is(leftAfter, identity: r, position: l) && Is(rightAfter, identity: l, position: r);
            var moved = Is(leftAfter, identity: l, position: r) && Is(rightAfter, identity: r, position: l);
            if (relabeled || moved)
            {
                allowed.Add(left.Value.Key);
                allowed.Add(right.Value.Key);
                notes.Add(label + ": swapped (" + (relabeled ? "identities exchanged in place" : "pin objects exchanged positions") + ")");
            }
            else
                notes.Add(label + ": pin change is not the declared swap");
        }
        return new Outcome(allowed, notes);
    }

    private static bool Is(PinFacts value, PinFacts identity, PinFacts position) =>
        value.OwnerUid == position.OwnerUid && value.PartId == position.PartId && value.Geometry == position.Geometry
        && value.Number == identity.Number && value.Name == identity.Name && value.Electrical == identity.Electrical;

    private static KeyValuePair<string, PinFacts>? Single(IReadOnlyDictionary<string, PinFacts> pins, DeclaredPair pair, string number)
    {
        var matches = pins.Where(entry => string.Equals(entry.Value.OwnerUid, pair.ComponentUid, StringComparison.OrdinalIgnoreCase) && entry.Value.PartId == pair.PartId && entry.Value.Number == number).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
