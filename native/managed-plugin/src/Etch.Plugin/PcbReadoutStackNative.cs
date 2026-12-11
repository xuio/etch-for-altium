using System.Globalization;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>pcb.readouts.inspect, layer-stack group (RO-STACK, chain proven live by RO-STACK2 job 5edc2dcc): StartServer
/// ("LayerStackManager") -> ILayerStackManager.OpenDocumentFromPcb(board) (an in-memory LSM document) -> ComputeImpedance()
/// -> impedance profiles and transmission line rows; plus IPCB_BoardEx.GetSignalDelayPerMeter on the first netted track of
/// each non-plane copper layer. Never ApplyToPcb, SaveToFile, SaveToVault or ShowDialog: the board and its file are not
/// touched (the action's read-only guard hashes them). SDK types only, no reflection. Each step and each value is read in
/// its own try/catch; failures go to the raw spec as <c>error</c> / <c>*_error</c>. Rows: <see cref="Etch.ProviderData.ReadoutsStackCore"/>.
/// The LSM document has no SDK close; it is left to the server (RO-STACK2 Flag 4).</summary>
internal static class PcbReadoutStackNative
{
    internal static JsonObject ReadRaw(IClient client, PCB.IPCB_Board board, IReadOnlyList<PCB.IPCB_Primitive> objects)
    {
        var steps = new JsonArray();
        var spec = new JsonObject { ["steps"] = steps, ["signal_layers"] = new JsonArray() };
        bool Step(string name, Action act)
        {
            try
            {
                act();
                steps.Add(new JsonObject { ["name"] = name, ["ok"] = true });
                return true;
            }
            catch (Exception e)
            {
                steps.Add(new JsonObject { ["name"] = name, ["error"] = e.GetType().Name + ": " + e.Message });
                return false;
            }
        }
        _ = Step("signal_layers", () => spec["signal_layers"] = SignalLayers(board, objects));
        PCB.ILayerStackManager? lsm = null;
        PCB.ILayerStackDocument? document = null;
        PCB.ILsmSdkStackup? stackup = null;
        var profiles = new JsonArray();
        var lines = new JsonArray();
        _ = Step("start_server", () => client.StartServer("LayerStackManager"))
            && Step("module", () => lsm = (PCB.ILayerStackManager)(object)(IClientHelper.GetServerModuleByName(client, "LayerStackManager")
                ?? throw new InvalidOperationException("module null")))
            && Step("open_from_pcb", () => document = PCB.ILayerStackManagerHelper.OpenDocumentFromPcb(lsm!, board)
                ?? throw new InvalidOperationException("document null"))
            && Step("compute_impedance", () => document!.ComputeImpedance())
            && Step("stackup", () => stackup = PCB.ILayerStackDocumentHelper.GetState_Stackup(document!)
                ?? throw new InvalidOperationException("stackup null"))
            && Step("profiles", () => Profiles(stackup!, profiles))
            && Step("lines", () => Lines(stackup!, lines));
        spec["profiles"] = profiles;
        spec["lines"] = lines;
        if (stackup is not null)
        {
            var lsmLayers = new JsonArray();
            try
            {
                LsmLayers(stackup, lsmLayers);
            }
            catch (Exception e)
            {
                spec["lsm_layers_error"] = e.GetType().Name + ": " + e.Message;
            }
            spec["lsm_layers"] = lsmLayers;
        }
        return spec;
    }

