using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Routing helpers for a caller that routes itself (etch does not route; it checks and expands paths the caller chooses).
/// <c>pcb.routing.context</c> reads the unrouted connections, the dominant width/clearance/via/diff-pair rules per net and
/// layer (Altium's own rule engine: <c>Internal_FindDominantRuleForObject(Pair)</c> on probe primitives that are never added
/// to the board), the copper layers and the nearby copper as compact tables. <c>pcb.routing.paths.check</c> checks planned
/// tracks/arcs/vias (built in memory with the typed factory, never added to the board) against the board's copper and
/// against each other with the shared dominant-rule gate (<see cref="GeometryDistanceActions.GatedActualCheck"/>) and
/// returns only the violations. Both are read-only (<see cref="ReadOnlyDocumentGuard"/>); writes go through
/// <c>pcb.routing.topology.apply</c>.
/// </summary>
internal static partial class PcbRoutingPathActions
{
    internal const string ContextSchema = "org.etch.pcb-routing-context";
    internal const string CheckSchema = "org.etch.pcb-routing-paths-check";
    const string Authority = "IPCB_Board.Internal_FindDominantRuleForObject(Pair) on unattached probe primitives (PCBObjectFactory, never AddPCBObject); IPCB_Connection ratsnest after the in-memory connectivity refresh; GatedActualCheck (enabled + CheckBinaryScope + ActualCheck) for planned copper";
    const double Mm = 1_000_000.0;

    sealed record Copper(PCB.IPCB_Primitive Primitive, string Kind, string? Net, string? Layer, long[] Box, string Label);

