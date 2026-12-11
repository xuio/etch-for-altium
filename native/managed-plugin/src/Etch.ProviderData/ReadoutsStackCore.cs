using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>pcb.readouts.inspect (H243), layer-stack group (RO-STACK): turns the raw Layer Stack Manager reads the plugin
/// took (in-memory LSM document from the board, <c>ComputeImpedance()</c>, transmission line rows) plus the board's own
/// <c>IPCB_BoardEx.GetSignalDelayPerMeter</c> per signal layer into reply rows. SDK-free so ProviderDataCli tests drive it
/// with fake rows.
/// <para>RO-STACK2 (live, job 5edc2dcc): with calc mode <c>trace_width</c> the solver SOLVES THE WIDTH for the profile's
/// target impedance, so Z/Zo echo the target and the width is the solver output; the impedance at the routed width is
/// not computed (null, reason <see cref="SolverSolvesWidth"/>). The SDK has a calc-mode getter only (no setter), so a
/// read-only analysis mode is not reachable. Delay: the solver's TP (ns/m) is reported as <c>lsm_delay_ps_per_m</c>
/// (authority <c>lsm_solved</c>) next to the board's GetSignalDelayPerMeter (s/m) with its own source; they differ
/// (BOTTOM 5.770 vs 6.194 ns/m live) and neither is preferred.</para>
/// <para>Layer naming (RO-STACK5): Altium keys every transmission line row by <c>ILsmSdkTLId.GetLayerId()</c>, the
/// <c>EDP.IXLibEntity.GetState_Id()</c> of the LSM layer the row belongs to (ILsmSdkLayer inherits IXLibEntity). A row is
/// named by that id join, so signal layers used as planes (no row, or only referenced as a row's top/bottom reference)
/// never shift the map. The board delay of the row is the board signal layer of the same layer (LSM and board read one
/// stack). Fallback when the plugin read no LSM layers: the RO-STACK3 row-order check (counts equal, outer microstrips),
/// else the layer is null with a reason. A board with 0 profiles reports naming <c>not_applicable</c>.</para></summary>
public static class ReadoutsStackCore
{
    public const string SolverSolvesWidth = "solver_solves_width";
    public const string NamingMethod = "tl_layer_id_eq_lsm_layer_id";
    public const string NamingCheck = "ILsmSdkTLId.GetLayerId() of each enabled row = EDP.IXLibEntity.GetState_Id() of an LSM layer; the row takes that layer's name";
    public const string FallbackMethod = "row_order_vs_board_signal_layers";
    public const string FallbackCheck = "enabled rows of a profile in LSM collection order = board non-plane copper layers top to bottom; counts equal, first row without top reference, last row without bottom reference";
    public const string LsmAuthority = "lsm_solved";
    public const string BoardDelaySource = "IPCB_BoardEx.GetSignalDelayPerMeter on the first netted track of the layer (s/m x 1e12)";
    public const string CalcModeFinding = "AD26 SDK: ILsmSdkTransmissionLine exposes GetState_CalcMode only (no setter; modes manual, impedance, trace_width, trace_clearance); ComputeImpedance solves the quantity of the stored mode, so a read-only analysis at the routed width is not reachable";

    static readonly Dictionary<string, string> ModeReason = new(StringComparer.Ordinal)
    {
        ["trace_width"] = SolverSolvesWidth,
        ["trace_clearance"] = "solver_solves_gap",
        ["impedance"] = "solver_uses_lsm_profile_width_not_routed_width",
        ["manual"] = "manual_mode_no_solve"
    };

