using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// <c>pcb.readouts.inspect</c> (H242/H243): Altium's own per-net, per-xSignal and per-differential-pair readouts, read-only.
/// Nets: routed length (IPCB_Net2.GetState_RoutedLength64), signal length / signal delay (IPCB_Net2; -1 = no single
/// pad-to-pad path, reported null with a reason), delay total (IPCB_Net2), via count (IPCB_Net). xSignals: IPCB_PinPair
/// length / routed / unrouted length and delay total. Differential pairs: native member values and their skew (H207).
/// Delays are seconds in the SDK (confirmed live by READOUT-PROBE) and are reported as *_ps. Each native read runs in its own
/// try/catch; a failed read is null with a reason in the reply, never a silent zero. Row building: <see cref="ReadoutsCore"/>.
/// Stack group (RO-STACK): in-memory Layer Stack Manager document + ComputeImpedance per profile/layer and the board's
/// GetSignalDelayPerMeter per signal layer from <see cref="PcbReadoutStackNative"/>, built by <see cref="ReadoutsStackCore"/>.
/// Board group (RO-BOARD): Board Information totals, holes / min drill and polygon areas from <see cref="PcbReadoutBoardNative"/>,
/// built by <see cref="ReadoutsBoardCore"/>; board-wide, so the connectivity refresh covers every net (the unrouted
/// connection count reads the ratsnest).
/// </summary>
internal static class PcbReadoutActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.readouts.inspect params", "path", "nets", "limit", "artifact_path");
        var (path, document, guard, _, board) = PcbRoutingPathActions.OpenReadOnly(client, parameters, "pcb.readouts.inspect");
        var limit = JsonFields.Int(parameters, "limit", 2000);
        if (limit < 1)
            throw new ApiException(400, "LIMIT_INVALID", "limit must be at least 1.");
        var wanted = JsonFields.Strings(parameters, "nets");
        var all = PcbTopologyActions.Nets(board);
        var missing = wanted.Where(name => !all.ContainsKey(name)).ToArray();
        if (missing.Length > 0)
            throw new ApiException(404, "NET_NOT_FOUND", "Nets not on the board: " + string.Join(", ", missing));
        var selected = wanted.Length == 0
            ? all.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value).ToArray()
            : wanted.Distinct(StringComparer.OrdinalIgnoreCase).Select(name => all[name]).ToArray();
        var connectivity = ConnectivityActions.RefreshConnectivity(document, board, all.Values.ToArray(), path);
        guard.Note("connectivity_refresh", ConnectivityActions.RefreshEvidence(guard.InitiallyModified, connectivity));
        var objects = PcbTopologyActions.Objects(board);
        var copper = ConnectivityActions.NetCopperStats(objects);
        var inScope = new HashSet<string>(selected.Select(net => net.GetState_Name() ?? ""), StringComparer.OrdinalIgnoreCase);

        var pairs = new JsonArray();
        var pairNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var primitive in objects.Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject")))
        {
            var row = new JsonObject();
            Read(row, "name", "", () => ((PCB.IPCB_DifferentialPair)primitive).GetState_Name());
            Read(row, "positive_net", "", () => ((RT_PCB.IPCB_DifferentialPair)(object)primitive).GetState_PositiveNet()?.GetState_Name());
            Read(row, "negative_net", "", () => ((RT_PCB.IPCB_DifferentialPair)(object)primitive).GetState_NegativeNet()?.GetState_Name());
            var (p, n) = (row["positive_net"]?.GetValue<string>(), row["negative_net"]?.GetValue<string>());
            foreach (var member in new[] { p, n })
                if (member is not null)
                    pairNets.Add(member);
            if (wanted.Length == 0 || p is not null && inScope.Contains(p) || n is not null && inScope.Contains(n))
                pairs.Add(row);
        }

        var nets = new JsonArray();
        foreach (var net in selected.Take(limit))
        {
            var name = net.GetState_Name() ?? "";
            var stats = copper.GetValueOrDefault(name);
            var raw = new JsonObject
            {
                ["name"] = name,
                ["track_count"] = stats?.TrackCount ?? 0,
                ["arc_count"] = stats?.ArcCount ?? 0,
                ["in_differential_pair"] = pairNets.Contains(name)
            };
            Read(raw, "routed_length", "_coord", () => ((PCB.IPCB_Net2)(object)net).GetState_RoutedLength64());
            Read(raw, "signal_length", "_coord", () => ((PCB.IPCB_Net2)(object)net).GetState_SignalLength());
            Read(raw, "signal_delay", "_native", () => Delay(((PCB.IPCB_Net2)(object)net).GetState_SignalDelay()));
            Read(raw, "delay_total", "_native", () => Delay(((PCB.IPCB_Net2)(object)net).GetState_DelayTotal()));
            Read(raw, "via_count", "", () => net.GetState_ViaCount());
            nets.Add(raw);
        }

        var pins = PcbXSignalActions.Pins(board);
        var existing = PcbXSignalActions.Pairs(board, pins);
        var xsignals = new JsonArray();
        var xsignalTotal = 0;
        foreach (var pair in existing)
        {
            var members = pair.Pins.Select(d => pins.TryGetValue(d, out var pin) ? pin.Net : null).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (wanted.Length > 0 && !members.Any(inScope.Contains))
                continue;
            xsignalTotal++;
            if (xsignals.Count >= limit)
                continue;
            var native = pair.Native;
            var raw = new JsonObject { ["name"] = pair.Name, ["nets"] = new JsonArray(members.Select(m => (JsonNode)m).ToArray()) };
            Read(raw, "length", "_coord", () => native.GetState_Length());
            Read(raw, "routed_length", "_coord", () => native.GetState_RoutedLength());
            Read(raw, "unrouted_length", "_coord", () => native.GetState_UnroutedLength());
            Read(raw, "delay_total", "_native", () => Delay(native.GetState_DelayTotal()));
            xsignals.Add(raw);
        }

        var result = ReadoutsCore.Build(new JsonObject { ["nets"] = nets, ["xsignals"] = xsignals, ["pairs"] = pairs });
        result["stack"] = ReadoutsStackCore.Build(PcbReadoutStackNative.ReadRaw(client, board, objects));
        result["path"] = path;
        result["sha256"] = guard.HashBefore;
        result["selected_net_count"] = selected.Length;
        result["xsignal_total"] = xsignalTotal;
        result["truncated"] = selected.Length > limit || xsignalTotal > limit;
        result["board"] = ReadoutsBoardCore.Build(PcbReadoutBoardNative.ReadRaw(board));
        result["authority"] = "Altium's native readouts after the in-memory connectivity refresh: IPCB_Net2 RoutedLength64/SignalLength/SignalDelay/DelayTotal, IPCB_Net.ViaCount, IPCB_PinPair Length/RoutedLength/UnroutedLength/DelayTotal, RT IPCB_DifferentialPair members; stack: in-memory LayerStackManager document from the board + ComputeImpedance (solver output, never applied or saved) and IPCB_BoardEx.GetSignalDelayPerMeter; skew is etch arithmetic on those values (H207); board group: Board Information totals (board iterator), IPCB_ManufacturingInfo_Holes, IPCB_Polygon AreaSize (board.sources); read-only";
        return InspectionArtifacts.Complete(parameters, guard.Seal(result));
    }

    /// <summary>One native read: the value under <c>field + suffix</c>, or on any exception <c>field + "_error"</c> (the core
    /// turns that into null with "native read failed: ..."), so one broken getter never hides the other values.</summary>
    static void Read(JsonObject raw, string field, string suffix, Func<object?> read)
    {
        try
        {
            raw[field + suffix] = read() switch
            {
                null => null,
                JsonNode node => node,
                string text => text,
                bool flag => flag,
                int number => number,
                long number => number,
                double number => number,
                var other => Convert.ToInt64(other, CultureInfo.InvariantCulture)
            };
        }
        catch (Exception e)
        {
            raw[field + "_error"] = e.GetType().Name + ": " + e.Message;
        }
    }

    /// <summary>A delay in seconds; NaN/Infinity as their invariant string (JSON has no literal), which the core refuses.</summary>
    static JsonNode Delay(double seconds) =>
        double.IsFinite(seconds) ? JsonValue.Create(seconds) : JsonValue.Create(seconds.ToString("R", CultureInfo.InvariantCulture))!;
}
