using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Altium's router, driven three ways (H83 order). <c>inspect</c> reads the public router preferences;
/// <c>pcb.routing.process.apply</c> runs fanout, ActiveRoute, gloss or retrace as process calls on a native selection;
/// <c>pcb.routing.interactive.plan/apply</c> drives the interactive router (PCB:AdvancedRoute and its pair and multi
/// variants, which take their path only from cursor picks) through exactly the caller's picks: system input under the
/// shared foreground lease (26.12 reads the cursor for picks; canvas messages make no copper), the hands-off notice
/// and input guard always on. Candidate
/// roots only; the copper Altium creates is adopted as etch-owned (topology UnionIndex band of <c>managed_prefix</c>),
/// checked by a DRC delta, saved and re-read after close/reopen; any failure restores the hash-bound pre-state and
/// the router preferences.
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

    private static string? LegacyName(int mode) => mode switch { 0 => "ignore", 1 => "walkaround", 2 => "push", _ => null };

    private static PCB.TPlaceTrackMode CornerValue(string corner) => corner switch
    {
        "any-angle" => AltiumEnum.Value<PCB.TPlaceTrackMode>("ePlaceTrackAny"),
        "90" => AltiumEnum.Value<PCB.TPlaceTrackMode>("ePlaceTrack9090"),
        "45" => AltiumEnum.Value<PCB.TPlaceTrackMode>("ePlaceTrack4590"),
        "90-arc" => AltiumEnum.Value<PCB.TPlaceTrackMode>("ePlaceTrack90Arc"),
        _ => throw new ApiException(400, "ROUTER_CORNER_STYLE_UNSUPPORTED", corner)
    };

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

    // ---------------------------------------------------------------- interactive router (input events, H94)

    /// <summary>Conflict modes the legacy typed preference sets before the session starts.</summary>
    private static readonly Dictionary<string, int> LegacyModes = new(StringComparer.Ordinal) { ["ignore"] = 0, ["walkaround"] = 1, ["push"] = 2 };

    /// <summary>Modes reached only inside the routing session (Shift+R cycle, verified on the status bar).</summary>
    private static readonly HashSet<string> SessionModes = new(StringComparer.Ordinal) { "hug-and-push", "stop-at-first" };

    /// <summary>The session conflict mode shown on Altium's status bar, or null when no panel names one.</summary>
    internal static string? StatusMode(IEnumerable<string> texts)
    {
        foreach (var raw in texts)
        {
            var text = raw.ToLowerInvariant();
            if (!text.Contains("obstacle", StringComparison.Ordinal) && !text.Contains("mode", StringComparison.Ordinal))
                continue;
            if (text.Contains("stop at first", StringComparison.Ordinal)) return "stop-at-first";
            if (text.Contains("hug", StringComparison.Ordinal)) return "hug-and-push";
            if (text.Contains("walkaround", StringComparison.Ordinal) || text.Contains("walk around", StringComparison.Ordinal)) return "walkaround";
            if (text.Contains("push", StringComparison.Ordinal)) return "push";
            if (text.Contains("ignor", StringComparison.Ordinal)) return "ignore";
        }
        return null;
    }

    internal sealed record Point(long X, long Y, string? Pad, bool LayerChange);
    internal sealed record Request(string Path, string Process, string[] Nets, Point[] Points, string? ConflictMode, string? CornerStyle, string[] SelectPads,
        bool AllowDrcDelta, bool AllowOtherCopperChanges, int SettleMs, CanvasTransport Transport);

    private static readonly string[] InteractiveFields = ["path", "expected_sha256", "managed_prefix", "id", "process", "net", "also_nets", "points", "conflict_mode", "corner_style",
        "select_pads", "allow_drc_delta", "allow_other_copper_changes", "settle_ms", "input"];

    private static Request ReadRequest(JsonElement parameters, PCB.IPCB_Board board, string path)
    {
        var process = JsonFields.String(parameters, "process") ?? "route";
        if (!Processes.ContainsKey(process))
            throw new ApiException(400, "ROUTER_PROCESS_UNSUPPORTED", process, new { supported = Processes.Keys });
        var nets = new List<string> { PcbTopologyActions.Required(parameters, "net") };
        if (parameters.TryGetProperty("also_nets", out var also) && also.ValueKind == JsonValueKind.Array)
            nets.AddRange(also.EnumerateArray().Select(item => item.GetString() ?? throw new ApiException(400, "INVALID_FIELD_TYPE", "also_nets")));
        if (nets.Count > 16)
            throw new ApiException(400, "ROUTER_TOO_MANY_NETS", "net + also_nets: at most 16 (never the whole board).");
        var known = PcbTopologyActions.Nets(board);
        foreach (var name in nets)
            if (!known.ContainsKey(name))
                throw new ApiException(404, "ROUTER_NET_NOT_FOUND", name);
        var mode = JsonFields.String(parameters, "conflict_mode");
        if (mode is not null && !LegacyModes.ContainsKey(mode) && !SessionModes.Contains(mode))
            throw new ApiException(400, "ROUTER_CONFLICT_MODE_UNSUPPORTED", mode, new { supported = LegacyModes.Keys.Concat(SessionModes), excluded = "autoroute modes (board/area autorouting stays excluded)" });
        var corner = JsonFields.String(parameters, "corner_style");
        if (corner is not null && !CornerStyles.ContainsKey(corner))
            throw new ApiException(400, "ROUTER_CORNER_STYLE_UNSUPPORTED", corner, new { supported = CornerStyles.Keys });
        var transport = (JsonFields.String(parameters, "input") ?? "system-input") switch
        {
            "window-messages" => CanvasTransport.WindowMessages,
            "window-messages-sent" => CanvasTransport.WindowMessagesSent,
            "system-input" => CanvasTransport.SystemInput,
            var other => throw new ApiException(400, "ROUTER_INPUT_UNSUPPORTED", other, new { supported = new[] { "window-messages", "window-messages-sent", "system-input" } })
        };
        var pads = PadIndex(board);
        if (!parameters.TryGetProperty("points", out var spec) || spec.ValueKind != JsonValueKind.Array || spec.GetArrayLength() < 2 || spec.GetArrayLength() > 64)
            throw new ApiException(400, "ROUTER_POINTS_REQUIRED", "points: 2..64 entries (start pad, waypoints, target).");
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
        if (!nets.Contains(RoomActions.NetName(pads[points[0].Pad!]) ?? "", StringComparer.OrdinalIgnoreCase))
            throw new ApiException(409, "ROUTER_START_PAD_NET_MISMATCH", points[0].Pad!, new { pad_net = RoomActions.NetName(pads[points[0].Pad!]), nets });
        var selectPads = parameters.TryGetProperty("select_pads", out var select) && select.ValueKind == JsonValueKind.Array
            ? select.EnumerateArray().Select(item => item.GetString() ?? "").ToArray() : [];
        foreach (var name in selectPads)
            if (!pads.TryGetValue(name, out var pad))
                throw new ApiException(404, "ROUTER_PAD_NOT_FOUND", name);
            else if (!nets.Contains(RoomActions.NetName(pad) ?? "", StringComparer.OrdinalIgnoreCase))
                throw new ApiException(409, "ROUTER_SELECTED_PAD_NET_NOT_DECLARED", name, new { pad_net = RoomActions.NetName(pad), hint = "declare every bus member in net/also_nets" });
        if (process == "multi" && selectPads.Length < 2)
            throw new ApiException(400, "ROUTER_MULTI_SELECTION_REQUIRED", "Multi-routing needs select_pads: the start pads of every bus member (caller-selected, never the whole board).");
        if (process == "diff-pair" && nets.Count != 2)
            throw new ApiException(400, "ROUTER_DIFF_PAIR_NETS_REQUIRED", "Differential-pair routing needs net + also_nets = the two member nets.");
        var settle = (int)JsonFields.Long(parameters, "settle_ms", 700);
        if (settle is < 200 or > 5000)
            throw new ApiException(400, "ROUTER_SETTLE_INVALID", "settle_ms 200..5000");
        return new(path, process, nets.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), points.ToArray(), mode, corner, selectPads,
            JsonFields.Bool(parameters, "allow_drc_delta", false), JsonFields.Bool(parameters, "allow_other_copper_changes", false), settle, transport);
    }

    /// <summary><c>pcb.routing.interactive.plan</c>: validate the picks, resolve pads, report router state and the input route. No input is sent.</summary>
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.interactive.plan params", InteractiveFields);
        var context = PcbTopologyActions.Open(client, parameters);
        var request = ReadRequest(parameters, context.Board, context.Path);
        var prefs = Prefs.Read(context.Server);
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
            conflict_mode = request.ConflictMode ?? LegacyName(prefs.LegacyMode),
            conflict_mode_route = request.ConflictMode is null ? "unchanged" : LegacyModes.ContainsKey(request.ConflictMode) ? "typed InteractiveRouteMode before the session" : "in-session Shift+R cycle verified on the status bar",
            corner_style = request.CornerStyle ?? CornerName(prefs.PlaceTrackMode),
            select_pads = request.SelectPads,
            input = InputName(request.Transport),
            uses_system_cursor = request.Transport == CanvasTransport.SystemInput,
            hands_off_notice = true,
            blockers = candidate ? Array.Empty<string>() : ["GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED"],
            authority = "read-only request validation over typed pads/nets and public router options; no input sent"
        };
    }

    /// <summary><c>pcb.routing.interactive.apply</c>: drive Altium's interactive router through exactly the given picks.</summary>
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.interactive.apply params", InteractiveFields);
        var context = PcbTopologyActions.Open(client, parameters, true);
        var normalized = Path.GetFullPath(context.Path).Replace('/', '\\');
        if (!ServerConfig.Load().IsGovernedCandidatePath(normalized))
            throw new ApiException(403, "GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED", "Interactive routing runs on candidate roots only.", new { path = normalized });
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var prefix = PcbTopologyActions.Required(parameters, "managed_prefix");
        if (prefix.Length < 3)
            throw new ApiException(400, "MANAGED_PREFIX_TOO_SHORT", prefix);
        var id = PcbTopologyActions.Required(parameters, "id");
        var request = ReadRequest(parameters, context.Board, context.Path);
        if (PcbTopologyActions.Objects(context.Board).Any(value => value.GetState_UnionIndex() == PcbTopologyActions.OwnershipIndex(prefix, ItemId(id, 0))))
            throw new ApiException(409, "ROUTER_ROUTE_ID_EXISTS", id, new { hint = "delete the owned route first or pick a new id" });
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
            JsonObject restored;
            try
            {
                prefsSet = SetPrefs(server, original, request.ConflictMode, request.CornerStyle);
                gesture = Drive(client, context, request);
            }
            finally { restored = RestorePrefs(server, original); prefsRestored = restored; }
            if (restored["restored"]?.GetValue<bool>() != true)
                throw new ApiException(500, "ROUTER_PREFERENCE_RESTORE_FAILED", "Router preferences differ from the pre-call state after the restore.", new { preferences = restored, gesture });
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = RouteSnapshot(board);
            var created = after.Where(pair => !before.ContainsKey(pair.Key)).Select(pair => pair.Value).ToList();
            var removed = before.Where(pair => !after.ContainsKey(pair.Key)).Select(pair => pair.Value).ToList();
            var routedNets = request.Nets.ToHashSet(StringComparer.OrdinalIgnoreCase);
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
                throw new ApiException(422, "ROUTER_CREATED_NO_COPPER", "Altium's router finished without new copper (blocked, cancelled or the picks did not reach the router).", new { gesture, change });
            if ((foreignCreated.Count > 0 || foreignRemoved.Count > 0) && !request.AllowOtherCopperChanges)
                throw new ApiException(409, "ROUTER_CHANGED_OTHER_COPPER", "The router changed copper of other nets or owned copper (push modes move obstacles); allow_other_copper_changes is false.", new { gesture, change });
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
                    ordered[n].Primitive.BeginModify();
                    try { ordered[n].Primitive.SetState_UnionIndex(index); }
                    finally { ordered[n].Primitive.EndModify(); }
                    adopted.Add(new { id = itemId, ownership_index = index, family = ordered[n].Family, net_name = ordered[n].Net, stable_id = ordered[n].Key });
                }
            }
            finally { server.PostProcess(); }
            var shaBeforeSave = HashFile(context.Path);
            var modifiedBeforeSave = context.Document.GetModified();
            PcbTopologyActions.SaveReopen(client, context);
            var shaAfterSave = HashFile(context.Path);
            var persisted = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var readback = RouteSnapshot(persisted);
            var differences = ownership.Where(pair => readback.Values.Count(r => r.Union == pair.Key && r.Key == pair.Value) != 1)
                .Select(pair => (object)new { ownership_index = pair.Key, expected_stable_id = pair.Value }).ToList();
            if (differences.Count > 0)
                throw new ApiException(422, "ROUTING_READBACK_MISMATCH", "Adopted router copper did not survive save/close/reopen.", new { differences, readback = readback.Values.Where(r => routedNets.Contains(r.Net ?? "")).Select(r => new { r.Key, r.Union }).Take(40).ToArray(), sha_before_save = shaBeforeSave, sha_after_save = shaAfterSave, modified_before_save = modifiedBeforeSave, gesture });
            var drcAfter = Drc(client, context.Path);
            var delta = DrcDelta(drcBefore, drcAfter);
            if (delta.Added.Count > 0 && !request.AllowDrcDelta)
                throw new ApiException(422, "ROUTER_DRC_DELTA", "The routed copper added DRC violations; allow_drc_delta is false.", new { added = delta.Added, removed_count = delta.Removed.Count, gesture });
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
                conflict_mode = request.ConflictMode ?? LegacyName(original.LegacyMode),
                corner_style = request.CornerStyle ?? CornerName(original.PlaceTrackMode),
                preferences_set = prefsSet,
                preferences_restored = prefsRestored,
                gesture,
                change,
                adopted,
                drc_delta = new { before = Count(drcBefore), after = Count(drcAfter), added = delta.Added, removed = delta.Removed },
                authority = "Altium's own interactive router entered through the governed candidate dispatcher; picks at PCBLocationToClient points fed as " +
                    (request.Transport == CanvasTransport.SystemInput ? "system input under the cross-instance foreground lease" : "window messages to the canvas (no system cursor)") +
                    "; hands-off notice + real-input guard; copper adopted into the topology UnionIndex band; safe-save close/reopen readback; typed batch DRC delta"
            };
        }
        catch (Exception error)
        {
            try
            {
                if (IClientHelper.GetDocumentByPath(client, context.Path) is { } open)
                    open.SetModified(false);
            }
            catch (Exception) { /* a destroyed native object must not skip the rollback below */ }   // the in-memory router edit is discarded; the backup is restored below
            PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_INTERACTIVE_ROUTE_ROLLED_BACK");
            throw;
        }
    }

    /// <summary>Set conflict mode (typed legacy preference) and corner style; read back.</summary>
    private static JsonObject SetPrefs(PCB.IPCB_ServerInterface server, Prefs original, string? mode, string? corner)
    {
        var evidence = new JsonObject();
        if (mode is not null && LegacyModes.TryGetValue(mode, out var legacy))
        {
            var system = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(503, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "");
            PCB.IPCB_SystemOptionsHelper.SetState_InteractiveRouteMode(system, (PCB.TInteractiveRouteMode)legacy);
            var read = (int)PCB.IPCB_SystemOptionsHelper.GetState_InteractiveRouteMode(system);
            if (read != legacy)
                throw new ApiException(422, "ROUTER_PREFERENCE_READBACK_MISMATCH", "InteractiveRouteMode", new { expected = legacy, actual = read });
            evidence["conflict_mode"] = new JsonObject { ["store"] = "legacy-typed", ["key"] = "InteractiveRouteMode", ["before"] = original.LegacyMode, ["set"] = read };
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

    private static void ImportStore(PCB.IPCB_ServerInterface server, string store, string text)
    {
        if (store == "system")
            (PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(503, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "")).Import_FromParameters(0, text);
        else
            (PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(server) ?? throw new ApiException(503, "PCB_ROUTING_OPTIONS_UNAVAILABLE", "")).Import_FromParameters(0, text);
    }

    private static List<string> Differences(List<KeyValuePair<string, string>> expected, List<KeyValuePair<string, string>> actual)
    {
        var a = expected.ToLookup(p => p.Key, p => p.Value);
        var b = actual.ToLookup(p => p.Key, p => p.Value);
        return a.Select(g => g.Key).Union(b.Select(g => g.Key)).Where(key => !a[key].SequenceEqual(b[key])).Order(StringComparer.Ordinal).Take(40).ToList();
    }

    /// <summary>Restore the typed router preferences and every exported option key the session changed; never throws (the caller decides).</summary>
    private static JsonObject RestorePrefs(PCB.IPCB_ServerInterface server, Prefs original)
    {
        var result = new JsonObject();
        try
        {
            var routing = PCB.IPCB_ServerInterfaceHelper.GetState_InteractiveRoutingOptions(server) ?? throw new ApiException(503, "PCB_ROUTING_OPTIONS_UNAVAILABLE", "");
            var system = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(503, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "");
            var changed = new JsonObject();
            var now = Prefs.Read(server);
            foreach (var store in new[] { "system", "interactive_routing" })
                if (now.Stores[store] != original.Stores[store])
                {
                    changed[store] = new JsonArray(Differences(Parse(original.Stores[store]), Parse(now.Stores[store])).Select(k => (JsonNode?)k).ToArray());
                    ImportStore(server, store, original.Stores[store]);
                }
            if ((int)PCB.IPCB_SystemOptionsHelper.GetState_InteractiveRouteMode(system) != original.LegacyMode)
                PCB.IPCB_SystemOptionsHelper.SetState_InteractiveRouteMode(system, (PCB.TInteractiveRouteMode)original.LegacyMode);
            if ((int)PCB.IPCB_InteractiveRoutingOptionsHelper.GetState_PlaceTrackMode(routing) != original.PlaceTrackMode)
                PCB.IPCB_InteractiveRoutingOptionsHelper.SetState_PlaceTrackMode(routing, (PCB.TPlaceTrackMode)original.PlaceTrackMode);
            var after = Prefs.Read(server);
            var remaining = new[] { "system", "interactive_routing" }.SelectMany(store => Differences(Parse(original.Stores[store]), Parse(after.Stores[store])).Select(d => store + ":" + d)).ToList();
            if (after.PlaceTrackMode != original.PlaceTrackMode) remaining.Add("PlaceTrackMode");
            if (after.LegacyMode != original.LegacyMode) remaining.Add("InteractiveRouteMode");
            result["changed_during_session"] = changed;
            result["restored"] = remaining.Count == 0;
            result["remaining_differences"] = new JsonArray(remaining.Select(k => (JsonNode?)k).ToArray());
        }
        catch (Exception error)
        {
            result["restored"] = false;
            result["error"] = error.GetBaseException().Message;
        }
        return result;
    }

    private static string InputName(CanvasTransport transport) => transport switch
    {
        CanvasTransport.WindowMessages => "window-messages",
        CanvasTransport.WindowMessagesSent => "window-messages-sent",
        _ => "system-input"
    };

    private sealed record Pick(int Index, string Label, long BoardX, long BoardY, int ClientX, int ClientY);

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
        var canvas = CanvasInput.ResolveCanvas(main);
        var picks = new List<Pick>();
        for (var i = 0; i < request.Points.Length; i++)
        {
            native.PCBLocationToClient(xs[i], ys[i], out var cx, out var cy);
            if (cx < 0 || cy < 0 || cx >= width || cy >= height)
                throw new ApiException(422, "ROUTER_POINT_OUTSIDE_VIEW", i.ToString(CultureInfo.InvariantCulture), new { width, height, cx, cy });
            picks.Add(new(i, request.Points[i].Pad ?? $"p{i}", request.Points[i].X, request.Points[i].Y,
                (int)Math.Round(cx * canvas.Width / (double)width), (int)Math.Round(cy * canvas.Height / (double)height)));
        }
        // Selection: exactly the caller's pads (multi-route), restored afterwards.
        var pads = PadIndex(board);
        var selected = PcbTopologyActions.Objects(board).Where(v => v.GetState_Selected()).ToList();
        foreach (var value in selected)
            value.SetState_Selected(false);
        var selectedForRoute = request.SelectPads.Select(name => (PCB.IPCB_Primitive)pads[name]).ToList();
        foreach (var pad in selectedForRoute)
            pad.SetState_Selected(true);
        var statusBefore = CanvasInput.StatusTexts();
        var uiDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var systemOptions = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(context.Server) ?? throw new ApiException(503, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "");
        var modeReads = new JsonArray();
        // The session conflict mode: the typed preference read on the UI thread while the router runs (bounded wait),
        // else a status-bar panel; null = unreadable (session-only modes then fail closed).
        string? SessionMode(string when)
        {
            int? raw = null;
            try
            {
                raw = uiDispatcher.Invoke<int?>(() => (int)PCB.IPCB_SystemOptionsHelper.GetState_InteractiveRouteMode(systemOptions),
                    System.Windows.Threading.DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromSeconds(2));
            }
            catch (Exception) { raw = null; }
            var texts = CanvasInput.StatusTexts();
            var status = StatusMode(texts);
            var typed = raw is { } value && value >= 0 && value < ConflictModes.Length ? ConflictModes[value] : null;
            lock (modeReads)
                modeReads.Add(new JsonObject { ["when"] = when, ["typed_raw"] = raw, ["typed_mode"] = typed, ["status_mode"] = status, ["status_texts"] = texts.Count });
            return status ?? typed;
        }
        var statusSamples = new JsonArray();
        var cursorSamples = new JsonArray();
        string? stopReason = null;
        Exception? workerFailure = null;
        Exception? routeFailure = null;
        var commandReturned = 0;
        var started = DateTimeOffset.UtcNow;
        var settle = request.SettleMs;
        object? restoration;
        CanvasEvent[] gestureEvents;
        JsonObject? noticeEvidence;
        object? windowFacts;
        long dispatchStarted = 0, dispatchReturned = 0;
        object? targets;
        using (var input = new CanvasInput(main, canvas, request.Transport))
        {
            windowFacts = input.WindowFacts();
            targets = picks.Select(p => { var t = input.InputTarget(p.ClientX, p.ClientY); return new { pick = p.Index, hwnd_class = t.ClassName, is_canvas = t.Handle == canvas.Handle, client = new[] { t.X, t.Y } }; }).ToArray();
            using var finished = new ManualResetEventSlim(false);
            using var pumping = new ManualResetEventSlim(false);
            _ = Task.Run(() =>
            {
                try
                {
                    // The router command starts when the UI thread pumps after the dispatch; picks go in after that.
                    if (!pumping.Wait(TimeSpan.FromSeconds(10)))
                        throw new ApiException(422, "ROUTER_COMMAND_NOT_STARTED", "The UI thread did not start pumping after the router dispatch.");
                    Thread.Sleep(600);
                    for (var i = 0; i < picks.Count; i++)
                    {
                        var pick = picks[i];
                        if (i > 0)
                        {
                            // The router follows the cursor: approach the pick in small steps like a hand would.
                            var from = picks[i - 1];
                            var steps = Math.Clamp((int)(Math.Sqrt(Math.Pow(pick.ClientX - from.ClientX, 2) + Math.Pow(pick.ClientY - from.ClientY, 2)) / 8), 4, 120);
                            for (var k = 1; k < steps; k++)
                            {
                                input.Move(from.ClientX + (pick.ClientX - from.ClientX) * k / steps, from.ClientY + (pick.ClientY - from.ClientY) * k / steps);
                                Thread.Sleep(12);
                            }
                        }
                        input.Move(pick.ClientX, pick.ClientY);
                        Thread.Sleep(settle);
                        input.Click(pick.ClientX, pick.ClientY);
                        var real = input.CursorInClient();
                        lock (cursorSamples)
                            cursorSamples.Add(new JsonObject { ["pick"] = i, ["requested_client"] = new JsonArray(pick.ClientX, pick.ClientY), ["real_cursor_client"] = new JsonArray(real.X, real.Y) });
                        Thread.Sleep(settle);
                        if (i == 0)
                        {
                            _ = SessionMode("after-start-pick");
                            var texts = CanvasInput.StatusTexts();
                            lock (statusSamples)
                                statusSamples.Add(new JsonObject { ["after_pick"] = 0, ["texts"] = new JsonArray(texts.Select(t => (JsonNode?)t).ToArray()), ["mode"] = StatusMode(texts) });
                            if (request.ConflictMode is { } wanted && SessionModes.Contains(wanted))
                            {
                                var reached = false;
                                for (var n = 0; n < 8 && !reached; n++)
                                {
                                    var mode = SessionMode("cycle-" + n);
                                    if (mode is null) { input.Abort("conflict-mode-unreadable"); break; }
                                    if (mode == wanted) { reached = true; break; }
                                    input.Key(0x52, shift: true);   // Shift+R: next conflict mode of this session
                                    Thread.Sleep(settle);
                                }
                                if (!reached)
                                    input.Abort("conflict-mode-not-reached");
                                input.ThrowIfAborted();
                            }
                        }
                        if (request.Points[i].LayerChange)
                        {
                            input.Key(0x6A);   // numpad *: next signal layer with a via
                            Thread.Sleep(settle);
                        }
                    }
                }
                catch (Exception error) { workerFailure = error; }
                finally
                {
                    // End the command: Esc ends the current route, a second Esc leaves the router. SendInput only while
                    // nothing aborted and Altium owns the foreground; otherwise posted keys (never fights the user).
                    for (var n = 0; n < 3; n++)
                    {
                        try
                        {
                            var posted = input.Aborted || input.Transport == CanvasTransport.WindowMessages || !input.MainOwnsForeground();
                            input.Key(0x1B, force: posted);
                        }
                        catch (Exception) { /* window gone */ }
                        Thread.Sleep(450);
                    }
                    finished.Set();
                }
            });
            dispatchStarted = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try
            {
                var processParameters = "";
                NativeProcessPolicy.DispatchGovernedCandidate(client, Processes[request.Process], ref processParameters, IClientHelper.GetCurrentView(client), context.Path, Directive);
                dispatchReturned = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // Pump: the router runs its own loop inside this pump until the final Esc ends it.
                pumping.Set();
                var deadline = DateTimeOffset.UtcNow.AddMilliseconds(15000 + picks.Count * 4L * settle);
                while (!finished.IsSet && DateTimeOffset.UtcNow < deadline)
                {
                    System.Windows.Forms.Application.DoEvents();
                    Thread.Sleep(10);
                }
                for (var n = 0; n < 20; n++)
                {
                    System.Windows.Forms.Application.DoEvents();
                    Thread.Sleep(10);
                }
                commandReturned = finished.IsSet ? 1 : 0;
            }
            catch (Exception error) { routeFailure = error; }
            finally
            {
                pumping.Set();
                finished.Wait(TimeSpan.FromSeconds(5));
                foreach (var pad in selectedForRoute)
                    try { pad.SetState_Selected(false); } catch (Exception) { }
                foreach (var value in selected)
                    try { value.SetState_Selected(true); } catch (Exception) { }
            }
            stopReason = input.AbortReason;
            noticeEvidence = new JsonObject
            {
                ["shown"] = true,
                ["text"] = CanvasInput.NoticeText,
                ["bounds"] = new JsonArray(input.NoticeBounds.X, input.NoticeBounds.Y, input.NoticeBounds.Width, input.NoticeBounds.Height),
                ["real_input_events"] = input.RealInputEvents
            };
            gestureEvents = input.Events.ToArray();
            input.Dispose();
            restoration = input.Restoration();
        }
        var evidence = new JsonObject
        {
            ["process"] = Processes[request.Process],
            ["input"] = InputName(request.Transport),
            ["uses_system_cursor"] = request.Transport == CanvasTransport.SystemInput,
            ["canvas"] = new JsonObject { ["class"] = canvas.ClassName, ["width"] = canvas.Width, ["height"] = canvas.Height, ["native_width"] = width, ["native_height"] = height },
            ["picks"] = JsonSerializer.SerializeToNode(picks.Select(p => new { p.Index, p.Label, board_nm = new[] { p.BoardX, p.BoardY }, client = new[] { p.ClientX, p.ClientY } }), JsonOptions.Default),
            ["cursor_samples"] = cursorSamples,
            ["status_before"] = new JsonArray(statusBefore.Select(t => (JsonNode?)t).ToArray()),
            ["status_samples"] = statusSamples,
            ["session_mode_reads"] = modeReads,
            ["events"] = JsonSerializer.SerializeToNode(gestureEvents.Select(e => new { e.Kind, e.ClientX, e.ClientY, e.Code, e.Delivered, e.UnixMs }), JsonOptions.Default),
            ["hands_off_notice"] = noticeEvidence,
            ["window_facts"] = JsonSerializer.SerializeToNode(windowFacts, JsonOptions.Default),
            ["input_targets"] = JsonSerializer.SerializeToNode(targets, JsonOptions.Default),
            ["restoration"] = JsonSerializer.SerializeToNode(restoration, JsonOptions.Default),
            ["dispatch_started_unix_ms"] = dispatchStarted,
            ["dispatch_returned_unix_ms"] = dispatchReturned,
            ["gesture_completed"] = commandReturned == 1,
            ["elapsed_ms"] = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
            ["stop_reason"] = stopReason
        };
        if (commandReturned != 1 && stopReason is null && routeFailure is null && workerFailure is null)
            throw new ApiException(422, "ROUTER_GESTURE_TIMEOUT", "The bounded router gesture did not complete.", evidence);
        if (stopReason is not null)
            throw new ApiException(409, "HANDS_OFF_INPUT_ABORTED", "Routing input stopped (" + stopReason + "); the board is restored.", evidence);
        if (routeFailure is not null)
            throw new ApiException(422, "ROUTER_COMMAND_FAILED", routeFailure.Message, evidence);
        if (workerFailure is not null)
            throw new ApiException(422, "ROUTER_GESTURE_FAILED", workerFailure.GetBaseException().Message, evidence);
        return evidence;
    }


    // ---------------------------------------------------------------- native router process calls (H83)

    /// <summary>Altium router commands run as process calls on a native selection: no keyboard or mouse input.</summary>
    internal static readonly Dictionary<string, (string Process, string Parameters)> Operations = new(StringComparer.Ordinal)
    {
        ["fanout"] = ("PCB:Fanout", "Action=Selected"),
        ["activeroute"] = ("ActiveRouteOptions:ActiveRouteCmd", "Action=SelectedPrims|UpdateCaption=False"),
        ["gloss"] = ("PCB:Gloss", "Track=True"),
        ["retrace"] = ("PCB:Retrace", "Track=True")
    };

    private static readonly string[] ProcessFields = ["path", "expected_sha256", "managed_prefix", "id", "operation", "component", "nets", "route_id", "allow_drc_delta", "allow_other_copper_changes"];

    /// <summary><c>pcb.routing.process.apply</c>: one Altium router command on exactly the caller's selection
    /// (fanout: one component; activeroute: the connections of 1..8 nets; gloss/retrace: the owned copper of one
    /// earlier route id). Candidate roots only; the new copper is adopted as etch-owned, DRC delta, save/reopen
    /// readback, rollback on failure. Whole-board commands are not reachable.</summary>
    internal static object ProcessApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.process.apply params", ProcessFields);
        var context = PcbTopologyActions.Open(client, parameters, true);
        var normalized = Path.GetFullPath(context.Path).Replace('/', '\\');
        if (!ServerConfig.Load().IsGovernedCandidatePath(normalized))
            throw new ApiException(403, "GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED", "Router process calls run on candidate roots only.", new { path = normalized });
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var prefix = PcbTopologyActions.Required(parameters, "managed_prefix");
        if (prefix.Length < 3)
            throw new ApiException(400, "MANAGED_PREFIX_TOO_SHORT", prefix);
        var id = PcbTopologyActions.Required(parameters, "id");
        var operation = PcbTopologyActions.Required(parameters, "operation");
        if (!Operations.TryGetValue(operation, out var command))
            throw new ApiException(400, "ROUTER_OPERATION_UNSUPPORTED", operation, new { supported = Operations.Keys });
        var board = context.Board;
        var objects = PcbTopologyActions.Objects(board);
        if (objects.Any(value => value.GetState_UnionIndex() == PcbTopologyActions.OwnershipIndex(prefix, ItemId(id, 0))))
            throw new ApiException(409, "ROUTER_ROUTE_ID_EXISTS", id);
        var targets = new List<PCB.IPCB_Primitive>();
        var routedNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previouslyOwned = new HashSet<int>();
        switch (operation)
        {
            case "fanout":
            {
                var designator = PcbTopologyActions.Required(parameters, "component");
                var matches = objects.Where(v => AltiumEnum.NameOf((PCB.TObjectId)v.Internal_GetState_ObjectID()) == "eComponentObject")
                    .Cast<PCB.IPCB_Component>().Where(c => string.Equals(PCB.IPCB_ComponentHelper.GetState_Name(c)?.GetState_Text(), designator, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1)
                    throw new ApiException(404, "ROUTER_COMPONENT_NOT_FOUND", designator, new { matches = matches.Length });
                targets.Add(matches[0]);
                foreach (var pad in PadIndex(board).Where(p => p.Key.StartsWith(designator + "-", StringComparison.OrdinalIgnoreCase)))
                    if (RoomActions.NetName(pad.Value) is { } net)
                        routedNets.Add(net);
                break;
            }
            case "activeroute":
            {
                if (!parameters.TryGetProperty("nets", out var spec) || spec.ValueKind != JsonValueKind.Array || spec.GetArrayLength() is < 1 or > 8)
                    throw new ApiException(400, "ROUTER_NETS_REQUIRED", "nets: 1..8 net names (never the whole board).");
                var known = PcbTopologyActions.Nets(board);
                foreach (var item in spec.EnumerateArray())
                    if (item.GetString() is not { } name || !known.ContainsKey(name))
                        throw new ApiException(404, "ROUTER_NET_NOT_FOUND", item.ToString());
                    else
                        routedNets.Add(name);
                // The board iterator does not return ratsnest connections (26.12 live): select the nets' pads instead.
                targets.AddRange(objects.Where(v => AltiumEnum.NameOf((PCB.TObjectId)v.Internal_GetState_ObjectID()) is "eConnectionObject" or "ePadObject" && routedNets.Contains(RoomActions.NetName(v) ?? "")));
                if (targets.Count == 0)
                    throw new ApiException(409, "ROUTER_NO_UNROUTED_CONNECTIONS", string.Join(",", routedNets));
                break;
            }
            default:
            {
                var routeId = PcbTopologyActions.Required(parameters, "route_id");
                for (var n = 0; n < 1000; n++)
                {
                    var index = PcbTopologyActions.OwnershipIndex(prefix, ItemId(routeId, n));
                    var owned = objects.Where(v => v.GetState_UnionIndex() == index).ToArray();
                    if (owned.Length == 0)
                        break;
                    targets.AddRange(owned.Where(v => RoomActions.Family(v) is "track" or "arc"));
                    previouslyOwned.Add(index);
                    foreach (var v in owned)
                        if (RoomActions.NetName(v) is { } net)
                            routedNets.Add(net);
                }
                if (targets.Count == 0)
                    throw new ApiException(404, "ROUTER_OWNED_ROUTE_NOT_FOUND", routeId);
                break;
            }
        }
        var drcBefore = Drc(client, context.Path);
        var backup = PcbTopologyActions.Backup(context.Path);
        var selected = objects.Where(v => v.GetState_Selected()).ToList();
        object? dispatch = null;
        try
        {
            var before = RouteSnapshot(board);
            var document = IClientHelper.GetDocumentByPath(client, context.Path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.Path);
            ForegroundLease.ShowDocument(client, document);
            foreach (var value in selected)
                value.SetState_Selected(false);
            foreach (var value in targets)
                value.SetState_Selected(true);
            var started = DateTimeOffset.UtcNow;
            try
            {
                var processParameters = command.Parameters;
                NativeProcessPolicy.DispatchGovernedCandidate(client, command.Process, ref processParameters, IClientHelper.GetCurrentView(client), context.Path, Directive);
                System.Windows.Forms.Application.DoEvents();
            }
            finally
            {
                foreach (var value in targets)
                    try { value.SetState_Selected(false); } catch (Exception) { /* rewritten by the command */ }
                foreach (var value in selected)
                    try { value.SetState_Selected(true); } catch (Exception) { }
            }
            dispatch = new { process = command.Process, parameters = command.Parameters, selected = targets.Count, elapsed_ms = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds };
            var current = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = RouteSnapshot(current);
            var created = after.Where(pair => !before.ContainsKey(pair.Key)).Select(pair => pair.Value).ToList();
            var removed = before.Where(pair => !after.ContainsKey(pair.Key)).Select(pair => pair.Value).ToList();
            var foreignCreated = created.Where(c => !routedNets.Contains(c.Net ?? "")).ToList();
            var foreignRemoved = removed.Where(r => !routedNets.Contains(r.Net ?? "") || (r.Union != 0 && (r.Union & unchecked((int)0x7FFF0000)) != PcbTopologyActions.OwnershipNamespace(prefix))).ToList();
            var keptOwned = previouslyOwned.Where(index => after.Values.Any(r => r.Union == index)).Count();
            var change = new
            {
                created = created.Select(c => c.Detail).ToArray(),
                removed = removed.Select(r => r.Detail).ToArray(),
                other_net_created = foreignCreated.Count,
                other_or_owned_removed = foreignRemoved.Count,
                owned_items_before = previouslyOwned.Count,
                owned_items_still_present = keptOwned,
                created_already_owned = created.Count(c => c.Union != 0 && (c.Union & unchecked((int)0x7FFF0000)) == PcbTopologyActions.OwnershipNamespace(prefix))
            };
            if (created.Count == 0)
                throw new ApiException(422, "ROUTER_CREATED_NO_COPPER", "The router command finished without new copper.", new { dispatch, change });
            if ((foreignCreated.Count > 0 || foreignRemoved.Count > 0) && !JsonFields.Bool(parameters, "allow_other_copper_changes", false))
                throw new ApiException(409, "ROUTER_CHANGED_OTHER_COPPER", "The router changed copper outside the selection's nets or owned copper of another prefix.", new { change });
            var ordered = created.Where(c => c.Union == 0 || (c.Union & unchecked((int)0x7FFF0000)) != PcbTopologyActions.OwnershipNamespace(prefix))
                .OrderBy(c => c.Family, StringComparer.Ordinal).ThenBy(c => c.Net, StringComparer.Ordinal).ThenBy(c => c.Key, StringComparer.Ordinal).ToList();
            var taken = PcbTopologyActions.Objects(current).Select(v => v.GetState_UnionIndex()).Where(v => v != 0).ToHashSet();
            var adopted = new List<object>();
            var ownership = new Dictionary<int, string>();
            context.Server.PreProcess();
            try
            {
                for (var n = 0; n < ordered.Count; n++)
                {
                    var itemId = ItemId(id, n);
                    var index = PcbTopologyActions.OwnershipIndex(prefix, itemId);
                    if (taken.Contains(index) || !ownership.TryAdd(index, ordered[n].Key))
                        throw new ApiException(409, "ROUTE_OWNERSHIP_COLLISION", itemId);
                    ordered[n].Primitive.BeginModify();
                    try { ordered[n].Primitive.SetState_UnionIndex(index); }
                    finally { ordered[n].Primitive.EndModify(); }
                    adopted.Add(new { id = itemId, ownership_index = index, family = ordered[n].Family, net_name = ordered[n].Net, stable_id = ordered[n].Key });
                }
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var persisted = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var readback = RouteSnapshot(persisted);
            var differences = ownership.Where(pair => readback.Values.Count(r => r.Union == pair.Key && r.Key == pair.Value) != 1)
                .Select(pair => (object)new { ownership_index = pair.Key, expected_stable_id = pair.Value }).ToList();
            if (differences.Count > 0)
                throw new ApiException(422, "ROUTING_READBACK_MISMATCH", "Adopted router copper did not survive save/close/reopen.", new { differences, readback = readback.Values.Where(r => routedNets.Contains(r.Net ?? "")).Select(r => new { r.Key, r.Union }).Take(40).ToArray() });
            var drcAfter = Drc(client, context.Path);
            var delta = DrcDelta(drcBefore, drcAfter);
            if (delta.Added.Count > 0 && !JsonFields.Bool(parameters, "allow_drc_delta", false))
                throw new ApiException(422, "ROUTER_DRC_DELTA", "The router copper added DRC violations; allow_drc_delta is false.", new { added = delta.Added, removed_count = delta.Removed.Count });
            return new
            {
                status = "applied",
                schema = "org.etch.pcb-routing-process",
                version = Version,
                path = context.Path,
                backup,
                input_sha256 = PcbTopologyActions.Required(parameters, "expected_sha256"),
                output_sha256 = HashFile(context.Path),
                operation,
                dispatch,
                change,
                adopted,
                drc_delta = new { before = Count(drcBefore), after = Count(drcAfter), added = delta.Added, removed = delta.Removed },
                authority = "Altium router command as a governed process call on a native API selection (no input events); copper adopted into the topology UnionIndex band; safe-save close/reopen readback; typed batch DRC delta"
            };
        }
        catch (Exception error)
        {
            try
            {
                if (IClientHelper.GetDocumentByPath(client, context.Path) is { } open)
                    open.SetModified(false);
            }
            catch (Exception) { /* a destroyed native object must not skip the rollback below */ }
            PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_ROUTING_PROCESS_ROLLED_BACK");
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

    private static string HashFile(string path) => ProviderData.FileSha256.Hex(path);

    private static JsonObject Drc(IClient client, string path) =>
        JsonSerializer.SerializeToNode(PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new { path, collision_check = false }, JsonOptions.Default)), JsonOptions.Default) as JsonObject
        ?? throw new ApiException(500, "DRC_RESULT_INVALID", path);

    private static object Count(JsonObject drc) => new { drc_passed = drc["drc_passed"]?.DeepClone(), native_violation_count = drc["native_violation_count"]?.DeepClone() };

    /// <summary>Violation identity for a delta: rule + descriptor. Altium renumbers the violation names ("0456: Track / Pad")
    /// on every run, so the raw rows are not comparable.</summary>
    internal static string ViolationKey(JsonNode row)
    {
        var rule = row["rule"]?["name"]?.ToString() ?? "";
        var text = row["short_descriptor"]?.ToString() ?? row["description"]?.ToString() ?? "";
        // An unrouted connection is renamed when one end gets copper ("Pad U2-2 and Pad R5-1" becomes "Pad U2-2 and
        // Track ..."): count unrouted connections per net instead of comparing their endpoints.
        if (text.StartsWith("Un-Routed Net Constraint: Net ", StringComparison.Ordinal))
        {
            var net = text["Un-Routed Net Constraint: Net ".Length..];
            var cut = net.IndexOf(" Between ", StringComparison.Ordinal);
            return rule + "|unrouted|" + (cut < 0 ? net : net[..cut]);
        }
        return rule + "|" + text;
    }

    private static (List<JsonNode> Added, List<JsonNode> Removed) DrcDelta(JsonObject before, JsonObject after)
    {
        static List<JsonNode> Rows(JsonObject drc) => (drc["violations"] as JsonArray ?? []).Where(row => row is not null).Select(row => row!).ToList();
        var a = Rows(before).GroupBy(ViolationKey).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var b = Rows(after).GroupBy(ViolationKey).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var added = Rows(after).GroupBy(ViolationKey).SelectMany(g => g.Take(Math.Max(0, g.Count() - a.GetValueOrDefault(g.Key)))).Select(row => row.DeepClone()).Take(50).ToList();
        var removed = Rows(before).GroupBy(ViolationKey).SelectMany(g => g.Take(Math.Max(0, g.Count() - b.GetValueOrDefault(g.Key)))).Select(row => row.DeepClone()).Take(50).ToList();
        return (added, removed);
    }

}
