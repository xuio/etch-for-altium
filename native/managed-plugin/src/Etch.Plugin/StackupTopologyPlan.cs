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

    /// <summary>Which layers the native stack loses and gains to reach <paramref name="desired"/>.
    /// <paramref name="plane"/> marks internal-plane layers: removing one is refused (STACK-REFUSE1, ruling main 14:46:
    /// neither V7 RemoveFromStack nor a master-stack RemoveLayer survived save + reopen live).</summary>
    internal static Result Plan(NativeLayer[] native, int[] desired, int top, int bottom, Func<int, string[]> users, Func<int, bool>? plane = null)
    {
        RequireOrder(desired, top, bottom);
        var wanted = desired.ToHashSet();
        var removed = native.Where(layer => !wanted.Contains(layer.Id)).ToArray();
        foreach (var layer in removed)
        {
            if (layer.Id == top || layer.Id == bottom)
                throw new ApiException(409, "MANDATORY_COPPER_LAYER_REMOVAL", "Top and Bottom Layer cannot be removed.");
            var using_ = users(layer.Id);
            if (using_.Length > 0)
                throw new ApiException(409, "LAYER_IN_USE", InUseMessage(layer.Name, layer.Id, using_), new
                {
                    layer_id = layer.Id,
                    name = layer.Name,
                    objects = using_,
                    object_count = using_.Length
                });
            if (plane?.Invoke(layer.Id) == true)
                throw new ApiException(409, "LAYER_REMOVE_PLANE_UNSUPPORTED", PlaneUnsupportedMessage(layer.Name, layer.Id), new
                {
                    layer_id = layer.Id,
                    name = layer.Name,
                    fix = "remove the layer in Altium's Layer Stack Manager"
                });
        }
        var present = native.Select(layer => layer.Id).ToHashSet();
        return new(removed.Select(layer => layer.Id).ToArray(), desired.Where(id => !present.Contains(id)).ToArray());
    }

    /// <summary>One native object on a copper layer: its kind ("track", "via", "split-plane", ...), UniqueId and
    /// whether it is part of a polygon's fill (native InPolygon).</summary>
    internal sealed record LayerUser(string Kind, string Id, bool InPolygon = false);

    /// <summary>The objects that keep a layer in use, as sorted distinct "kind:id". Not users (H215): Altium's derived
    /// split plane (it exists for every internal plane and goes with it) and any polygon fill primitive (InPolygon:
    /// on a plane the split plane's "Polygon Track" pullback border and "Polygon Region"; on a signal layer the
    /// pour's fill, where the polygon itself is the user). Those are not selectable alone and have no UniqueId.</summary>
    internal static string[] Users(IEnumerable<LayerUser> objects)
        => objects.Where(user => user.Kind != "split-plane" && !user.InPolygon).Select(user => $"{user.Kind}:{user.Id}")
            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();

    /// <summary>One object that ties a net to a plane by net only (a via whose span crosses the plane, a through-hole
    /// pad): kind "via" or "pad". It has no object on the plane layer, so it never blocks the removal (ruling 14:01).</summary>
    internal sealed record PlaneTie(string Kind, string Net);

    /// <summary>What a plane removal drops (ruling main 14:01): the plane's own split planes (deleted with it, as net
    /// names, one per split plane, sorted) and per net of those split planes the vias/pads that lose their plane
    /// connection (only nets with any; sorted by net). Evidence for the plan warning LAYER_REMOVE_DROPS_PLANE_CONNECTIONS.</summary>
    internal sealed record PlaneRemoval(string[] SplitPlaneNets, (string Net, int Vias, int Pads)[] Connections);

    internal static PlaneRemoval Removal(IEnumerable<string> splitPlaneNets, IEnumerable<PlaneTie> ties)
    {
        var nets = splitPlaneNets.Select(net => net ?? "").Order(StringComparer.Ordinal).ToArray();
        var named = nets.Where(net => net.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var connections = ties.Where(tie => named.Contains(tie.Net ?? ""))
            .GroupBy(tie => named.First(net => net.Equals(tie.Net, StringComparison.OrdinalIgnoreCase)), StringComparer.Ordinal)
            .Select(group => (group.Key, group.Count(tie => tie.Kind == "via"), group.Count(tie => tie.Kind == "pad")))
            .Where(row => row.Item2 + row.Item3 > 0).OrderBy(row => row.Key, StringComparer.Ordinal).ToArray();
        return new(nets, connections);
    }

    /// <summary>The LAYER_REMOVE_DROPS_PLANE_CONNECTIONS message; DesignPlanCore and design_plan.py word it the same.</summary>
    internal static string DropsConnectionsMessage(string name, int id, IEnumerable<(string Net, int Vias, int Pads)> nets)
    {
        var rows = nets.ToArray();
        return $"Removing layer {name} (layer_id {id}) drops the plane connection of {rows.Length} net(s): {string.Join(", ", rows.Select(row => $"{row.Net} ({row.Vias} via(s), {row.Pads} pad(s))"))}.";
    }

    /// <summary>The LAYER_REMOVE_PLANE_UNSUPPORTED message; DesignPlanCore (plan blocker) and design_plan.py word it the same.</summary>
    internal static string PlaneUnsupportedMessage(string name, int id)
        => $"Removing internal plane layer {name} (layer_id {id}) is not supported through the API: Altium restores the plane on save + reopen; remove the layer in Altium's Layer Stack Manager.";

    /// <summary>The LAYER_IN_USE message; DesignPlanCore (plan blocker) and design_plan.py word it the same.</summary>
    internal static string InUseMessage(string name, int id, string[] users)
        => $"Layer {name} (layer_id {id}) is used by {users.Length} native object(s): {string.Join(", ", users)}; delete or move them first.";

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
