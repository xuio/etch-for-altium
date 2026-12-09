using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Board-wide pad ownership rows of <c>design.annotation_swap.inspect</c> (<c>pcb_pad_owner_readback</c>), built from
/// one board walk (host-independent core of the plugin's <c>AnnotationSwapActions.PcbPadOwnerRows</c>).
/// The former native route walked the whole board once per component and asked every component about every board pad
/// (components x board objects native calls; 24 min on a 1046-component board). This core takes one snapshot per
/// component and pad, where the host has already resolved each pad's owner (<c>IPCB_Pad.Component</c>) and asked that
/// owner once whether <c>Internal_Getstate_PadByName(pad name)</c> is this pad. The rows and their order are the same as
/// the per-component scan: components ordered by stable source id (stable over board order), each followed by its
/// owned pads ordered by pad unique id, then the unowned pads in board order, then one stable sort by kind and id.
/// The host uses this only when pad and component unique ids are non-empty and unique and every pad owner is a board
/// component; otherwise it keeps the per-component scan.
/// </summary>
public static class AnnotationSwapPadOwnerCore
{
    public const string OwnershipAuthority = "native IPCB_Component.Internal_Getstate_PadByName identity";
    public const string SwapMetadataAuthority = "native IPCB_Pad swap-ID and owner-part state";
    public const string NoOwnerAuthority = "native component group and pad-name ownership lookups returned no owner";

    public sealed record Component(string UniqueId, string SourceUniqueId, string SourceDesignator, string Designator, int UnionIndex)
    {
        public string StableSourceUid => SourceUniqueId.Trim().TrimStart('\\');
    }

    /// <summary>One board pad. <paramref name="OwnerIndex"/> indexes the component list (-1 = free pad);
    /// <paramref name="OwnerMatches"/> = the owner's PadByName(pad name) is this pad.</summary>
    public sealed record Pad(string UniqueId, string Name, string Net, bool Locked, int UnionIndex, int OwnerPartId, string SwapIdPad, string SwapIdPart, string SwappedPadName, int OwnerIndex, bool OwnerMatches);

