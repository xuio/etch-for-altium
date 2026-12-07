using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Altium's own interactive router driven through exact clicks: the caller decides where the route goes
/// (start, waypoints, target, layer changes), Altium decides how to get around obstacles (its conflict mode
/// and corner style). Candidate roots only (the governed interactive dispatcher), one connection, pair or
/// selected bus per call, never a whole board. The copper Altium creates is adopted as etch-owned (topology
/// UnionIndex band of <c>managed_prefix</c>), checked by a DRC delta, saved and re-read after close/reopen;
/// any failure restores the hash-bound pre-state. Router preferences are restored on every path.
/// </summary>
internal static class PcbInteractiveRouteActions
{
    private const string Version = "1.0.0";
    private const string Directive = "goal:standing-autonomy-2026-08-26";

    /// <summary>Altium's <c>TAdvancedRouteMode</c> order (Advpcb RTTI): the index written to the preference.</summary>
    internal static readonly string[] ConflictModes =
        ["ignore", "walkaround", "push", "hug-and-push", "stop-at-first", "autoroute-current-layer", "autoroute-multi-layer"];

    /// <summary>Corner styles of the public <c>IPCB_InteractiveRoutingOptions.PlaceTrackMode</c> (TPlaceTrackMode).</summary>
    internal static readonly Dictionary<string, string> CornerStyles = new(StringComparer.Ordinal)
    {
        ["any-angle"] = "ePlaceTrackAny", ["90"] = "ePlaceTrack9090", ["45"] = "ePlaceTrack4590", ["90-arc"] = "ePlaceTrack90Arc"
    };

    internal static readonly Dictionary<string, string> Processes = new(StringComparer.Ordinal)
    {
        ["route"] = "PCB:AdvancedRoute", ["diff-pair"] = "PCB:AdvancedDiffPairRoute", ["multi"] = "PCB:AdvancedMultiRoute"
    };

