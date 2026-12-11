using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// <c>pcb.board_setup.inspect</c>: a PcbDoc's board setup (stackup, design rules, net and
/// component classes, impedance profiles, drill pairs) in exactly the shapes the typed writers
/// (<c>pcb.stackup.apply</c>, <c>pcb.rules.apply</c>, <c>pcb.connectivity.apply</c>,
/// <c>pcb.impedance.apply</c>, <c>pcb.drill_pairs.apply</c>) accept, so a client can round-trip
/// it through a file and write back only what changed.
/// </summary>
internal static class BoardSetupActions
{
    internal const string Schema = "org.etch.board-setup";

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.board_setup.inspect params", "path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", "pcb.board_setup.inspect requires params.path."));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        AutomationModule.LeaseDocumentPaths([path]);
        if (IClientHelper.GetDocumentByPath(client, path) is null && IClientHelper.OpenDocument(client, "PCB", path) is null)
            throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
            ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var (rules, unmanagedRules) = PcbRuleActions.Specs(board);
        return new
        {
            schema = Schema,
            version = "1.0.0",
            path,
            sha256 = Sha256(path),
            rule_system = PcbRuleSystem.Of(board),
            stackup = PcbStackupActions.Specs(board),
            rules,
            unmanaged_rules = unmanagedRules,
            classes = ConnectivityActions.ClassSpecs(board),
            impedance_profiles = ImpedanceSpecs(board),
            drill_pairs = PcbDrillActions.Specs(board),
            readout_probe = ReadoutProbe(board),
            authority = "typed native readers projected onto the pcb.*.apply writer input shapes"
        };
    }

    /// <summary>READOUT-PROBE only (never merged): raw native readout values, each read in its own try.</summary>
    private static object ReadoutProbe(PCB.IPCB_Board board)
    {
        static object Try(Func<object?> read) { try { return read() ?? "null"; } catch (Exception e) { return "ERR " + e.GetType().Name + ": " + e.Message; } }
        var id_eArcObject = (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject");
        var id_eConnectionObject = (int)AltiumEnum.Value<PCB.TObjectId>("eConnectionObject");
        var id_eDifferentialPairObject = (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject");
        var id_eNetObject = (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject");
        var id_eTrackObject = (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject");
        var id_eViaObject = (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject");
        var objects = PcbTopologyActions.Objects(board);
        var counts = objects.GroupBy(v => v.Internal_GetState_ObjectID()).ToDictionary(g => g.Key.ToString(), g => g.Count());
        PCB.IPCB_BoardEx? boardEx = null;
        var boardExCast = Try(() => { boardEx = (PCB.IPCB_BoardEx)(object)board; return "ok"; });
        var routable = new HashSet<int> { id_eTrackObject, id_eArcObject, id_eViaObject };
        var byNet = objects.Where(v => routable.Contains(v.Internal_GetState_ObjectID())).GroupBy(v => ConnectivityActions.NetName(v) ?? "").ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        var nets = new List<object>();
        foreach (var net in objects.Where(v => v.Internal_GetState_ObjectID() == id_eNetObject).Cast<PCB.IPCB_Net>().OrderBy(n => n.GetState_Name(), StringComparer.Ordinal))
        {
            var name = net.GetState_Name();
            var prims = byNet.TryGetValue(name, out var list) ? list : [];
            nets.Add(new object[]
            {
                name,
                Try(() => net.GetState_RoutedLength()),
                Try(() => ((PCB.IPCB_Net2)(object)net).GetState_RoutedLength64()),
                Try(() => ((PCB.IPCB_Net2)(object)net).GetState_SignalLength()),
                Try(() => ((PCB.IPCB_Net2)(object)net).GetState_SignalDelay()),
                Try(() => ((PCB.IPCB_Net2)(object)net).GetState_DelayTotal()),
                Try(() => net.GetState_ViaCount()),
                prims.Length,
                Try(() => boardEx is null ? null : prims.Sum(v => boardEx.GetSignalDelayForPrim(v))),
                Try(() => boardEx is null ? null : prims.Where(v => v.Internal_GetState_ObjectID() != id_eViaObject).Sum(v => boardEx.GetSignalDelayForPrim(v)))
            });
        }
        var perLayer = new List<object>();
        foreach (var group in objects.Where(v => v.Internal_GetState_ObjectID() == id_eTrackObject && ConnectivityActions.NetName(v) is not null).GroupBy(v => PCB.IPCB_PrimitiveHelper.GetState_Layer(v).ToString()))
        {
            var track = group.First();
            perLayer.Add(new object[] { group.Key, ConnectivityActions.NetName(track) ?? "", track.GetState_UniqueId(), Try(() => boardEx?.GetSignalDelayPerMeter(track)), Try(() => boardEx?.GetSignalDelayForPrim(track)) });
        }
        var pinPairs = new List<object>();
        var manager = PCB.IPCB_BoardHelper.GetState_PinPairsManager(board);
        var pairCount = manager?.GetState_PinPairsCount() ?? -1;
        for (var i = 0; manager is not null && i < pairCount && pinPairs.Count < 40; i++)
        {
            if (PCB.IPCB_PinPairsManagerHelper.GetState_PinPairs(manager, i) is not { } pair)
                continue;
            pinPairs.Add(new object[] { Try(() => pair.GetState_Name()), Try(() => pair.GetState_Length()), Try(() => pair.GetState_RoutedLength()), Try(() => pair.GetState_UnroutedLength()), Try(() => pair.GetState_DelayTotal()), Try(() => pair.GetState_NodeCount()) });
        }
        var diffPairs = objects.Where(v => v.Internal_GetState_ObjectID() == id_eDifferentialPairObject).Take(40).Select(v =>
        {
            var raw = (RT_PCB.IPCB_DifferentialPair)(object)v;
            return (object)new object[] { ((PCB.IPCB_DifferentialPair)v).GetState_Name(), Try(() => raw.GetState_PositiveNet()?.GetState_Name()), Try(() => raw.GetState_NegativeNet()?.GetState_Name()) };
        }).ToList();
        var profiles = new List<object>();
        Try(() =>
        {
            if (PCB.IPCB_BoardHelper.GetState_MasterStack(board) is not PCB.IPCB_MasterLayerStack2 stack)
                return "no stack2";
            for (var index = 0; index < stack.GetImpedanceProfileCount(); index++)
            {
                var profile = PCB.IPCB_MasterLayerStack2Helper.GetImpedanceProfileByIndex(stack, index);
                for (var t = 0; profile is not null && t < profile.GetTraceImpedanceCount(); t++)
                {
                    var trace = PCB.IPCB_ImpedanceProfileHelper.GetTraceImpedanceByIndex(profile, t);
                    if (trace is null)
                        continue;
                    profiles.Add(new object[] { index, Try(() => PCB.IPCB_TraceImpedanceHelper.GetState_Layer(trace).GetID()), Try(() => trace.GetState_PropagationSpeed()), Try(() => trace.GetState_CalculatedImpedance()), Try(() => trace.GetState_ImpedanceError()) });
                }
            }
            return "ok";
        });
        return new
        {
            note = "READOUT-PROBE raw values; nets rows = [name, Net.RoutedLength, Net2.RoutedLength64, Net2.SignalLength, Net2.SignalDelay, Net2.DelayTotal, ViaCount, prim_count, sum BoardEx.GetSignalDelayForPrim(track+arc+via), same without vias]",
            board_ex_cast = boardExCast,
            object_counts = counts,
            connection_count = objects.Count(v => v.Internal_GetState_ObjectID() == id_eConnectionObject),
            pin_pair_count = pairCount,
            pin_pairs = pinPairs,
            diff_pair_count = objects.Count(v => v.Internal_GetState_ObjectID() == id_eDifferentialPairObject),
            diff_pairs = diffPairs,
            per_layer_track = perLayer,
            profiles,
            nets
        };
    }

    /// <summary>
    /// Profiles as pcb.impedance.apply specs. The writer uses one width/gap for every signal
    /// layer; a profile whose enabled layers disagree is reported with <c>uniform=false</c>.
    /// </summary>
    private static object[] ImpedanceSpecs(PCB.IPCB_Board board)
    {
        var names = PcbStackupActions.LayerNames(board);
        string Name(long id) => names.TryGetValue(id, out var name) ? name : $"layer-{id}";
        var result = new List<object>();
        foreach (var profile in JsonSerializer.SerializeToElement(PcbActions.InspectStackImpedanceProfiles(board), JsonOptions.Default).EnumerateArray())
        {
            var traces = profile.GetProperty("traces").EnumerateArray().Where(trace => trace.GetProperty("enabled").GetBoolean()).ToArray();
            var widths = traces.Select(trace => trace.GetProperty("trace_width_internal").GetInt32()).Distinct().ToArray();
            var gaps = traces.Select(trace => trace.GetProperty("diff_pair_gap_internal").GetInt32()).Distinct().ToArray();
            var differential = profile.GetProperty("kind").GetString() == "differential";
            var references = traces.SelectMany(trace => new[] { trace.GetProperty("ref_top_layer_id").GetInt64(), trace.GetProperty("ref_bottom_layer_id").GetInt64() })
                .Where(names.ContainsKey).Distinct().Select(Name).ToArray();
            result.Add(new
            {
                name = profile.GetProperty("name").GetString(),
                kind = differential ? "differential" : "single-ended",
                target_ohms = profile.GetProperty("target_ohms").GetDouble(),
                tolerance_percent = profile.GetProperty("tolerance_percent").GetDouble(),
                trace_width_nm = widths.Length == 0 ? (long?)null : NativeUnits.CoordToNanometers(widths[0]),
                trace_gap_nm = differential && gaps.Length > 0 ? NativeUnits.CoordToNanometers(gaps[0]) : (long?)null,
                signal_layers = traces.Select(trace => Name(trace.GetProperty("layer_id").GetInt64())).ToArray(),
                reference_layers = references,
                coplanar = profile.GetProperty("coplanar").GetBoolean(),
                uniform = widths.Length <= 1 && (!differential || gaps.Length <= 1)
            });
        }
        return [.. result];
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
