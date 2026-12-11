namespace Etch.Plugin;

/// <summary>Pure plan for a <c>pcb.stackup.apply</c> layer-count change: which copper layers the native layer stack
/// loses and gains and the final order. Signal (mid) and internal-plane layers may be added or removed; Top and
/// Bottom stay first and last; a layer that still carries copper primitives is never removed. No Altium types, so
/// PluginCoreTests runs it offline; the caller supplies the enum values.</summary>
internal static class StackupTopologyPlan
{
    internal sealed record NativeLayer(int Id, string Name, int Primitives);
    internal sealed record DesiredLayer(int? Id, string Name);
    internal sealed record Result(int[] Order, int[] Remove, int[] Insert);

    internal static Result Plan(NativeLayer[] native, DesiredLayer[] desired, int top, int bottom, Func<int, bool> copper, Func<int, string?> kind)
    {
        if (desired.Length < 2)
            throw new ApiException(400, "LAYERS_REQUIRED", "A stackup needs at least Top and Bottom Layer.");
        var order = new int[desired.Length];
        for (var index = 0; index < desired.Length; index++)
        {
            var row = desired[index];
            var id = row.Id ?? native.FirstOrDefault(layer => layer.Name.Equals(row.Name, StringComparison.OrdinalIgnoreCase))?.Id
                ?? throw new ApiException(400, "STACKUP_LAYER_KIND_REQUIRED", $"Layer {index} ({row.Name}) is new: give its layer_kind (eV6_MidLayerN or eV6_InternalPlaneN).", new { index, name = row.Name });
            if (!copper(id))
                throw new ApiException(400, "STACKUP_LAYER_NOT_COPPER", $"Layer {index} ({row.Name}) is not a copper signal or internal-plane layer.", new { index, name = row.Name, layer_kind = kind(id) });
            order[index] = id;
        }
        var duplicate = order.GroupBy(id => id).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new ApiException(400, "STACKUP_DUPLICATE_LAYER", $"{kind(duplicate.Key)} appears more than once.", new { layer_kind = kind(duplicate.Key) });
        if (order[0] != top || order[^1] != bottom)
            throw new ApiException(409, "STACKUP_OUTER_LAYERS_FIXED", "Top Layer must stay first and Bottom Layer last.", new { first = kind(order[0]), last = kind(order[^1]) });
        var wanted = order.ToHashSet();
        var removed = native.Where(layer => !wanted.Contains(layer.Id)).ToArray();
        var busy = removed.Where(layer => layer.Primitives > 0).ToArray();
        if (busy.Length > 0)
            throw new ApiException(409, "STACKUP_LAYER_HAS_COPPER", $"Cannot remove {busy[0].Name}: {busy[0].Primitives} copper primitive(s) sit on it.", new
            {
                layer = busy[0].Name,
                primitives = busy[0].Primitives,
                layers = busy.Select(layer => new { name = layer.Name, layer_kind = kind(layer.Id), primitives = layer.Primitives }).ToArray()
            });
        var present = native.Select(layer => layer.Id).ToHashSet();
        return new(order, removed.Select(layer => layer.Id).ToArray(), order.Where(id => !present.Contains(id)).ToArray());
    }
}
