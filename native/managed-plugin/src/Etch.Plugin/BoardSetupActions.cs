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
            authority = "typed native readers projected onto the pcb.*.apply writer input shapes"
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