    private static readonly Regex RouterKey = new("rout|track|corner|gloss|push|hug|obstac|via|plow|walk|conflict|smart|arc", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RouteModeKey = new(@"(^|\.)RouteMode$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // ---------------------------------------------------------------- inspect

    /// <summary><c>pcb.routing.interactive.inspect</c>: read-only router preference census (no document needed).</summary>
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.interactive.inspect params", "all_keys");
        var all = JsonFields.Bool(parameters, "all_keys", false);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var prefs = Prefs.Read(server);
        return new
        {
            schema = "org.etch.pcb-interactive-router-preferences",
            version = Version,
            conflict_mode = prefs.ConflictMode() ?? LegacyName(prefs.LegacyMode),
            conflict_mode_store = prefs.ModeStore() ?? new { store = "legacy-typed", key = "InteractiveRouteMode", raw = prefs.LegacyMode.ToString(CultureInfo.InvariantCulture) },
            corner_style = CornerName(prefs.PlaceTrackMode),
            place_track_mode = prefs.PlaceTrackMode,
            legacy_interactive_route_mode = prefs.LegacyMode,
            stores = prefs.Stores.ToDictionary(pair => pair.Key, pair => Filter(pair.Value, all)),
            conflict_modes = ConflictModes,
            corner_styles = CornerStyles.Keys.ToArray(),
            processes = Processes,
            authority = "public IPCB_SystemOptions / IPCB_InteractiveRoutingOptions Export_ToParameters and typed getters; read-only"
        };
    }

    private static Dictionary<string, string> Filter(string export, bool all) =>
        Parse(export).Where(pair => all || RouterKey.IsMatch(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    internal static List<KeyValuePair<string, string>> Parse(string export)
    {
        var rows = new List<KeyValuePair<string, string>>();
        foreach (var item in (export ?? "").Split('|'))
        {
            var cut = item.IndexOf('=');
            if (cut > 0)
                rows.Add(new(item[..cut].Trim(), item[(cut + 1)..]));
        }
        return rows;
    }

    internal static string Replace(string export, string key, string value)
    {
        var parts = (export ?? "").Split('|');
        var hits = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var cut = parts[i].IndexOf('=');
            if (cut > 0 && parts[i][..cut].Trim().Equals(key, StringComparison.Ordinal))
            {
                parts[i] = parts[i][..(cut + 1)] + value;
                hits++;
            }
        }
        if (hits != 1)
            throw new ApiException(422, "ROUTER_PREFERENCE_KEY_AMBIGUOUS", key, new { hits });
        return string.Join('|', parts);
    }

    private static PCB.TPlaceTrackMode CornerValue(string corner) => corner switch
    {
        "any-angle" => AltiumEnum.Value<PCB.TPlaceTrackMode>("ePlaceTrackAny"),
        "90" => AltiumEnum.Value<PCB.TPlaceTrackMode>("ePlaceTrack9090"),
        "45" => AltiumEnum.Value<PCB.TPlaceTrackMode>("ePlaceTrack4590"),
        "90-arc" => AltiumEnum.Value<PCB.TPlaceTrackMode>("ePlaceTrack90Arc"),
        _ => throw new ApiException(400, "ROUTER_CORNER_STYLE_UNSUPPORTED", corner)
    };

    private static string? LegacyName(int mode) => mode switch { 0 => "ignore", 1 => "walkaround", 2 => "push", _ => null };

    private static string? CornerName(int mode) =>
        CornerStyles.Keys.FirstOrDefault(key => (int)CornerValue(key) == mode);

    /// <summary>Router preference snapshot over the public option objects.</summary>
    private sealed class Prefs
    {
        internal required Dictionary<string, string> Stores { get; init; }
        internal int PlaceTrackMode { get; init; }
        internal int LegacyMode { get; init; }

        internal static Prefs Read(PCB.IPCB_ServerInterface server)
        {
            var system = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(503, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "");
            var routing = PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(server) ?? throw new ApiException(503, "PCB_ROUTING_OPTIONS_UNAVAILABLE", "");
            string a = "", b = "", c = "";
            system.Export_ToParameters(ref a);
            routing.Export_ToParameters(ref b);
            routing.Export_ToParameters_GeneralOptions(ref c);
            return new Prefs
            {
                Stores = new(StringComparer.Ordinal) { ["system"] = a, ["interactive_routing"] = b, ["interactive_routing_general"] = c },
                PlaceTrackMode = (int)PCB.IPCB_InteractiveRoutingOptionsHelper.GetState_PlaceTrackMode(routing),
                LegacyMode = (int)PCB.IPCB_SystemOptionsHelper.GetState_InteractiveRouteMode(system)
            };
        }

        /// <summary>The single store whose export carries the advanced-router RouteMode key, or null.</summary>
        internal (string Store, string Key, string Value)? ModeEntry()
        {
            foreach (var store in new[] { "system", "interactive_routing" })
                foreach (var pair in Parse(Stores[store]).Where(pair => RouteModeKey.IsMatch(pair.Key)))
                    return (store, pair.Key, pair.Value);
            return null;
        }

        internal object? ModeStore() => ModeEntry() is { } entry ? new { store = entry.Store, key = entry.Key, raw = entry.Value } : null;

        internal string? ConflictMode() =>
            ModeEntry() is { } entry && int.TryParse(entry.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 0 && index < ConflictModes.Length ? ConflictModes[index] : null;
    }

    private static void ImportStore(PCB.IPCB_ServerInterface server, string store, string text)
    {
        if (store == "system")
        {
            var system = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(503, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "");
            system.Import_FromParameters(0, text);
        }
        else
        {
            var routing = PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(server) ?? throw new ApiException(503, "PCB_ROUTING_OPTIONS_UNAVAILABLE", "");
            routing.Import_FromParameters(0, text);
        }
    }

    /// <summary>Set conflict mode and corner style; every other exported key must stay byte-equal.</summary>
    private static JsonObject SetPrefs(PCB.IPCB_ServerInterface server, Prefs original, string? mode, string? corner)
    {
        var evidence = new JsonObject();
        if (mode is not null)
        {
            if (original.ModeEntry() is null)
            {
                // 26.12: no public export carries the advanced router's RouteMode; the typed legacy
                // IPCB_SystemOptions.InteractiveRouteMode (Ignore/Avoid/Push) is the only public writer.
                var legacy = mode switch { "ignore" => 0, "walkaround" => 1, "push" => 2, _ => -1 };
                if (legacy < 0)
                    throw new ApiException(409, "ROUTER_CONFLICT_MODE_STORE_UNAVAILABLE", "No public option carries this router conflict mode; it is not set through keyboard cycling.", new { mode, settable = new[] { "ignore", "walkaround", "push" } });
                var system = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(503, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "");
                PCB.IPCB_SystemOptionsHelper.SetState_InteractiveRouteMode(system, (PCB.TInteractiveRouteMode)legacy);
                var read = (int)PCB.IPCB_SystemOptionsHelper.GetState_InteractiveRouteMode(system);
                if (read != legacy)
                    throw new ApiException(422, "ROUTER_PREFERENCE_READBACK_MISMATCH", "InteractiveRouteMode", new { expected = legacy, actual = read });
                evidence["conflict_mode"] = new JsonObject { ["store"] = "legacy-typed", ["key"] = "InteractiveRouteMode", ["before"] = original.LegacyMode, ["set"] = read };
                mode = null;
            }
        }
        if (mode is not null)
        {
            var entry = original.ModeEntry()!.Value;
            if (!int.TryParse(entry.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                throw new ApiException(409, "ROUTER_CONFLICT_MODE_FORMAT_UNKNOWN", entry.Key, new { raw = entry.Value });
            var index = Array.IndexOf(ConflictModes, mode).ToString(CultureInfo.InvariantCulture);
            if (entry.Value != index)
            {
                var desired = Replace(original.Stores[entry.Store], entry.Key, index);
                ImportStore(server, entry.Store, desired);
                var after = Prefs.Read(server);
                var expected = Parse(desired);
                if (!expected.SequenceEqual(Parse(after.Stores[entry.Store])))
                    throw new ApiException(422, "ROUTER_PREFERENCE_READBACK_MISMATCH", entry.Key, new { store = entry.Store, differences = Differences(expected, Parse(after.Stores[entry.Store])) });
            }
            evidence["conflict_mode"] = new JsonObject { ["store"] = entry.Store, ["key"] = entry.Key, ["before"] = entry.Value, ["set"] = index };
        }
        if (corner is not null)
        {
            var routing = PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(server) ?? throw new ApiException(503, "PCB_ROUTING_OPTIONS_UNAVAILABLE", "");
            var value = CornerValue(corner);
            PCB.IPCB_InteractiveRoutingOptionsHelper.SetState_PlaceTrackMode(routing, value);
            var read = (int)PCB.IPCB_InteractiveRoutingOptionsHelper.GetState_PlaceTrackMode(routing);
            if (read != (int)value)
                throw new ApiException(422, "ROUTER_PREFERENCE_READBACK_MISMATCH", "PlaceTrackMode", new { expected = (int)value, actual = read });
            evidence["corner_style"] = new JsonObject { ["before"] = original.PlaceTrackMode, ["set"] = read };
        }
        return evidence;
    }

    private static object RestorePrefs(PCB.IPCB_ServerInterface server, Prefs original)
    {
        var now = Prefs.Read(server);
        foreach (var store in new[] { "system", "interactive_routing" })
            if (now.Stores[store] != original.Stores[store])
                ImportStore(server, store, original.Stores[store]);
        var routing = PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(server) ?? throw new ApiException(503, "PCB_ROUTING_OPTIONS_UNAVAILABLE", "");
        var systemOptions = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(503, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "");
        if ((int)PCB.IPCB_SystemOptionsHelper.GetState_InteractiveRouteMode(systemOptions) != original.LegacyMode)
            PCB.IPCB_SystemOptionsHelper.SetState_InteractiveRouteMode(systemOptions, (PCB.TInteractiveRouteMode)original.LegacyMode);
        if ((int)PCB.IPCB_InteractiveRoutingOptionsHelper.GetState_PlaceTrackMode(routing) != original.PlaceTrackMode)
            PCB.IPCB_InteractiveRoutingOptionsHelper.SetState_PlaceTrackMode(routing, (PCB.TPlaceTrackMode)original.PlaceTrackMode);
        var after = Prefs.Read(server);
        var differences = new[] { "system", "interactive_routing" }.SelectMany(store => Differences(Parse(original.Stores[store]), Parse(after.Stores[store])).Select(d => store + ":" + d)).ToList();
        if (after.PlaceTrackMode != original.PlaceTrackMode)
            differences.Add("PlaceTrackMode");
        if (after.LegacyMode != original.LegacyMode)
            differences.Add("InteractiveRouteMode");
        if (differences.Count > 0)
            throw new ApiException(500, "ROUTER_PREFERENCE_RESTORE_FAILED", "Router preferences differ from the pre-call state.", new { differences });
        return new { restored = true, conflict_mode = after.ConflictMode(), place_track_mode = after.PlaceTrackMode };
    }

    private static List<string> Differences(List<KeyValuePair<string, string>> expected, List<KeyValuePair<string, string>> actual)
    {
        var a = expected.ToLookup(p => p.Key, p => p.Value);
        var b = actual.ToLookup(p => p.Key, p => p.Value);
        return a.Select(g => g.Key).Union(b.Select(g => g.Key)).Where(key => !a[key].SequenceEqual(b[key])).Order(StringComparer.Ordinal).Take(40).ToList();
    }

    // ---------------------------------------------------------------- request

    internal sealed record Point(long X, long Y, string? Pad, bool LayerChange);
    internal sealed record Request(string Path, string Process, string Net, string[] Nets, Point[] Points, string? ConflictMode, string? CornerStyle, string[] SelectPads, bool AllowDrcDelta, bool AllowOtherCopperChanges, int SettleMs);

    private static Request ReadRequest(JsonElement parameters, PCB.IPCB_Board board, string path)
    {
        var process = JsonFields.String(parameters, "process") ?? "route";
        if (!Processes.ContainsKey(process))
            throw new ApiException(400, "ROUTER_PROCESS_UNSUPPORTED", process, new { supported = Processes.Keys });
        var net = PcbTopologyActions.Required(parameters, "net");
        var nets = new List<string> { net };
        if (parameters.TryGetProperty("also_nets", out var also) && also.ValueKind == JsonValueKind.Array)
            nets.AddRange(also.EnumerateArray().Select(item => item.GetString() ?? throw new ApiException(400, "INVALID_FIELD_TYPE", "also_nets")));
        var known = PcbTopologyActions.Nets(board);
        foreach (var name in nets)
            if (!known.ContainsKey(name))
                throw new ApiException(404, "ROUTER_NET_NOT_FOUND", name);
        var mode = JsonFields.String(parameters, "conflict_mode");
        if (mode is not null && !ConflictModes.Contains(mode))
            throw new ApiException(400, "ROUTER_CONFLICT_MODE_UNSUPPORTED", mode, new { supported = ConflictModes });
        var corner = JsonFields.String(parameters, "corner_style");
        if (corner is not null && !CornerStyles.ContainsKey(corner))
            throw new ApiException(400, "ROUTER_CORNER_STYLE_UNSUPPORTED", corner, new { supported = CornerStyles.Keys });
        var pads = PadIndex(board);
        if (!parameters.TryGetProperty("points", out var spec) || spec.ValueKind != JsonValueKind.Array || spec.GetArrayLength() < 2 || spec.GetArrayLength() > 64)
            throw new ApiException(400, "ROUTER_POINTS_REQUIRED", "points: 2..64 entries (start, waypoints, target).");
        var points = new List<Point>();
        foreach (var item in spec.EnumerateArray())
        {
            JsonFields.Only(item, "points[]", "at_nm", "pad", "layer_change_after");
            var padName = JsonFields.String(item, "pad");
            long x, y;
            if (padName is not null)
            {
                if (!pads.TryGetValue(padName, out var pad))
                    throw new ApiException(404, "ROUTER_PAD_NOT_FOUND", padName);
                x = NativeUnits.CoordToNanometers(pad.GetState_XLocation());
                y = NativeUnits.CoordToNanometers(pad.GetState_YLocation());
            }
            else if (item.TryGetProperty("at_nm", out var at) && at.ValueKind == JsonValueKind.Array && at.GetArrayLength() == 2)
            {
                x = at[0].GetInt64();
                y = at[1].GetInt64();
            }
            else
                throw new ApiException(400, "ROUTER_POINT_INVALID", "Each point needs pad (designator-pin) or at_nm [x, y].");
            points.Add(new(x, y, padName, JsonFields.Bool(item, "layer_change_after", false)));
        }
        if (points[0].Pad is null)
            throw new ApiException(400, "ROUTER_START_PAD_REQUIRED", "The first point must be a pad of the routed net (the router starts on copper).");
        var selectPads = parameters.TryGetProperty("select_pads", out var select) && select.ValueKind == JsonValueKind.Array
            ? select.EnumerateArray().Select(item => item.GetString() ?? "").ToArray() : [];
        foreach (var name in selectPads)
            if (!pads.ContainsKey(name))
                throw new ApiException(404, "ROUTER_PAD_NOT_FOUND", name);
        if (process == "multi" && selectPads.Length < 2)
            throw new ApiException(400, "ROUTER_MULTI_SELECTION_REQUIRED", "Multi-routing needs select_pads: the start pads of every bus member (caller-selected, never the whole board).");
        var settle = (int)JsonFields.Long(parameters, "settle_ms", 700);
        if (settle is < 200 or > 5000)
            throw new ApiException(400, "ROUTER_SETTLE_INVALID", "settle_ms 200..5000");
        return new(path, process, net, nets.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), points.ToArray(), mode, corner, selectPads,
            JsonFields.Bool(parameters, "allow_drc_delta", false), JsonFields.Bool(parameters, "allow_other_copper_changes", false), settle);
    }

    private static Dictionary<string, PCB.IPCB_Pad> PadIndex(PCB.IPCB_Board board)
    {
        var pads = new Dictionary<string, PCB.IPCB_Pad>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in PcbTopologyActions.Objects(board).Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) == "ePadObject"))
        {
            var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(value);
            if (owner is null)
                continue;
            var designator = PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text() ?? owner.GetState_SourceDesignator();
            var pad = (PCB.IPCB_Pad)value;
            pads.TryAdd($"{designator}-{pad.GetState_Name()}", pad);
        }
        return pads;
    }

    private static readonly string[] Fields = ["path", "expected_sha256", "managed_prefix", "id", "process", "net", "also_nets", "points", "conflict_mode", "corner_style", "select_pads", "allow_drc_delta", "allow_other_copper_changes", "settle_ms"];

    /// <summary><c>pcb.routing.interactive.plan</c>: validate the gesture, resolve pads, report the router state. No input is sent.</summary>
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.interactive.plan params", Fields);
        var context = PcbTopologyActions.Open(client, parameters);
        var request = ReadRequest(parameters, context.Board, context.Path);
        var server = context.Server;
        var prefs = Prefs.Read(server);
        var candidate = ServerConfig.Load().IsGovernedCandidatePath(Path.GetFullPath(context.Path).Replace('/', '\\'));
        return new
        {
            schema = "org.etch.pcb-interactive-route-plan",
            version = Version,
            path = context.Path,
            sha256 = HashFile(context.Path),
            governed_candidate_path = candidate,
            process = Processes[request.Process],
            nets = request.Nets,
            points = request.Points.Select(p => new { at_nm = new[] { p.X, p.Y }, pad = p.Pad, layer_change_after = p.LayerChange }),
            conflict_mode = request.ConflictMode ?? prefs.ConflictMode(),
            conflict_mode_settable = prefs.ModeEntry() is not null,
            corner_style = request.CornerStyle ?? CornerName(prefs.PlaceTrackMode),
            select_pads = request.SelectPads,
            blockers = candidate ? Array.Empty<string>() : ["GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED"],
            authority = "read-only request validation over typed pads/nets and public router option exports; no input sent"
        };
    }

