namespace Etch.Plugin;

/// <summary>Native copper layer-count change, shared by design.pcb.apply and pcb.stackup.apply. Decisions come from
/// StackupTopologyPlan; this class only reads the AD26 typed layer stack and runs IPCB_LayerStack_V7Helper
/// RemoveFromStack / InsertLayer / InsertInStackBelow. Call inside PCBServer PreProcess/PostProcess.</summary>
internal static class PcbStackTopology
{
    internal static int Top => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer");
    internal static int Bottom => (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");

    /// <summary>The plan for <paramref name="desired"/> against the board as it is now (no mutation).</summary>
    internal static StackupTopologyPlan.Result Plan(PCB.IPCB_Board board, int[] desired)
    {
        var layers = NativeLayers(Stack(board));
        var byId = layers.ToDictionary(LayerId);
        Dictionary<string, string[]>? census = null;
        return StackupTopologyPlan.Plan(layers.Select(layer => new StackupTopologyPlan.NativeLayer(LayerId(layer), Name(layer))).ToArray(),
            desired, Top, Bottom, id => (census ??= Users(board)).TryGetValue(Name(byId[id]), out var users) ? users : []);
    }

    /// <summary>Per copper layer name: the native objects that keep it in use (StackupTopologyPlan.Users form,
    /// "kind:unique_id"). An object counts on the layer it sits on; a via also on its start and stop layer (blind or
    /// buried). Altium's derived split plane and polygon fill primitives (InPolygon, e.g. the split plane's pullback
    /// border tracks and fill region) are dropped (H215: GetState_UsedByPrims counted them, so no plane could ever be
    /// removed). Shared by the apply check and the pull census (layer_users).</summary>
    internal static Dictionary<string, string[]> Users(PCB.IPCB_Board board)
    {
        var found = new Dictionary<string, List<StackupTopologyPlan.LayerUser>>(StringComparer.OrdinalIgnoreCase);
        void Add(string? layer, StackupTopologyPlan.LayerUser user)
        {
            if (string.IsNullOrEmpty(layer))
                return;
            if (!found.TryGetValue(layer, out var list))
                found[layer] = list = [];
            list.Add(user);
        }
        foreach (var value in PcbTopologyActions.Objects(board))
        {
            var objectId = value.Internal_GetState_ObjectID();
            var user = new StackupTopologyPlan.LayerUser(UserKind(AltiumEnum.NameOf((PCB.TObjectId)objectId) ?? objectId.ToString()), value.GetState_UniqueId() ?? "", value.GetState_InPolygon());
            if (objectId == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject") && value is PCB.IPCB_Via via)
            {
                Add(RoomActions.ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(via)), user);
                Add(RoomActions.ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(via)), user);
                continue;
            }
            Add(RoomActions.LayerName(board, value), user);
        }
        return found.ToDictionary(pair => pair.Key, pair => StackupTopologyPlan.Users(pair.Value), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>What removing internal plane <paramref name="layerName"/> drops (StackupTopologyPlan.Removal): its split
    /// planes' nets, and the vias whose span crosses the plane and the through-hole (Multi-Layer) pads on those nets.
    /// Pull evidence for the plan warning LAYER_REMOVE_DROPS_PLANE_CONNECTIONS; null when the layer has no split plane.</summary>
    internal static StackupTopologyPlan.PlaneRemoval? Removal(PCB.IPCB_Board board, string layerName)
    {
        var planes = PcbTopologyActions.PlaneRegions(board, layerName);
        if (planes.Length == 0)
            return null;
        var order = NativeLayers(Stack(board)).Select(Name).ToList();
        int Index(string? name) => name is null ? -1 : order.FindIndex(value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
        var at = Index(layerName);
        var via = (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject");
        var pad = (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject");
        var ties = new List<StackupTopologyPlan.PlaneTie>();
        foreach (var value in PcbTopologyActions.Objects(board))
        {
            var objectId = value.Internal_GetState_ObjectID();
            if (objectId == via && value is PCB.IPCB_Via v)
            {
                int low = Index(RoomActions.ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(v))), high = Index(RoomActions.ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(v)));
                if (at >= 0 && low >= 0 && high >= 0 && Math.Min(low, high) <= at && at <= Math.Max(low, high))
                    ties.Add(new("via", RoomActions.NetName(value) ?? ""));
            }
            else if (objectId == pad && (RoomActions.LayerName(board, value) ?? "").Replace("-", "").Replace(" ", "").Equals("MultiLayer", StringComparison.OrdinalIgnoreCase))
                ties.Add(new("pad", RoomActions.NetName(value) ?? ""));
        }
        return StackupTopologyPlan.Removal(planes.Select(plane => RoomActions.NetName(plane) ?? ""), ties);
    }

    /// <summary>eTrackObject -> track, eSplitPlaneObject -> split-plane.</summary>
    internal static string UserKind(string objectId)
    {
        var core = objectId.StartsWith('e') ? objectId[1..] : objectId;
        core = core.EndsWith("Object", StringComparison.Ordinal) ? core[..^"Object".Length] : core;
        return string.Concat(core.Select((c, i) => char.IsUpper(c) ? (i > 0 ? "-" : "") + char.ToLowerInvariant(c) : c.ToString()));
    }

    /// <summary>Brings the native copper stack to exactly <paramref name="desired"/> (ids, top to bottom).</summary>
    internal static StackupTopologyPlan.Result Apply(PCB.IPCB_Board board, int[] desired, Action setter)
    {
        var plan = Plan(board, desired);
        var stack = Stack(board);
        foreach (var layer in NativeLayers(stack).Where(layer => plan.Remove.Contains(LayerId(layer))).ToArray())
        {
            // Ruling main 14:01 (STACK-APPLY7: a split plane left on the layer makes Altium restore it on reload): a
            // removed plane takes its own split planes (and their fill) with it, in the same transaction.
            var name = Name(layer);
            var id = LayerId(layer);
            foreach (var splitPlane in PcbTopologyActions.PlaneRegions(board, name))
            {
                board.RemovePCBObject(splitPlane);
                setter();
            }
            // STACK-APPLY10: the V7 stack is a view; save writes the master layer stack, which kept the plane, so
            // reopen restored it (STACK-APPLY7/9). Remove the layer from the master stack, then from the V7 view if
            // it is still listed there.
            if (PCB.IPCB_BoardHelper.GetState_MasterStack(board) is { } master && MasterLayer(master, name) is { } masterLayer)
            {
                PCB.IPCB_MasterLayerStackHelper.RemoveLayer(master, masterLayer);
                setter();
            }
            if (NativeLayers(stack).FirstOrDefault(value => LayerId(value) == id) is { } still)
            {
                PCB.IPCB_LayerStack_V7Helper.RemoveFromStack(stack, still);
                setter();
            }
        }
        foreach (var id in plan.Insert)
        {
            PCB.IPCB_LayerStack_V7Helper.InsertLayer(stack, (PCB.TV6_Layer)id);
            setter();
        }
        for (var index = 1; index < desired.Length; index++)
        {
            var actual = NativeLayers(stack);
            if (index < actual.Length && LayerId(actual[index]) == desired[index])
                continue;
            var target = actual.SingleOrDefault(layer => LayerId(layer) == desired[index])
                ?? throw new ApiException(422, "LAYER_INSERT_FAILED", "Requested layer was not present after native insertion.");
            var previous = actual[index - 1];
            PCB.IPCB_LayerStack_V7Helper.RemoveFromStack(stack, target);
            PCB.IPCB_LayerStack_V7Helper.InsertInStackBelow(stack, previous, target);
            setter();
        }
        var final = NativeLayers(stack).Select(LayerId).ToArray();
        if (!final.SequenceEqual(desired))
            throw new ApiException(422, "LAYER_STACK_ORDER_MISMATCH", "Native topology did not reach desired order.", new { desired, actual = final });
        return plan;
    }

    /// <summary>The master-stack layer object named <paramref name="name"/> (physical walk, bounded), or null.</summary>
    internal static PCB.IPCB_LayerObject? MasterLayer(PCB.IPCB_MasterLayerStack master, string name)
    {
        var physical = AltiumEnum.Value<PCB.TLayerClassID>("eLayerClass_Physical");
        var seen = 0;
        for (var layer = PCB.IPCB_LayerStackBaseHelper.First(master, physical); layer is not null && seen++ < 512;
             layer = PCB.IPCB_LayerStackBaseHelper.Next(master, physical, layer))
            if (string.Equals(layer.GetState_LayerName(), name, StringComparison.OrdinalIgnoreCase))
                return layer;
        return null;
    }

    internal static PCB.IPCB_LayerStack_V7 Stack(PCB.IPCB_Board board)
        => PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");

    internal static PCB.IPCB_LayerObject_V7[] NativeLayers(PCB.IPCB_LayerStack_V7 stack)
    {
        var values = new List<PCB.IPCB_LayerObject_V7>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            values.Add(layer);
        return [.. values];
    }

    internal static int LayerId(PCB.IPCB_LayerObject_V7 layer) => (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
    internal static string Name(PCB.IPCB_LayerObject_V7 layer) => (layer as PCB.IPCB_LayerObject)?.GetState_LayerName() ?? LayerId(layer).ToString();
}
