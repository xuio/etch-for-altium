namespace Etch.Plugin;

/// <summary>The one rule set for a native copper layer-count change, shared by <c>design.pcb.apply</c> and
/// <c>pcb.stackup.apply</c> (PcbStackTopology executes it). Signal (mid) and internal-plane layers may be added or
/// removed; Top and Bottom stay first and last; a layer native primitives still use is never removed. No Altium
/// types, so PluginCoreTests runs it offline; the caller supplies the enum values.</summary>
internal static class StackupTopologyPlan
{
    internal sealed record NativeLayer(int Id, string Name);
    internal sealed record DesiredLayer(int? Id, string Name);
    internal sealed record Result(int[] Remove, int[] Insert);

    /// <summary>Desired copper order: unique ids, Top first, Bottom last.</summary>
    internal static void RequireOrder(int[] desired, int top, int bottom)
    {
        if (desired.Length < 2)
            throw new ApiException(422, "LAYER_STACK_TOO_SMALL", "A physical stack requires at least Top and Bottom Layer.");
        if (desired.Distinct().Count() != desired.Length)
            throw new ApiException(422, "DUPLICATE_LAYER_ID", "Layer IDs must be unique.");
        if (desired[0] != top || desired[^1] != bottom)
            throw new ApiException(422, "LAYER_STACK_BOUNDARIES_INVALID", "Top Layer must be first and Bottom Layer last.");
    }

    /// <summary>Which layers the native stack loses and gains to reach <paramref name="desired"/>.</summary>
    internal static Result Plan(NativeLayer[] native, int[] desired, int top, int bottom, Func<int, bool> usedByPrims)
    {
        RequireOrder(desired, top, bottom);
        var wanted = desired.ToHashSet();
        var removed = native.Where(layer => !wanted.Contains(layer.Id)).ToArray();
        foreach (var layer in removed)
        {
            if (layer.Id == top || layer.Id == bottom)
                throw new ApiException(409, "MANDATORY_COPPER_LAYER_REMOVAL", "Top and Bottom Layer cannot be removed.");
            if (usedByPrims(layer.Id))
                throw new ApiException(409, "LAYER_IN_USE", "Cannot remove a layer used by native primitives.", new
                {
                    layer_id = layer.Id,
                    name = layer.Name
                });
        }
        var present = native.Select(layer => layer.Id).ToHashSet();
        return new(removed.Select(layer => layer.Id).ToArray(), desired.Where(id => !present.Contains(id)).ToArray());
    }

    /// <summary>pcb.stackup.apply rows -> layer ids: a row names its layer by layer_kind/layer_id, or by the name
    /// of a layer the board already has; a new layer needs its kind, and only copper layers belong in the stack.</summary>
    internal static int[] Resolve(DesiredLayer[] rows, NativeLayer[] native, Func<int, bool> copper, Func<int, string?> kind)
    {
        var ids = new int[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            var id = row.Id ?? native.FirstOrDefault(layer => layer.Name.Equals(row.Name, StringComparison.OrdinalIgnoreCase))?.Id
                ?? throw new ApiException(400, "STACKUP_LAYER_KIND_REQUIRED", $"Layer {index} ({row.Name}) is new: give its layer_kind (eV6_MidLayerN or eV6_InternalPlaneN).", new { index, name = row.Name });
            if (!copper(id))
                throw new ApiException(400, "STACKUP_LAYER_NOT_COPPER", $"Layer {index} ({row.Name}) is not a copper signal or internal-plane layer.", new { index, name = row.Name, layer_kind = kind(id) });
            ids[index] = id;
        }
        return ids;
    }

    /// <summary>Stackup length readback check (copper thickness, dielectric height, any writer-checked length). AD26
    /// stores lengths as internal coordinates (2.54 nm steps), so 35000 nm reads back as 35001 nm. The request is
    /// converted to the native grid the same way the writer does (<paramref name="toNativeNm"/>: nm -> coord -> nm),
    /// then compared exactly: the source keeps the design intent, and a real difference (35010 vs 35001) still fails.</summary>
    internal static bool LengthMatches(long requestedNm, long readbackNm, Func<long, long> toNativeNm)
        => toNativeNm(requestedNm) == readbackNm;
}