    // ---------------------------------------------------------------- apply

    /// <summary><c>pcb.routing.interactive.apply</c>: drive Altium's interactive router through exactly the given clicks.</summary>
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.interactive.apply params", Fields);
        var context = PcbTopologyActions.Open(client, parameters, true);
        var normalized = Path.GetFullPath(context.Path).Replace('/', '\\');
        if (!ServerConfig.Load().IsGovernedCandidatePath(normalized))
            throw new ApiException(403, "GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED", "Interactive routing runs on candidate roots only (canaries/candidates under the work root).", new { path = normalized });
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var prefix = PcbTopologyActions.Required(parameters, "managed_prefix");
        if (prefix.Length < 3)
            throw new ApiException(400, "MANAGED_PREFIX_TOO_SHORT", prefix);
        var id = PcbTopologyActions.Required(parameters, "id");
        var request = ReadRequest(parameters, context.Board, context.Path);
        var firstIndex = PcbTopologyActions.OwnershipIndex(prefix, ItemId(id, 0));
        if (PcbTopologyActions.Objects(context.Board).Any(value => value.GetState_UnionIndex() == firstIndex))
            throw new ApiException(409, "ROUTER_ROUTE_ID_EXISTS", id, new { hint = "delete the owned route first (pcb.routing.topology.apply with this managed_prefix) or pick a new id" });
        var drcBefore = Drc(client, context.Path);
        var server = context.Server;
        var original = Prefs.Read(server);
        var backup = PcbTopologyActions.Backup(context.Path);
        JsonObject? prefsSet = null;
        object? prefsRestored = null;
        JsonObject? gesture = null;
        try
        {
            var before = RouteSnapshot(context.Board);
            try
            {
                prefsSet = SetPrefs(server, original, request.ConflictMode, request.CornerStyle);
                gesture = Drive(client, context, request);
            }
            finally { prefsRestored = RestorePrefs(server, original); }
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = RouteSnapshot(board);
            var created = after.Where(pair => !before.ContainsKey(pair.Key)).Select(pair => pair.Value).ToList();
            var removed = before.Where(pair => !after.ContainsKey(pair.Key)).Select(pair => pair.Value).ToList();
            var routedNets = request.Nets.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (request.Process == "multi")
                foreach (var pad in request.SelectPads)
                    if (PadIndex(board).TryGetValue(pad, out var native) && RoomActions.NetName(native) is { } padNet)
                        routedNets.Add(padNet);
            var foreignCreated = created.Where(c => !routedNets.Contains(c.Net ?? "")).ToList();
            var foreignRemoved = removed.Where(r => !routedNets.Contains(r.Net ?? "") || (r.Union != 0 && (r.Union & unchecked((int)0x7FFF0000)) != PcbTopologyActions.OwnershipNamespace(prefix))).ToList();
            var change = new
            {
                created = created.Select(c => c.Detail).ToArray(),
                removed = removed.Select(r => r.Detail).ToArray(),
                other_net_created = foreignCreated.Count,
                other_or_owned_removed = foreignRemoved.Count
            };
            if (created.Count == 0)
                throw new ApiException(422, "ROUTER_CREATED_NO_COPPER", "Altium's router finished without new copper (blocked, cancelled or a stop-at-first-obstacle end).", new { gesture, change });
            if ((foreignCreated.Count > 0 || foreignRemoved.Count > 0) && !request.AllowOtherCopperChanges)
                throw new ApiException(409, "ROUTER_CHANGED_OTHER_COPPER", "The router changed copper of other nets or owned copper (push/hug modes move obstacles); allow_other_copper_changes is false.", new { change });
            // Adopt: deterministic order -> <id>/<n> ownership in the topology band of managed_prefix.
            var ordered = created.OrderBy(c => c.Family, StringComparer.Ordinal).ThenBy(c => c.Net, StringComparer.Ordinal).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
            var taken = PcbTopologyActions.Objects(board).Select(value => value.GetState_UnionIndex()).Where(value => value != 0).ToHashSet();
            var adopted = new List<object>();
            var ownership = new Dictionary<int, string>();
            server.PreProcess();
            try
            {
                for (var n = 0; n < ordered.Count; n++)
                {
                    var itemId = ItemId(id, n);
                    var index = PcbTopologyActions.OwnershipIndex(prefix, itemId);
                    if (taken.Contains(index) || !ownership.TryAdd(index, ordered[n].Key))
                        throw new ApiException(409, "ROUTE_OWNERSHIP_COLLISION", itemId);
                    ordered[n].Primitive.SetState_UnionIndex(index);
                    adopted.Add(new { id = itemId, ownership_index = index, family = ordered[n].Family, net_name = ordered[n].Net, stable_id = ordered[n].Key });
                }
            }
            finally { server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var persisted = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var readback = RouteSnapshot(persisted);
            var differences = new List<object>();
            foreach (var (index, key) in ownership)
            {
                var owned = readback.Values.Where(r => r.Union == index).ToArray();
                if (owned.Length != 1 || owned[0].Key != key)
                    differences.Add(new { ownership_index = index, expected_stable_id = key, actual = owned.Select(o => o.Key).ToArray() });
            }
            if (differences.Count > 0)
                throw new ApiException(422, "ROUTING_READBACK_MISMATCH", "Adopted router copper did not survive save/close/reopen.", new { differences });
            var drcAfter = Drc(client, context.Path);
            var delta = DrcDelta(drcBefore, drcAfter);
            if (delta.Added.Count > 0 && !request.AllowDrcDelta)
                throw new ApiException(422, "ROUTER_DRC_DELTA", "The routed copper added DRC violations; allow_drc_delta is false.", new { added = delta.Added, removed_count = delta.Removed.Count });
            return new
            {
                status = "applied",
                schema = "org.etch.pcb-interactive-route",
                version = Version,
                path = context.Path,
                backup,
                input_sha256 = PcbTopologyActions.Required(parameters, "expected_sha256"),
                output_sha256 = HashFile(context.Path),
                process = Processes[request.Process],
                conflict_mode = request.ConflictMode ?? original.ConflictMode() ?? LegacyName(original.LegacyMode),
                corner_style = request.CornerStyle ?? CornerName(original.PlaceTrackMode),
                preferences_set = prefsSet,
                preferences_restored = prefsRestored,
                gesture,
                change,
                adopted,
                drc_delta = new { before = Count(drcBefore), after = Count(drcAfter), added = delta.Added, removed = delta.Removed },
                authority = "Altium's own interactive router entered through the governed candidate dispatcher with exact SendInput clicks at PCBLocationToClient points; copper adopted into the topology UnionIndex band; safe-save close/reopen readback; typed batch DRC delta"
            };
        }
        catch (Exception error)
        {
            if (IClientHelper.GetDocumentByPath(client, context.Path) is { } open)
                open.SetModified(false);   // the in-memory router edit is discarded; the backup is restored below
            PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_INTERACTIVE_ROUTE_ROLLED_BACK");
            throw;
        }
    }

