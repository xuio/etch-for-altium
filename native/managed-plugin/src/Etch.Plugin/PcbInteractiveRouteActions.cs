using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Router census and Altium's router commands as process calls (no keyboard or mouse input).
/// <c>inspect</c> reads the public router preferences; <c>pcb.routing.process.apply</c> runs fanout, ActiveRoute,
/// gloss or retrace on a native selection. The interactive router itself (PCB:AdvancedRoute and its pair and
/// multi variants) takes its path only from cursor input and is not driven (routing goes through
/// direct track placement). Process calls run on candidate roots only; the copper Altium creates is adopted as
/// etch-owned (topology UnionIndex band of <c>managed_prefix</c>), checked by a DRC delta, saved and re-read after
/// close/reopen; any failure restores the hash-bound pre-state.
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

    // ---------------------------------------------------------------- native router process calls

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
    /// earlier route id, or of 1..8 nets under managed_prefix). Candidate roots only; the new copper is adopted as etch-owned, DRC delta, save/reopen
    /// readback, rollback on failure. Whole-board commands are not reachable.</summary>
    internal static object ProcessApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.process.apply params", ProcessFields);
        PcbFanoutActions.Spec? fanout = null;
        if (JsonFields.String(parameters, "operation") == "fanout")
            fanout = new([PcbTopologyActions.Required(parameters, "component")], [], new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        return Run(client, parameters, fanout, "pcb.routing.process.apply");
    }

    /// <summary>The shared run of <c>pcb.routing.process.apply</c> and <c>pcb.routing.fanout.apply</c>. A fanout always
    /// runs under the declared Fanout Options dialog policy (the command opens that modal every time).</summary>
    internal static object Run(IClient client, JsonElement parameters, PcbFanoutActions.Spec? fanout, string action)
    {
        var context = PcbTopologyActions.Open(client, parameters, true);
        var normalized = Path.GetFullPath(context.Path).Replace('/', '\\');
        if (!ServerConfig.Load().IsGovernedCandidatePath(normalized))
            throw new ApiException(403, "GOVERNED_INTERACTIVE_CANDIDATE_REQUIRED", "Router process calls run on candidate roots only.", new { path = normalized });
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var prefix = PcbTopologyActions.Required(parameters, "managed_prefix");
        if (prefix.Length < 3)
            throw new ApiException(400, "MANAGED_PREFIX_TOO_SHORT", prefix);
        var id = PcbTopologyActions.Required(parameters, "id");
        var operation = fanout is null ? PcbTopologyActions.Required(parameters, "operation") : "fanout";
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
                foreach (var designator in fanout!.Components)
                {
                    var component = PcbFanoutActions.Component(objects, designator);
                    targets.Add(component);
                    foreach (var pad in PcbFanoutActions.Pads(component, designator))
                        if (RoomActions.NetName(pad) is { } net)
                            routedNets.Add(net);
                }
                foreach (var net in fanout.Nets)
                    if (!routedNets.Contains(net))
                        throw new ApiException(404, "FANOUT_NET_NOT_ON_COMPONENTS", net, new { components = fanout.Components });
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
            case "gloss" or "retrace" when JsonFields.String(parameters, "route_id") is null:
            {
                // Direct-placement batches (etch pcb route apply) own their copper under hashed ids of managed_prefix:
                // gloss/retrace the owned tracks and arcs of 1..8 nets of that prefix.
                if (!parameters.TryGetProperty("nets", out var spec) || spec.ValueKind != JsonValueKind.Array || spec.GetArrayLength() is < 1 or > 8)
                    throw new ApiException(400, "ROUTER_NETS_REQUIRED", "route_id, or nets: 1..8 net names whose copper managed_prefix owns.");
                var wanted = JsonFields.Strings(parameters, "nets").ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var v in objects.Where(v => RoomActions.Family(v) is "track" or "arc" && PcbTopologyActions.IsOwnedBy(v, prefix) && wanted.Contains(RoomActions.NetName(v) ?? "")))
                {
                    targets.Add(v);
                    previouslyOwned.Add(v.GetState_UnionIndex());
                    routedNets.Add(RoomActions.NetName(v)!);
                }
                if (targets.Count == 0)
                    throw new ApiException(404, "ROUTER_OWNED_ROUTE_NOT_FOUND", string.Join(",", wanted));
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
        // No primitive reference is used after the command: gloss/retrace replace the selected tracks, so references
        // taken before it are destroyed afterwards ("Object accessed after being destroyed"). The targets are selected
        // through their references before the command (route copper often has no UniqueId); afterwards the selection
        // is cleared and the caller's previous selection restored by a fresh board iteration.
        var originallySelected = new HashSet<string>(StringComparer.Ordinal);
        var selectedCount = 0;
        object? dispatch = null;
        (string? Name, Dictionary<string, int[]> Originals) temporaryRule = (null, new(StringComparer.Ordinal));
        object? fanoutDialog = null, fanoutRule = null, fanoutFilter = null;
        var fanoutAction = action;
        try
        {
            var before = RouteSnapshot(board);
            var document = IClientHelper.GetDocumentByPath(client, context.Path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", context.Path);
            ForegroundLease.ShowDocument(client, document);
            PcbAdvancedActions.SetSelection(board, context.Path, new HashSet<string>(StringComparer.Ordinal), originallySelected);
            foreach (var value in targets)
                value.SetState_Selected(true);
            selectedCount = targets.Count;
            targets.Clear();
            var started = DateTimeOffset.UtcNow;
            try
            {
                var processParameters = command.Parameters;
                if (fanout is null)
                {
                    NativeProcessPolicy.DispatchGovernedCandidate(client, command.Process, ref processParameters, IClientHelper.GetCurrentView(client), context.Path, Directive);
                    System.Windows.Forms.Application.DoEvents();
                }
                else
                {
                    // Options: a temporary scoped Fanout Control rule (removed again below) and the Fanout Options
                    // check boxes, set inside the one declared dialog of this run.
                    context.Server.PreProcess();
                    try { temporaryRule = PcbFanoutActions.AddRule(board, context.Server, fanout, id); }
                    finally { context.Server.PostProcess(); }
                    string? boxes = null;
                    ActionDialogPolicy.Event[] events;
                    using (var dialogs = ActionDialogPolicy.Start(fanoutAction, [PcbFanoutActions.Dialog(fanout, value => boxes = value)], TimeSpan.FromSeconds(180)))
                    {
                        NativeProcessPolicy.DispatchGovernedCandidate(client, command.Process, ref processParameters, IClientHelper.GetCurrentView(client), context.Path, Directive);
                        System.Windows.Forms.Application.DoEvents();
                        events = dialogs.Complete(TimeSpan.FromMilliseconds(500));
                        if (dialogs.Failure is { } failure)
                            throw new ApiException(422, "FANOUT_DIALOG_FAILED", failure.Message, new { events = events.Select(e => new { e.Status, e.FingerprintSha256, e.DialogTitle, e.ControlText, e.Action }) });
                    }
                    fanoutDialog = new { boxes, events = events.Select(e => new { e.Status, fingerprint = e.FingerprintSha256, title = e.DialogTitle, control = e.ControlText, e.Action }).ToArray() };
                }
            }
            finally
            {
                try
                {
                    if (PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) is { } fresh)
                        PcbAdvancedActions.SetSelection(fresh, context.Path, originallySelected, null);
                }
                catch (Exception) { /* the selection is cosmetic; the copper diff below decides */ }
            }
            dispatch = new { process = command.Process, parameters = command.Parameters, selected = selectedCount, elapsed_ms = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds };
            var current = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = RouteSnapshot(current);
            if (fanout is { Nets.Length: > 0 })
            {
                // Altium fans out every pad of the selected components: keep the requested nets' new copper only.
                var keep = fanout.Nets.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var drop = after.Where(pair => !before.ContainsKey(pair.Key) && !keep.Contains(pair.Value.Net ?? "")).ToList();
                context.Server.PreProcess();
                try { foreach (var pair in drop) current.RemovePCBObject(pair.Value.Primitive); }
                finally { context.Server.PostProcess(); }
                foreach (var pair in drop) after.Remove(pair.Key);
                fanoutFilter = new { removed_other_net_items = drop.Count, other_nets = drop.Select(pair => pair.Value.Net).Distinct().Order().Take(40).ToArray() };
            }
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
            if (created.Count == 0 && removed.Count == 0)
                throw new ApiException(422, "ROUTER_NO_EFFECT", "The router command changed no copper (already glossed/retraced, or nothing routable).", new { dispatch, change, fanout_dialog = fanoutDialog, fanout_filter = fanoutFilter });
            // A gloss/retrace may only remove copper (a retrace drops a sliver an earlier gloss left): applied when every
            // removed item is copper of this prefix on the requested nets; any other removal keeps the refusal below.
            var removedOnly = operation is "gloss" or "retrace" && created.Count == 0 && removed.All(r => routedNets.Contains(r.Net ?? "") && r.Union != 0 && (r.Union & unchecked((int)0x7FFF0000)) == PcbTopologyActions.OwnershipNamespace(prefix));
            if (created.Count == 0 && !removedOnly)
                throw new ApiException(422, "ROUTER_CREATED_NO_COPPER", "The router command finished without new copper.", new { dispatch, change, fanout_dialog = fanoutDialog, fanout_filter = fanoutFilter });
            if ((foreignCreated.Count > 0 || foreignRemoved.Count > 0) && !JsonFields.Bool(parameters, "allow_other_copper_changes", false))
                throw new ApiException(409, "ROUTER_CHANGED_OTHER_COPPER", "The router changed copper outside the selection's nets or owned copper of another prefix.", new { change, fanout_dialog = fanoutDialog, fanout_filter = fanoutFilter });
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
            if (temporaryRule.Name is not null || temporaryRule.Originals.Count > 0)
            {
                context.Server.PreProcess();
                try { fanoutRule = PcbFanoutActions.RemoveRule(current, temporaryRule.Name, temporaryRule.Originals); }
                finally { context.Server.PostProcess(); }
            }
            PcbTopologyActions.SaveReopen(client, context);
            var persisted = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var readback = RouteSnapshot(persisted);
            if (temporaryRule.Name is { } ruleName && PcbRuleActions.Rules(persisted).Any(r => string.Equals(r.GetState_Name(), ruleName, StringComparison.Ordinal)))
                throw new ApiException(422, "FANOUT_RULE_PERSISTED", ruleName);
            if (PcbFanoutActions.Changed(persisted, temporaryRule.Originals) is { Length: > 0 } changedRules)
                throw new ApiException(422, "FANOUT_RULE_PERSISTED", "Fanout Control rule options were not restored before save.", new { rules = changedRules });
            var differences = ownership.Where(pair => readback.Values.Count(r => r.Union == pair.Key && r.Key == pair.Value) != 1)
                .Select(pair => (object)new { ownership_index = pair.Key, expected_stable_id = pair.Value }).ToList();
            if (differences.Count > 0)
                throw new ApiException(422, "ROUTING_READBACK_MISMATCH", "Adopted router copper did not survive save/close/reopen.", new { differences, readback = readback.Values.Where(r => routedNets.Contains(r.Net ?? "")).Select(r => new { r.Key, r.Union }).Take(40).ToArray() });
            // Gloss/retrace split an owned item into several pieces under one ownership index (pieces are reported,
            // never merged): index -> piece count after save/reopen, for every earlier-owned index now in > 1 piece.
            var splitIndices = readback.Values.Where(r => previouslyOwned.Contains(r.Union)).GroupBy(r => r.Union).Where(g => g.Count() > 1).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), g => g.Count());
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
                removed_only = removedOnly,
                adopted,
                split_indices = splitIndices,
                drc_delta = new { before = Count(drcBefore), after = Count(drcAfter), added = delta.Added, removed = delta.Removed },
                fanout = fanout?.Receipt,
                fanout_dialog = fanoutDialog,
                fanout_rule = fanoutRule,
                fanout_filter = fanoutFilter,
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

    internal static JsonObject Drc(IClient client, string path) =>
        JsonSerializer.SerializeToNode(PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new { path, collision_check = false }, JsonOptions.Default)), JsonOptions.Default) as JsonObject
        ?? throw new ApiException(500, "DRC_RESULT_INVALID", path);

    internal static object Count(JsonObject drc) => new { drc_passed = drc["drc_passed"]?.DeepClone(), native_violation_count = drc["native_violation_count"]?.DeepClone() };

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

    internal static (List<JsonNode> Added, List<JsonNode> Removed) DrcDelta(JsonObject before, JsonObject after)
    {
        static List<JsonNode> Rows(JsonObject drc) => (drc["violations"] as JsonArray ?? []).Where(row => row is not null).Select(row => row!).ToList();
        var a = Rows(before).GroupBy(ViolationKey).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var b = Rows(after).GroupBy(ViolationKey).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var added = Rows(after).GroupBy(ViolationKey).SelectMany(g => g.Take(Math.Max(0, g.Count() - a.GetValueOrDefault(g.Key)))).Select(row => row.DeepClone()).Take(50).ToList();
        var removed = Rows(before).GroupBy(ViolationKey).SelectMany(g => g.Take(Math.Max(0, g.Count() - b.GetValueOrDefault(g.Key)))).Select(row => row.DeepClone()).Take(50).ToList();
        return (added, removed);
    }

}