    /// <summary>LSM layers of every stack with their XLib id (the key <c>ILsmSdkTLId.GetLayerId()</c> uses), name, type id and
    /// position; the core names transmission line rows by this id join (RO-STACK5).</summary>
    static void LsmLayers(PCB.ILsmSdkStackup stackup, JsonArray rows)
    {
        var stacks = (PCB.ILsmSdkLayerStackCollection)(stackup.Internal_GetState_Stacks() ?? throw new InvalidOperationException("layer stack collection null"));
        for (var s = 0; s < stacks.GetCount(); s++)
        {
            if (stacks.Internal_GetItem(s) is not { } stackItem)
                continue;
            var stack = (PCB.ILsmSdkLayerStack)stackItem;
            if (stack.Internal_GetState_Layers() is not { } layersItem)
                continue;
            var layers = (PCB.ILsmSdkLayerCollection)layersItem;
            var stackId = stack.GetState_ID();
            for (var i = 0; i < layers.GetCount(); i++)
            {
                if (layers.Internal_GetItem(i) is not { } layerItem)
                    continue;
                var layer = (PCB.ILsmSdkLayer)layerItem;
                var row = new JsonObject { ["stack_id"] = stackId };
                Read(row, "id", () => layer.GetState_Id());
                Read(row, "name", () => layer.GetState_Name());
                Read(row, "type_id", () => layer.GetState_TypeId());
                Read(row, "enabled", () => layer.GetState_IsEnabled());
                rows.Add(row);
            }
        }
    }

    static void Profiles(PCB.ILsmSdkStackup stackup, JsonArray rows)
    {
        var collection = (PCB.ILsmSdkImpedanceProfileCollection)(stackup.Internal_GetState_ImpedanceProfiles() ?? throw new InvalidOperationException("impedance profile collection null"));
        for (var i = 0; i < collection.GetCount(); i++)
        {
            if (collection.Internal_GetItem(i) is not { } profileItem)
                continue;
            var profile = (PCB.ILsmSdkImpedanceProfile)profileItem;
            var row = new JsonObject();
            Read(row, "id", () => profile.GetState_ID());
            Read(row, "custom_name", () => profile.GetState_CustomName());
            Read(row, "auto_name", () => profile.GetState_AutoName());
            Read(row, "impedance_ohm", () => profile.GetState_Impedance_ohm());
            Read(row, "tolerance_percent", () => profile.GetState_TolerancePercent());
            rows.Add(row);
        }
    }

    static void Lines(PCB.ILsmSdkStackup stackup, JsonArray rows)
    {
        var collection = (PCB.ILsmSdkTransmissionLineCollection)(stackup.Internal_GetState_TransmissionLines() ?? throw new InvalidOperationException("transmission line collection null"));
        for (var i = 0; i < collection.GetCount(); i++)
        {
            if (collection.Internal_GetItem(i) is not { } lineItem)
                continue;
            var line = (PCB.ILsmSdkTransmissionLine)lineItem;
            var row = new JsonObject();
            var id = line.Internal_GetState_ID();
            Read(row, "profile_id", () => id?.GetProfileId());
            Read(row, "layer_id", () => id?.GetLayerId());
            Read(row, "stack_id", () => id?.GetStackId());
            Read(row, "enabled", () => line.GetState_IsEnabled());
            Read(row, "differential", () => line.GetState_IsDifferential());
            Read(row, "calc_mode_native", () => Convert.ToInt32(line.Internal_GetState_CalcMode(), CultureInfo.InvariantCulture));
            Read(row, "calc_mode", () => ModeName(Convert.ToInt32(line.Internal_GetState_CalcMode(), CultureInfo.InvariantCulture)));
            Read(row, "tl_type", () => line.GetState_TLTypeName());
            Read(row, "width_mm", () => Nullable(line.Internal_GetState_TraceWidth_mm()));
            Read(row, "gap_mm", () => Nullable(line.Internal_GetState_TraceGap_mm()));
            Read(row, "error_pct", () => Nullable(line.Internal_GetState_ImpedanceErrorPercent()));
            Read(row, "top_ref", () => line.GetState_TopRefLayerId());
            Read(row, "bottom_ref", () => line.GetState_BottomRefLayerId());
            var ep = line.Internal_GetState_ElectricParameters();
            Read(row, "z_ohm", () => Nullable(ep?.GetZohm()));
            Read(row, "ze_ohm", () => Nullable(ep?.GetZeohm()));
            Read(row, "zo_ohm", () => Nullable(ep?.GetZoohm()));
            Read(row, "tp_ns_per_m", () => Nullable(ep?.GetTPnsperm()));
            Read(row, "l_nh_per_m", () => Nullable(ep?.GetLnHperm()));
            Read(row, "c_pf_per_m", () => Nullable(ep?.GetCpFperm()));
            rows.Add(row);
        }
    }