    /// <summary>True when the snapshot satisfies the identity preconditions of the single-walk route.</summary>
    public static bool SingleWalkEligible(IReadOnlyList<Component> components, IReadOnlyList<Pad> pads)
    {
        var componentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in components)
            if (component.UniqueId.Length == 0 || !componentIds.Add(component.UniqueId))
                return false;
        var padIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pad in pads)
            if (pad.UniqueId.Length == 0 || !padIds.Add(pad.UniqueId) || pad.OwnerIndex < -1 || pad.OwnerIndex >= components.Count)
                return false;
        return true;
    }

    /// <summary>Rows from the single-walk snapshot (components and pads in board iteration order).</summary>
    public static JsonArray Rows(IReadOnlyList<Component> components, IReadOnlyList<Pad> pads, IReadOnlySet<string> routedNets)
    {
        var owned = new List<Pad>[components.Count];
        for (var index = 0; index < components.Count; index++)
            owned[index] = [];
        foreach (var pad in pads)
            if (pad.OwnerIndex >= 0 && pad.OwnerMatches)
                owned[pad.OwnerIndex].Add(pad);
        var rows = new List<JsonObject>(components.Count + pads.Count);
        var ownedPadIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var index in Enumerable.Range(0, components.Count).OrderBy(index => components[index].StableSourceUid, StringComparer.Ordinal))
        {
            var component = components[index];
            rows.Add(ComponentRow(component));
            foreach (var pad in owned[index].OrderBy(pad => pad.UniqueId, StringComparer.Ordinal))
            {
                ownedPadIds.Add(pad.UniqueId);
                rows.Add(PadRow(pad, component, routedNets));
            }
        }
        foreach (var pad in pads)
            if (!ownedPadIds.Contains(pad.UniqueId))
                rows.Add(PadRow(pad, null, routedNets));
        return Sorted(rows);
    }

    /// <summary>The former per-component scan over the same snapshot, kept as the equivalence reference:
    /// for every component (stable source id order) every board pad is tested with <paramref name="padByName"/>
    /// (component index, pad name) -> pad index or null, exactly as the native route did.</summary>
    public static JsonArray ReferenceRows(IReadOnlyList<Component> components, IReadOnlyList<Pad> pads, IReadOnlySet<string> routedNets, Func<int, string, int?> padByName)
    {
        var rows = new List<JsonObject>();
        var ownedPadIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var index in Enumerable.Range(0, components.Count).OrderBy(index => components[index].StableSourceUid, StringComparer.Ordinal))
        {
            var component = components[index];
            rows.Add(ComponentRow(component));
            var componentPads = pads.Where(pad => padByName(index, pad.Name) is int candidate && (ReferenceEquals(pads[candidate], pad) || (pads[candidate].UniqueId.Length > 0 && pads[candidate].UniqueId.Equals(pad.UniqueId, StringComparison.OrdinalIgnoreCase)))).OrderBy(pad => pad.UniqueId, StringComparer.Ordinal);
            foreach (var pad in componentPads)
            {
                ownedPadIds.Add(pad.UniqueId);
                rows.Add(PadRow(pad, component, routedNets));
            }
        }
        foreach (var pad in pads)
            if (!ownedPadIds.Contains(pad.UniqueId))
                rows.Add(PadRow(pad, null, routedNets));
        return Sorted(rows);
    }

    /// <summary>Synthetic board for the equivalence/time self-test: components with numbered and lettered pads, a duplicate
    /// pad name inside some components (PadByName returns the first), free pads, shared source ids and routed nets.</summary>
    public static JsonObject SelfTest(int componentCount, int padsPerComponent, int seed)
    {
        var random = new Random(seed);
        var components = new List<Component>();
        var pads = new List<Pad>();
        var byName = new Dictionary<(int, string), int>();
        for (var c = 0; c < componentCount; c++)
        {
            var source = c % 97 == 0 ? "\\SHARED" + (c % 3) : "\\" + random.Next().ToString("X8") + c;
            components.Add(new Component("CU" + random.Next().ToString("X8") + c, source, "D" + c, "D" + c, c % 5 == 0 ? 1 : 0));
        }
        var order = new List<Pad>();
        for (var c = 0; c < componentCount; c++)
            for (var p = 0; p < padsPerComponent + (c % 11 == 0 ? 1 : 0); p++)
            {
                var name = p == padsPerComponent ? "1" : (c % 4 == 0 ? "A" : "") + (p + 1);
                order.Add(new Pad("PU" + random.Next().ToString("X8") + "-" + c + "-" + p, name, random.Next(4) == 0 ? "" : "N" + random.Next(componentCount), p % 7 == 0, 0, p % 3, p % 2 == 0 ? "S" + p : "", "", "", c, false));
            }
        for (var f = 0; f < componentCount / 10; f++)
            order.Add(new Pad("FU" + random.Next().ToString("X8") + "-" + f, "F" + f, "N" + random.Next(componentCount), false, 0, 0, "", "", "", -1, false));
        // Board iteration order is not grouped by component.
        foreach (var pad in order.OrderBy(_ => random.Next()))
        {
            var index = pads.Count;
            var first = pad.OwnerIndex >= 0 && byName.TryAdd((pad.OwnerIndex, pad.Name), index);
            pads.Add(pad with { OwnerMatches = first });
        }
        var routed = new HashSet<string>(Enumerable.Range(0, componentCount).Where(n => n % 3 == 0).Select(n => "n" + n), StringComparer.OrdinalIgnoreCase);
        var watch = Stopwatch.StartNew();
        var eligible = SingleWalkEligible(components, pads);
        var fast = Rows(components, pads, routed).ToJsonString();
        var fastMs = watch.Elapsed.TotalMilliseconds;
        var repeat = Rows(components, pads, routed).ToJsonString();
        watch.Restart();
        var reference = ReferenceRows(components, pads, routed, (component, name) => byName.TryGetValue((component, name), out var hit) ? hit : null).ToJsonString();
        var referenceMs = watch.Elapsed.TotalMilliseconds;
        return new JsonObject
        {
            ["components"] = components.Count,
            ["pads"] = pads.Count,
            ["eligible"] = eligible,
            ["identical"] = fast == reference,
            ["repeat_identical"] = fast == repeat,
            ["row_count"] = JsonNode.Parse(fast)!.AsArray().Count,
            ["single_walk_ms"] = Math.Round(fastMs, 1),
            ["reference_ms"] = Math.Round(referenceMs, 1),
        };
    }

    private static JsonObject ComponentRow(Component component) => new() { { "kind", "component" }, { "unique_id", component.UniqueId }, { "source_unique_id", component.SourceUniqueId }, { "designator", component.Designator }, { "union_index", component.UnionIndex } };

    private static JsonObject PadRow(Pad pad, Component? owner, IReadOnlySet<string> routedNets)
    {
        var row = new JsonObject { { "kind", "pad" }, { "pad_unique_id", pad.UniqueId }, { "pad_name", pad.Name }, { "net", pad.Net }, { "routed_or_plane_connected", pad.Net.Length > 0 && routedNets.Contains(pad.Net) }, { "locked", pad.Locked }, { "pad_union_index", pad.UnionIndex }, { "owner_part_id", pad.OwnerPartId }, { "swap_id_pad", pad.SwapIdPad }, { "swap_id_part", pad.SwapIdPart }, { "swapped_pad_name", pad.SwappedPadName } };
        row["owner_unique_id"] = owner?.UniqueId ?? "";
        row["owner_source_unique_id"] = owner?.SourceUniqueId ?? "";
        row["owner_source_designator"] = owner?.SourceDesignator ?? "";
        row["owner_designator"] = owner?.Designator ?? "";
        row["owner_union_index"] = owner?.UnionIndex ?? -1;
        row["ownership_authority"] = owner is null ? NoOwnerAuthority : OwnershipAuthority;
        row["swap_metadata_authority"] = SwapMetadataAuthority;
        return row;
    }

    private static JsonArray Sorted(List<JsonObject> rows) => new(rows.OrderBy(row => row["kind"]!.GetValue<string>(), StringComparer.Ordinal).ThenBy(row => row["unique_id"]?.GetValue<string>() ?? row["pad_unique_id"]?.GetValue<string>() ?? "", StringComparer.Ordinal).Select(row => (JsonNode?)row).ToArray());
}
