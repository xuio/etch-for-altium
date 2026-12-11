using System.Globalization;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>pcb.readouts.inspect (H242/H243), net section: turns the raw native reads the plugin took (Altium's own values,
/// never an etch recomputation) into the reply rows. SDK-free so ProviderDataCli tests can drive it with fake nets.
/// Raw input per value: <c>&lt;field&gt;_coord</c> (int64 Altium coordinate; routed length from IPCB_Net2.GetState_RoutedLength64, 1 = 1/10000 mil = 2.54 nm),
/// <c>&lt;field&gt;_native</c> (float64 delay as the SDK returns it) or <c>&lt;field&gt;_count</c>, and on a failed read
/// <c>&lt;field&gt;_error</c>. Every output value that is not available is null with a <c>&lt;field&gt;_reason</c>; there is no
/// silent zero. Units per H170: lengths as *_nm (int) + *_mm, delays as *_ps.</summary>
public static class ReadoutsCore
{
    public const string Schema = "org.etch.pcb-readouts-inspect";
    public const string Version = "0.1.0";

    /// <summary>Delay unit of IPCB_Net2.GetState_SignalDelay/GetState_DelayTotal and IPCB_PinPair.GetState_DelayTotal:
    /// seconds, confirmed live by READOUT-PROBE (sodimm fixture: PinPair DelayTotal 4.960e-10 over 76.2815 mm = 6.50 ns/m,
    /// inside BoardEx.GetSignalDelayPerMeter 5.76e-9..6.96e-9 s/m; Net2.DelayTotal = sum of GetSignalDelayForPrim).</summary>
    public const string DelayNativeUnit = "s";
    public const double DelayScaleToPs = 1e12;
    public const string DelayUnitsStatus = "confirmed";

    /// <summary>IPCB_Net2.GetState_SignalLength / GetState_SignalDelay return -1 when Altium has no single pad-to-pad
    /// signal path (READOUT-PROBE: 37 of 229 sodimm nets, 36 of them with vias / branching).</summary>
    public const string NoValueSentinel = "altium-no-value: AD26 returns -1 (no single pad-to-pad signal path, e.g. a branching net)";

    public const string ZeroWithTracks = "altium-zero-with-tracks: AD26 reports 0 although the net has tracks or arcs";

    public static long CoordToNm(long coord) =>
        checked((long)Math.Round(coord * 2.54, MidpointRounding.AwayFromZero));

    public static JsonObject DelayUnits() => new()
    {
        ["status"] = DelayUnitsStatus,
        ["native_unit"] = DelayNativeUnit,
        ["scale_to_ps"] = DelayScaleToPs,
        ["note"] = "delay *_ps = native float64 (seconds) x scale_to_ps; *_native is the raw SDK value"
    };

    /// <summary>Builds the reply's net section from {nets, xsignals, pairs} raw rows.</summary>
    public static JsonObject Build(JsonObject spec)
    {
        var nets = new JsonArray();
        var byName = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in Rows(spec, "nets"))
        {
            var row = NetRow(raw);
            nets.Add(row);
            byName[(string)row["name"]!] = row;
        }
        var xsignals = new JsonArray();
        foreach (var raw in Rows(spec, "xsignals"))
            xsignals.Add(XSignalRow(raw));
        var pairs = new JsonArray();
        foreach (var raw in Rows(spec, "pairs"))
            pairs.Add(PairRow(raw, byName));
        return new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["delay_units"] = DelayUnits(),
            ["net_count"] = nets.Count,
            ["nets"] = nets,
            ["xsignal_count"] = xsignals.Count,
            ["xsignals"] = xsignals,
            ["differential_pair_count"] = pairs.Count,
            ["differential_pairs"] = pairs,
            ["unavailable_fields"] = Histogram(nets, xsignals, pairs)
        };
    }

    public static JsonObject NetRow(JsonObject raw)
    {
        var tracks = (raw["track_count"]?.GetValue<int>() ?? 0) + (raw["arc_count"]?.GetValue<int>() ?? 0);
        var row = new JsonObject { ["name"] = raw["name"]?.GetValue<string>() ?? "" };
        Length(row, raw, "routed_length", tracks);
        Length(row, raw, "signal_length", tracks);
        Count(row, raw, "via_count");
        Delay(row, raw, "signal_delay", tracks);
        Delay(row, raw, "delay_total", tracks);
        row["in_differential_pair"] = raw["in_differential_pair"]?.DeepClone();
        row["copper_track_count"] = tracks;
        return row;
    }

    public static JsonObject XSignalRow(JsonObject raw)
    {
        var row = new JsonObject
        {
            ["name"] = raw["name"]?.GetValue<string>() ?? "",
            ["nets"] = raw["nets"]?.DeepClone() ?? new JsonArray()
        };
        // A pin pair has no own copper count: 0 is a real reading here (unrouted), unrouted_length says how far it is.
        Length(row, raw, "length", 0);
        Length(row, raw, "routed_length", 0);
        Length(row, raw, "unrouted_length", 0);
        Delay(row, raw, "delay_total", 0);
        return row;
    }

    /// <summary>H207: skew = |native routed length (+) - native routed length (-)|, arithmetic on Altium's values only.</summary>
    public static JsonObject PairRow(JsonObject raw, IReadOnlyDictionary<string, JsonObject> nets)
    {
        var name = raw["name"]?.GetValue<string>() ?? "";
        var p = raw["positive_net"]?.GetValue<string>();
        var n = raw["negative_net"]?.GetValue<string>();
        var row = new JsonObject { ["name"] = name, ["positive_net"] = p, ["negative_net"] = n };
        JsonObject? Member(string? net) => net is not null && nets.TryGetValue(net, out var r) ? r : null;
        var (pos, neg) = (Member(p), Member(n));
        foreach (var (side, member, net) in new[] { ("positive", pos, p), ("negative", neg, n) })
        {
            row[side + "_routed_length_nm"] = member?["routed_length_nm"]?.DeepClone();
            row[side + "_routed_length_mm"] = member?["routed_length_mm"]?.DeepClone();
            row[side + "_delay_total_ps"] = member?["delay_total_ps"]?.DeepClone();
        }
        string? Missing(string field) =>
            p is null || n is null ? "pair member net unreadable"
            : pos is null || neg is null ? "pair member net not in the selection"
            : pos[field] is null ? $"positive net {p}: {pos[field.Replace("_nm", "").Replace("_ps", "") + "_reason"]}"
            : neg[field] is null ? $"negative net {n}: {neg[field.Replace("_nm", "").Replace("_ps", "") + "_reason"]}"
            : null;
        var lengthReason = Missing("routed_length_nm");
        if (lengthReason is null)
        {
            var a = pos!["routed_length_nm"]!.GetValue<long>();
            var b = neg!["routed_length_nm"]!.GetValue<long>();
            row["skew_nm"] = Math.Abs(a - b);
            row["skew_mm"] = Mm(Math.Abs(a - b));
            row["longer"] = a > b ? "positive" : a < b ? "negative" : "equal";
        }
        else
        {
            row["skew_nm"] = null;
            row["skew_mm"] = null;
            row["longer"] = null;
            row["skew_reason"] = lengthReason;
        }
        var delayReason = Missing("delay_total_ps");
        if (delayReason is null)
            row["skew_ps"] = Math.Round(Math.Abs(pos!["delay_total_ps"]!.GetValue<double>() - neg!["delay_total_ps"]!.GetValue<double>()), 3);
        else
        {
            row["skew_ps"] = null;
            row["skew_ps_reason"] = delayReason;
        }
        row["skew_source"] = "abs difference of Altium's native per-net routed length / delay total (H207)";
        return row;
    }

    static IEnumerable<JsonObject> Rows(JsonObject spec, string key) =>
        spec[key] is JsonArray array ? array.OfType<JsonObject>() : [];

    static string? ReadFailure(JsonObject raw, string field, string suffix) =>
        raw[field + "_error"] is { } error ? "native read failed: " + error.GetValue<string>()
        : raw.ContainsKey(field + suffix) ? null
        : "not read";

    static void Length(JsonObject row, JsonObject raw, string field, int tracks)
    {
        var reason = ReadFailure(raw, field, "_coord");
        long? nm = null;
        if (reason is null && raw[field + "_coord"] is null)
            reason = "native value null";
        if (reason is null)
        {
            var coord = raw[field + "_coord"]!.GetValue<long>();
            if (coord == -1)
                reason = NoValueSentinel;
            else if (coord < 0)
                reason = $"native value negative ({coord.ToString(CultureInfo.InvariantCulture)})";
            else if (coord == 0 && tracks > 0)
                reason = ZeroWithTracks;
            else
                nm = CoordToNm(coord);
        }
        row[field + "_nm"] = nm;
        row[field + "_mm"] = nm is null ? null : Mm(nm.Value);
        if (reason is not null)
            row[field + "_reason"] = reason;
    }

    static void Delay(JsonObject row, JsonObject raw, string field, int tracks)
    {
        var reason = ReadFailure(raw, field, "_native");
        double? native = null;
        if (reason is null && raw[field + "_native"] is null)
            reason = "native value null";
        if (reason is null)
        {
            native = Native(raw[field + "_native"]!);
            if (double.IsNaN(native.Value) || double.IsInfinity(native.Value))
                reason = "native value not finite";
            else if (native == -1)
                reason = NoValueSentinel;
            else if (native < 0)
                reason = "native value negative (" + native.Value.ToString("R", CultureInfo.InvariantCulture) + ")";
            else if (native == 0 && tracks > 0)
                reason = ZeroWithTracks;
        }
        var ok = reason is null;
        row[field + "_ps"] = ok ? Math.Round(native!.Value * DelayScaleToPs, 3) : null;
        row[field + "_native"] = native is { } v && double.IsFinite(v) ? v : null;
        if (!ok)
            row[field + "_reason"] = reason;
    }

    /// <summary>A delay as a JSON number, or a non-finite double in its string form ("NaN", "Infinity"; JSON has no literal).</summary>
    static double Native(JsonNode value) =>
        value is JsonValue v && v.TryGetValue<string>(out var text)
            ? double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            : value.GetValue<double>();

    static void Count(JsonObject row, JsonObject raw, string field)
    {
        var reason = raw[field + "_error"] is { } error ? "native read failed: " + error.GetValue<string>()
            : raw[field] is null ? "not read" : null;
        row[field] = reason is null ? raw[field]!.GetValue<int>() : null;
        if (reason is not null)
            row[field + "_reason"] = reason;
    }

    static double Mm(long nm) => Math.Round(nm / 1_000_000.0, 6);

    static JsonObject Histogram(params JsonArray[] sections)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var section in sections)
            foreach (var row in section.OfType<JsonObject>())
                foreach (var (key, _) in row)
                    if (key.EndsWith("_reason", StringComparison.Ordinal))
                        counts[key[..^"_reason".Length]] = counts.GetValueOrDefault(key[..^"_reason".Length]) + 1;
        var result = new JsonObject();
        foreach (var (key, count) in counts)
            result[key] = count;
        return result;
    }
}