    static string? ModeName(int mode) =>
        mode == (int)AltiumEnum.Value<PCB.TLsmSdkTLCalcMode>("LsmTLCalcMode_TraceWidth") ? "trace_width"
        : mode == (int)AltiumEnum.Value<PCB.TLsmSdkTLCalcMode>("LsmTLCalcMode_Impedance") ? "impedance"
        : mode == (int)AltiumEnum.Value<PCB.TLsmSdkTLCalcMode>("LsmTLCalcMode_TraceClearance") ? "trace_clearance"
        : mode == (int)AltiumEnum.Value<PCB.TLsmSdkTLCalcMode>("LsmTLCalcMode_Manual") ? "manual"
        : null;

    static double? Nullable(object? raw) =>
        raw is not null && ((PCB.ILsmSdkNullableDouble)raw).GetHasValue() ? ((PCB.ILsmSdkNullableDouble)raw).GetValue() : null;

    static bool IsSignal(int id) => AltiumKinds.Layer(id) is string kind
        && (kind is "eV6_TopLayer" or "eV6_BottomLayer" || kind.StartsWith("eV6_MidLayer", StringComparison.Ordinal));

    /// <summary>Non-plane copper layers top to bottom, each with GetSignalDelayPerMeter (s/m) on its first netted track.</summary>
    static JsonArray SignalLayers(PCB.IPCB_Board board, IReadOnlyList<PCB.IPCB_Primitive> objects)
    {
        var rows = new JsonArray();
        var track = (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject");
        var planeFirst = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1");
        var planeLast = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");
        PCB.IPCB_BoardEx? boardEx = null;
        string? castError = null;
        try { boardEx = (PCB.IPCB_BoardEx)(object)board; }
        catch (Exception e) { castError = e.GetType().Name + ": " + e.Message; }
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new InvalidOperationException("layer stack null");
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            // Kind from the layer id (Altium answers every interface type test with yes): signal copper only.
            var v6 = (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
            if (v6 >= planeFirst && v6 <= planeLast || !IsSignal(v6))
                continue;
            var value = (PCB.IPCB_LayerObject)(object)layer;
            var row = new JsonObject { ["name"] = value.GetState_LayerName() };
            var first = objects.FirstOrDefault(o => o.Internal_GetState_ObjectID() == track
                && (int)PCB.IPCB_PrimitiveHelper.GetState_Layer(o) == v6 && ConnectivityActions.NetName(o) is not null);
            if (first is not null)
            {
                row["track_net"] = ConnectivityActions.NetName(first);
                if (boardEx is null)
                    row["delay_error"] = "IPCB_BoardEx cast failed: " + castError;
                else
                    Read(row, "delay_per_m_native", () => boardEx.GetSignalDelayPerMeter(first));
            }
            rows.Add(row);
        }
        return rows;
    }

    static void Read(JsonObject row, string field, Func<object?> read)
    {
        try
        {
            row[field] = read() switch
            {
                null => null,
                string text => text,
                bool flag => flag,
                int number => number,
                long number => number,
                double number => double.IsFinite(number) ? number : number.ToString("R", CultureInfo.InvariantCulture),
                var other => Convert.ToString(other, CultureInfo.InvariantCulture)
            };
        }
        catch (Exception e)
        {
            row[(field == "delay_per_m_native" ? "delay" : field) + "_error"] = e.GetType().Name + ": " + e.Message;
        }
    }
}