    public static JsonObject Build(JsonObject spec)
    {
        var steps = spec["steps"] as JsonArray ?? [];
        var failed = steps.OfType<JsonObject>().FirstOrDefault(s => s["error"] is not null);
        var layers = Objects(spec, "signal_layers");
        var boardDelay = new JsonArray(layers.Select(BoardDelayRow).ToArray<JsonNode?>());
        var result = new JsonObject
        {
            ["steps"] = steps.DeepClone(),
            ["calc_mode_finding"] = CalcModeFinding,
            ["board_delay"] = boardDelay
        };
        if (failed is not null)
        {
            result["status"] = "unavailable";
            result["reason"] = "lsm step " + Text(failed["name"]) + " failed: " + Text(failed["error"]);
            result["profiles"] = new JsonArray();
            return result;
        }
        var names = layers.Select(l => Text(l["name"])).ToArray();
        var delayByLayer = layers.Where(l => l["name"] is not null)
            .GroupBy(l => Text(l["name"]), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var lines = Objects(spec, "lines");
        var lsmLayers = Objects(spec, "lsm_layers");
        var lsmById = lsmLayers.Where(l => !string.IsNullOrEmpty(Text(l["id"])))
            .GroupBy(l => Key(l["id"]), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => Text(g.First()["name"]), StringComparer.OrdinalIgnoreCase);
        var byId = lsmById.Count > 0;
        var profiles = new JsonArray();
        var allMapped = true;
        foreach (var profile in Objects(spec, "profiles"))
        {
            var id = Text(profile["id"]);
            var enabled = lines.Where(l => Text(l["profile_id"]) == id && l["enabled"]?.GetValue<bool>() == true).ToArray();
            var differential = enabled.Any(l => l["differential"]?.GetValue<bool>() == true);
            var rowNames = new string?[enabled.Length];
            var reasons = new string?[enabled.Length];
            string? naming = null;
            if (byId)
            {
                for (var i = 0; i < enabled.Length; i++)
                {
                    if (lsmById.TryGetValue(Key(enabled[i]["layer_id"]), out var n) && !string.IsNullOrEmpty(n))
                        rowNames[i] = n;
                    else
                        reasons[i] = "layer_mapping_unresolved: row layer_id " + Text(enabled[i]["layer_id"]) + " matches no LSM layer id";
                }
                naming = enabled.Length == 0 ? "no enabled transmission line rows"
                    : reasons.FirstOrDefault(r => r is not null);
            }
            else
            {
                naming = Naming(enabled, names);
                for (var i = 0; i < enabled.Length; i++)
                {
                    rowNames[i] = naming is null ? names[i] : null;
                    reasons[i] = naming;
                }
            }
            allMapped &= naming is null;
            var target = Number(profile["impedance_ohm"]);
            var rows = new JsonArray();
            for (var i = 0; i < enabled.Length; i++)
                rows.Add(LineRow(enabled[i], rowNames[i], reasons[i], differential, target, delayByLayer));
            var rowSet = new HashSet<string>(rowNames.OfType<string>(), StringComparer.OrdinalIgnoreCase);
            var refNames = enabled.SelectMany(l => new[] { l["top_ref"], l["bottom_ref"] }).Where(r => r is not null)
                .Select(r => lsmById.TryGetValue(Key(r), out var n) ? n : null).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var custom = profile["custom_name"]?.GetValue<string>();
            profiles.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = string.IsNullOrEmpty(custom) ? profile["auto_name"]?.GetValue<string>() : custom,
                ["auto_name"] = profile["auto_name"]?.GetValue<string>(),
                ["kind"] = differential ? "differential" : "single_ended",
                ["target_ohm"] = target,
                ["tolerance_percent"] = Number(profile["tolerance_percent"]),
                ["enabled_line_count"] = enabled.Length,
                ["layer_naming_status"] = naming is null ? "mapped" : "unresolved",
                ["layer_naming_reason"] = naming,
                ["board_layers_without_row"] = new JsonArray(names.Where(n => !rowSet.Contains(n))
                    .Select(n => (JsonNode?)new JsonObject { ["name"] = n, ["used_as_reference"] = refNames.Contains(n) }).ToArray()),
                ["layers"] = rows
            });
        }
        result["status"] = "ok";
        result["layer_naming"] = new JsonObject
        {
            ["method"] = byId ? NamingMethod : FallbackMethod,
            ["check"] = byId ? NamingCheck : FallbackCheck,
            ["status"] = profiles.Count == 0 ? "not_applicable" : allMapped ? "mapped" : "unresolved",
            ["reason"] = profiles.Count == 0 ? "board has no impedance profiles" : null,
            ["lsm_layer_count"] = lsmLayers.Length,
            ["lsm_layers_error"] = spec["lsm_layers_error"]?.DeepClone(),
            ["board_signal_layers"] = new JsonArray(names.Select(n => (JsonNode?)n).ToArray())
        };
        result["profiles"] = profiles;
        return result;
    }

    static string? Naming(JsonObject[] enabled, string[] names)
    {
        if (enabled.Length == 0)
            return "no enabled transmission line rows";
        if (enabled.Length != names.Length)
            return $"layer_mapping_unresolved: {enabled.Length} enabled rows vs {names.Length} board signal layers";
        if (enabled[0]["top_ref"] is not null)
            return "layer_mapping_unresolved: first row has a top reference layer (not an outer microstrip)";
        if (enabled[^1]["bottom_ref"] is not null)
            return "layer_mapping_unresolved: last row has a bottom reference layer (not an outer microstrip)";
        return null;
    }

    static JsonObject LineRow(JsonObject raw, string? layer, string? namingReason, bool differential, double? target, Dictionary<string, JsonObject> delayByLayer)
    {
        var mode = raw["calc_mode"]?.GetValue<string>();
        var width = Nm(raw["width_mm"]);
        var row = new JsonObject
        {
            ["layer"] = layer,
            ["layer_reason"] = layer is null ? namingReason : null,
            ["lsm_layer_id"] = raw["layer_id"]?.DeepClone(),
            ["tl_type"] = raw["tl_type"]?.DeepClone(),
            ["calc_mode"] = mode,
            ["calc_mode_native"] = raw["calc_mode_native"]?.DeepClone(),
            ["has_top_reference"] = raw["top_ref"] is not null,
            ["has_bottom_reference"] = raw["bottom_ref"] is not null,
            ["lsm_width_nm"] = width,
            ["lsm_width_mm"] = Mm(width)
        };
        var solved = mode == "trace_width";
        row["solved_width_nm"] = solved ? width : null;
        row["solved_width_mm"] = solved ? Mm(width) : null;
        if (!solved)
            row["solved_width_reason"] = "calc mode " + (mode ?? "unknown") + " does not solve the width";
        if (differential)
        {
            var gap = Nm(raw["gap_mm"]);
            row["gap_nm"] = gap;
            row["gap_mm"] = Mm(gap);
            row["gap_solved"] = mode == "trace_clearance";
            var zo = Number(raw["zo_ohm"]);
            row["target_zdiff_ohm"] = target;
            row["target_zo_ohm"] = target is null ? null : target / 2;
            row["solver_ze_ohm"] = Number(raw["ze_ohm"]);
            row["solver_zo_ohm"] = zo;
            row["solver_zdiff_ohm"] = zo is null ? null : Math.Round(2 * zo.Value, 6);
            row["solver_zdiff_derivation"] = "2 x Zo";
        }
        else
        {
            row["target_z_ohm"] = target;
            row["solver_z_ohm"] = Number(raw["z_ohm"]);
        }
        row["impedance_error_percent"] = Number(raw["error_pct"]);
        row["impedance_at_routed_width_ohm"] = null;
        row["impedance_at_routed_width_reason"] = mode is not null && ModeReason.TryGetValue(mode, out var why) ? why : "calc mode unknown";
        var tp = Number(raw["tp_ns_per_m"]);
        row["lsm_delay_ps_per_m"] = tp is null ? null : Math.Round(tp.Value * 1000, 3);
        row["lsm_delay_authority"] = LsmAuthority;
        if (tp is null)
            row["lsm_delay_reason"] = "solver returned no TP";
        row["inductance_nh_per_m"] = Number(raw["l_nh_per_m"]);
        row["capacitance_pf_per_m"] = Number(raw["c_pf_per_m"]);
        var board = layer is not null && delayByLayer.TryGetValue(layer, out var b) ? BoardDelayRow(b) : null;
        row["board_delay_ps_per_m"] = board?["delay_ps_per_m"]?.DeepClone();
        row["board_delay_source"] = BoardDelaySource;
        if (board?["delay_ps_per_m"] is null)
            row["board_delay_reason"] = layer is null ? "layer not named" : board?["reason"]?.DeepClone() ?? "layer not in board signal layers";
        foreach (var field in new[] { "z_ohm", "ze_ohm", "zo_ohm", "tp_ns_per_m", "width_mm", "gap_mm", "error_pct" })
            if (raw[field + "_error"] is JsonNode error)
                row[field + "_read_error"] = "native read failed: " + Text(error);
        return row;
    }

    static JsonObject BoardDelayRow(JsonObject raw)
    {
        var row = new JsonObject { ["layer"] = raw["name"]?.DeepClone(), ["track_net"] = raw["track_net"]?.DeepClone(), ["source"] = BoardDelaySource };
        var native = raw["delay_per_m_native"] is JsonValue v && v.TryGetValue<double>(out var s) && double.IsFinite(s) && s > 0 ? s : (double?)null;
        row["delay_ps_per_m"] = native is null ? null : Math.Round(native.Value * ReadoutsCore.DelayScaleToPs, 3);
        if (native is null)
            row["reason"] = raw["delay_error"] is JsonNode e ? "native read failed: " + Text(e)
                : raw["delay_per_m_native"] is null ? "no netted track on the layer" : "not a positive finite value: " + Text(raw["delay_per_m_native"]);
        return row;
    }

    static JsonObject[] Objects(JsonObject spec, string key) => (spec[key] as JsonArray ?? []).OfType<JsonObject>().ToArray();

    static string Key(JsonNode? node) => Text(node).Trim().Trim('{', '}');

    static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToJsonString() ?? "";

    static double? Number(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;

    static long? Nm(JsonNode? mm) => Number(mm) is double value ? (long)Math.Round(value * 1_000_000, MidpointRounding.AwayFromZero) : null;

    static double? Mm(long? nm) => nm is null ? null : Math.Round(nm.Value / 1_000_000.0, 6);
}