    internal static string ItemId(string id, int n) => id + "/" + n.ToString("D3", CultureInfo.InvariantCulture);

    private sealed record RoutePrim(string Key, string Family, string? Net, int Union, PCB.IPCB_Primitive Primitive, object Detail);

    /// <summary>Tracks, arcs and vias by deterministic geometry id (+ occurrence number for exact duplicates).</summary>
    private static Dictionary<string, RoutePrim> RouteSnapshot(PCB.IPCB_Board board)
    {
        var result = new Dictionary<string, RoutePrim>(StringComparer.Ordinal);
        foreach (var value in PcbTopologyActions.Objects(board))
        {
            var family = RoomActions.Family(value);
            if (family is not ("track" or "arc" or "via"))
                continue;
            var baseKey = (RoomActions.StableId(value) ?? "?") + ":" + RoomActions.NetName(value);
            var key = baseKey;
            for (var n = 1; result.ContainsKey(key); n++)
                key = baseKey + "#" + n.ToString(CultureInfo.InvariantCulture);
            result[key] = new(key, family, RoomActions.NetName(value), value.GetState_UnionIndex(), value, RoomActions.PrimitiveDetail(board, value));
        }
        return result;
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static JsonObject Drc(IClient client, string path) =>
        JsonSerializer.SerializeToNode(PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new { path, collision_check = false }, JsonOptions.Default)), JsonOptions.Default) as JsonObject
        ?? throw new ApiException(500, "DRC_RESULT_INVALID", path);

    private static object Count(JsonObject drc) => new { drc_passed = drc["drc_passed"]?.DeepClone(), native_violation_count = drc["native_violation_count"]?.DeepClone() };

    private static (List<JsonNode> Added, List<JsonNode> Removed) DrcDelta(JsonObject before, JsonObject after)
    {
        static List<JsonNode> Rows(JsonObject drc) => (drc["violations"] as JsonArray ?? []).Where(row => row is not null).Select(row => row!).ToList();
        var a = Rows(before).GroupBy(row => row.ToJsonString()).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var b = Rows(after).GroupBy(row => row.ToJsonString()).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var added = Rows(after).GroupBy(row => row.ToJsonString()).SelectMany(g => g.Take(Math.Max(0, g.Count() - a.GetValueOrDefault(g.Key)))).Select(row => row.DeepClone()).Take(50).ToList();
        var removed = Rows(before).GroupBy(row => row.ToJsonString()).SelectMany(g => g.Take(Math.Max(0, g.Count() - b.GetValueOrDefault(g.Key)))).Select(row => row.DeepClone()).Take(50).ToList();
        return (added, removed);
    }

    // ---------------------------------------------------------------- gesture

    private static JsonObject Drive(IClient client, PcbTopologyActions.Context context, Request request)
    {
        var document = IClientHelper.GetDocumentByPath(client, context.Path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.Path);
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        System.Windows.Forms.Application.DoEvents();
        var board = context.Board;
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "");
        graphical.SetIs3D(false);
        var native = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        var xs = request.Points.Select(p => NativeUnits.NanometersToCoord(p.X)).ToArray();
        var ys = request.Points.Select(p => NativeUnits.NanometersToCoord(p.Y)).ToArray();
        var span = Math.Max(Math.Max(xs.Max() - xs.Min(), ys.Max() - ys.Min()), NativeUnits.NanometersToCoord(2_000_000));
        var margin = span / 2;
        native.ZoomOnRect(xs.Min() - margin, ys.Min() - margin, xs.Max() + margin, ys.Max() + margin, false, true);
        System.Windows.Forms.Application.DoEvents();
        var width = native.GraphicalViewForm_ClientWidth();
        var height = native.GraphicalViewForm_ClientHeight();
        var main = new IntPtr(unchecked((long)client.GetMainWindowHandle()));
        var canvas = AnnotationSwapActions.ResolveCanvasWindow(main, width, height);
        var clicks = new List<AnnotationSwapActions.PadClick>();
        for (var i = 0; i < request.Points.Length; i++)
        {
            native.PCBLocationToClient(xs[i], ys[i], out var cx, out var cy);
            if (cx < 0 || cy < 0 || cx >= width || cy >= height)
                throw new ApiException(422, "ROUTER_POINT_OUTSIDE_VIEW", i.ToString(CultureInfo.InvariantCulture), new { width, height, cx, cy });
            var sx = (int)Math.Round(cx * canvas.Width / (double)width);
            var sy = (int)Math.Round(cy * canvas.Height / (double)height);
            clicks.Add(new(request.Points[i].Pad ?? $"p{i}", request.Points[i].Pad ?? "", xs[i], ys[i], cx, cy, sx, sy));
        }
        // Bus: select exactly the caller's pads (restored afterwards).
        var pads = PadIndex(board);
        var selected = new List<PCB.IPCB_Primitive>();
        foreach (var value in PcbTopologyActions.Objects(board).Where(v => v.GetState_Selected()))
        {
            value.SetState_Selected(false);
            selected.Add(value);
        }
        var selectedForRoute = request.SelectPads.Select(name => (PCB.IPCB_Primitive)pads[name]).ToList();
        foreach (var pad in selectedForRoute)
            pad.SetState_Selected(true);
        var events = new ConcurrentQueue<AnnotationSwapActions.WindowEvent>();
        Exception? workerFailure = null;
        string? stopReason = null;
        using var finished = new ManualResetEventSlim(false);
        var settle = request.SettleMs;
        var points = request.Points;
        _ = Task.Run(() =>
        {
            try
            {
                Thread.Sleep(600);
                AnnotationSwapActions.RequireForeground(main);
                for (var i = 0; i < clicks.Count; i++)
                {
                    if (!AnnotationSwapActions.MainWindowOwnsForeground(main)) { stopReason = $"foreground-lost-before-point-{i}"; break; }
                    AnnotationSwapActions.SendCanvasMove(canvas.Handle, clicks[i], events);
                    Thread.Sleep(settle);
                    if (!AnnotationSwapActions.MainWindowOwnsForeground(main)) { stopReason = $"foreground-lost-at-point-{i}"; break; }
                    AnnotationSwapActions.SendNativePadClick(canvas.Handle, clicks[i], events);
                    Thread.Sleep(settle);
                    if (points[i].LayerChange)
                    {
                        if (!AnnotationSwapActions.MainWindowOwnsForeground(main)) { stopReason = $"foreground-lost-at-layer-change-{i}"; break; }
                        AnnotationSwapActions.SendKey(0x6A, events, "sendinput-numpad-star-layer-change");
                        Thread.Sleep(settle);
                    }
                }
            }
            catch (Exception error) { workerFailure = error; }
            finally
            {
                // End the command: Esc only while the Altium main window owns the foreground (never into a dialog).
                try
                {
                    for (var n = 0; n < 3; n++)
                    {
                        Thread.Sleep(400);
                        if (!AnnotationSwapActions.MainWindowOwnsForeground(main)) { stopReason ??= "foreground-lost-at-termination"; break; }
                        AnnotationSwapActions.SendKey(0x1b, events, $"sendinput-escape-{n + 1}");
                    }
                }
                catch (Exception error) { workerFailure ??= error; }
                finished.Set();
            }
        });
        Exception? routeFailure = null;
        var started = DateTimeOffset.UtcNow;
        try
        {
            var parameters = "";
            NativeProcessPolicy.DispatchGovernedCandidate(client, Processes[request.Process], ref parameters, IClientHelper.GetCurrentView(client), context.Path, Directive);
        }
        catch (Exception error) { routeFailure = error; }
        finally
        {
            finished.Wait(TimeSpan.FromMilliseconds(4000 + clicks.Count * (3L * settle)));
            System.Windows.Forms.Application.DoEvents();
            foreach (var pad in selectedForRoute)
                pad.SetState_Selected(false);
            foreach (var value in selected)
                value.SetState_Selected(true);
        }
        var evidence = new JsonObject
        {
            ["process"] = Processes[request.Process],
            ["canvas"] = new JsonObject { ["class"] = canvas.ClassName, ["width"] = canvas.Width, ["height"] = canvas.Height, ["native_width"] = width, ["native_height"] = height },
            ["clicks"] = JsonSerializer.SerializeToNode(clicks.Select(c => new { pad = c.Name, board = new[] { c.BoardX, c.BoardY }, client = new[] { c.ClientX, c.ClientY } }), JsonOptions.Default),
            ["events"] = JsonSerializer.SerializeToNode(events.ToArray().Select(e => new { e.Kind, e.ClientX, e.ClientY, e.Posted, e.UnixMs }), JsonOptions.Default),
            ["command_returned"] = finished.IsSet,
            ["elapsed_ms"] = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
            ["stop_reason"] = stopReason
        };
        if (!finished.IsSet)
            throw new ApiException(422, "ROUTER_GESTURE_TIMEOUT", "The bounded router gesture did not complete.", evidence);
        if (routeFailure is not null)
            throw new ApiException(422, "ROUTER_COMMAND_FAILED", routeFailure.Message, evidence);
        if (workerFailure is not null)
            throw new ApiException(422, "ROUTER_GESTURE_FAILED", workerFailure.Message, evidence);
        if (stopReason is not null)
            throw new ApiException(422, "ROUTER_FOREGROUND_LOST", "A window other than the Altium main window took the foreground (dialog or another process); input stopped.", evidence);
        return evidence;
    }
}
