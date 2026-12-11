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
        return StackupTopologyPlan.Plan(layers.Select(layer => new StackupTopologyPlan.NativeLayer(LayerId(layer), Name(layer))).ToArray(),
            desired, Top, Bottom, id => byId[id] is PCB.IPCB_LayerObject legacy && legacy.GetState_UsedByPrims());
    }

    /// <summary>Brings the native copper stack to exactly <paramref name="desired"/> (ids, top to bottom).</summary>
    internal static StackupTopologyPlan.Result Apply(PCB.IPCB_Board board, int[] desired, Action setter)
    {
        var plan = Plan(board, desired);
        var stack = Stack(board);
        foreach (var layer in NativeLayers(stack).Where(layer => plan.Remove.Contains(LayerId(layer))).ToArray())
        {
            PCB.IPCB_LayerStack_V7Helper.RemoveFromStack(stack, layer);
            setter();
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
    private static string Name(PCB.IPCB_LayerObject_V7 layer) => (layer as PCB.IPCB_LayerObject)?.GetState_LayerName() ?? LayerId(layer).ToString();
}
