using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>Native desired-state routing, plane, teardrop and testpoint operations.</summary>
internal static class PcbTopologyActions
{
    internal static object RoutingInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.topology.inspect params", "path", "managed_prefix", "copper_only", "artifact_path");
        var copperOnly = JsonFields.Bool(parameters, "copper_only", false);
        var context = Open(client, parameters);
        var prefix = JsonFields.String(parameters, "managed_prefix");
        var nativeSmart = EtchOwnership.NativeSmartUnionIndexes(context.Board);
        var candidates = Objects(context.Board).Where(Route).Where(value => prefix is null || OwnedBy(value, prefix, nativeSmart)).Select(value => (Primitive: value, Kind: PcbKeepoutState.IsKeepout(value) ? "keepout" : RoomActions.LayerKind(value))).ToArray();
        var routes = candidates.Where(value => !copperOnly || value.Kind == "copper").Select(value => RouteRecord(context.Board, value.Primitive, value.Kind)).ToArray();
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.pcb-routing-topology",
            version = "1.0.0",
            path = context.Path,
            sha256 = Hash(context.Path),
            board_origin_nm = RoomActions.BoardOriginNm(context.Board),
            managed_prefix = prefix,
            copper_only = copperOnly,
            layer_kind_counts = candidates.GroupBy(value => value.Kind, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal),
            route_count = routes.Length,
            routes,
            authority = "AD26 typed IPCB_Track/Arc/Via geometry, layer, net, native UniqueID and durable UnionIndex ownership readback"
        });
    }

    internal static object RoutingApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.topology.apply params", "path", "expected_sha256", "managed_prefix", "routes", "reconnect", "repour", "drc", "drc_allowed_new", "remove_unique_ids", "allow_stale_pour_rows");
        // remove_unique_ids: compensation mode; removes exactly these primitives of the managed group (their native unique
        // ids, as an earlier apply reported them on its create rows) and nothing else; routes and reconnect must be empty.
        // repour: none (default) | touched (pours the written copper overlaps, on its layers) | all (whole board).
        // drc: a before/after DRC inside the write; more new rows than drc_allowed_new (the violations the caller's plan
        // declared) rolls the file back byte-exactly and refuses (ROUTING_DRC_REGRESSION).
        var repourMode = JsonFields.String(parameters, "repour", "none")!;
        if (repourMode is not ("none" or "touched" or "all"))
            throw new ApiException(400, "ROUTE_REPOUR_INVALID", repourMode);
        var checkDrc = JsonFields.Bool(parameters, "drc", false);
        var allowedNew = checked((int)JsonFields.Long(parameters, "drc_allowed_new", 0));
        // allow_stale_pour_rows: accept DRC rows the baseline repour of stale pours adds (default: refuse, STALE_POUR_DRC_ROWS).
        var allowStale = JsonFields.Bool(parameters, "allow_stale_pour_rows", false);
        if (allowedNew < 0)
            throw new ApiException(400, "ROUTE_DRC_ALLOWED_INVALID", allowedNew.ToString());
        var context = Open(client, parameters, true);
        GuardHash(context.Path, Required(parameters, "expected_sha256"));
        var prefix = Required(parameters, "managed_prefix");
        if (prefix.Length < 3)
            throw new ApiException(400, "MANAGED_PREFIX_TOO_SHORT", prefix);
        var specs = Array(parameters, "routes");
        RejectZeroLengthTracks(specs);
        var reconnect = Array(parameters, "reconnect");
        HashSet<string>? removeIds = null;
        if (parameters.TryGetProperty("remove_unique_ids", out var removeField) && removeField.ValueKind != JsonValueKind.Null)
        {
            if (removeField.ValueKind != JsonValueKind.Array || removeField.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())))
                throw new ApiException(400, "ROUTE_REMOVE_IDS_INVALID", "remove_unique_ids must be an array of native unique id strings.");
            removeIds = new HashSet<string>(removeField.EnumerateArray().Select(value => value.GetString()!), StringComparer.Ordinal);
            if (removeIds.Count == 0 || specs.Length > 0 || reconnect.Length > 0)
                throw new ApiException(400, "ROUTE_REMOVE_IDS_INVALID", "remove_unique_ids needs at least one id and no routes or reconnect.");
        }
        var desired = new HashSet<int>();
        var drcBefore = checkDrc ? DrcRows(client, context.Path, "before") : null;
        int[]? baselinePours = null;
        JsonObject? baselineInfo = null;
        var backup = Backup(context.Path);
        var changes = new List<object>();
        var written = new List<RouteApplyGuard.Copper>();
        void Touch(PCB.IPCB_Primitive value) => written.Add(new(RoomActions.NetName(value), RoomActions.LayerName(context.Board, value), PcbRoutingPathActions.Box(value)));
        JsonObject? repourReceipt = null;
        JsonObject? drcReceipt = null;
        try
        {
            // Repoured baseline (as pcb.teardrops.apply): a repour refreshes every pour it touches, and a stale pour (poured
            // under older rules) then shows violations the write did not cause. So the pours the write will touch (owned
            // copper now + the planned copper) are repoured first and the DRC after the write is compared against that.
            if (drcBefore is not null && repourMode != "none")
            {
                baselinePours = repourMode == "all" ? [] : TouchedPourIndexes(context, PlannedTouch(context, prefix, specs));
                var baselineRepour = RepourForRoutes(context, repourMode, [], baselinePours);
                var repoured = DrcRows(client, context.Path, "repoured-baseline");
                var stale = RouteApplyGuard.Compare(drcBefore, repoured, null);
                baselineInfo = new JsonObject
                {
                    ["violations_before"] = stale.Before, ["violations_repoured"] = stale.After, ["stale_pour_rows"] = stale.Added.Count,
                    ["stale_by_rule"] = JsonSerializer.SerializeToNode(stale.AddedByRule), ["capped"] = stale.Capped, ["repoured_count"] = baselineRepour["repoured_count"]?.DeepClone()
                };
                baselineInfo["allow_stale_pour_rows"] = allowStale;
                RefuseStalePourRows(stale.Added.Count, allowStale, new { repour = new { baseline = baselineInfo } });
                drcBefore = repoured;
            }
            var nets = Nets(context.Board);
            var initial = Objects(context.Board);
            if (removeIds is not null)
            {
                var ownedIds = initial.Where(Route).Where(value => OwnedBy(value, prefix)).Select(value => value.GetState_UniqueId()).ToHashSet(StringComparer.Ordinal);
                var foreign = removeIds.Where(id => !ownedIds.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToArray();
                if (foreign.Length > 0)
                    throw new ApiException(409, "ROUTE_REMOVE_ID_NOT_OWNED", $"{foreign.Length} unique id(s) are not tracks/arcs/vias owned under {prefix}; nothing was removed.", new { unique_ids = foreign });
            }
            context.Server.PreProcess();
            try
            {
                MigrateLegacy(context.Board, initial, prefix, changes);
                foreach (var spec in specs)
                    JsonFields.Only(spec, "route", "id", "family", "properties");
                var owners = AssignOwnership(prefix, specs.Select(spec => Required(spec, "id")), "DUPLICATE_ROUTE_OWNERSHIP");
                foreach (var spec in specs)
                {
                    var id = Required(spec, "id");
                    var ownership = owners[id];
                    desired.Add(ownership);
                    var family = Required(spec, "family");
                    if (family is not ("track" or "arc" or "via"))
                        throw new ApiException(400, "ROUTE_FAMILY_UNSUPPORTED", family);
                    var props = Object(spec, "properties");
                    var owned = initial.Where(value => value.GetState_UnionIndex() == ownership).ToArray();
                    // One id owning several primitives (a gloss/retrace split, or Altium splitting a track at a junction):
                    // remove them all and create the desired primitive once, so no duplicate copper survives.
                    if (owned.Length > 1)
                    {
                        if (owned.Any(value => !Route(value)))
                            throw new ApiException(409, "ROUTE_OWNERSHIP_COLLISION", id);
                        foreach (var value in owned)
                        {
                            Touch(value);
                            context.Board.RemovePCBObject(value);
                        }
                        owned = [];
                    }
                    var existing = owned.FirstOrDefault();
                    var matches = existing is not null && RoomActions.Family(existing) == family && RoomActions.GeometryMatches(context.Board, existing, props) && MatchesPlacement(context.Board, existing, props);
                    if (matches)
                    {
                        changes.Add(new
                        {
                            op = "noop",
                            id,
                            ownership_index = ownership
                        });
                        continue;
                    }
                    if (existing is not null)
                    {
                        if (!Route(existing))
                            throw new ApiException(409, "ROUTE_OWNERSHIP_COLLISION", id);
                        Touch(existing);
                        context.Board.RemovePCBObject(existing);
                    }
                    var nativeId = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
                    var created = RoomActions.CreateGeometry(context.Server, context.Board, family, nativeId, props, nets);
                    created.SetState_UnionIndex(ownership);
                    context.Board.AddPCBObject(created);
                    Touch(created);
                    changes.Add(new
                    {
                        op = existing is null ? "create" : "replace",
                        id,
                        unique_id = nativeId,
                        ownership_index = ownership
                    });
                }
                foreach (var stale in initial.Where(Route).Where(value => OwnedBy(value, prefix) && (removeIds is null ? !desired.Contains(value.GetState_UnionIndex()) : removeIds.Contains(value.GetState_UniqueId()))))
                {
                    Touch(stale);
                    context.Board.RemovePCBObject(stale);
                    changes.Add(new
                    {
                        op = "delete",
                        native_id = stale.GetState_UniqueId(),
                        ownership_index = stale.GetState_UnionIndex()
                    });
                }
                var current = Objects(context.Board);
                var byId = current.Where(value => !string.IsNullOrWhiteSpace(value.GetState_UniqueId())).GroupBy(value => value.GetState_UniqueId(), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
                var byOwnership = current.Where(value => value.GetState_UnionIndex() != 0).GroupBy(value => value.GetState_UnionIndex()).ToDictionary(group => group.Key, group => group.ToArray());
                foreach (var spec in reconnect)
                {
                    JsonFields.Only(spec, "reconnect", "unique_id", "ownership_index", "net_name");
                    var id = JsonFields.String(spec, "unique_id");
                    var ownership = JsonFields.Long(spec, "ownership_index", -1);
                    if ((id is null) == (ownership < 0))
                        throw new ApiException(400, "RECONNECT_IDENTITY_REQUIRED", "Specify exactly one of unique_id or ownership_index.");
                    PCB.IPCB_Primitive? primitive = null;
                    if (id is not null)
                        byId.TryGetValue(id, out primitive);
                    else if (byOwnership.TryGetValue(checked((int)ownership), out var owned) && owned.Length == 1)
                        primitive = owned[0];
                    if (primitive is null || !Reconnectable(primitive))
                        throw new ApiException(404, "RECONNECT_PRIMITIVE_NOT_FOUND", id ?? ownership.ToString());
                    var name = spec.TryGetProperty("net_name", out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
                    PCB.IPCB_Net? net = null;
                    if (name is not null && !nets.TryGetValue(name, out net))
                        throw new ApiException(404, "RECONNECT_NET_NOT_FOUND", name);
                    primitive.SetState_Net(net);
                    changes.Add(new
                    {
                        op = "reconnect",
                        unique_id = id,
                        ownership_index = ownership < 0 ? null : (int?)ownership,
                        net_name = name
                    });
                }
            }
            finally { context.Server.PostProcess(); }
            if (repourMode != "none")
            {
                repourReceipt = RepourForRoutes(context, repourMode, written, baselinePours);
                if (baselineInfo is not null)
                    repourReceipt["baseline"] = baselineInfo;
            }
            SaveReopen(client, context);
            var readback = RoutingInspect(client, JsonSerializer.SerializeToElement(new
            {
                path = context.Path,
                managed_prefix = prefix
            }, JsonOptions.Default));
            var persistedBoard = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var persisted = Objects(persistedBoard);
            var differences = new List<object>();
            var persistedOwners = AssignOwnership(prefix, specs.Select(spec => Required(spec, "id")), "DUPLICATE_ROUTE_OWNERSHIP");
            foreach (var spec in specs)
            {
                var id = Required(spec, "id");
                var ownership = persistedOwners[id];
                var owned = persisted.Where(value => value.GetState_UnionIndex() == ownership).ToArray();
                if (owned.Length != 1)
                {
                    differences.Add(new
                    {
                        id,
                        ownership_index = ownership,
                        code = owned.Length == 0 ? "route-missing" : "route-ownership-ambiguous",
                        native_count = owned.Length
                    });
                    continue;
                }
                var props = Object(spec, "properties");
                var expectedFamily = Required(spec, "family");
                if (RoomActions.Family(owned[0]) != expectedFamily)
                    differences.Add(new
                    {
                        id,
                        code = "route-family-mismatch",
                        expected = expectedFamily,
                        actual = RoomActions.Family(owned[0])
                    });
                else if (!RoomActions.GeometryMatches(persistedBoard, owned[0], props))
                    differences.Add(new
                    {
                        id,
                        code = "route-geometry-mismatch",
                        actual = RoomActions.PrimitiveDetail(persistedBoard, owned[0])
                    });
                if (!MatchesPlacement(persistedBoard, owned[0], props))
                    differences.Add(new
                    {
                        id,
                        code = "route-placement-mismatch",
                        actual = RoomActions.PrimitiveDetail(persistedBoard, owned[0])
                    });
            }
            var persistedById = persisted.Where(value => !string.IsNullOrWhiteSpace(value.GetState_UniqueId())).GroupBy(value => value.GetState_UniqueId(), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            foreach (var id in removeIds ?? [])
                if (persistedById.ContainsKey(id))
                    differences.Add(new { unique_id = id, code = "route-remove-survived" });
            var persistedByOwnership = persisted.Where(value => value.GetState_UnionIndex() != 0).GroupBy(value => value.GetState_UnionIndex()).ToDictionary(group => group.Key, group => group.ToArray());
            foreach (var spec in reconnect)
            {
                var id = JsonFields.String(spec, "unique_id");
                var ownership = JsonFields.Long(spec, "ownership_index", -1);
                PCB.IPCB_Primitive? primitive = null;
                if (id is not null)
                    persistedById.TryGetValue(id, out primitive);
                else if (ownership >= 0 && persistedByOwnership.TryGetValue(checked((int)ownership), out var owned) && owned.Length == 1)
                    primitive = owned[0];
                var expectedNet = spec.TryGetProperty("net_name", out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;
                if (primitive is null || !string.Equals(RoomActions.NetName(primitive), expectedNet, StringComparison.OrdinalIgnoreCase))
                    differences.Add(new
                    {
                        unique_id = id,
                        ownership_index = ownership < 0 ? null : (int?)ownership,
                        code = "reconnect-readback-mismatch",
                        expected_net = expectedNet,
                        actual_net = primitive is null ? null : RoomActions.NetName(primitive)
                    });
            }
            if (differences.Count > 0)
                throw new ApiException(422, "ROUTING_READBACK_MISMATCH", "Managed routing postconditions did not survive save/close/reopen.", new
                {
                    differences
                });
            // DRC gate: more new violation rows than the plan declared rolls the file back (outer catch) and refuses.
            if (drcBefore is not null)
                drcReceipt = DrcGate(client, context.Path, drcBefore, allowedNew, repourReceipt, "ROUTING_DRC_REGRESSION", "routed board", written.Select(piece => piece.Net));
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = Required(parameters, "expected_sha256"),
                output_sha256 = Hash(context.Path),
                changes,
                repour = repourReceipt,
                drc = drcReceipt,
                readback,
                authority = "AD26 typed route factories and net reconnects; unowned primitives preserved; exact safe-save close/reopen postconditions"
            };
        }
        catch (Exception error) { Rollback(client, context.Path, backup, error, "PCB_ROUTING_TOPOLOGY_ROLLED_BACK"); throw; }
    }

    internal static object PlanesInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.planes.inspect params", "path", "managed_prefix", "artifact_path");
        var context = Open(client, parameters);
        var prefix = JsonFields.String(parameters, "managed_prefix");
        var planes = InternalPlanes(context.Board);
        var split = Objects(context.Board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eSplitPlaneObject")).Cast<PCB.IPCB_SplitPlane>().Where(value => prefix is null || OwnedBy(value, prefix, EtchOwnership.NativeSmartUnionIndexes(context.Board))).Select(value => SplitDetail(context.Board, value)).ToArray();
        var teardrops = Objects(context.Board).Where(value => value.GetState_TearDrop()).Select(value => new { unique_id = value.GetState_UniqueId(), ownership_index = value.GetState_UnionIndex(), family = RoomActions.Family(value), net_name = RoomActions.NetName(value) }).ToArray();
        return InspectionArtifacts.Complete(parameters, new
        {
            path = context.Path,
            sha256 = Hash(context.Path),
            internal_planes = planes,
            split_planes = split,
            teardrops,
            authority = "AD26 V7 internal-plane layer state, IPCB_SplitPlane segments, durable UnionIndex ownership and typed teardrop flags"
        });
    }

    internal static object PlanesApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.planes.apply params", "path", "expected_sha256", "managed_prefix", "internal_planes", "split_planes", "split_region_nets", "teardrops");
        var context = Open(client, parameters, true);
        GuardHash(context.Path, Required(parameters, "expected_sha256"));
        var prefix = Required(parameters, "managed_prefix");
        var requestedSplit = Array(parameters, "split_planes");
        var regionNets = Array(parameters, "split_region_nets");
        // Altium derives the split planes of an internal plane from the split lines (tracks) drawn on that plane layer and
        // rebuilds them on every open: an IPCB_SplitPlane written directly is gone after save/reopen (proven on 26.12, also
        // with a via of the split net inside it). Refused before anything is written; the lines plus split_region_nets
        // are the native route.
        if (requestedSplit.Length > 0)
            throw new ApiException(409, "SPLIT_PLANE_NEEDS_SPLIT_LINES",
                "Altium derives split planes from split lines on the plane layer and rebuilds them on open; a split plane written directly is not saved. " +
                "Draw the split boundary as tracks on the plane layer (pcb.routing.topology.apply, layer = the plane, width = the split clearance), then set the net of the derived region with split_region_nets [{layer, at_nm, net_name}] (a point inside the region).",
                new { split_planes = requestedSplit.Length, use = new[] { "pcb.routing.topology.apply", "pcb.planes.apply split_region_nets" } });
        if (Array(parameters, "teardrops").Length > 0)
            throw new ApiException(409, "USE_EXPLICIT_TEARDROP_TOPOLOGY", "AD26 does not persist direct TearDrop-bit mutation; use pcb.teardrops.apply with reviewed native copper contours.");
        var desired = new HashSet<int>();
        var inputSha = Hash(context.Path);
        // BATCH-FIX4 (ruling 11:21): no write, no backup. The backup is taken only after a change was counted, right
        // before the save; until then the disk file is the input and a failure discards the unsaved memory state.
        string? backup = null;
        var applied = new List<object>();
        // BATCH-FIX2: every branch that changes the board counts; zero changes = nothing is saved (PLANE-NET1C: a
        // no-change apply saved anyway and changed the PcbDoc hash).
        var changes = 0;
        try
        {
            var nets = Nets(context.Board);
            var initial = Objects(context.Board);
            context.Server.PreProcess();
            try
            {
                MigrateLegacy(context.Board, initial, prefix, applied);
                changes += applied.Count;
                foreach (var spec in Array(parameters, "internal_planes"))
                {
                    JsonFields.Only(spec, "internal plane", "layer", "net_name");
                    var name = Required(spec, "layer");
                    var layer = Layer(context.Board, name, true);
                    var net = Required(spec, "net_name");
                    if (!nets.ContainsKey(net))
                        throw new ApiException(404, "PLANE_NET_NOT_FOUND", net);
                    var oldNet = context.Board.GetState_InternalPlaneNetName(layer);
                    if (string.Equals(oldNet, net, StringComparison.OrdinalIgnoreCase))
                    {
                        // The layer is on the net already; a region left off it (older writers) is still repaired.
                        var repaired = SyncPlaneRegionNets(context.Board, name, oldNet, net);
                        if (repaired > 0)
                            changes++;
                        applied.Add(new
                        {
                            kind = "internal-plane",
                            op = repaired == 0 ? "noop" : "assign-regions",
                            layer = name,
                            net_name = net,
                            regions = repaired
                        });
                        continue;
                    }
                    changes++;
                    context.Board.SetState_InternalPlaneNetName(layer, net);
                    context.Board.InvalidatePlane((int)layer.GetID());
                    var regions = SyncPlaneRegionNets(context.Board, name, oldNet, net);
                    applied.Add(new
                    {
                        kind = "internal-plane",
                        op = "assign",
                        layer = name,
                        net_name = net,
                        regions
                    });
                }
                foreach (var spec in requestedSplit)
                {
                    JsonFields.Only(spec, "split plane", "id", "layer", "net_name", "points_nm");
                    var id = Required(spec, "id");
                    var ownership = OwnershipIndex(prefix, id);
                    if (!desired.Add(ownership))
                        throw new ApiException(400, "DUPLICATE_SPLIT_PLANE_OWNERSHIP", id);
                    var owned = initial.Where(value => value.GetState_UnionIndex() == ownership).ToArray();
                    if (owned.Length > 1)
                        throw new ApiException(409, "SPLIT_PLANE_OWNERSHIP_AMBIGUOUS", id);
                    var old = owned.SingleOrDefault();
                    if (old is not null && old.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eSplitPlaneObject"))
                        throw new ApiException(409, "SPLIT_PLANE_OWNERSHIP_COLLISION", id);
                    if (old is PCB.IPCB_SplitPlane existing && SplitMatches(context.Board, existing, spec))
                    {
                        applied.Add(new
                        {
                            kind = "split-plane",
                            op = "noop",
                            id,
                            ownership_index = ownership
                        });
                        continue;
                    }
                    changes++;
                    if (old is not null)
                        context.Board.RemovePCBObject(old);
                    var plane = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(context.Server, AltiumEnum.Value<PCB.TObjectId>("eSplitPlaneObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_SplitPlane ?? throw new ApiException(422, "SPLIT_PLANE_CREATE_FAILED", id);
                    plane.SetState_UniqueID(Guid.NewGuid().ToString("N")[..8].ToUpperInvariant());
                    plane.SetState_UnionIndex(ownership);
                    RoomActions.SetLayer(context.Board, plane, Required(spec, "layer"));
                    var net = Required(spec, "net_name");
                    if (!nets.TryGetValue(net, out var nativeNet))
                        throw new ApiException(404, "PLANE_NET_NOT_FOUND", net);
                    plane.SetState_Net(nativeNet);
                    var points = Points(spec, "points_nm");
                    plane.SetState_PointCount(points.Length);
                    for (var index = 0; index < points.Length; index++)
                        PCB.IPCB_SplitPlaneHelper.SetState_Segments(plane, index, new PCB.PolySegment { Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"), Vx = NativeUnits.NanometersToCoord(points[index][0]), Vy = NativeUnits.NanometersToCoord(points[index][1]) });
                    context.Board.AddPCBObject(plane);
                    plane.Pour();
                    applied.Add(new
                    {
                        kind = "split-plane",
                        op = old is null ? "create" : "replace",
                        id,
                        ownership_index = ownership
                    });
                }
                foreach (var spec in regionNets)
                {
                    JsonFields.Only(spec, "split region net", "layer", "at_nm", "net_name");
                    var region = SplitRegionAt(context.Board, Objects(context.Board), spec);
                    var net = Required(spec, "net_name");
                    if (!nets.TryGetValue(net, out var nativeNet))
                        throw new ApiException(404, "PLANE_NET_NOT_FOUND", net);
                    if (string.Equals(RoomActions.NetName(region), net, StringComparison.OrdinalIgnoreCase))
                    {
                        applied.Add(new { kind = "split-region-net", op = "noop", layer = Required(spec, "layer"), net_name = net });
                        continue;
                    }
                    changes++;
                    region.BeginModify();
                    region.SetState_Net(nativeNet);
                    region.EndModify();
                    applied.Add(new { kind = "split-region-net", op = "assign", layer = Required(spec, "layer"), net_name = net });
                }
                foreach (var stale in initial.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eSplitPlaneObject") && OwnedBy(value, prefix) && !desired.Contains(value.GetState_UnionIndex())))
                {
                    changes++;
                    context.Board.RemovePCBObject(stale);
                    applied.Add(new
                    {
                        kind = "delete-split-plane",
                        native_id = stale.GetState_UniqueId(),
                        ownership_index = stale.GetState_UnionIndex()
                    });
                }
            }
            finally { context.Server.PostProcess(); }
            if (changes == 0)
            {
                // Nothing changed: no save. The in-memory document is left unmodified and the file on disk must still
                // hash to the input (anything else is a writer bug and rolls back byte-exactly).
                context.Document.SetModified(false);
                var diskSha = Hash(context.Path);
                if (!string.Equals(diskSha, inputSha, StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(500, "PLANES_NOOP_FILE_CHANGED", "A no-change plane apply changed the PcbDoc on disk.",
                        new { input_sha256 = inputSha, output_sha256 = diskSha });
                var unchangedReadback = PlanesInspect(client, JsonSerializer.SerializeToElement(new
                {
                    path = context.Path,
                    managed_prefix = prefix
                }, JsonOptions.Default));
                return new
                {
                    status = "unchanged",
                    saved = false,
                    path = context.Path,
                    backup = (string?)null,
                    input_sha256 = inputSha,
                    output_sha256 = inputSha,
                    applied,
                    readback = unchangedReadback,
                    authority = "AD26 native internal/split plane models: every requested plane already in place, nothing written"
                };
            }
            backup = Backup(context.Path, inputSha);
            SaveReopen(client, context);
            var readback = PlanesInspect(client, JsonSerializer.SerializeToElement(new
            {
                path = context.Path,
                managed_prefix = prefix
            }, JsonOptions.Default));
            var persistedBoard = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var persisted = Objects(persistedBoard);
            var differences = new List<object>();
            foreach (var spec in Array(parameters, "internal_planes"))
            {
                var name = Required(spec, "layer");
                var actual = persistedBoard.GetState_InternalPlaneNetName(Layer(persistedBoard, name, true));
                var expected = Required(spec, "net_name");
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    differences.Add(new
                    {
                        kind = "internal-plane",
                        layer = name,
                        expected,
                        actual
                    });
                var persistedRegions = PlaneRegions(persistedBoard, name);
                foreach (var region in persistedRegions.Where(value => RegionFollowsLayer(RoomActions.NetName(value), persistedRegions.Length, expected, expected)))
                    differences.Add(new
                    {
                        kind = "plane-region",
                        layer = name,
                        expected,
                        actual = RoomActions.NetName(region)
                    });
            }
            foreach (var spec in requestedSplit)
            {
                var id = Required(spec, "id");
                var ownership = OwnershipIndex(prefix, id);
                var owned = persisted.Where(value => value.GetState_UnionIndex() == ownership).ToArray();
                if (owned.Length != 1 || AltiumCast.Pcb<PCB.IPCB_SplitPlane>(owned[0], "eSplitPlaneObject") is not { } plane || !SplitMatches(persistedBoard, plane, spec) || plane.GetState_AreaSize() <= 0)
                    differences.Add(new
                    {
                        kind = "split-plane",
                        id,
                        ownership_index = ownership,
                        code = "split-plane-readback-mismatch",
                        native_count = owned.Length
                    });
            }
            foreach (var spec in regionNets)
            {
                var region = SplitRegionAt(persistedBoard, persisted, spec);
                if (!string.Equals(RoomActions.NetName(region), Required(spec, "net_name"), StringComparison.OrdinalIgnoreCase))
                    differences.Add(new { kind = "split-region-net", layer = Required(spec, "layer"), expected = Required(spec, "net_name"), actual = RoomActions.NetName(region) });
            }
            var managedCount = persisted.Count(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eSplitPlaneObject") && OwnedBy(value, prefix));
            if (managedCount != desired.Count)
                differences.Add(new
                {
                    kind = "split-plane",
                    code = "managed-split-count-mismatch",
                    expected = desired.Count,
                    actual = managedCount
                });
            if (differences.Count > 0)
                throw new ApiException(422, "PLANE_READBACK_MISMATCH", "Plane postconditions did not survive save/close/reopen.", new
                {
                    differences
                });
            return new
            {
                status = "applied",
                saved = true,
                path = context.Path,
                backup,
                output_sha256 = Hash(context.Path),
                applied,
                readback,
                authority = "AD26 native internal/split plane models with exact idempotent save/reopen postconditions"
            };
        }
        // BATCH-FIX4B: nothing was saved, but the disk no longer matches the input (an outside writer): close without
        // saving and return the original error; DiscardUnsaved would misreport it as ROLLBACK_FAILED.
        catch (ApiException error) when (backup is null && error.Code is "PLANES_NOOP_FILE_CHANGED" or "PLANES_INPUT_CHANGED_BEFORE_SAVE")
        {
            try { Close(client, context.Path); } catch { /* the original error is the answer */ }
            throw;
        }
        catch (Exception error) when (backup is null) { DiscardUnsaved(client, context.Path, inputSha, error, "PCB_PLANE_TOPOLOGY_ROLLED_BACK"); throw; }
        catch (Exception error) { Rollback(client, context.Path, backup!, error, "PCB_PLANE_TOPOLOGY_ROLLED_BACK"); throw; }
    }

    internal static object TeardropsInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.teardrops.inspect params", "path", "managed_prefix", "artifact_path");
        var context = Open(client, parameters);
        var prefix = JsonFields.String(parameters, "managed_prefix");
        var ownershipScope = prefix is null ? null : "teardrop:" + prefix;
        var nativeSmart = EtchOwnership.NativeSmartUnionIndexes(context.Board);
        var all = Objects(context.Board);
        var managed = all.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && !value.GetState_IsKeepout()).Cast<PCB.IPCB_Region>().Where(value => ownershipScope is not null ? OwnedBy(value, ownershipScope, nativeSmart) : (value.GetState_Name() ?? "").StartsWith("TEARDROP:", StringComparison.Ordinal)).ToArray();
        var regions = managed.Select(value => RoomActions.PrimitiveDetail(context.Board, value)).ToArray();
        // Teardrops Altium generated itself (Tools > Teardrops) carry the native TearDrop flag and are not etch-managed:
        // counted separately so an etch-managed count of 0 is never read as "the board has no teardrops".
        // managed is a subset of the same enumeration, so reference identity is exact here.
        var managedIndexes = Enumerable.Range(0, all.Length).Where(index => managed.Any(owned => ReferenceEquals(owned, all[index]))).ToHashSet();
        var native = Etch.ProviderData.BoardSweepCore.NativeTeardrops(all.Select(value => value.GetState_TearDrop()).ToArray(), managedIndexes).Select(index => all[index]).ToArray();
        static object[] By(IEnumerable<string?> keys) => keys.GroupBy(key => key ?? "", StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => (object)new { name = group.Key, count = group.Count() }).ToArray();
        return InspectionArtifacts.Complete(parameters, new
        {
            path = context.Path,
            sha256 = Hash(context.Path),
            managed_prefix = prefix,
            teardrop_count = regions.Length,
            teardrops = regions,
            teardrop_scope = "etch_managed",
            native_teardrop_count = native.Length,
            native_teardrops = new
            {
                scope = "native_tear_drop_flag_not_etch_managed",
                by_family = By(native.Select(RoomActions.Family)),
                by_layer = By(native.Select(value => RoomActions.LayerName(context.Board, value))),
                net_count = native.Select(RoomActions.NetName).Where(name => !string.IsNullOrEmpty(name)).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            },
            authority = "AD26 native ownership-scoped copper IPCB_Region topology; explicit reviewed contour, net and layer; no synthetic auto-generation"
        });
    }

    internal static object TeardropsApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.teardrops.apply params", "path", "expected_sha256", "managed_prefix", "teardrops", "repour", "drc", "allow_stale_pour_rows");
        var repour = JsonFields.String(parameters, "repour", "auto");
        if (repour is not ("auto" or "never"))
            throw new ApiException(400, "TEARDROP_REPOUR_INVALID", repour ?? "");
        var checkDrc = JsonFields.Bool(parameters, "drc", true);
        var allowStale = JsonFields.Bool(parameters, "allow_stale_pour_rows", false);
        var context = Open(client, parameters, true);
        GuardHash(context.Path, Required(parameters, "expected_sha256"));
        var prefix = Required(parameters, "managed_prefix");
        if (prefix.Length < 3)
            throw new ApiException(400, "MANAGED_PREFIX_TOO_SHORT", prefix);
        var scope = "teardrop:" + prefix;
        var specs = Array(parameters, "teardrops");
        foreach (var spec in specs)
            JsonFields.Only(spec, "teardrop", "id", "layer", "net_name", "points_nm", "locked");
        // Every item already in place: nothing is written, the file keeps its hash (no save, no DRC run).
        var unchanged = TeardropsUnchanged(context.Board, scope, specs);
        if (unchanged is not null)
            return new
            {
                status = "noop",
                path = context.Path,
                input_sha256 = Required(parameters, "expected_sha256"),
                output_sha256 = Hash(context.Path),
                changes = unchanged
            };
        var before = checkDrc ? PcbTuningActions.DrcCounts(client, context.Path, "before", "teardrops") : null;
        var desired = new HashSet<int>();
        var backup = Backup(context.Path);
        var changes = new List<object>();
        // Touched layers, known before the write: each item's layer plus the layers of the owned regions it may replace
        // or delete (a superset when an item is a noop). The same set drives the baseline repour and the repour after the write.
        var touchedLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in specs)
            touchedLayers.Add(Required(spec, "layer"));
        foreach (var value in Objects(context.Board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && OwnedBy(value, scope)))
            touchedLayers.Add(RoomActions.LayerName(context.Board, value) ?? "");
        string[] reanalyzedNets = [];
        PcbTuningActions.DrcSummary? baseline = null;
        try
        {
            if (before is not null && RepourTouched(context, repour, touchedLayers))
            {
                baseline = PcbTuningActions.DrcCounts(client, context.Path, "repoured-baseline", "teardrops");
                RefuseStalePourRows(StaleRows(before, baseline), allowStale, new { drc = new { violations_before = before.Total, violations_repoured_baseline = baseline.Total,
                    stale_pour_rows = StaleRows(before, baseline), stale_by_rule = PcbTuningActions.DrcDelta(before, baseline).Added } });
            }
            var initial = Objects(context.Board);
            var nets = Nets(context.Board);
            var reanalyzeGeometry = new List<JsonObject>(); // REANALYZE1D H1: the guard reports into the reply
            context.Server.PreProcess();
            try
            {
                MigrateLegacy(context.Board, initial, scope, changes);
                var owners = AssignOwnership(scope, specs.Select(spec => Required(spec, "id")), "DUPLICATE_TEARDROP_OWNERSHIP");
                foreach (var spec in specs)
                {
                    var id = Required(spec, "id");
                    var ownership = owners[id];
                    desired.Add(ownership);
                    var props = TeardropProps(spec, id);
                    var owned = initial.Where(value => value.GetState_UnionIndex() == ownership).ToArray();
                    if (owned.Length > 1)
                        throw new ApiException(409, "TEARDROP_OWNERSHIP_AMBIGUOUS", id);
                    var old = owned.SingleOrDefault();
                    if (old is not null && old.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject"))
                        throw new ApiException(409, "TEARDROP_OWNERSHIP_COLLISION", id);
                    if (old is not null && RoomActions.GeometryMatches(context.Board, old, props) && MatchesPlacement(context.Board, old, props))
                    {
                        changes.Add(new
                        {
                            op = "noop",
                            id,
                            ownership_index = ownership
                        });
                        continue;
                    }
                    if (old is not null)
                        context.Board.RemovePCBObject(old);
                    var region = RoomActions.CreateGeometry(context.Server, context.Board, "region", Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), props, nets);
                    region.SetState_UnionIndex(ownership);
                    context.Board.AddPCBObject(region);
                    changes.Add(new
                    {
                        op = old is null ? "create" : "replace",
                        id,
                        ownership_index = ownership
                    });
                }
                foreach (var stale in initial.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && OwnedBy(value, scope) && !desired.Contains(value.GetState_UnionIndex())))
                {
                    context.Board.RemovePCBObject(stale);
                    changes.Add(new
                    {
                        op = "delete",
                        ownership_index = stale.GetState_UnionIndex()
                    });
                }
                // New copper regions change connectivity; the validation materialises a connection object for every
                // unrouted connection on the board, which the save would write and the next open would replace
                // (PcbConnectionLines.ValidateNetsForSave analyses the nets that own one).
                reanalyzedNets = PcbConnectionLines.ValidateNetsForSave(context.Board, [], reanalyzeGeometry);
            }
            finally { context.Server.PostProcess(); }
            // Pours on a touched layer are repoured so the DRC sees the real clearance. Only those: a whole-board
            // repour would also refresh unrelated stale pours, save them, and let the DRC delta refuse for violations
            // the teardrops did not cause.
            var repourPolygons = TouchedPours(context, repour, touchedLayers);
            var repoured = RepourTouched(context, repour, touchedLayers);
            SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var persisted = Objects(reopened);
            var differences = new List<object>();
            var persistedOwners = AssignOwnership(scope, specs.Select(spec => Required(spec, "id")), "DUPLICATE_TEARDROP_OWNERSHIP");
            foreach (var spec in specs)
            {
                var id = Required(spec, "id");
                var ownership = persistedOwners[id];
                var owned = persisted.Where(value => value.GetState_UnionIndex() == ownership).ToArray();
                var props = TeardropProps(spec, id);
                if (owned.Length != 1 || owned[0].Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") || !RoomActions.GeometryMatches(reopened, owned[0], props) || !MatchesPlacement(reopened, owned[0], props))
                    differences.Add(new
                    {
                        id,
                        ownership_index = ownership,
                        code = "teardrop-readback-mismatch",
                        native_count = owned.Length
                    });
            }
            var managedCount = persisted.Count(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && OwnedBy(value, scope));
            if (managedCount != desired.Count)
                differences.Add(new
                {
                    code = "managed-teardrop-count-mismatch",
                    expected = desired.Count,
                    actual = managedCount
                });
            if (differences.Count > 0)
                throw new ApiException(422, "TEARDROP_READBACK_MISMATCH", "Explicit native teardrop topology did not survive save/close/reopen.", new
                {
                    differences
                });
            // DRC guard: any new violation (count or rule) rolls the file back and refuses.
            JsonObject? drc = null;
            if (before is not null)
            {
                var after = PcbTuningActions.DrcCounts(client, context.Path, "after", "teardrops");
                var (added, regressed) = PcbTuningActions.DrcDelta(baseline ?? before, after);
                drc = new JsonObject { ["violations_before"] = before.Total, ["violations_repoured_baseline"] = baseline?.Total, ["violations_after"] = after.Total, ["compared_against"] = baseline is null ? "before" : "repoured-baseline", ["stale_pour_rows"] = baseline is null ? null : StaleRows(before, baseline), ["allow_stale_pour_rows"] = allowStale, ["new_by_rule"] = JsonSerializer.SerializeToNode(added) };
                if (regressed)
                    throw new ApiException(422, "TEARDROP_DRC_REGRESSION", "The board with these teardrops has DRC violations the original did not have; the original was restored.", new { drc });
            }
            var readback = TeardropsInspect(client, JsonSerializer.SerializeToElement(new
            {
                path = context.Path,
                managed_prefix = prefix
            }, JsonOptions.Default));
            return new
            {
                reanalyze_geometry = PcbConnectionLines.GeometryJson(reanalyzeGeometry),
                warnings = PcbConnectionLines.Warnings(reanalyzeGeometry),
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = Required(parameters, "expected_sha256"),
                output_sha256 = Hash(context.Path),
                changes,
                readback,
                reanalyzed_nets = reanalyzedNets,
                repoured,
                repoured_polygons = repourPolygons.Count,
                drc,
                authority = "AD26 typed copper IPCB_Region desired state with durable UnionIndex ownership, net/layer binding and exact save/reopen postconditions"
            };
        }
        catch (Exception error) { Rollback(client, context.Path, backup, error, "PCB_TEARDROP_TOPOLOGY_ROLLED_BACK"); throw; }
    }

    internal static object TestpointsInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.testpoints.inspect params", "path", "artifact_path");
        var context = Open(client, parameters);
        // Only pads and vias carry testpoint state; other iterator objects (nets, rules, classes...) throw EIntfCastError on the getters.
        // A native failure names its stage and object so it is diagnosable instead of a bare "Interface not supported".
        var stage = "iterate";
        object[] points;
        PCB.TRuleKind[] ruleKinds;
        try
        {
            var found = new List<object>();
            foreach (var value in Objects(context.Board).Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) is "ePadObject" or "eViaObject"))
            {
                stage = "testpoint flags " + value.GetState_UniqueId();
                if (value.GetState_IsTestPoint_Top() || value.GetState_IsTestPoint_Bottom() || value.GetState_IsAssyTestPoint_Top() || value.GetState_IsAssyTestPoint_Bottom())
                {
                    stage = "testpoint detail " + value.GetState_UniqueId();
                    found.Add(TestpointDetail(value, context.Board));
                }
            }
            points = [.. found];
            stage = "rule kinds";
            ruleKinds = Objects(context.Board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject")).Cast<PCB.IPCB_Rule>().Select(PCB.IPCB_RuleHelper.GetState_RuleKind).ToArray();
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            throw new ApiException(500, "TESTPOINT_INSPECT_NATIVE_FAILED", stage + ": " + error.Message);
        }
        return InspectionArtifacts.Complete(parameters, new
        {
            path = context.Path,
            sha256 = Hash(context.Path),
            testpoints = points,
            has_fabrication_style_rule = ruleKinds.Contains(AltiumEnum.Value<PCB.TRuleKind>("eRule_TestPointStyle")),
            has_fabrication_usage_rule = ruleKinds.Contains(AltiumEnum.Value<PCB.TRuleKind>("eRule_TestPointUsage")),
            has_assembly_style_rule = ruleKinds.Contains(AltiumEnum.Value<PCB.TRuleKind>("eRule_AssyTestPointStyle")),
            has_assembly_usage_rule = ruleKinds.Contains(AltiumEnum.Value<PCB.TRuleKind>("eRule_AssyTestPointUsage")),
            authority = "AD26 native testpoint flags, physical pad/via state, ownership and rule kinds"
        });
    }

    internal static object TestpointsAllocate(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.testpoints.allocate params", "path", "expected_sha256", "net_names", "side", "minimum_diameter_nm", "allow_component_pads", "assembly");
        var context = Open(client, parameters, true);
        GuardHash(context.Path, Required(parameters, "expected_sha256"));
        var names = JsonFields.Strings(parameters, "net_names");
        if (names.Length == 0)
            throw new ApiException(400, "TESTPOINT_NETS_REQUIRED", "net_names");
        var side = (JsonFields.String(parameters, "side") ?? "either").ToLowerInvariant();
        if (side is not ("top" or "bottom" or "either"))
            throw new ApiException(400, "TESTPOINT_SIDE_INVALID", side);
        var minimum = JsonFields.Long(parameters, "minimum_diameter_nm", 500000);
        var allowComponent = JsonFields.Bool(parameters, "allow_component_pads", false);
        var assembly = JsonFields.Bool(parameters, "assembly", false);
        var candidates = Objects(context.Board).Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) is "ePadObject" or "eViaObject").Where(value => allowComponent || PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null).Select(value => new { value, net = RoomActions.NetName(value), diameter = Diameter(value), at = Location(value), top = SideAccessible(context.Board, value, true), bottom = SideAccessible(context.Board, value, false) }).Where(value => value.diameter >= minimum && value.net is not null && (side == "either" ? value.top || value.bottom : side == "top" ? value.top : value.bottom)).ToArray();
        var chosen = new List<TestpointChoice>();
        var picks = names.Distinct(StringComparer.OrdinalIgnoreCase).Select(name =>
        {
            var candidate = candidates.Where(value => value.net!.Equals(name, StringComparison.OrdinalIgnoreCase)).OrderByDescending(value => value.diameter).ThenBy(value => value.at[0]).ThenBy(value => value.at[1]).ThenBy(value => value.value.GetState_UnionIndex()).FirstOrDefault() ?? throw new ApiException(422, "TESTPOINT_CANDIDATE_NOT_FOUND", name);
            var top = side == "top" || (side == "either" && candidate.top);
            var bottom = side == "bottom" || (side == "either" && !candidate.top && candidate.bottom);
            return (name, candidate, top, bottom);
        }).ToArray();
        // Every chosen pad/via already carries exactly these flags: nothing is written, the file keeps its hash.
        if (picks.All(pick => TestpointFlags(pick.candidate.value, assembly) == (pick.top, pick.bottom)))
            return new
            {
                status = "noop",
                path = context.Path,
                output_sha256 = Hash(context.Path),
                chosen = picks.Select(pick => new TestpointChoice(pick.name, pick.candidate.value.GetState_UniqueId(), pick.candidate.value.GetState_UnionIndex(), RoomActions.Family(pick.candidate.value), pick.candidate.at[0], pick.candidate.at[1], pick.top ? "top" : "bottom", pick.candidate.diameter, assembly)).ToArray()
            };
        var backup = Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var (name, candidate, top, bottom) in picks)
                {
                    if (assembly)
                    {
                        candidate.value.SetState_IsAssyTestPoint_Top(false);
                        candidate.value.SetState_IsAssyTestPoint_Bottom(false);
                        candidate.value.SetState_IsAssyTestPoint_Top(top);
                        candidate.value.SetState_IsAssyTestPoint_Bottom(bottom);
                    }
                    else
                    {
                        candidate.value.SetState_IsTestPoint_Top(false);
                        candidate.value.SetState_IsTestPoint_Bottom(false);
                        candidate.value.SetState_IsTestPoint_Top(top);
                        candidate.value.SetState_IsTestPoint_Bottom(bottom);
                    }
                    chosen.Add(new(name, candidate.value.GetState_UniqueId(), candidate.value.GetState_UnionIndex(), RoomActions.Family(candidate.value), candidate.at[0], candidate.at[1], top ? "top" : "bottom", candidate.diameter, assembly));
                }
            }
            finally { context.Server.PostProcess(); }
            SaveReopen(client, context);
            var readback = TestpointsInspect(client, JsonSerializer.SerializeToElement(new
            {
                path = context.Path
            }, JsonOptions.Default));
            var data = JsonSerializer.SerializeToElement(readback, JsonOptions.Default);
            var points = data.GetProperty("testpoints").EnumerateArray().ToArray();
            var differences = new List<object>();
            foreach (var expected in chosen)
            {
                var matches = points.Where(point => (expected.OwnershipIndex != 0 && point.GetProperty("ownership_index").GetInt32() == expected.OwnershipIndex) || (expected.OwnershipIndex == 0 && string.Equals(point.GetProperty("net_name").GetString(), expected.NetName, StringComparison.OrdinalIgnoreCase) && point.GetProperty("x_nm").GetInt64() == expected.XNm && point.GetProperty("y_nm").GetInt64() == expected.YNm)).ToArray();
                var flag = matches.Length == 1 && (expected.Assembly ? (expected.Side == "top" ? matches[0].GetProperty("assembly_top").GetBoolean() : matches[0].GetProperty("assembly_bottom").GetBoolean()) : (expected.Side == "top" ? matches[0].GetProperty("top").GetBoolean() : matches[0].GetProperty("bottom").GetBoolean()));
                if (!flag)
                    differences.Add(new
                    {
                        net_name = expected.NetName,
                        ownership_index = expected.OwnershipIndex,
                        x_nm = expected.XNm,
                        y_nm = expected.YNm,
                        code = "testpoint-readback-mismatch",
                        native_count = matches.Length
                    });
            }
            if (differences.Count > 0)
                throw new ApiException(422, "TESTPOINT_READBACK_MISMATCH", "Allocated testpoint flags did not survive save/close/reopen.", new
                {
                    differences
                });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                output_sha256 = Hash(context.Path),
                chosen,
                policy = "deterministic largest physically side-accessible non-component pad/via per requested net with coordinate/ownership tie-break and exact readback; no autonomous XY placement",
                readback
            };
        }
        catch (Exception error) { Rollback(client, context.Path, backup, error, "TESTPOINT_ALLOCATION_ROLLED_BACK"); throw; }
    }

    /// <summary>RoomActions.Family names a flagged via "testpoint", so the family of an allocate row changes once its flag is
    /// cleared; release compares the flag-independent kind (a repeat release is then a noop, not a refusal).</summary>
    private static string FlagFreeFamily(PCB.IPCB_Primitive value) => FlagFreeFamily(RoomActions.Family(value));
    private static string FlagFreeFamily(string family) => family.Equals("testpoint", StringComparison.OrdinalIgnoreCase) ? "via" : family;

    private static (bool Top, bool Bottom) TestpointFlags(PCB.IPCB_Primitive value, bool assembly) => assembly
        ? (value.GetState_IsAssyTestPoint_Top(), value.GetState_IsAssyTestPoint_Bottom())
        : (value.GetState_IsTestPoint_Top(), value.GetState_IsTestPoint_Bottom());

    /// <summary>
    /// Clears testpoint flags that pcb.testpoints.allocate set: each item is a row of its <c>chosen</c> list. The pad or
    /// via must still be at that point with that net and family; anything else is refused before a change. Items
    /// whose flag is already clear are no-ops; when all are, nothing is saved.
    /// </summary>
    internal static object TestpointsRelease(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.testpoints.release params", "path", "expected_sha256", "testpoints");
        var context = Open(client, parameters, true);
        GuardHash(context.Path, Required(parameters, "expected_sha256"));
        var items = Array(parameters, "testpoints");
        if (items.Length == 0)
            throw new ApiException(400, "TESTPOINTS_REQUIRED", "testpoints");
        var objects = Objects(context.Board).Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) is "ePadObject" or "eViaObject").ToArray();
        var plan = new List<(string Net, long X, long Y, PCB.IPCB_Primitive Target, bool Assembly, string Side, bool Set)>();
        var refused = new List<object>();
        foreach (var item in items)
        {
            // Rows are taken as allocate returns them (its chosen list is camelCase: netName, xNm, ...) or in snake_case.
            JsonFields.Only(item, "testpoint", "net_name", "unique_id", "ownership_index", "family", "x_nm", "y_nm", "side", "diameter_nm", "assembly",
                "netName", "uniqueId", "ownershipIndex", "xNm", "yNm", "diameterNm");
            static string Key(JsonElement row, string snake, string camel) => row.TryGetProperty(camel, out _) ? camel : snake;
            var net = JsonFields.String(item, Key(item, "net_name", "netName")) ?? "";
            var x = JsonFields.Long(item, Key(item, "x_nm", "xNm"), long.MinValue);
            var y = JsonFields.Long(item, Key(item, "y_nm", "yNm"), long.MinValue);
            var itemSide = (JsonFields.String(item, "side") ?? "").ToLowerInvariant();
            var assembly = JsonFields.Bool(item, "assembly", false);
            var family = JsonFields.String(item, "family");
            var ownership = (int)JsonFields.Long(item, Key(item, "ownership_index", "ownershipIndex"), 0);
            if (net.Length == 0 || itemSide is not ("top" or "bottom") || x == long.MinValue || y == long.MinValue)
                throw new ApiException(400, "TESTPOINT_RELEASE_ITEM_INVALID", "Each item needs net_name, x_nm, y_nm (or netName, xNm, yNm) and side top|bottom: a row of the allocate result's chosen list.");
            var matches = objects.Where(value => string.Equals(RoomActions.NetName(value), net, StringComparison.OrdinalIgnoreCase) && Location(value) is var at && at[0] == x && at[1] == y
                && (family is null || string.Equals(FlagFreeFamily(value), FlagFreeFamily(family), StringComparison.OrdinalIgnoreCase))
                && (ownership == 0 || value.GetState_UnionIndex() == ownership)).ToArray();
            if (matches.Length != 1)
            {
                refused.Add(new { net_name = net, x_nm = x, y_nm = y, side = itemSide, code = matches.Length == 0 ? "testpoint-not-found" : "testpoint-ambiguous", native_count = matches.Length });
                continue;
            }
            var flags = TestpointFlags(matches[0], assembly);
            plan.Add((net, x, y, matches[0], assembly, itemSide, itemSide == "top" ? flags.Top : flags.Bottom));
        }
        if (refused.Count > 0)
            throw new ApiException(409, "TESTPOINT_RELEASE_REFUSED", "Only testpoints from a pcb.testpoints.allocate result can be released, at their allocated pad/via; nothing was changed.", new { refused });
        var rows = plan.Select(step => new { op = step.Set ? "clear" : "noop", net_name = step.Net, x_nm = step.X, y_nm = step.Y, side = step.Side, assembly = step.Assembly }).ToArray();
        if (plan.All(step => !step.Set))
            return new { status = "noop", path = context.Path, output_sha256 = Hash(context.Path), changes = rows };
        var backup = Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var step in plan.Where(step => step.Set))
                {
                    if (step.Assembly && step.Side == "top") step.Target.SetState_IsAssyTestPoint_Top(false);
                    else if (step.Assembly) step.Target.SetState_IsAssyTestPoint_Bottom(false);
                    else if (step.Side == "top") step.Target.SetState_IsTestPoint_Top(false);
                    else step.Target.SetState_IsTestPoint_Bottom(false);
                }
            }
            finally { context.Server.PostProcess(); }
            SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var still = Objects(reopened).Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) is "ePadObject" or "eViaObject").Where(value =>
                plan.Any(step => step.Set && string.Equals(RoomActions.NetName(value), step.Net, StringComparison.OrdinalIgnoreCase) && Location(value) is var at && at[0] == step.X && at[1] == step.Y
                    && (step.Side == "top" ? TestpointFlags(value, step.Assembly).Top : TestpointFlags(value, step.Assembly).Bottom))).Count();
            if (still > 0)
                throw new ApiException(422, "TESTPOINT_RELEASE_READBACK_MISMATCH", "Released testpoint flags were still set after save/close/reopen.", new { still });
            return new { status = "applied", path = context.Path, backup, output_sha256 = Hash(context.Path), changes = rows };
        }
        catch (Exception error) { Rollback(client, context.Path, backup, error, "TESTPOINT_RELEASE_ROLLED_BACK"); throw; }
    }

    internal static object TestpointsValidate(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.testpoints.validate params", "path", "net_names", "minimum_diameter_nm", "require_style_rule", "require_usage_rule", "assembly", "drc_report_path", "artifact_path");
        var path = Required(parameters, "path");
        var inspection = TestpointsInspect(client, JsonSerializer.SerializeToElement(new
        {
            path
        }, JsonOptions.Default));
        var data = JsonSerializer.SerializeToElement(inspection, JsonOptions.Default);
        var minimum = JsonFields.Long(parameters, "minimum_diameter_nm", 500000);
        var requested = JsonFields.Strings(parameters, "net_names");
        var assembly = JsonFields.Bool(parameters, "assembly", false);
        var points = data.GetProperty("testpoints").EnumerateArray().Where(point => assembly ? point.GetProperty("assembly_top").GetBoolean() || point.GetProperty("assembly_bottom").GetBoolean() : point.GetProperty("top").GetBoolean() || point.GetProperty("bottom").GetBoolean()).ToArray();
        var relevant = requested.Length == 0 ? points : points.Where(point => requested.Contains(point.GetProperty("net_name").GetString() ?? "", StringComparer.OrdinalIgnoreCase)).ToArray();
        var findings = new List<object>();
        foreach (var net in requested)
            if (!relevant.Any(point => string.Equals(point.GetProperty("net_name").GetString(), net, StringComparison.OrdinalIgnoreCase)))
                findings.Add(new
                {
                    code = "TESTPOINT_NET_UNCOVERED",
                    net_name = net,
                    assembly
                });
        foreach (var point in relevant)
        {
            var id = point.GetProperty("unique_id").GetString();
            var ownership = point.GetProperty("ownership_index").GetInt32();
            var x = point.GetProperty("x_nm").GetInt64();
            var y = point.GetProperty("y_nm").GetInt64();
            if (point.GetProperty("diameter_nm").GetInt64() < minimum)
                findings.Add(new
                {
                    code = "TESTPOINT_TOO_SMALL",
                    unique_id = id,
                    ownership_index = ownership,
                    x_nm = x,
                    y_nm = y,
                    minimum_diameter_nm = minimum
                });
            if (point.GetProperty("under_component").GetBoolean())
                findings.Add(new
                {
                    code = "TESTPOINT_UNDER_COMPONENT",
                    unique_id = id,
                    ownership_index = ownership,
                    x_nm = x,
                    y_nm = y
                });
            if ((assembly ? point.GetProperty("assembly_top").GetBoolean() : point.GetProperty("top").GetBoolean()) && !point.GetProperty("physically_accessible_top").GetBoolean())
                findings.Add(new
                {
                    code = "TESTPOINT_TOP_NOT_PHYSICALLY_ACCESSIBLE",
                    unique_id = id,
                    ownership_index = ownership,
                    x_nm = x,
                    y_nm = y
                });
            if ((assembly ? point.GetProperty("assembly_bottom").GetBoolean() : point.GetProperty("bottom").GetBoolean()) && !point.GetProperty("physically_accessible_bottom").GetBoolean())
                findings.Add(new
                {
                    code = "TESTPOINT_BOTTOM_NOT_PHYSICALLY_ACCESSIBLE",
                    unique_id = id,
                    ownership_index = ownership,
                    x_nm = x,
                    y_nm = y
                });
        }
        var style = assembly ? data.GetProperty("has_assembly_style_rule").GetBoolean() : data.GetProperty("has_fabrication_style_rule").GetBoolean();
        var usage = assembly ? data.GetProperty("has_assembly_usage_rule").GetBoolean() : data.GetProperty("has_fabrication_usage_rule").GetBoolean();
        if (JsonFields.Bool(parameters, "require_style_rule", true) && !style)
            findings.Add(new
            {
                code = "TESTPOINT_STYLE_RULE_MISSING",
                assembly
            });
        if (JsonFields.Bool(parameters, "require_usage_rule", true) && !usage)
            findings.Add(new
            {
                code = "TESTPOINT_USAGE_RULE_MISSING",
                assembly
            });
        object? drc = null;
        var report = JsonFields.String(parameters, "drc_report_path");
        if (report is not null)
        {
            drc = PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new
            {
                path,
                report_path = report
            }, JsonOptions.Default));
            var drcData = JsonSerializer.SerializeToElement(drc, JsonOptions.Default);
            if (!drcData.GetProperty("drc_passed").GetBoolean())
                findings.Add(new
                {
                    code = "NATIVE_DRC_FAILED",
                    report_path = report,
                    violation_count = drcData.GetProperty("violation_count")
                });
        }
        return InspectionArtifacts.Complete(parameters, new
        {
            status = findings.Count == 0 ? "passed" : "failed",
            passed = findings.Count == 0,
            assembly,
            requested_net_count = requested.Length,
            relevant_testpoint_count = relevant.Length,
            findings,
            inspection,
            drc,
            authority = "native category-specific flags, pad/via physical side access, sizes, component obstruction, fabrication/assembly rule presence and optional IPCB_Board batch DRC"
        });
    }

    internal sealed record Context(string Path, IServerDocument Document, PCB.IPCB_ServerInterface Server, PCB.IPCB_Board Board);
    private sealed record TestpointChoice(string NetName, string? UniqueId, int OwnershipIndex, string Family, long XNm, long YNm, string Side, long DiameterNm, bool Assembly);
    internal static Context Open(IClient client, JsonElement parameters, bool mutation = false)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        if (mutation) DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        if (mutation && document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        return new(path, document, server, board);
    }
    internal static PCB.IPCB_Primitive[] Objects(PCB.IPCB_Board board)
        => BoardWalkCache.Walk(board);
    internal static Dictionary<string, PCB.IPCB_Net> Nets(PCB.IPCB_Board board) => Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>().ToDictionary(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase);
    private static JsonObject RouteRecord(PCB.IPCB_Board board, PCB.IPCB_Primitive value, string layerKind)
    {
        var record = JsonSerializer.SerializeToNode(RoomActions.PrimitiveDetail(board, value), JsonOptions.Default) as JsonObject ?? throw new ApiException(500, "ROUTE_RECORD_INVALID", value.GetState_UniqueId() ?? "");
        record["layer_kind"] = layerKind;
        if (RoomActions.UniqueIdReason(value.GetState_UniqueId()) is string reason)
            record["unique_id_reason"] = reason;
        record["stable_id"] = RoomActions.StableId(value);   // D3: deterministic geometry id, beside an honest unique_id
        return record;
    }
    private static bool Route(PCB.IPCB_Primitive value) => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) is "eTrackObject" or "eArcObject" or "eViaObject";
    private static bool Reconnectable(PCB.IPCB_Primitive value) => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) is "eTrackObject" or "eArcObject" or "eViaObject" or "ePadObject";
    // Ownership lives in the native UnionIndex. Altium allocates its own unions low: simple unions from 1 upward and smart
    // unions (via stitching, shielding, tables, tuning) from 0x00100000 upward. etch topology ownership therefore lives in
    // the reserved band 0x20000000-0x3FFFFFFF (13-bit prefix namespace, 16-bit item), clear of Altium's allocators and of
    // the room (>= 0x40000000), keepout (0x6B4F) and MCAD (0x6D43) tags. The legacy 15-bit namespace could land on
    // Altium's smart-union band; legacy objects are only recognised outside native smart unions and are migrated in
    // place on the next write.
    private static bool OwnedBy(PCB.IPCB_Primitive value, string prefix) => OwnedBy(value, prefix, null);
    /// <summary>True when the primitive carries the ownership namespace of <paramref name="prefix"/> (pcb.routing.paths.check ignore_prefix).</summary>
    internal static bool IsOwnedBy(PCB.IPCB_Primitive value, string prefix) => OwnedBy(value, prefix, null);
    private static bool OwnedBy(PCB.IPCB_Primitive value, string prefix, HashSet<int>? nativeSmart)
    {
        var index = value.GetState_UnionIndex();
        if ((index & unchecked((int)0x7FFF0000)) == OwnershipNamespace(prefix))
            return true;
        return nativeSmart is not null && IsLegacyOwned(index, prefix, nativeSmart);
    }
    // When the legacy namespace already lies in the reserved band it equals the new one: nothing is legacy then.
    private static bool IsLegacyOwned(int index, string prefix, HashSet<int> nativeSmart)
        => index != 0 && LegacyOwnershipNamespace(prefix) != OwnershipNamespace(prefix)
           && (index & unchecked((int)0x7FFF0000)) == LegacyOwnershipNamespace(prefix) && !nativeSmart.Contains(index);
    internal static int OwnershipNamespace(string prefix)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("pcb-topology:" + prefix));
        return EtchOwnership.TopologyBand | ((BitConverter.ToUInt16(bytes) & 0x1FFF) << 16);
    }
    internal static int LegacyOwnershipNamespace(string prefix)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("pcb-topology:" + prefix));
        var value = BitConverter.ToUInt16(bytes) & 0x7FFF;
        if (value == 0)
            value = 1;
        return value << 16;
    }
    /// <summary>Ownership indices for one apply: each id starts at its hashed item (<see cref="OwnershipIndex"/>) and, when
    /// that item is already taken by an earlier id (ids in ordinal order), probes the next free item of the prefix's
    /// 16-bit space. Collision-free ids keep exactly the index they always had (existing tags stay readable); thousands of
    /// ids per prefix no longer fail on a 16-bit hash collision. A repeated id is refused with <paramref name="duplicateCode"/>.</summary>
    internal static Dictionary<string, int> AssignOwnership(string prefix, IEnumerable<string> ids, string duplicateCode)
    {
        var list = ids.ToList();
        var duplicate = list.GroupBy(id => id, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new ApiException(400, duplicateCode, duplicate.Key);
        if (list.Count > 0xFFFF)
            throw new ApiException(400, "OWNERSHIP_SPACE_EXHAUSTED", prefix, new { ids = list.Count, capacity = 0xFFFF });
        var space = OwnershipNamespace(prefix);
        var used = new HashSet<int>();
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in list.Order(StringComparer.Ordinal))
        {
            var item = OwnershipIndex(prefix, id) & 0xFFFF;
            while (!used.Add(item))
                item = item == 0xFFFF ? 1 : item + 1;
            result[id] = space | item;
        }
        return result;
    }
    internal static int OwnershipIndex(string prefix, string id)
    {
        var bytes = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("pcb-topology-item:" + prefix + "\n" + id));
        var item = BitConverter.ToUInt16(bytes);
        if (item == 0)
            item = 1;
        return OwnershipNamespace(prefix) | item;
    }
    /// <summary>Rewrites legacy-namespace objects of this prefix to the reserved band, keeping the item bits (same id).</summary>
    /// <summary>The no-op rows when every teardrop is already in place (no legacy ownership to migrate, no stale
    /// managed region); null when the apply has something to write.</summary>
    private static object[]? TeardropsUnchanged(PCB.IPCB_Board board, string scope, JsonElement[] specs)
    {
        var initial = Objects(board);
        var nativeSmart = EtchOwnership.NativeSmartUnionIndexes(board);
        if (initial.Any(value => IsLegacyOwned(value.GetState_UnionIndex(), scope, nativeSmart)))
            return null;
        var owners = AssignOwnership(scope, specs.Select(spec => Required(spec, "id")), "DUPLICATE_TEARDROP_OWNERSHIP");
        var region = (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject");
        var rows = new List<object>();
        foreach (var spec in specs)
        {
            var id = Required(spec, "id");
            var ownership = owners[id];
            var props = TeardropProps(spec, id);
            var owned = initial.Where(value => value.GetState_UnionIndex() == ownership).ToArray();
            if (owned.Length != 1 || owned[0].Internal_GetState_ObjectID() != region || !RoomActions.GeometryMatches(board, owned[0], props) || !MatchesPlacement(board, owned[0], props))
                return null;
            rows.Add(new { op = "noop", id, ownership_index = ownership });
        }
        var desired = owners.Values.ToHashSet();
        if (initial.Any(value => value.Internal_GetState_ObjectID() == region && OwnedBy(value, scope) && !desired.Contains(value.GetState_UnionIndex())))
            return null;
        return [.. rows];
    }

    // Pours on a touched layer (repour "auto"). Only those: a whole-board repour would also refresh unrelated stale pours,
    // save them, and let the DRC delta refuse for violations the write did not cause.
    static List<PCB.IPCB_Primitive> TouchedPours(Context context, string? repour, HashSet<string> layers) => repour == "auto"
        ? Objects(context.Board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject") && layers.Any(layer => RenderLayerResolver.SameLayerName(layer, RoomActions.LayerName(context.Board, value)))).ToList()
        : [];

    static bool RepourTouched(Context context, string? repour, HashSet<string> layers)
    {
        var pours = TouchedPours(context, repour, layers);
        if (pours.Count == 0)
            return false;
        var list = ((RT_PCB.IPCB_ServerInterface)(object)context.Server).CreatePCBPrimitiveList();
        foreach (var polygon in pours)
            list.Add((RT_PCB.IPCB_Primitive)(object)polygon);
        ((RT_PCB.IPCB_BoardEx2)(object)context.Board).RepourPolygons(list);
        return true;
    }

    private static void MigrateLegacy(PCB.IPCB_Board board, IEnumerable<PCB.IPCB_Primitive> objects, string prefix, List<object> changes)
    {
        var nativeSmart = EtchOwnership.NativeSmartUnionIndexes(board);
        foreach (var value in objects.Where(value => IsLegacyOwned(value.GetState_UnionIndex(), prefix, nativeSmart)).ToArray())
        {
            var legacy = value.GetState_UnionIndex();
            var migrated = OwnershipNamespace(prefix) | (legacy & 0xFFFF);
            value.SetState_UnionIndex(migrated);
            changes.Add(new { op = "migrate", legacy_ownership_index = legacy, ownership_index = migrated });
        }
    }
    private static bool MatchesPlacement(PCB.IPCB_Board board, PCB.IPCB_Primitive value, JsonElement props)
    {
        var layer = JsonFields.String(props, "layer");
        var net = JsonFields.String(props, "net_name");
        return (layer is null || RenderLayerResolver.SameLayerName(layer, RoomActions.LayerName(board, value))) && (net is null || string.Equals(net, RoomActions.NetName(value), StringComparison.OrdinalIgnoreCase)) && value.GetState_Moveable() != JsonFields.Bool(props, "locked", false);
    }
    private static object[] InternalPlanes(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var result = new List<object>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var id = PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
            if (id < AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") || id > AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16"))
                continue;
            var legacy = layer as PCB.IPCB_LayerObject ?? throw new ApiException(422, "LAYER_OBJECT_UNAVAILABLE", id.ToString());
            result.Add(new
            {
                layer_id = (int)id,
                layer = legacy.GetState_LayerName(),
                net_name = board.GetState_InternalPlaneNetName(PCB.IPCB_LayerObjectHelper.V7_LayerID(legacy))
            });
        }
        return result.ToArray();
    }
    private static PCB.V7_LayerBase Layer(PCB.IPCB_Board board, string name, bool requirePlane)
    {
        var (layer, _, id) = RoomActions.StackLayer(board, name);
        if (requirePlane && (id < (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") || id > (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16")))
            throw new ApiException(400, "INTERNAL_PLANE_LAYER_REQUIRED", name);
        return layer;
    }
    private static object SplitDetail(PCB.IPCB_Board board, PCB.IPCB_SplitPlane value) => new { unique_id = value.GetState_UniqueId(), ownership_index = value.GetState_UnionIndex(), layer = RoomActions.LayerName(board, value), net_name = RoomActions.NetName(value), poured = value.GetState_AreaSize() > 0, points_nm = Enumerable.Range(0, value.GetState_PointCount()).Select(index => { var segment = PCB.IPCB_SplitPlaneHelper.GetState_Segments(value, index); return new[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy) }; }).ToArray() };
    /// <summary>The smallest derived split region on the spec's plane layer whose outline contains at_nm.</summary>
    // An internal plane carries its net twice: on the layer (InternalPlaneNetName) and on every split-plane region
    // Altium derives on that layer (IPCB_SplitPlane.Net). Setting only the layer leaves the regions on their old net or
    // on none, Altium keeps that through save/reopen, and vias of the plane net find no plane (NetAntennae). A layer
    // without split lines has one region, which always takes the layer net; with split lines, a region on no net or on
    // the old layer net follows the layer and a region on another net keeps it (split_region_nets owns those).
    internal static PCB.IPCB_SplitPlane[] PlaneRegions(PCB.IPCB_Board board, string layerName) =>
        Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eSplitPlaneObject"))
            .Select(value => AltiumCast.Pcb<PCB.IPCB_SplitPlane>(value, "eSplitPlaneObject"))
            .OfType<PCB.IPCB_SplitPlane>()
            .Where(value => RenderLayerResolver.SameLayerName(layerName, RoomActions.LayerName(board, value)))
            .ToArray();

    internal static bool RegionFollowsLayer(string? regionNet, int regionCount, string? oldNet, string? newNet) =>
        !string.IsNullOrEmpty(newNet)
        && !string.Equals(regionNet ?? "", newNet, StringComparison.OrdinalIgnoreCase)
        && (regionCount == 1 || string.IsNullOrEmpty(regionNet) || string.Equals(regionNet, oldNet ?? "", StringComparison.OrdinalIgnoreCase));

    internal static int SyncPlaneRegionNets(PCB.IPCB_Board board, string layerName, string? oldNet, string? newNet)
    {
        if (string.IsNullOrEmpty(newNet))
            return 0;
        var regions = PlaneRegions(board, layerName);
        var follow = regions.Where(value => RegionFollowsLayer(RoomActions.NetName(value), regions.Length, oldNet, newNet)).ToArray();
        if (follow.Length == 0)
            return 0;
        if (!Nets(board).TryGetValue(newNet, out var net))
            throw new ApiException(404, "PLANE_NET_NOT_FOUND", newNet);
        foreach (var region in follow)
        {
            region.BeginModify();
            region.SetState_Net(net);
            region.EndModify();
        }
        return follow.Length;
    }

    private static PCB.IPCB_SplitPlane SplitRegionAt(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, JsonElement spec)
    {
        var layer = Required(spec, "layer");
        _ = Layer(board, layer, true);
        if (!spec.TryGetProperty("at_nm", out var at) || at.ValueKind != JsonValueKind.Array || at.GetArrayLength() != 2 || !at[0].TryGetInt64(out var x) || !at[1].TryGetInt64(out var y))
            throw new ApiException(400, "INTEGER_POINT_REQUIRED", "at_nm");
        var hits = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eSplitPlaneObject"))
            .Select(value => AltiumCast.Pcb<PCB.IPCB_SplitPlane>(value, "eSplitPlaneObject"))
            .OfType<PCB.IPCB_SplitPlane>()
            .Where(value => RenderLayerResolver.SameLayerName(layer, RoomActions.LayerName(board, value)))
            .Select(value => (Plane: value, Ring: Enumerable.Range(0, value.GetState_PointCount()).Select(index => { var segment = PCB.IPCB_SplitPlaneHelper.GetState_Segments(value, index); return (X: (double)NativeUnits.CoordToNanometers(segment.Vx), Y: (double)NativeUnits.CoordToNanometers(segment.Vy)); }).ToArray()))
            .Where(value => value.Ring.Length >= 3 && Contains(value.Ring, x, y))
            .OrderBy(value => Math.Abs(Area(value.Ring)))
            .ToArray();
        return hits.Length > 0 ? hits[0].Plane : throw new ApiException(404, "SPLIT_REGION_NOT_FOUND",
            $"No split region on {layer} contains ({x}, {y}) nm. Draw the split lines on the plane layer first; Altium derives the regions from them.", new { layer, at_nm = new[] { x, y } });
    }
    private static bool Contains((double X, double Y)[] ring, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            if ((ring[i].Y > y) != (ring[j].Y > y) && x < (ring[j].X - ring[i].X) * (y - ring[i].Y) / (ring[j].Y - ring[i].Y) + ring[i].X)
                inside = !inside;
        return inside;
    }
    private static double Area((double X, double Y)[] ring)
    {
        var sum = 0d;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            sum += (ring[j].X + ring[i].X) * (ring[j].Y - ring[i].Y);
        return sum / 2;
    }
    private static bool SplitMatches(PCB.IPCB_Board board, PCB.IPCB_SplitPlane value, JsonElement spec)
    {
        if (!RenderLayerResolver.SameLayerName(Required(spec, "layer"), RoomActions.LayerName(board, value)) || !string.Equals(RoomActions.NetName(value), Required(spec, "net_name"), StringComparison.OrdinalIgnoreCase))
            return false;
        var expected = Points(spec, "points_nm");
        if (value.GetState_PointCount() != expected.Length)
            return false;
        for (var index = 0; index < expected.Length; index++)
        {
            var actual = PCB.IPCB_SplitPlaneHelper.GetState_Segments(value, index);
            if (Math.Abs(NativeUnits.CoordToNanometers(actual.Vx) - expected[index][0]) > 10 || Math.Abs(NativeUnits.CoordToNanometers(actual.Vy) - expected[index][1]) > 10)
                return false;
        }
        return true;
    }
    private static JsonElement TeardropProps(JsonElement spec, string id) => JsonSerializer.SerializeToElement(new { layer = Required(spec, "layer"), net_name = Required(spec, "net_name"), locked = JsonFields.Bool(spec, "locked", false), points_nm = Points(spec, "points_nm"), holes_nm = System.Array.Empty<long[][]>(), name = "TEARDROP:" + id }, JsonOptions.Default);
    private static object TestpointDetail(PCB.IPCB_Primitive value, PCB.IPCB_Board board)
    {
        static T Field<T>(string field, Func<T> read)
        {
            try { return read(); }
            catch (Exception error) when (error is COMException or InvalidCastException) { throw new COMException(field + ": " + error.Message, error); }
        }
        var at = Field("location", () => Location(value));
        return new
        {
            unique_id = value.GetState_UniqueId(),
            ownership_index = value.GetState_UnionIndex(),
            family = Field("family", () => RoomActions.Family(value)),
            net_name = Field("net_name", () => RoomActions.NetName(value)),
            x_nm = at[0],
            y_nm = at[1],
            diameter_nm = Field("diameter", () => Diameter(value)),
            under_component = Field("under_component", () => PCB.IPCB_PrimitiveHelper.GetState_Component(value) is not null),
            top = value.GetState_IsTestPoint_Top(),
            bottom = value.GetState_IsTestPoint_Bottom(),
            assembly_top = value.GetState_IsAssyTestPoint_Top(),
            assembly_bottom = value.GetState_IsAssyTestPoint_Bottom(),
            physically_accessible_top = Field("physically_accessible_top", () => SideAccessible(board, value, true)),
            physically_accessible_bottom = Field("physically_accessible_bottom", () => SideAccessible(board, value, false))
        };
    }
    private static long Diameter(PCB.IPCB_Primitive value) => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject") && value is PCB.IPCB_Via via ? NativeUnits.CoordToNanometers(via.GetState_Size()) : value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject") && value is PCB.IPCB_Pad pad ? NativeUnits.CoordToNanometers(Math.Max(pad.GetState_TopXSize(), pad.GetState_TopYSize())) : 0;
    private static long[] Location(PCB.IPCB_Primitive value) => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject") && value is PCB.IPCB_Via via ? [NativeUnits.CoordToNanometers(via.GetState_XLocation()), NativeUnits.CoordToNanometers(via.GetState_YLocation())] : value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject") && value is PCB.IPCB_Pad pad ? [NativeUnits.CoordToNanometers(pad.GetState_XLocation()), NativeUnits.CoordToNanometers(pad.GetState_YLocation())] : [0, 0];
    private static bool SideAccessible(PCB.IPCB_Board board, PCB.IPCB_Primitive value, bool top)
    {
        // Dispatch on ObjectID first: AD26 answers QueryInterface(IPCB_Via) for some pads, and the via getters then fail (test-board XDKEDGEX).
        if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject") && value is PCB.IPCB_Via via)
        {
            var low = PCB.IPCB_ViaHelper.GetState_LowLayer(via);
            var high = PCB.IPCB_ViaHelper.GetState_HighLayer(via);
            var wanted = RoomActions.StackLayerName(board, top ? "Top Layer" : "Bottom Layer");
            return (low is not null && string.Equals(board.LayerName(low), wanted, StringComparison.OrdinalIgnoreCase)) || (high is not null && string.Equals(board.LayerName(high), wanted, StringComparison.OrdinalIgnoreCase));
        }
        if (AltiumCast.IsPcb(value, "ePadObject"))
        {
            var layer = RoomActions.LayerName(board, value);
            return string.Equals(layer, "Multi-Layer", StringComparison.OrdinalIgnoreCase) || string.Equals(layer, RoomActions.StackLayerName(board, top ? "Top Layer" : "Bottom Layer"), StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
    private static long[][] Points(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < 3)
            throw new ApiException(400, "POLYGON_POINTS_REQUIRED", name);
        return value.EnumerateArray().Select(point => point.ValueKind == JsonValueKind.Array && point.GetArrayLength() == 2 && point[0].TryGetInt64(out var x) && point[1].TryGetInt64(out var y) ? new[] { x, y } : throw new ApiException(400, "INVALID_POINT", name)).ToArray();
    }
    /// <summary>Refuses every route track whose two ends land on the same native coordinate, before the backup and
    /// before anything is written. Altium keeps such a track in memory but does not save it, so the apply used to fail
    /// only after the save with ROUTING_READBACK_MISMATCH (route-missing). Malformed points are left to the normal
    /// per-route validation.</summary>
    internal static void RejectZeroLengthTracks(JsonElement[] specs)
    {
        var ids = new List<string>();
        foreach (var spec in specs)
        {
            if (spec.ValueKind != JsonValueKind.Object || JsonFields.String(spec, "family") != "track"
                || !spec.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object
                || !TryPoint(props, "start_nm", out var start) || !TryPoint(props, "end_nm", out var end))
                continue;
            if (NativeUnits.NanometersToCoord(start[0]) == NativeUnits.NanometersToCoord(end[0]) && NativeUnits.NanometersToCoord(start[1]) == NativeUnits.NanometersToCoord(end[1]))
                ids.Add(JsonFields.String(spec, "id") ?? "");
        }
        if (ids.Count > 0)
            throw new ApiException(400, "ZERO_LENGTH_TRACK", $"{ids.Count} route track(s) have the same start and end point; Altium does not save a zero-length track. Remove them or give them length.", new
            {
                route_ids = ids.Take(32).ToArray(),
                count = ids.Count
            });
    }
    private static bool TryPoint(JsonElement props, string name, out long[] point)
    {
        point = [];
        if (!props.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2 || !value[0].TryGetInt64(out var x) || !value[1].TryGetInt64(out var y))
            return false;
        point = [x, y];
        return true;
    }
    private static JsonElement Object(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : throw new ApiException(400, "OBJECT_REQUIRED", name); internal static JsonElement[] Array(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
            return [];
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "ARRAY_REQUIRED", name);
        return value.EnumerateArray().Select(item => item.Clone()).ToArray();
    }
    internal static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name); internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    internal static void GuardHash(string path, string expected)
    {
        var actual = Hash(path);
        if (actual != expected)
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
    }
    /// <summary>Repour for a route write. touched: only the poured, unshelved pours the written copper overlaps (its
    /// layer, or any layer for a Multi-Layer via; box + the board's largest clearance); all: the whole board. The
    /// receipt lists what was repoured and what was skipped, so "nothing touched, no repour" is visible.</summary>
    static PCB.IPCB_Primitive[] Polygons(Context context) =>
        Objects(context.Board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject")).ToArray();

    internal static int[] TouchedPourIndexes(Context context, IReadOnlyList<RouteApplyGuard.Copper> copper, PCB.IPCB_Primitive[]? polygons = null)
    {
        polygons ??= Polygons(context);
        var pours = polygons.Select((value, index) => new RouteApplyGuard.Pour(index, RoomActions.NetName(value), RoomActions.LayerName(context.Board, value), PcbRoutingPathActions.Box(value))).ToArray();
        return RouteApplyGuard.PoursToRepour(pours, copper, PcbRoutingPathActions.MaxClearanceNm(context.Board), RenderLayerResolver.SameLayerName);
    }

    // Copper a route write touches, known before the write: the prefix's owned route copper (kept, replaced or removed)
    // plus every route spec's planned copper. A superset of what the write touches, so the baseline repours no fewer pours.
    static List<RouteApplyGuard.Copper> PlannedTouch(Context context, string prefix, IEnumerable<JsonElement> specs)
    {
        var copper = Objects(context.Board).Where(value => Route(value) && OwnedBy(value, prefix))
            .Select(value => new RouteApplyGuard.Copper(RoomActions.NetName(value), RoomActions.LayerName(context.Board, value), PcbRoutingPathActions.Box(value))).ToList();
        foreach (var spec in specs)
            if (RouteApplyGuard.PlannedCopper(JsonFields.String(spec, "family"), spec.TryGetProperty("properties", out var props) ? props : default) is { } piece)
                copper.Add(piece);
        return copper;
    }

    // also: pour indexes repoured as well (the repoured baseline's set), so the DRC after the write sees the same pours refreshed.
    internal static JsonObject RepourForRoutes(Context context, string mode, IReadOnlyList<RouteApplyGuard.Copper> written, int[]? also = null)
    {
        var polygons = Polygons(context);
        object Row(PCB.IPCB_Primitive value, string? reason = null) => new { name = ((PCB.IPCB_Polygon)value).GetState_Name(), net = RoomActions.NetName(value), layer = RoomActions.LayerName(context.Board, value), reason };
        if (mode == "all")
        {
            ((RT_PCB.IPCB_BoardEx2)(object)context.Board).RepourAllPolygons();
            return new JsonObject { ["mode"] = "all", ["repoured_count"] = polygons.Length };
        }
        var hit = TouchedPourIndexes(context, written, polygons);
        if (also is not null)
            hit = hit.Union(also.Where(index => index >= 0 && index < polygons.Length)).OrderBy(index => index).ToArray();
        var repour = new List<PCB.IPCB_Primitive>();
        var skipped = new List<object>();
        foreach (var value in hit.Select(index => polygons[index]))
        {
            var polygon = (PCB.IPCB_Polygon)value;
            if (PcbPolygonNative.IsShelved(polygon))
                skipped.Add(Row(value, "shelved"));
            else if (!polygon.GetState_Poured())
                skipped.Add(Row(value, "not poured"));
            else
                repour.Add(value);
        }
        if (repour.Count > 0)
        {
            var list = ((RT_PCB.IPCB_ServerInterface)(object)context.Server).CreatePCBPrimitiveList();
            foreach (var value in repour)
                list.Add((RT_PCB.IPCB_Primitive)(object)value);
            ((RT_PCB.IPCB_BoardEx2)(object)context.Board).RepourPolygons(list);
        }
        return new JsonObject
        {
            ["mode"] = "touched",
            ["repoured_count"] = repour.Count,
            ["repoured"] = JsonSerializer.SerializeToNode(repour.Select(value => Row(value)).ToArray()),
            ["skipped"] = JsonSerializer.SerializeToNode(skipped),
            ["untouched_count"] = polygons.Length - hit.Length,
            ["note"] = repour.Count == 0 ? "no pour overlaps the written copper: nothing repoured" : null
        };
    }

    /// <summary>DRC gate of a guarded write (routes, via fences, stitching): compare the after-write DRC with the
    /// pre-write rows; more new rows than allowedNew throws `code` inside the caller's try, so its catch restores the
    /// action's byte backup. Returns the receipt otherwise.</summary>
    internal static JsonObject DrcGate(IClient client, string path, RouteApplyGuard.DrcRun before, int allowedNew, JsonObject? repour, string code, string what,
        IEnumerable<string?>? planNets = null)
    {
        var after = DrcRows(client, path, "after");
        var delta = RouteApplyGuard.Compare(before, after, planNets);
        var max = Math.Max(before.MaxViolations, after.MaxViolations);
        var receipt = RouteApplyGuard.Receipt(delta, allowedNew, max);
        if (RouteApplyGuard.Refuses(delta, allowedNew))
            throw new ApiException(422, code, RouteApplyGuard.RefusalMessage(delta, allowedNew, what, max), new { drc = receipt, repour });
        return receipt;
    }

    /// <summary>Rule name + short descriptor of every violation of one native DRC run (report next to the PcbDoc). The
    /// main pass runs at PcbActions.DeltaMaxViolations (B15: the board's 500 limit made window churn look new); the run
    /// says whether it still hit its limit.</summary>
    internal static RouteApplyGuard.DrcRun DrcRows(IClient client, string path, string tag)
    {
        var report = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "-route-drc-" + tag + ".html");
        var result = JsonSerializer.SerializeToElement(PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new { path, report_path = report, collision_check = false }, JsonOptions.Default),
            PcbActions.DeltaMaxViolations), JsonOptions.Default);
        var rows = new List<RouteApplyGuard.DrcRow>();
        if (result.TryGetProperty("violations", out var violations) && violations.ValueKind == JsonValueKind.Array)
            foreach (var violation in violations.EnumerateArray())
            {
                string? Text(JsonElement owner, string name) => owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                var rule = violation.TryGetProperty("rule", out var ruleValue) ? (ruleValue.ValueKind == JsonValueKind.String ? ruleValue.GetString() : Text(ruleValue, "name")) : null;
                var objects = new List<RouteApplyGuard.DrcObject>();
                foreach (var name in new[] { "primitive1", "primitive2" })
                    if (violation.TryGetProperty(name, out var primitive) && primitive.ValueKind == JsonValueKind.Object && Text(primitive, "family") != "eRuleObject")
                    {
                        double[]? bounds = primitive.TryGetProperty("bounds_mm", out var box) && box.ValueKind == JsonValueKind.Array && box.GetArrayLength() == 4
                            ? box.EnumerateArray().Select(v => v.GetDouble()).ToArray() : null;
                        // B26: the component the object is (family eComponentObject: its designator) or belongs to (owner_component).
                        var owner = primitive.TryGetProperty("owner_component", out var ownerValue) ? Text(ownerValue, "designator") : null;
                        var component = !string.IsNullOrEmpty(owner) ? owner : Text(primitive, "family") == "eComponentObject" ? Text(primitive, "designator") : null;
                        objects.Add(new(DrcObjectKind(Text(primitive, "family"), Text(primitive, "object_kind")), Text(primitive, "net"), bounds,
                            string.IsNullOrEmpty(component) ? null : component));
                    }
                rows.Add(new(rule, Text(violation, "short_descriptor") ?? Text(violation, "description"), objects));
            }
        var main = result.TryGetProperty("main_pass", out var mainPass) && mainPass.ValueKind == JsonValueKind.Object ? mainPass : default;
        var max = main.ValueKind == JsonValueKind.Object && main.TryGetProperty("max_violations", out var maxValue) && maxValue.TryGetInt32(out var maxNumber) ? maxNumber : 0;
        // A missing limit or flag counts as capped: an unknown window is never compared as complete.
        var capped = main.ValueKind != JsonValueKind.Object || !main.TryGetProperty("truncated", out var truncated) || truncated.ValueKind != JsonValueKind.False;
        // SAVEREOPEN1/1B: the rows are read; no violation object of this guard pass outlives it. Mixing the explicit
        // removal with the native reset faulted ADVPCB.DLL either way round (SAVEREOPEN1 p1ac; REMOVE-RESET2D/2E: the
        // native reset after a DRC pass), so this DRC-running path removes only, as pcb.drc does, and keeps the flag.
        var document = IClientHelper.GetDocumentByPath(client, path);
        var modified = document?.GetModified();
        PcbActions.ClearTransientViolations(path);
        if (document is not null && modified is { } wasModified && document.GetModified() != wasModified)
            document.SetModified(wasModified);
        return new(rows, max, capped);
    }

    /// <summary>Host kind of a DRC row object: track/arc/via/pad from the native object family, else its object kind.</summary>
    internal static string? DrcObjectKind(string? family, string? objectKind) => family switch
    {
        "eTrackObject" => "track", "eArcObject" => "arc", "eViaObject" => "via", "ePadObject" => "pad",
        _ => objectKind ?? family
    };

    internal static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    /// <summary>BATCH-FIX4: the backup of an apply that writes only once it counted a change. The disk file must still
    /// be the input (nothing was saved yet); a different hash is PLANES_INPUT_CHANGED_BEFORE_SAVE, no backup taken.</summary>
    internal static string Backup(string path, string inputSha256)
    {
        var disk = Hash(path);
        if (!string.Equals(disk, inputSha256, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PLANES_INPUT_CHANGED_BEFORE_SAVE", "The PcbDoc on disk changed during the apply; nothing saved.",
                new { input_sha256 = inputSha256, disk_sha256 = disk });
        return Backup(path);
    }
    /// <summary>BATCH-FIX4: a failure before the backup (no save happened): close the document without saving, so the
    /// unsaved memory state is dropped, and prove the disk file is still the input (else ROLLBACK_FAILED).</summary>
    internal static void DiscardUnsaved(IClient client, string path, string inputSha256, Exception error, string code)
    {
        string? closeError = null;
        bool documentHeld;
        try { Close(client, path); }
        catch (Exception close) { closeError = close.ToString(); }
        try { documentHeld = IClientHelper.GetDocumentByPath(client, path) is not null; }
        catch { documentHeld = true; }
        var disk = Hash(path);
        var byteExact = string.Equals(disk, inputSha256, StringComparison.OrdinalIgnoreCase);
        if (!byteExact || documentHeld)
            throw new ApiException(500, "ROLLBACK_FAILED", code, new { error = error.ToString(), rollback = new { expected_sha256 = inputSha256, restored_sha256 = disk, byte_exact = byteExact, close_error = closeError, document_held = documentHeld, backup = (string?)null } });
        throw new ApiException(422, code, "Native PCB topology mutation failed before any write; unsaved changes discarded, file unchanged.", new
        {
            error = error.ToString(),
            native_code = (error as ApiException)?.Code,
            native_details = (error as ApiException)?.Details,
            backup = (string?)null,
            rollback = new { expected_sha256 = inputSha256, restored_sha256 = disk, byte_exact = true, close_error = closeError, nothing_saved = true }
        });
    }
    internal static void SaveReopen(IClient client, Context context)
    {
        context.Document.SetModified(true);
        PcbPreSave.Clear(context.Document);
        { context.Document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        Close(client, context.Path);
        if (IClientHelper.OpenDocument(client, "PCB", context.Path) is null)
            throw new ApiException(422, "PCBDOC_REOPEN_FAILED", context.Path);
    }
    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            ForegroundLease.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }
    /// <summary>Shared stale-pour gate of the route and teardrop applies (RouteApplyGuard.StalePourRefusal): throws
    /// STALE_POUR_DRC_ROWS (409) inside the caller's try, so its catch restores the original byte-exactly.</summary>
    static void RefuseStalePourRows(int staleRows, bool allowed, object detail)
    {
        if (RouteApplyGuard.StalePourRefusal(staleRows, allowed) is { } message)
            throw new ApiException(409, "STALE_POUR_DRC_ROWS", message, detail);
    }

    /// <summary>DRC rows a repoured baseline has beyond the board before (per rule growth, summed).</summary>
    static int StaleRows(PcbTuningActions.DrcSummary before, PcbTuningActions.DrcSummary baseline) => PcbTuningActions.DrcDelta(before, baseline).Added.Values.Sum();

    /// <summary>Restores the backup after a failed mutation. With expectedSha256 (the hash-bound input) the restored
    /// file must hash to it (byte-exact) and the 422 carries the receipt; a mismatch is ROLLBACK_FAILED.</summary>
    internal static void Rollback(IClient client, string path, string backup, Exception error, string code, string? expectedSha256 = null)
    {
        // SAVEREOPEN1: a failed Close does not abort the restore. The close error is recorded; the backup is copied back
        // and the disk hash must equal the backup hash. A document Altium still holds after the failed close is reported
        // (document_held) as ROLLBACK_FAILED, because its unsaved memory state may differ from the restored disk file.
        string restored, backupHash;
        string? closeError = null;
        var documentHeld = false;
        try
        {
            try { Close(client, path); }
            catch (Exception close)
            {
                closeError = close.ToString();
                try { documentHeld = IClientHelper.GetDocumentByPath(client, path) is not null; }
                catch { documentHeld = true; } // unknown counts as held: never report a clean state that was not read back
            }
            File.Copy(backup, path, true);
            restored = Hash(path);
            backupHash = Hash(backup);
        }
        catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", code, new { error = error.ToString(), rollback = rollback.ToString(), close_error = closeError, document_held = documentHeld, backup }); }
        var diskEqualsBackup = string.Equals(restored, backupHash, StringComparison.OrdinalIgnoreCase);
        var byteExact = expectedSha256 is null ? (bool?)null : Etch.ProviderData.FileSha256.Matches(expectedSha256, restored);
        if (byteExact == false || !diskEqualsBackup || documentHeld)
            throw new ApiException(500, "ROLLBACK_FAILED", code, new { error = error.ToString(), rollback = new { expected_sha256 = expectedSha256, restored_sha256 = restored, backup_sha256 = backupHash, disk_equals_backup = diskEqualsBackup, byte_exact = byteExact, close_error = closeError, document_held = documentHeld }, backup });
        throw new ApiException(422, code, "Native PCB topology mutation failed; original restored.", new
        {
            error = error.ToString(),
            native_code = (error as ApiException)?.Code,
            native_details = (error as ApiException)?.Details,
            backup,
            rollback = new { expected_sha256 = expectedSha256, restored_sha256 = restored, backup_sha256 = backupHash, disk_equals_backup = diskEqualsBackup, byte_exact = byteExact, close_error = closeError, document_held = documentHeld }
        });
    }
}