    internal static object Context(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.context params", "path", "nets", "net_class", "component", "components", "area_mm", "include", "include_pours", "max_rows");
        var (path, document, guard, server, board) = OpenReadOnly(client, parameters, "pcb.routing.context");
        var include = parameters.TryGetProperty("include", out _) ? JsonFields.Strings(parameters, "include").ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(["connections", "rules", "layers", "obstacles", "pads", "net_classes", "board_outline"], StringComparer.OrdinalIgnoreCase);
        var maxRows = JsonFields.Int(parameters, "max_rows", 400);
        var origin = RoomActions.BoardOriginNm(board);
        var objects = PcbTopologyActions.Objects(board);
        var nets = PcbTopologyActions.Nets(board);

        // Selection: explicit nets + net-class members + nets on the component's pads + nets of connections in the area.
        var selected = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (parameters.TryGetProperty("nets", out _))
            foreach (var net in JsonFields.Strings(parameters, "nets"))
                selected.Add(nets.ContainsKey(net) ? nets[net].GetState_Name() : throw new ApiException(404, "NET_NOT_FOUND", net));
        if (JsonFields.String(parameters, "net_class") is { } className)
        {
            var found = objects.Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>()
                .FirstOrDefault(c => string.Equals(c.GetState_Name(), className, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(404, "NET_CLASS_NOT_FOUND", className);
            var count = ((PCB.IPCB_ObjectClass2)found).GetState_MembersCount();
            foreach (var member in Enumerable.Range(0, count).Select(found.GetState_MemberName))
                if (nets.ContainsKey(member))
                    selected.Add(nets[member].GetState_Name());
        }
        var warnings = new List<string>();
        var pads = Pads(board, objects, origin, warnings);
        // One component (component) or several (components): their nets are selected and all their pads are listed.
        var components = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (JsonFields.String(parameters, "component") is { } single)
            components.Add(single);
        if (parameters.TryGetProperty("components", out _))
            components.UnionWith(JsonFields.Strings(parameters, "components"));
        foreach (var designator in components)
        {
            var own = pads.Where(p => string.Equals(p.Designator, designator, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (own.Length == 0)
                throw new ApiException(404, "COMPONENT_NOT_FOUND", designator);
            foreach (var pad in own.Where(p => p.Net is not null))
                selected.Add(pad.Net!);
        }
        double[]? area = null;
        if (parameters.TryGetProperty("area_mm", out var areaValue))
        {
            area = areaValue.EnumerateArray().Select(v => v.GetDouble()).ToArray();
            if (area.Length != 4 || area[0] >= area[2] || area[1] >= area[3])
                throw new ApiException(400, "AREA_INVALID", "area_mm is [left, bottom, right, top] in board millimetres.");
        }
        if (selected.Count == 0 && area is null)
            throw new ApiException(400, "SELECTION_REQUIRED", "Give nets, net_class, component or area_mm.");
        // Obstacles leave out only the nets the caller routes (explicit selection); nets that merely have a connection
        // inside area_mm are other copper the caller must route around.
        var routing = new HashSet<string>(selected, StringComparer.OrdinalIgnoreCase);
        var pours = JsonFields.Bool(parameters, "include_pours", false);

        // The ratsnest is only needed for connections (or an area selection); a pads/rules/layers read skips the refresh.
        if (include.Contains("connections") || area is not null)
        {
            var connectivity = ConnectivityActions.RefreshConnectivity(document, board, nets.Values.ToArray(), path);
            guard.Note("connectivity_refresh", ConnectivityActions.RefreshEvidence(guard.InitiallyModified, connectivity));
            objects = PcbTopologyActions.Objects(board);
        }
        var padAt = pads.Where(p => p.Net is not null).GroupBy(p => (p.Net!.ToUpperInvariant(), p.XNm, p.YNm)).ToDictionary(g => g.Key, g => g.First().Ref);
        var connections = new List<object?[]>();
        foreach (var c in objects.Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eConnectionObject")))
        {
            var connection = (PCB.IPCB_Connection)c;
            var net = RoomActions.NetName(c) ?? "";
            long x1 = Nm(connection.GetState_X1()) - origin[0], y1 = Nm(connection.GetState_Y1()) - origin[1], x2 = Nm(connection.GetState_X2()) - origin[0], y2 = Nm(connection.GetState_Y2()) - origin[1];
            var inArea = area is not null && (Inside(area, x1, y1) || Inside(area, x2, y2));
            if (!selected.Contains(net) && !inArea)
                continue;
            if (inArea)
                selected.Add(net);
            connections.Add(new object?[] { net, padAt.GetValueOrDefault((net.ToUpperInvariant(), x1, y1)), R(x1), R(y1), padAt.GetValueOrDefault((net.ToUpperInvariant(), x2, y2)), R(x2), R(y2), R(Math.Sqrt(Math.Pow(x2 - x1, 2) + Math.Pow(y2 - y1, 2))) });
        }
        connections.Sort((a, b) => string.CompareOrdinal((string)a[0]!, (string)b[0]!) != 0 ? string.CompareOrdinal((string)a[0]!, (string)b[0]!) : string.CompareOrdinal(a[1] as string ?? "", b[1] as string ?? ""));

        var layers = CopperLayers(board);
        var result = new JsonObject
        {
            ["schema"] = ContextSchema,
            ["version"] = ContextVersion,
            ["path"] = path,
            ["sha256"] = guard.HashBefore,
            ["frame"] = "board",
            ["units"] = "mm",
            ["board_origin_nm"] = new JsonArray(origin[0], origin[1]),
            // PADNM1B: iu_nm = nanometres per native coordinate unit (2.54); every *_iu column is the exact integer IU value
            // (board frame = coordinate minus the board origin's), the 4-decimal mm columns stay for older readers.
            ["iu_nm"] = IuNm,
            ["nets"] = new JsonArray(selected.Select(n => (JsonNode)n).ToArray()),
        };
        if (include.Contains("layers"))
            // layer_id = native V6 id (Top 1, MidLayer n = n+1, Bottom 32): Width rule keys (MIDLAYERn_*) resolve by it, not by stack order.
        {
            // net = the plane layer's net (null on signal layers); pours = poured polygon copper per (net, layer), pieces =
            // its InPolygon primitives: an offline check derives plane nets from both (PLANEAUTO1, no --plane-net needed).
            result["layers"] = Table(["name", "kind", "layer_id", "net"], layers.Select(l => new object?[] { l.Name, l.Plane ? "plane" : "signal", l.V6, l.Net }));
            // PLANEAUTO1B: the net comes from the owning POLYGON (its region pieces read back with a null net); the polygon
            // record itself also counts, so a pour is listed even when no piece is walked (pieces = InPolygon primitives).
            var polyId = (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject");
            var poured = objects.Where(p => (p.GetState_InPolygon() || p.Internal_GetState_ObjectID() == polyId) && RoomActions.LayerKind(p) == "copper" && !OnPlane(p))
                .Select(p => (Net: PourNet(p, polyId), Layer: RoomActions.ContextLayerName(board, p), Piece: p.GetState_InPolygon() ? 1 : 0))
                .Where(t => t.Net is not null && t.Layer is not null)
                .GroupBy(t => (Net: t.Net!, Layer: t.Layer!)).OrderBy(g => g.Key.Net, StringComparer.Ordinal).ThenBy(g => g.Key.Layer, StringComparer.Ordinal)
                .Select(g => new object?[] { g.Key.Net, g.Key.Layer, g.Sum(t => t.Piece), PourShapes(board, objects, polyId, origin, g.Key.Net, g.Key.Layer) }).ToArray();
            // POURJOIN1: shapes = the poured region pieces (rings in board mm, hole flag): the offline check joins a pour-net
            // via/TH pad to a pour only where a piece covers it; [] = no region piece (hatched or unpoured), null = a contour not read: coverage unknown.
            result["pours"] = Table(["net", "layer", "pieces", "shapes"], poured);
            // SPLITPLANE1 (CALIB18B): every split-plane region (IPCB_SplitPlane) with its net, plane layer and outline
            // vertices (board mm). With split lines Altium derives one region per area, the layer-net remainder too; the
            // offline check joins a drilled object to the net of the smallest region containing its centre. A plane
            // layer with no row here keeps its whole-layer net (layers.net).
            var splitId = (int)AltiumEnum.Value<PCB.TObjectId>("eSplitPlaneObject");
            var splits = objects.Where(p => p.Internal_GetState_ObjectID() == splitId)
                .Select(p => AltiumCast.Pcb<PCB.IPCB_SplitPlane>(p, "eSplitPlaneObject")).OfType<PCB.IPCB_SplitPlane>()
                .Select(s => new object?[] { RoomActions.NetName(s), RoomActions.ContextLayerName(board, s), new JsonArray(Enumerable.Range(0, s.GetState_PointCount())
                    .Select(i => { var seg = PCB.IPCB_SplitPlaneHelper.GetState_Segments(s, i); return (JsonNode)new JsonArray(R(NativeUnits.CoordToNanometers(seg.Vx) - origin[0]), R(NativeUnits.CoordToNanometers(seg.Vy) - origin[1])); }).ToArray()) })
                .Where(r => r[1] is not null)
                .OrderBy(r => (string)r[1]!, StringComparer.Ordinal).ThenBy(r => r[0] as string ?? "", StringComparer.Ordinal).ToArray();
            result["splits"] = Table(["net", "layer", "points"], splits);
        }
        if (include.Contains("connections"))
            result["connections"] = Table(["net", "from", "x1", "y1", "to", "x2", "y2", "length"], connections.Take(maxRows), connections.Count);
        // OFFCHK2A: the obstacle area is known before the pads block, so every pad in it (any net) is listed with its true
        // shape; an offline check then needs no obstacle bounding box for it.
        var obstacleBox = include.Contains("obstacles") ? area is not null ? area.Select(v => (long)Math.Round(v * Mm)).ToArray() : PadBox(pads, selected, components) : null;
        if (include.Contains("pads"))
        {
            var absArea = obstacleBox is null ? null : new[] { obstacleBox[0] + origin[0], obstacleBox[1] + origin[1], obstacleBox[2] + origin[0], obstacleBox[3] + origin[1] };
            var stack = PcbCopperActions.Stack(board);
            var holeWarnings = new List<string>();
            var rows = pads.Where(p => (p.Designator is not null && components.Contains(p.Designator)) || (p.Net is not null && selected.Contains(p.Net) && (components.Count == 0 || parameters.TryGetProperty("nets", out _)))
                    || (absArea is not null && Overlaps(Box(p.Native), absArea, 0)))
                .OrderBy(p => p.Ref, StringComparer.Ordinal).Select(p =>
                {
                    var shapes = PadShapes(board, p, stack);
                    // CTXHOLE1 guard: a Multi-Layer pad with a drill must carry its hole columns.
                    if (RoomActions.OnMultiLayer(p.Native) && p.Native.GetState_HoleSize() > 0 && PadHole(p)[0] is null)
                        holeWarnings.Add($"pad {p.Ref} is on the Multi-Layer with hole {R(Nm(p.Native.GetState_HoleSize()))} mm but no hole columns were written");  // [corner_radius_mm, layers, corner_radius_iu, layers_iu]
                    return new object?[] { p.Ref, p.Net, R(p.XNm), R(p.YNm), p.Layer, R(p.ExtentXNm), R(p.ExtentYNm), p.Rotation, p.Round ? "round" : "rect" }
                        .Concat(PadHole(p)).Concat(shapes.Take(2)).Concat(PadIu(p, origin)).Concat(PadHoleIu(p)).Concat(shapes.Skip(2))
                        .Concat(new object?[] { R(p.SizeXNm), R(p.SizeYNm), Iu(p.SizeXNm), Iu(p.SizeYNm) }).ToArray();
                }).ToArray();
            // size_x/size_y: copper extent along the board axes (rotation applied); rotation: absolute pad rotation (degrees).
            // hole_mm..hole_shape: the drilled hole of a through-hole pad (null on SMD pads), see PadHole.
            // corner_radius_mm, layers: rounded-rectangle corner of the top layer and the layers whose copper differs, see PadShapes.
            // pad_size_x/pad_size_y (+ _iu): the pad's own top size before rotation (PADGEOM1B, 1.2.0); size_x/size_y stay the box.
            result["pads"] = Table(["pad", "net", "x", "y", "layer", "size_x", "size_y", "rotation", "shape", "hole_mm", "hole_width_mm", "hole_rotation_deg", "plated", "hole_shape", "corner_radius_mm", "layers",
                "x_iu", "y_iu", "size_x_iu", "size_y_iu", "hole_iu", "hole_width_iu", "corner_radius_iu", "layers_iu",
                "pad_size_x", "pad_size_y", "pad_size_x_iu", "pad_size_y_iu"], rows.Take(maxRows), rows.Length);
            var listed = rows.Select(r => ((string)r[0]!).Split('#')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var dup = warnings.Where(w => listed.Contains(w.Split(' ')[1])).ToArray();
            var notes = dup.Concat(holeWarnings).ToArray();
            if (notes.Length > 0)
                result["warnings"] = new JsonArray(notes.Select(w => (JsonNode)w).ToArray());
        }
        if (include.Contains("rules"))
            result["rules"] = Rules(server, board, nets, selected, layers.Where(l => !l.Plane).ToArray());
        if (include.Contains("net_classes"))
        {
            result["net_classes"] = NetClasses(objects, out var classEnabled);
            result["net_classes_enabled"] = classEnabled;   // NETCLASSEN1: class -> its enabled state (net_classes keeps its shape)
        }
        if (include.Contains("obstacles"))
        {
            var box = obstacleBox;
            if (box is not null)
            {
                var abs = new[] { box[0] + origin[0], box[1] + origin[1], box[2] + origin[0], box[3] + origin[1] };
                var rows = CopperOf(board, objects, pours).Where(c => (c.Net is null || !routing.Contains(c.Net)) && Overlaps(c.Box, abs, 0))
                    .Select(c => new object?[] { c.Kind, c.Net, c.Layer, R(c.Box[0] - origin[0]), R(c.Box[1] - origin[1]), R(c.Box[2] - origin[0]), R(c.Box[3] - origin[1]), c.Kind == "pad" ? c.Label : null }.Concat(BoxIu(c.Box, origin)).ToArray())
                    .Concat(KeepoutsOf(board, objects).Where(k => Overlaps(k.Keepout.Box, abs, 0)).Select(k =>
                    {
                        var (kind, layer) = RoutingGeometry.KeepoutRow(k.Keepout.Kind, k.AllLayers ? RoutingGeometry.KeepoutScope.AllLayers : RoutingGeometry.KeepoutScope.OwnLayer, k.Keepout.Layer);
                        var b = k.Keepout.Box;
                        return new object?[] { kind, null, layer, R(b[0] - origin[0]), R(b[1] - origin[1]), R(b[2] - origin[0]), R(b[3] - origin[1]), null }.Concat(BoxIu(b, origin)).ToArray();
                    })).ToArray();
                result["obstacles"] = Table(["kind", "net", "layer", "l", "b", "r", "t", "ref", "l_iu", "b_iu", "r_iu", "t_iu"], rows.Take(maxRows), rows.Length);
                result["obstacle_area_mm"] = new JsonArray(R(box[0]), R(box[1]), R(box[2]), R(box[3]));
            }
        }
        // OUTLINECTX1: the outline polygon (outer contour lines/arcs + board cutouts) for an offline Board Outline Clearance check.
        if (include.Contains("board_outline"))
            result["board_outline"] = BoardOutline(board, objects, origin);
        result["authority"] = Authority;
        return guard.Seal(result);
    }

    /// <summary>OUTLINECTX1: board outline in the board frame (nm). outer = Altium's own outline segments (IPCB_BoardOutline
    /// via IPCB_PolygonHelper.GetState_Segments, the pcb.inspect board_outline_segments_nm rows shifted by the board origin);
    /// cutouts = board-cutout regions (eRegionKind_BoardCutout) as contour rings (IPCB_Region geometric polygon, arcs already
    /// polygonized by Altium), the board shape itself excluded by the shared phantom predicate. complete = false when the outer
    /// contour or a cutout contour was not read; an offline check then reports the outline as unavailable instead of passing.</summary>
    static JsonObject BoardOutline(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, long[] origin)
    {
        var notes = new JsonArray();
        JsonNode? outer = null;
        try
        {
            if (PCB.IPCB_BoardHelper.GetState_BoardOutline(board) is { } outline)
                outer = JsonSerializer.SerializeToNode(PcbActions.SegmentsNm(PcbActions.ReadOutlineSegments(outline), origin[0], origin[1]));
            else
                notes.Add("board outline not readable (IPCB_Board.BoardOutline null)");
        }
        catch (COMException error) { notes.Add("board outline getter failed: " + error.Message); }
        var cutouts = new JsonArray();
        var regionId = (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject");
        var cutoutKind = AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout");
        var regions = objects.Where(o => o.Internal_GetState_ObjectID() == regionId && PCB.IPCB_RegionHelper.GetState_Kind((PCB.IPCB_Region)o) == cutoutKind).ToArray();
        if (regions.Length > 0)
        {
            var identityNotes = new JsonArray();
            var boardRegions = PcbCopperActions.BoardRegionIdentities(board, identityNotes);
            var outlineRaw = PcbCopperActions.OutlineRaw(board);
            foreach (var region in regions.Cast<PCB.IPCB_Region>())
            {
                if (PcbCopperActions.PhantomReason(board, region, boardRegions, outlineRaw) is not null)
                    continue;
                var unavailable = new JsonArray();
                var rings = new JsonArray();
                foreach (var contour in PcbCopperActions.RegionContours(region, unavailable).OfType<JsonObject>())
                {
                    var points = contour["points_nm"]?.AsArray().OfType<JsonArray>().Where(q => q[0] is not null && q[1] is not null)
                        .Select(q => (JsonNode)new JsonArray(q[0]!.GetValue<long>() - origin[0], q[1]!.GetValue<long>() - origin[1])).ToArray() ?? [];
                    rings.Add(new JsonObject { ["hole"] = contour["is_hole"]?.GetValue<bool>() ?? false, ["points_nm"] = new JsonArray(points) });
                }
                if (unavailable.Count > 0)
                    notes.Add($"cutout {region.GetState_UniqueId()} contour not read");
                cutouts.Add(new JsonObject { ["unique_id"] = region.GetState_UniqueId(), ["rings"] = rings });
            }
        }
        return new JsonObject
        {
            ["frame"] = "board",
            ["units"] = "nm",
            ["outer"] = outer,
            ["cutouts"] = cutouts,
            ["complete"] = outer is not null && notes.Count == 0,
            ["notes"] = notes,
            ["authority"] = "IPCB_Board.BoardOutline segments (IPCB_PolygonHelper.GetState_Segments) + eRegionKind_BoardCutout region contours"
        };
    }

    internal static object Check(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.paths.check params", "path", "primitives", "ignore_prefix", "max_violations", "include_pours");
        JsonFields.Require(parameters, "primitives");                          // the planned route to check; fail before opening the board
        var (path, _, guard, server, board) = OpenReadOnly(client, parameters, "pcb.routing.paths.check");
        var maxViolations = JsonFields.Int(parameters, "max_violations", 200);
        var ignore = JsonFields.String(parameters, "ignore_prefix");
        var nets = PcbTopologyActions.Nets(board);
        var origin = RoomActions.BoardOriginNm(board);
        if (!parameters.TryGetProperty("primitives", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "ARRAY_REQUIRED", "primitives");
        var planned = new List<(string Path, string Id, PCB.IPCB_Primitive Primitive, string? Net, string? Layer, long[] Box)>();
        foreach (var spec in list.EnumerateArray())
        {
            JsonFields.Only(spec, "primitive", "id", "group", "family", "properties");
            var family = JsonFields.String(spec, "family") ?? throw new ApiException(400, "FIELD_REQUIRED", "family");
            if (family is not ("track" or "arc" or "via"))
                throw new ApiException(400, "ROUTE_FAMILY_UNSUPPORTED", family);
            var props = spec.GetProperty("properties");
            var net = JsonFields.String(props, "net_name");
            if (net is not null && !nets.ContainsKey(net))
                throw new ApiException(404, "NET_NOT_FOUND", net);
            var primitive = Detached(server, board, family, "CHK" + planned.Count.ToString("X5"), props, nets);
            planned.Add((JsonFields.String(spec, "group") ?? "", JsonFields.String(spec, "id") ?? "", primitive, net, RoomActions.ContextLayerName(board, primitive), Box(primitive)));
        }
        // Poured copper (polygon pieces) is left out unless include_pours: a repour after the write moves it clear of the
        // new copper. Fixed regions, fills, tracks, arcs, vias and pads are always checked. The polygons of other nets the
        // planned copper crosses are listed with their state, so the caller sees which ones a repour must clear (and which
        // will not repour: shelved, not poured, locked).
        var includePours = JsonFields.Bool(parameters, "include_pours", false);
        var allObjects = PcbTopologyActions.Objects(board);
        var poursCrossed = new List<object>();
        if (!includePours)
            foreach (var poly in allObjects.Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject")).Cast<PCB.IPCB_Polygon>())
            {
                var prim = (PCB.IPCB_Primitive)poly;
                var polyNet = RoomActions.NetName(prim);
                var polyLayer = RoomActions.ContextLayerName(board, prim);
                var box = Box(prim);
                if (!planned.Any(p => (p.Net is null || !string.Equals(p.Net, polyNet, StringComparison.OrdinalIgnoreCase))
                        && (p.Layer is null || string.Equals(p.Layer, polyLayer, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Layer, "Multi-Layer", StringComparison.OrdinalIgnoreCase))
                        && Overlaps(p.Box, box, 0)))
                    continue;
                bool shelved = PcbPolygonNative.IsShelved(poly), poured = poly.GetState_Poured(), locked = ((PCB.IPCB_Group)poly).GetState_PrimitiveLock();
                poursCrossed.Add(new { name = poly.GetState_Name(), net = polyNet, layer = polyLayer, poured, shelved, locked, repours = poured && !shelved && !locked });
            }
        var copper = CopperOf(board, allObjects, includePours)
            .Where(c => ignore is null || !PcbTopologyActions.IsOwnedBy(c.Primitive, ignore)).ToArray();
        var keepouts = KeepoutsOf(board, allObjects).ToArray();
        var margin = MaxClearanceNm(board);
        var clearance = AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance");
        var violations = new List<object>();
        var checkedPairs = 0;
        void Test(int index, PCB.IPCB_Primitive other, string? otherNet, long[] otherBox, string against)
        {
            var mine = planned[index];
            if (mine.Net is not null && otherNet is not null && string.Equals(mine.Net, otherNet, StringComparison.OrdinalIgnoreCase))
                return;
            if (!Overlaps(mine.Box, otherBox, margin))
                return;
            checkedPairs++;
            var gate = GeometryDistanceActions.GatedActualCheck(board, mine.Primitive, other, clearance, "ROUTING_CHECK_MUTATED");
            if (gate.Violation is null || violations.Count >= maxViolations)
                return;
            long? distance = null;
            try { distance = Nm(board.PrimPrimDistance(mine.Primitive, other)); } catch (COMException) { }
            var at = new[] { (Math.Max(mine.Box[0], otherBox[0]) + Math.Min(mine.Box[2], otherBox[2])) / 2 - origin[0], (Math.Max(mine.Box[1], otherBox[1]) + Math.Min(mine.Box[3], otherBox[3])) / 2 - origin[1] };
            violations.Add(new
            {
                path = mine.Path,
                id = mine.Id,
                against,
                at_mm = new[] { R(at[0]), R(at[1]) },
                rule = gate.Rule!.GetState_Name(),
                gap_mm = R(Nm(((PCB.IPCB_ClearanceConstraint)gate.Rule!).GetState_Gap())),
                actual_mm = distance is null ? (double?)null : R(distance.Value)
            });
        }
        for (var i = 0; i < planned.Count; i++)
        {
            foreach (var other in copper)
                Test(i, other.Primitive, other.Net, other.Box, other.Label);
            for (var j = i + 1; j < planned.Count; j++)
                Test(i, planned[j].Primitive, planned[j].Net, planned[j].Box, "planned " + planned[j].Path + " " + planned[j].Id);
            foreach (var (keepout, all) in keepouts)
            {
                var mine = planned[i];
                if (!Overlaps(mine.Box, keepout.Box, margin))
                    continue;
                checkedPairs++;
                if (KeepoutHit(board, mine.Primitive, keepout, all, clearance) is not { } hit || violations.Count >= maxViolations)
                    continue;
                var at = new[] { (Math.Max(mine.Box[0], keepout.Box[0]) + Math.Min(mine.Box[2], keepout.Box[2])) / 2 - origin[0], (Math.Max(mine.Box[1], keepout.Box[1]) + Math.Min(mine.Box[3], keepout.Box[3])) / 2 - origin[1] };
                violations.Add(new
                {
                    path = mine.Path,
                    id = mine.Id,
                    against = keepout.Label,
                    at_mm = new[] { R(at[0]), R(at[1]) },
                    rule = hit.Rule,
                    gap_mm = R(hit.Gap),
                    actual_mm = hit.Distance < 0 ? (double?)null : R(hit.Distance)
                });
            }
        }
        return guard.Seal(new
        {
            schema = CheckSchema,
            version = "1.0.0",
            path,
            sha256 = guard.HashBefore,
            planned = planned.Count,
            board_copper = copper.Length,
            checked_pairs = checkedPairs,
            violation_count = violations.Count,
            truncated = violations.Count >= maxViolations,
            include_pours = includePours,
            pours_crossed = poursCrossed,
            violations,
            authority = Authority
        });
    }

    // ---------------------------------------------------------------- helpers

    internal static (string Path, IServerDocument Document, ReadOnlyDocumentGuard Guard, PCB.IPCB_ServerInterface Server, PCB.IPCB_Board Board) OpenReadOnly(IClient client, JsonElement parameters, string action)
    {
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "PATH_REQUIRED", action + " requires params.path."));
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        AutomationModule.LeaseDocumentPaths([path]);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, action, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        return (path, document, guard, server, board);
    }

    /// <summary>A pad: SizeX/SizeY are its own (unrotated) top sizes, ExtentX/ExtentY its copper extent along the board axes
    /// (rotation applied; the bounding box for non-orthogonal rotations), Rotation the absolute pad rotation in degrees.</summary>
    sealed record PadRow(string Ref, string? Designator, string? Net, long XNm, long YNm, string? Layer, long SizeXNm, long SizeYNm,
        double Rotation, bool Round, long ExtentXNm, long ExtentYNm, PCB.IPCB_Pad Native);

    /// <summary>All pads with a unique ref per pad: a pad name used more than once on one component (e.g. the shell or VBUS pads
    /// of a USB-C receptacle) gets "#1", "#2", ... in board order (x, then y) on every copy, and a warning, so a plain ref never
    /// picks one copy silently.</summary>
    static List<PadRow> Pads(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, long[] origin, List<string>? warnings = null)
    {
        var rows = new List<PadRow>();
        foreach (var p in objects.Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")))
        {
            var pad = (PCB.IPCB_Pad)p;
            var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(p);
            var designator = owner is null ? null : PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text();
            long sx = Nm(pad.GetState_TopXSize()), sy = Nm(pad.GetState_TopYSize());
            var rotation = pad.GetState_Rotation();
            var shape = ((PCB.TShape)pad.Internal_GetState_TopShape()).ToString();
            var round = shape.Contains("Round", StringComparison.OrdinalIgnoreCase) && !shape.Contains("Rect", StringComparison.OrdinalIgnoreCase);
            var extent = RoutingGeometry.Extent(sx, sy, rotation);
            rows.Add(new((designator ?? "free") + "." + pad.GetState_Name(), designator, RoomActions.NetName(p), Nm(pad.GetState_XLocation()) - origin[0], Nm(pad.GetState_YLocation()) - origin[1],
                RoomActions.ContextLayerName(board, p), sx, sy, Math.Round(rotation, 3), round, (long)Math.Round(extent.X), (long)Math.Round(extent.Y), pad));
        }
        foreach (var group in rows.GroupBy(r => r.Ref, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToArray())
        {
            var copies = group.OrderBy(r => r.XNm).ThenBy(r => r.YNm).ToArray();
            for (var i = 0; i < copies.Length; i++)
                rows[rows.IndexOf(copies[i])] = copies[i] with { Ref = copies[i].Ref + "#" + (i + 1) };
            warnings?.Add($"pad {group.Key} appears {copies.Length} times: refs " + string.Join(", ", copies.Select((r, i) => $"{r.Ref}#{i + 1} ({R(r.XNm)}, {R(r.YNm)})")));
        }
        return rows;
    }

    /// <summary>The hole columns of a pad row (PADHOLE-H2H): hole_mm = hole diameter (slot width), hole_width_mm = slot length
    /// (slots only), hole_rotation_deg = hole rotation relative to the pad, plated, hole_shape round/square/slot. All null for a
    /// pad without a drilled hole (not on the Multi-Layer by layer identity, CTXHOLE1: never its display name; or hole size 0), so the offline H2H check never judges an SMD pad.</summary>
    static object?[] PadHole(PadRow p)
    {
        var pad = p.Native;
        var holeNm = Nm(pad.GetState_HoleSize());
        if (holeNm <= 0 || !RoomActions.OnMultiLayer(pad))
            return [null, null, null, null, null];
        var shape = HoleShape(pad.Internal_GetState_HoleType());
        return [R(holeNm), shape == "slot" ? R(Nm(pad.GetState_HoleWidth())) : null, Math.Round(pad.GetState_HoleRotation(), 3), pad.GetState_Plated(), shape];
    }

    /// <summary>The shape columns of a pad row (OFFCHK2A), read per copper layer by PcbCopperActions.Pad (ShapeOnLayer,
    /// X/YSizeOnLayer, IsPadRemoved, CRPercentageOnLayer): corner_radius_mm = the rounded-rectangle corner radius of the
    /// pad's top copper layer (null when not a rounded rectangle); layers = null when every copper layer matches the row's
    /// top columns, else [[layer, size_x, size_y, shape, corner_radius_mm, removed], ...] for each layer that differs (then
    /// corner_radius_iu, layers_iu: the same in exact IU, PADNM1B)
    /// (sizes along the board axes like size_x/size_y; removed = no copper on that layer). Pad offsets from the hole are
    /// not reported. A failed native read gives [null, null] (the row's top columns stay the only shape).</summary>
    static object?[] PadShapes(PCB.IPCB_Board board, PadRow p, PcbCopperActions.StackLayer[] stack)
    {
        JsonArray copper;
        try { copper = PcbCopperActions.Pad(board, p.Native, stack)["copper"] as JsonArray ?? []; }
        catch (Exception error) when (error is COMException or InvalidCastException) { return [null, null, null, null]; }
        var layers = copper.OfType<JsonObject>().Select(c =>
        {
            var shape = (string?)c["shape"];
            long? x = (long?)c["x_nm"], y = (long?)c["y_nm"], corner = (long?)c["corner_radius_nm"];
            var round = shape is not null ? shape.Contains("Round", StringComparison.OrdinalIgnoreCase) && !shape.Contains("Rect", StringComparison.OrdinalIgnoreCase) : p.Round;
            var extent = x is { } sx && y is { } sy ? RoutingGeometry.Extent(sx, sy, p.Rotation) : (X: (double)p.ExtentXNm, Y: (double)p.ExtentYNm);
            return (Layer: (string?)c["layer"], Own: (x ?? p.SizeXNm, y ?? p.SizeYNm), X: (long)Math.Round(extent.X), Y: (long)Math.Round(extent.Y), Round: round, Corner: corner, Removed: (bool?)c["removed"] == true);
        }).ToArray();
        if (layers.Length == 0)
            return [null, null, null, null];
        var top = layers[0].Corner;
        var differ = layers.Where(l => l.Removed || l.Own != (p.SizeXNm, p.SizeYNm) || l.Round != p.Round || l.Corner != top).ToArray();
        var rows = differ.Length == 0 ? null : new JsonArray(differ.Select(l => (JsonNode)new JsonArray(l.Layer, R(l.X), R(l.Y), l.Round ? "round" : "rect", l.Corner is { } c ? R(c) : null, l.Removed, R(l.Own.Item1), R(l.Own.Item2))).ToArray());
        // PADNM1B: corner_radius_iu, layers_iu = [[size_x_iu, size_y_iu, corner_radius_iu], ...] parallel to `layers`.
        // PADGEOM1B (1.2.0): each `layers` entry appends the layer's own size [.., pad_size_x, pad_size_y], each layers_iu entry its IU twins.
        var rowsIu = differ.Length == 0 ? null : new JsonArray(differ.Select(l => (JsonNode)new JsonArray(Iu(l.X), Iu(l.Y), l.Corner is { } c ? Iu(c) : null, Iu(l.Own.Item1), Iu(l.Own.Item2))).ToArray());
        return [top is { } t ? R(t) : null, rows, top is { } ti ? Iu(ti) : null, rowsIu];
    }

    /// <summary>hole_shape of a pad: Internal_GetState_HoleType() returns the TExtendedHoleType number (Int32), so its
    /// ToString() is "0"/"1"/"2" and never names the shape (PADHOLE-FIX2); the member name is looked up in the running
    /// Altium. An unknown number reads as round.</summary>
    static string HoleShape(long holeType) => AltiumEnum.KindName<PCB.TExtendedHoleType>(holeType) switch
    {
        "eSlotHole" => "slot",
        "eSquareHole" => "square",
        _ => "round",
    };

    static long[]? PadBox(List<PadRow> pads, ISet<string> nets, ISet<string> components)
    {
        var own = pads.Where(p => components.Count > 0 ? p.Designator is not null && components.Contains(p.Designator) : p.Net is not null && nets.Contains(p.Net)).ToArray();
        if (own.Length == 0)
            return null;
        const long pad = 1_000_000;
        return [own.Min(p => p.XNm) - pad, own.Min(p => p.YNm) - pad, own.Max(p => p.XNm) + pad, own.Max(p => p.YNm) + pad];
    }

    sealed record LayerRow(string Name, PCB.IV7_Layer Id, bool Plane, int V6 = 0, string? Net = null);

    static LayerRow[] CopperLayers(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var rows = new List<LayerRow>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            if (layer is PCB.IPCB_ElectricalLayer && layer is PCB.IPCB_LayerObject value)
                {
                // Plane = V6 id in eV6_InternalPlane1..16 (as DesignPcbStateActions.IsPlane); type tests on Altium objects always succeed.
                var v6 = (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
                var plane = v6 >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && v6 <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");
                // PLANEAUTO1: a plane layer carries its net (InternalPlaneNetName, as PcbRouteAuxActions.PlaneNets); null = none.
                var planeNet = plane ? board.GetState_InternalPlaneNetName(PCB.IPCB_LayerObjectHelper.V7_LayerID(value)) : null;
                rows.Add(new(value.GetState_LayerName(), PCB.IPCB_LayerObjectHelper.V7_LayerID(value), plane, v6, string.IsNullOrEmpty(planeNet) ? null : planeNet));
            }
        return [.. rows];
    }

    /// <summary>Dominant rules per selected net from probe primitives (never added to the board): width per signal layer
    /// (collapsed to layer "*" when equal on all), clearance to any other copper, routing via style and the differential
    /// pair rule when one applies.</summary>
    static JsonObject Rules(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, Dictionary<string, PCB.IPCB_Net> nets, IEnumerable<string> selected, LayerRow[] signal)
    {
        var widthRows = new List<object?[]>();
        var clearanceRows = new List<object?[]>();
        var viaRows = new List<object?[]>();
        var pairRows = new List<object?[]>();
        var matched = new List<(string Net, long RoutedNm, long ToleranceNm, string Rule)>();
        if (signal.Length == 0)
            throw new ApiException(422, "SIGNAL_LAYERS_UNAVAILABLE", "");
        var probeProps = (string? net, string layer) => net is null
            ? JsonSerializer.SerializeToElement(new { layer, start_nm = new long[] { 0, 0 }, end_nm = new long[] { 1_000_000, 0 }, width_nm = 100_000 }, JsonOptions.Default)
            : JsonSerializer.SerializeToElement(new { net_name = net, layer, start_nm = new long[] { 0, 0 }, end_nm = new long[] { 1_000_000, 0 }, width_nm = 100_000 }, JsonOptions.Default);
        var other = Detached(server, board, "track", "PRBOTHER", probeProps(null, signal[0].Name), nets);
        foreach (var net in selected)
        {
            var perLayer = new List<(string Layer, long Min, long Pref, long Max, string Rule)>();
            var pairLayer = new List<object?[]>();
            foreach (var layer in signal)
            {
                var probe = Detached(server, board, "track", "PRB", probeProps(net, layer.Name), nets);
                // ROUTE-DSL1C-A: the dominant pair rule and its width/gap on THIS layer (native GetState_*(layer)).
                if (board.Internal_FindDominantRuleForObject(probe, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_DifferentialPairsRouting")) is { } foundPair && (PCB.IPCB_DifferentialPairsRoutingRule)foundPair is var pair)
                    pairLayer.Add([net, layer.Name, R(Nm(pair.GetState_MinWidth(layer.Id))), R(Nm(pair.GetState_PreferedWidth(layer.Id))), R(Nm(pair.GetState_MaxWidth(layer.Id))),
                        R(Nm(pair.GetState_MinGap(layer.Id))), R(Nm(pair.GetState_PreferedGap(layer.Id))), R(Nm(pair.GetState_MaxGap(layer.Id))), ((PCB.IPCB_Rule)pair).GetState_Name()]);
                if (board.Internal_FindDominantRuleForObject(probe, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinWidth")) is { } foundWidth && (PCB.IPCB_MaxMinWidthConstraint)foundWidth is var width)
                    perLayer.Add((layer.Name, Nm(width.GetState_MinWidth(layer.Id)), Nm(width.GetState_FavoredWidth(layer.Id)), Nm(width.GetState_MaxWidth(layer.Id)), ((PCB.IPCB_Rule)width).GetState_Name()));
                if (layer == signal[0])
                {
                    if (board.Internal_FindDominantRuleForObjectPair(probe, other, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance")) is { } foundGap && (PCB.IPCB_ClearanceConstraint)foundGap is var gap)
                        clearanceRows.Add([net, R(Nm(gap.GetState_Gap())), ((PCB.IPCB_Rule)gap).GetState_Name()]);
                    // ROUTE-DSL1C-B: dominant MatchedLengths rule + Altium's native routed length of the net (H207).
                    if (nets.TryGetValue(net, out var routedNet) && board.Internal_FindDominantRuleForObject(probe, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_MatchedLengths")) is { } foundMatched && (PCB.IPCB_MatchedNetLengthsConstraint)foundMatched is var matchedRule)
                        matched.Add((net, Nm(routedNet.GetState_RoutedLength()), Nm(matchedRule.GetState_Tolerance()), ((PCB.IPCB_Rule)matchedRule).GetState_Name()));
                }
            }
            if (perLayer.Count > 0 && perLayer.All(w => w.Min == perLayer[0].Min && w.Pref == perLayer[0].Pref && w.Max == perLayer[0].Max && w.Rule == perLayer[0].Rule))
                widthRows.Add([net, "*", R(perLayer[0].Min), R(perLayer[0].Pref), R(perLayer[0].Max), perLayer[0].Rule]);
            else
                widthRows.AddRange(perLayer.Select(w => new object?[] { net, w.Layer, R(w.Min), R(w.Pref), R(w.Max), w.Rule }));
            // Collapsed to layer "*" when every signal layer has the same pair rule and values (as the width table).
            if (pairLayer.Count == signal.Length && pairLayer.All(row => row.Skip(2).SequenceEqual(pairLayer[0].Skip(2))))
                pairRows.Add([net, "*", .. pairLayer[0].Skip(2)]);
            else
                pairRows.AddRange(pairLayer);
            var via = Detached(server, board, "via", "PRBVIA", JsonSerializer.SerializeToElement(new { net_name = net, at_nm = new long[] { 0, 0 }, diameter_nm = 400_000, hole_diameter_nm = 200_000 }, JsonOptions.Default), nets);
            if (board.Internal_FindDominantRuleForObject(via, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_RoutingViaStyle")) is { } foundStyle && (PCB.IPCB_RoutingViaStyleRule)foundStyle is var style)
                viaRows.Add([net, R(Nm(style.GetState_MinWidth())), R(Nm(style.GetState_PreferedWidth())), R(Nm(style.GetState_MaxWidth())), R(Nm(style.GetState_MinHoleWidth())), R(Nm(style.GetState_PreferedHoleWidth())), R(Nm(style.GetState_MaxHoleWidth())), ((PCB.IPCB_Rule)style).GetState_Name()]);
        }
        return new JsonObject
        {
            ["width"] = Table(["net", "layer", "min", "preferred", "max", "rule"], widthRows),
            ["clearance"] = Table(["net", "gap", "rule"], clearanceRows),
            ["via"] = Table(["net", "min_d", "preferred_d", "max_d", "min_hole", "preferred_hole", "max_hole", "rule"], viaRows),
            ["diff_pair"] = Table(["net", "layer", "min_width", "preferred_width", "max_width", "min_gap", "preferred_gap", "max_gap", "rule"], pairRows),
            // Grouped per rule over the selected nets: delta = longest routed length in the group - this net's routed length.
            ["matched_length"] = Table(["net", "routed_length", "tolerance", "longest", "delta", "within", "rule"], matched.GroupBy(m => m.Rule).SelectMany(group =>
            {
                var longest = group.Max(m => m.RoutedNm);
                return group.Select(m => new object?[] { m.Net, R(m.RoutedNm), R(m.ToleranceNm), R(longest), R(longest - m.RoutedNm), longest - m.RoutedNm <= m.ToleranceNm, m.Rule });
            })),
        };
    }

    /// <summary>Keepouts as routing obstacles (Kind = the primitive family, Net null: a keepout blocks every net). AllLayers for
    /// Keep-Out-layer and Multi-Layer keepouts; a keepout on a copper layer blocks that layer; other layers are skipped.</summary>
    static IEnumerable<(Copper Keepout, bool AllLayers)> KeepoutsOf(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects)
    {
        var keepOutLayer = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_KeepOutLayer");
        var multiLayer = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer");
        foreach (var p in objects)
        {
            var kind = AltiumEnum.NameOf((PCB.TObjectId)p.Internal_GetState_ObjectID()) switch
            {
                "eTrackObject" => "track", "eArcObject" => "arc", "eFillObject" => "fill", "eRegionObject" => "region", _ => null
            };
            if (kind is null)
                continue;
            var scope = RoutingGeometry.Keepout(p.GetState_IsKeepout(), p.Internal_GetState_Layer(), keepOutLayer, multiLayer, RoomActions.LayerKind(p) == "copper");
            if (scope == RoutingGeometry.KeepoutScope.None)
                continue;
            var layer = RoomActions.ContextLayerName(board, p);
            yield return (new Copper(p, kind, null, layer, Box(p), "keepout " + kind + " " + (scope == RoutingGeometry.KeepoutScope.AllLayers ? "all layers" : layer)),
                scope == RoutingGeometry.KeepoutScope.AllLayers);
        }
    }

    /// <summary>A probe/planned primitive against a keepout: null when it is on another layer or far enough, else (gap, distance, rule).</summary>
    static (long Gap, long Distance, string Rule)? KeepoutHit(PCB.IPCB_Board board, PCB.IPCB_Primitive mine, Copper keepout, bool allLayers, PCB.TRuleKind clearance)
    {
        var myLayer = RoomActions.ContextLayerName(board, mine);
        if (!allLayers && !string.Equals(myLayer, keepout.Layer, StringComparison.OrdinalIgnoreCase) && !string.Equals(myLayer, "Multi-Layer", StringComparison.OrdinalIgnoreCase))
            return null;
        long gap = 0;
        var rule = "keepout";
        if (board.Internal_FindDominantRuleForObjectPair(mine, keepout.Primitive, (int)clearance) is { } found && ((PCB.IPCB_Rule)found).GetState_DRCEnabled())
        {
            gap = Nm(((PCB.IPCB_ClearanceConstraint)found).GetState_Gap());
            rule = ((PCB.IPCB_Rule)found).GetState_Name();
        }
        long distance;
        try { distance = Nm(board.PrimPrimDistance(mine, keepout.Primitive)); }
        catch (COMException) { return (gap, -1, rule); }
        return distance < Math.Max(gap, 1) ? (gap, distance, rule) : null;
    }

    static IEnumerable<Copper> CopperOf(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, bool includePours = true)
    {
        foreach (var p in objects)
        {
            if (!includePours && p.GetState_InPolygon())
                continue;
            var kind = AltiumEnum.NameOf((PCB.TObjectId)p.Internal_GetState_ObjectID()) switch
            {
                "eTrackObject" => "track", "eArcObject" => "arc", "eViaObject" => "via", "ePadObject" => "pad", "eFillObject" => "fill",
                // Copper regions only: board-shape, cutout and other non-copper regions (often on Multi-Layer) are no copper.
                "eRegionObject" when !p.GetState_IsKeepout() && PCB.IPCB_RegionHelper.GetState_Kind((PCB.IPCB_Region)p) == AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_Copper") => "region",
                _ => null
            };
            if (kind is null || PcbKeepoutState.IsKeepout(p))
                continue;   // keepouts are no copper: KeepoutsOf lists them with their layer reach
            var layer = RoomActions.ContextLayerName(board, p);
            if (kind is "track" or "arc" or "fill" or "region" && (RoomActions.LayerKind(p) != "copper" || OnPlane(p)))
                continue;   // internal-plane copper is negative: vias through it follow the plane clearance rule, not Clearance
            string label;
            if (kind == "pad")
            {
                var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(p);
                label = "pad " + (owner is null ? "free" : PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text()) + "." + ((PCB.IPCB_Pad)p).GetState_Name();
            }
            else
                label = kind + " " + (CopperNet(p) ?? "no-net") + " " + layer;
            yield return new(p, kind, CopperNet(p), layer, Box(p), kind == "pad" ? label[4..] : label);
        }
    }

    /// <summary>Net of a copper primitive. Poured polygon children (InPolygon tracks, arcs, regions) carry no net of their own
    /// (live: Bluetooth_Sentinel GND pour tracks read net null while the query InNet('GND') matches them): their net is the
    /// parent polygon's.</summary>
    /// <summary>PLANEAUTO1B: a pour's net = the owning polygon's net (a polygon record: its own); the piece's net only
    /// when the owner cannot be read.</summary>
    /// <summary>POURJOIN1: the poured region pieces of one (net, layer) pour as [{hole, points: [[x, y] mm, board frame]}] per piece.</summary>
    static JsonArray? PourShapes(PCB.IPCB_Board board, IEnumerable<PCB.IPCB_Primitive> objects, int polyId, long[] origin, string net, string layer)
    {
        var regionId = (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject");
        var shapes = new JsonArray();
        foreach (var p in objects.Where(o => o.GetState_InPolygon() && o.Internal_GetState_ObjectID() == regionId && !OnPlane(o)))
        {
            if (PourNet(p, polyId) != net || RoomActions.ContextLayerName(board, p) != layer)
                continue;
            var unavailable = new JsonArray();
            var piece = new JsonArray();
            foreach (var contour in PcbCopperActions.RegionContours((PCB.IPCB_Region)p, unavailable).OfType<JsonObject>())
            {
                var points = contour["points_nm"]?.AsArray().OfType<JsonArray>().Where(q => q[0] is not null && q[1] is not null)
                    .Select(q => (JsonNode)new JsonArray(R(q[0]!.GetValue<long>() - origin[0]), R(q[1]!.GetValue<long>() - origin[1]))).ToArray() ?? [];
                var pointsIu = contour["points_nm"]?.AsArray().OfType<JsonArray>().Where(q => q[0] is not null && q[1] is not null)
                    .Select(q => (JsonNode)new JsonArray(IuAt(q[0]!.GetValue<long>(), origin[0]), IuAt(q[1]!.GetValue<long>(), origin[1]))).ToArray() ?? [];
                piece.Add(new JsonObject { ["hole"] = contour["is_hole"]?.GetValue<bool>() ?? false, ["points"] = new JsonArray(points), ["points_iu"] = new JsonArray(pointsIu) });
            }
            if (unavailable.Count > 0)
                return null;  // a contour not read: coverage unknown for this pour (the check joins as before, with a note)
            if (piece.Count > 0)
                shapes.Add(piece);
        }
        return shapes;
    }

    static string? PourNet(PCB.IPCB_Primitive p, int polyId)
    {
        if (p.Internal_GetState_ObjectID() == polyId)
            return RoomActions.NetName(p);
        try { if (PCB.IPCB_PrimitiveHelper.GetState_Polygon(p) is { } polygon && RoomActions.NetName(polygon) is { } net) return net; }
        catch (COMException) { }
        return RoomActions.NetName(p);
    }

    static string? CopperNet(PCB.IPCB_Primitive p)
    {
        var net = RoomActions.NetName(p);
        if (net is not null || !p.GetState_InPolygon())
            return net;
        try { return PCB.IPCB_PrimitiveHelper.GetState_Polygon(p) is { } polygon ? RoomActions.NetName(polygon) : null; }
        catch (COMException) { return null; }
    }

    /// <summary>A typed primitive bound to the board (IPCB_Primitive.SetState_Board) but never added to it: the rule engine
    /// resolves scopes and dominant rules for it while the board's object list and the file stay untouched.</summary>
    static PCB.IPCB_Primitive Detached(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, string family, string id, JsonElement props, Dictionary<string, PCB.IPCB_Net> nets)
    {
        var primitive = RoomActions.CreateGeometry(server, board, family, id, props, nets);
        PCB.IPCB_PrimitiveHelper.SetState_Board(primitive, board);
        return primitive;
    }

    static bool OnPlane(PCB.IPCB_Primitive p)
    {
        int id;
        try { id = p.Internal_GetState_Layer(); } catch (COMException) { return false; }
        return id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");
    }

    internal static long MaxClearanceNm(PCB.IPCB_Board board)
    {
        long best = 0;
        foreach (var rule in PcbRuleActions.Rules(board))
            if (PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance") && rule.GetState_DRCEnabled())
                best = Math.Max(best, Nm(((PCB.IPCB_ClearanceConstraint)rule).GetState_Gap()));
        return best;
    }

    /// <summary>CLSNATIVE1: the board's user net classes -> member net names, read from the board's class objects
    /// (IPCB_ObjectClass of eClassMemberKind_Net, IPCB_ObjectClass2.GetState_MembersCount/GetState_MemberName). Altium's
    /// built-in "All Nets" superclass (GetState_SuperClass) is skipped; classes Altium made from schematic directives stay.
    /// The whole board, not the selection: a rule may name a class whose members lie outside the routed area.</summary>
    internal static JsonObject NetClasses(PCB.IPCB_Primitive[] objects) => NetClasses(objects, out _);

    /// <summary>NETCLASSEN1: also each listed class's enabled state (IPCB_ObjectClass GetState_Enabled; null if unreadable).</summary>
    internal static JsonObject NetClasses(PCB.IPCB_Primitive[] objects, out JsonObject enabled)
    {
        var netKind = (int)AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Net");
        var block = new JsonObject();
        enabled = new JsonObject();
        var classes = objects.Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>()
            .Where(c => (int)PCB.IPCB_ObjectClassHelper.GetState_MemberKind(c) == netKind && !c.GetState_SuperClass())
            .OrderBy(c => c.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var c in classes)
        {
            var name = c.GetState_Name() ?? "";
            if (name.Length == 0 || block.ContainsKey(name))
                continue;
            var count = ((PCB.IPCB_ObjectClass2)c).GetState_MembersCount();
            var members = Enumerable.Range(0, count).Select(c.GetState_MemberName).Where(m => !string.IsNullOrEmpty(m))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m, StringComparer.OrdinalIgnoreCase);
            block[name] = new JsonArray(members.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());
            bool? on;
            try { on = c.GetState_Enabled(); }
            catch (System.Runtime.InteropServices.COMException) { on = null; }
            enabled[name] = on is bool value ? JsonValue.Create(value) : null;
        }
        return block;
    }

    static JsonObject Table(string[] columns, IEnumerable<object?[]> rows, int? total = null)
    {
        var array = new JsonArray();
        foreach (var row in rows)
            array.Add(new JsonArray(row.Select(v => v is null ? null : v is JsonNode node ? node : (JsonNode?)JsonValue.Create(v)).ToArray()));
        var table = new JsonObject { ["columns"] = new JsonArray(columns.Select(c => (JsonNode)c).ToArray()), ["rows"] = array };
        if (total is not null && total.Value > array.Count)
            table["total"] = total.Value;
        return table;
    }

    internal static long[] Box(PCB.IPCB_Primitive p)
    {
        var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle(p);
        return [Nm(rect.Left), Nm(rect.Bottom), Nm(rect.Right), Nm(rect.Top)];
    }

    static bool Overlaps(long[] a, long[] b, long margin) => a[0] - margin <= b[2] && b[0] <= a[2] + margin && a[1] - margin <= b[3] && b[1] <= a[3] + margin;
    static bool Inside(double[] area, long x, long y) => x / Mm >= area[0] && x / Mm <= area[2] && y / Mm >= area[1] && y / Mm <= area[3];
    static long Nm(int coord) => NativeUnits.CoordToNanometers(coord);

    /// <summary>PADNM1B: routing.context 1.1.0 adds exact integer IU columns (*_iu, points_iu) next to the 4-decimal mm ones;
    /// the mm columns round to 100 nm, too coarse for a 1-IU (2.54 nm) gap.</summary>
    /// PADGEOM1B: 1.2.0 adds the pad's own (unrotated) size: pad_size_x/pad_size_y (+ _iu) and per-layer own sizes.
    internal const string ContextVersion = "1.2.0";
    static double IuNm => NativeUnits.CoordToNanometers(1_000_000) / 1_000_000.0;
    /// <summary>A length (size, hole, radius) in IU.</summary>
    static long Iu(long nm) => NativeUnits.NanometersToCoord(nm);
    /// <summary>A board-frame position in IU: absolute coordinate minus the board origin's coordinate (both exact).</summary>
    static long IuAt(long absNm, long originNm) => NativeUnits.NanometersToCoord(absNm) - (long)NativeUnits.NanometersToCoord(originNm);
    static object?[] BoxIu(long[] abs, long[] origin) => [IuAt(abs[0], origin[0]), IuAt(abs[1], origin[1]), IuAt(abs[2], origin[0]), IuAt(abs[3], origin[1])];
    /// <summary>x_iu, y_iu, size_x_iu, size_y_iu of a pad row (sizes = the board-axis extent, like size_x/size_y).</summary>
    static object?[] PadIu(PadRow p, long[] origin) => [IuAt(p.XNm + origin[0], origin[0]), IuAt(p.YNm + origin[1], origin[1]), Iu(p.ExtentXNm), Iu(p.ExtentYNm)];
    /// <summary>hole_iu, hole_width_iu (null where hole_mm / hole_width_mm are null).</summary>
    static object?[] PadHoleIu(PadRow p)
    {
        var hole = PadHole(p);
        if (hole[0] is null)
            return [null, null];
        return [Iu(Nm(p.Native.GetState_HoleSize())), hole[1] is null ? null : Iu(Nm(p.Native.GetState_HoleWidth()))];
    }
    static double R(long nm) => Math.Round(nm / Mm, 4);
    static double R(double nm) => Math.Round(nm / Mm, 4);
}
