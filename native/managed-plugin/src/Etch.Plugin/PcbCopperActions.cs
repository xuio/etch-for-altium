using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using System.Runtime.InteropServices;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>Read-only bulk copper geometry (pads, vias, board outline) for a whole board, in mm from the board origin.</summary>
internal static class PcbCopperActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.copper.inspect params", "path", "layers", "nets", "designators", "region_mm", "frame", "include", "limit", "artifact_path", "simplify_mm", "max_contour_points");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        CopperGeometryCore.Filter filter;
        try { filter = CopperGeometryCore.ParseFilter(JsonNode.Parse(parameters.GetRawText())!.AsObject()); }
        catch (CopperGeometryCore.FilterException error)
        {
            // Literal codes so the generated params manifest lists every filter error.
            throw error.Code switch
            {
                "FILTER_ARRAY_REQUIRED" => new ApiException(400, "FILTER_ARRAY_REQUIRED", error.Message),
                "REGION_INVALID" => new ApiException(400, "REGION_INVALID", error.Message),
                "INCLUDE_UNKNOWN" => new ApiException(400, "INCLUDE_UNKNOWN", error.Message),
                "LIMIT_INVALID" => new ApiException(400, "LIMIT_INVALID", error.Message),
                "FRAME_INVALID" => new ApiException(400, "FRAME_INVALID", error.Message),
                "SIMPLIFY_INVALID" => new ApiException(400, "SIMPLIFY_INVALID", error.Message),
                "MAX_CONTOUR_POINTS_INVALID" => new ApiException(400, "MAX_CONTOUR_POINTS_INVALID", error.Message),
                _ => new ApiException(400, error.Code, error.Message)
            };
        }
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        // Read-only guard (ReadOnlyDocumentGuard): a detected change is never hidden; the modified flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "copper inspection", static (message, details) => new ApiException(500, "READ_ONLY_COPPER_INSPECTION_MUTATED_FILE", message, details));
        {
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var stack = Stack(board);
            var pads = new JsonArray();
            var vias = new JsonArray();
            var cutouts = new JsonArray();
            var outlineNotes = new JsonArray();
            var polygons = new JsonArray();
            var regions = new JsonArray();
            var fills = new JsonArray();
            var tracks = new JsonArray();
            var arcs = new JsonArray();
            var components = new JsonArray();
            var copperLayers = stack.Select(layer => layer.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var boardRegions = filter.Include.Contains("outline") ? BoardRegionIdentities(board, outlineNotes) : [];
            var profObjects = Prof.Span("copper.objects");
            // Hidden pad-counterhole drill objects are not vias (one rule, PcbHoleActions.CounterholeDrills).
            var counterholeDrills = filter.Include.Contains("vias") ? new PcbHoleActions.CounterholeDrills(board) : null;
            foreach (var value in PcbRuleActions.Objects(board))
            {
                var id = value.Internal_GetState_ObjectID();
                if (id == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject") && filter.Include.Contains("pads"))
                    pads.Add(Pad(board, (PCB.IPCB_Pad)value, stack));
                else if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject") && filter.Include.Contains("vias") && counterholeDrills?.Is((PCB.IPCB_Via)value) != true)
                    vias.Add(Via(board, (PCB.IPCB_Via)value, stack));
                else if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject"))
                {
                    var boardCutout = PCB.IPCB_RegionHelper.GetState_Kind((PCB.IPCB_Region)value) == AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_BoardCutout");
                    if (boardCutout && filter.Include.Contains("outline"))
                        cutouts.Add(Cutout(board, (PCB.IPCB_Region)value, boardRegions));
                    if (filter.Include.Contains("regions"))
                        regions.Add(Region(board, (PCB.IPCB_Region)value, copperLayers, boardCutout));
                }
                else if (id == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject") && filter.Include.Contains("polygons"))
                    polygons.Add(Polygon(board, (PCB.IPCB_Polygon)value));
                else if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eFillObject") && filter.Include.Contains("fills"))
                    fills.Add(Fill(board, (PCB.IPCB_Fill)value, copperLayers));
                else if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject") && filter.Include.Contains("tracks"))
                    tracks.Add(Track(board, (PCB.IPCB_Track)value, copperLayers));
                else if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject") && filter.Include.Contains("arcs"))
                    arcs.Add(Arc(board, (PCB.IPCB_Arc)value, copperLayers));
                else if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject") && filter.Include.Contains("components"))
                    components.Add(Component(board, (PCB.IPCB_Component)value));
            }
            profObjects.Dispose();
            var raw = new JsonObject
            {
                ["board_origin_nm"] = new JsonArray(NativeUnits.CoordToNanometers(board.GetState_XOrigin()), NativeUnits.CoordToNanometers(board.GetState_YOrigin())),
                ["layer_stack"] = new JsonArray(stack.Select(layer => (JsonNode?)new JsonObject { ["name"] = layer.Name, ["kind"] = layer.Kind }).ToArray()),
                ["pads"] = pads,
                ["vias"] = vias,
                ["outline"] = filter.Include.Contains("outline") ? Outline(board, cutouts, outlineNotes) : null,
                ["polygons"] = polygons,
                ["regions"] = regions,
                ["fills"] = fills,
                ["tracks"] = tracks,
                ["arcs"] = arcs,
                ["components"] = components
            };
            var result = CopperGeometryCore.Build(raw, filter);
            var unchanged = guard.Verify();
            result["path"] = path;
            result["native_sha256"] = "sha256:" + guard.HashBefore;
            result["board_unit"] = ReplyUnits.BoardUnit(board);   // H170 point 4: pcb.spatial replies state it
            // true, or "unverified_document_already_modified" (only the file hash is verified then).
            result["read_only_unchanged"] = unchanged;
            result["authority"] = "typed IPCB_Pad/IPCB_Via/IPCB_BoardOutline/board-cutout IPCB_Region state from the board iterator; polygons: IPCB_Polygon state + segments, poured copper = the polygon group's child IPCB_Region geometric polygons (IPCB_GroupHelper.GroupIterator_Create, read only; never repoured), shelved from IPCB_Polygon2.GetState_Shelved; regions: IPCB_Region kind/keepout/owner + IPCB_RegionHelper.GetGeometricPolygon; fills: IPCB_Fill corners X1..Y2 rotated about their centre by Rotation; per-layer pad size and shape from IPCB_Pad *OnLayer getters; tracks/arcs: IPCB_Track X1..Y2/Width, IPCB_Arc centre/radius/angles/LineWidth, owner from InPolygon/GetState_Component; components: IPCB_Component location/rotation/layer + IPCB_PrimitiveHelper.BoundingRectangle; board layer names from IPCB_Board.LayerName";
            return InspectionArtifacts.Complete(parameters, result);
        }
    }

    internal sealed record StackLayer(string Name, string Kind, PCB.V7_LayerBase Layer, int V6);

    /// <summary>Electrical layers in stack order (top to bottom) with their board names.</summary>
    /// <summary>The top copper layer (first signal layer of the stack), for top-side pad getters (N10 composite).</summary>
    internal static PCB.V7_LayerBase? TopSignalLayer(PCB.IPCB_Board board) => Stack(board).FirstOrDefault(layer => layer.Kind == "signal")?.Layer;

    /// <summary>Copper layer names a via spans (high to low end, stack order), for the N10 per-layer composite.</summary>
    internal static string[]? ViaLayerNames(PCB.IPCB_Board board, PCB.IPCB_Via via)
    {
        var stack = Stack(board);
        var high = PCB.IPCB_ViaHelper.GetState_HighLayer(via) is { } h ? board.LayerName(h) : null;
        var low = PCB.IPCB_ViaHelper.GetState_LowLayer(via) is { } l ? board.LayerName(l) : null;
        var start = Array.FindIndex(stack, layer => string.Equals(layer.Name, high, StringComparison.OrdinalIgnoreCase));
        var stop = Array.FindIndex(stack, layer => string.Equals(layer.Name, low, StringComparison.OrdinalIgnoreCase));
        return start < 0 || stop < 0 ? null : stack[Math.Min(start, stop)..(Math.Max(start, stop) + 1)].Select(layer => layer.Name).ToArray();
    }

    internal static StackLayer[] Stack(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var result = new List<StackLayer>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var id = PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
            var kind = id >= AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") && id <= AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer") ? "signal"
                : id >= AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16") ? "plane" : null;
            if (kind is null || layer is not PCB.IPCB_LayerObject legacy)
                continue;
            var v7 = PCB.IPCB_LayerObjectHelper.V7_LayerID(legacy);
            result.Add(new(board.LayerName(v7) ?? legacy.GetState_LayerName(), kind, v7, (int)id));
        }
        return [.. result];
    }

    internal static JsonObject Pad(PCB.IPCB_Board board, PCB.IPCB_Pad pad, StackLayer[] stack)
    {
        var unavailable = new JsonArray();
        var layerName = ReadRef(() => RoomActions.LayerName(board, pad), "layer", unavailable);
        var side = Read(() => (int)pad.Internal_GetState_Layer(), "side", unavailable) is int sideLayer
            ? AltiumEnum.NameOf((PCB.TV6_Layer)sideLayer) switch
            {
                "eV6_TopLayer" => "top",
                "eV6_BottomLayer" => "bottom",
                "eV6_MultiLayer" => "multilayer",
                _ => null
            }
            : null;
        if (side is null)
            Unavailable(unavailable, "side", "pad layer is not top, bottom or multi-layer: " + (layerName ?? "unknown"));
        var copper = new JsonArray();
        var stackObject = pad as PCB.IPCB_StackObject;
        if (stackObject is null)
            Unavailable(unavailable, "removed_pad", "IPCB_Pad does not expose IPCB_StackObject; removed-pad state per layer unknown (0 x 0 size still marks no copper)");
        var layers = side == "multilayer" ? stack.Where(layer => layer.Kind == "signal")
            : stack.Where(layer => string.Equals(layer.Name, layerName, StringComparison.OrdinalIgnoreCase));
        foreach (var layer in layers)
        {
            string? shape = null;
            int? x = null, y = null;
            bool? removed = null;
            try { removed = stackObject is null ? null : PCB.IPCB_StackObjectHelper.GetState_IsPadRemoved(stackObject, layer.Layer); }
            catch (COMException error) { Unavailable(unavailable, "removed_pad:" + layer.Name, "native IsPadRemoved failed: " + error.Message); }
            var removedUnknown = removed is null; // getter failed or no IPCB_StackObject: copper state of this layer is unknown, never assumed
            try
            {
                shape = ((PCB.TShape)pad.Internal_GetState_ShapeOnLayer(layer.Layer)).ToString();
                x = pad.GetState_XSizeOnLayer(layer.Layer);
                y = pad.GetState_YSizeOnLayer(layer.Layer);
            }
            catch (COMException error) { Unavailable(unavailable, "size_on_layer:" + layer.Name, "native per-layer getter failed: " + error.Message); }
            int? offsetX = null, offsetY = null;
            try { offsetX = pad.GetState_XPadOffsetOnLayer(layer.V6); offsetY = pad.GetState_YPadOffsetOnLayer(layer.V6); }
            catch (COMException error) { Unavailable(unavailable, "offset:" + layer.Name, "native pad offset-from-hole getter failed: " + error.Message); }
            var row = new JsonObject { ["offset_x_nm"] = Nm(offsetX, "offset_x:" + layer.Name, unavailable), ["offset_y_nm"] = Nm(offsetY, "offset_y:" + layer.Name, unavailable), ["layer"] = layer.Name, ["removed"] = removed, ["removed_unknown"] = removedUnknown ? true : null, ["shape"] = shape, ["x_nm"] = Nm(x, "size_x:" + layer.Name, unavailable), ["y_nm"] = Nm(y, "size_y:" + layer.Name, unavailable) };
            PadShapeDetail(pad, layer, shape, x, y, row, unavailable);
            copper.Add(row);
        }
        var designator = ReadRef(() => PCB.IPCB_PrimitiveHelper.GetState_Component(pad) is { } owner
            ? Empty(owner.GetState_SourceDesignator()) ?? Empty(PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text()) : null, "designator", unavailable);
        JsonObject? hole = null;
        try
        {
            var holeSize = pad.GetState_HoleSize();
            if (holeSize != 0)
                hole = new JsonObject
                {
                    ["size_nm"] = Nm(holeSize, "hole.diameter", unavailable),
                    ["slot_nm"] = Nm(pad.GetState_HoleWidth(), "hole.slot_length", unavailable),
                    ["type"] = (int)pad.Internal_GetState_HoleType(),
                    ["plated"] = pad.GetState_Plated(),
                    ["rotation_deg"] = pad.GetState_HoleRotation()
                };
        }
        catch (COMException error) { Unavailable(unavailable, "hole", "native hole getter failed: " + error.Message); }
        return new JsonObject
        {
            ["designator"] = designator,
            ["pin"] = ReadRef(() => Empty(pad.GetState_Name()), "pin", unavailable),
            ["net"] = ReadRef(() => RoomActions.NetName(pad), "net", unavailable),
            ["unique_id"] = ReadRef(() => Empty(pad.GetState_UniqueId()), "unique_id", unavailable),
            ["x_nm"] = Nm(Read(() => pad.GetState_XLocation(), "x", unavailable), "x", unavailable),
            ["y_nm"] = Nm(Read(() => pad.GetState_YLocation(), "y", unavailable), "y", unavailable),
            ["rotation_deg"] = Read(() => pad.GetState_Rotation(), "rotation", unavailable),
            ["layer"] = layerName,
            ["side"] = side,
            ["mode"] = Read(() => (int)pad.Internal_GetState_Mode(), "mode", unavailable),
            ["copper"] = copper,
            ["hole"] = hole,
            ["unavailable"] = unavailable
        };
    }

    /// <summary>N11/F1 (recheck 2026-12-03), typed SDK only: a rounded-rectangle pad layer gets its corner radius (native
    /// IPCB_Pad2 CRPercentageOnLayer = radius as % of half the shorter side, and the radius in nm); a custom-shaped pad layer
    /// gets its true outline (IPCB_CustomPadShape.RegionShapeOnLayer contours in the pad's local frame, marked
    /// outline_frame "pad-local"; CopperGeometryCore places them at the pad location and rotation) instead of only the bounding size.</summary>
    private static void PadShapeDetail(PCB.IPCB_Pad pad, StackLayer layer, string? shape, int? x, int? y, JsonObject row, JsonArray unavailable)
    {
        if (shape is not null && shape.Contains("RoundedRect", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var percent = (int)((PCB.IPCB_Pad2)(object)pad).GetState_CRPercentageOnLayer(layer.Layer);
                row["corner_radius_percent"] = percent;
                if (x is { } sx && y is { } sy)
                    row["corner_radius_nm"] = Nm((int)Math.Round(Math.Min(Math.Abs(sx), Math.Abs(sy)) / 2.0 * percent / 100.0), "corner_radius:" + layer.Name, unavailable);
            }
            catch (Exception error) when (error is COMException or InvalidCastException) { Unavailable(unavailable, "corner_radius:" + layer.Name, "native CRPercentageOnLayer failed: " + error.Message); }
        }
        try
        {
            if (pad is not PCB.IPCB_CustomPadShape custom || ((PCB.IPCB_Pad4)(object)pad).HasCustomShapes() is false)
                return;
            var kind = custom.Internal_GetProperty_CustomShapeKind(layer.Layer);
            if (custom.Internal_GetState_RegionShapeOnLayer(layer.Layer) is PCB.IPCB_Region region)
            {
                row["custom_shape_kind"] = kind;
                row["outline"] = RegionContours(region, unavailable);
                row["outline_frame"] = "pad-local";
            }
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { Unavailable(unavailable, "outline:" + layer.Name, "native custom pad shape getter failed: " + error.Message); }
    }

    private static JsonObject Via(PCB.IPCB_Board board, PCB.IPCB_Via via, StackLayer[] stack)
    {
        var unavailable = new JsonArray();
        // Same naming as pcb.advanced.inspect: high_layer = the via's top-side end (IPCB_Via.HighLayer), low_layer = bottom-side end.
        var lowName = ReadRef(() => PCB.IPCB_ViaHelper.GetState_LowLayer(via) is { } low ? board.LayerName(low) : null, "low_layer", unavailable);
        var highName = ReadRef(() => PCB.IPCB_ViaHelper.GetState_HighLayer(via) is { } high ? board.LayerName(high) : null, "high_layer", unavailable);
        if (lowName is null) Unavailable(unavailable, "low_layer", "native via low layer unavailable");
        if (highName is null) Unavailable(unavailable, "high_layer", "native via high layer unavailable");
        var start = Array.FindIndex(stack, layer => string.Equals(layer.Name, highName, StringComparison.OrdinalIgnoreCase));
        var stop = Array.FindIndex(stack, layer => string.Equals(layer.Name, lowName, StringComparison.OrdinalIgnoreCase));
        JsonArray? layers = null;
        var removed = new JsonArray();
        var unknown = new JsonArray();
        if (start < 0 || stop < 0)
            Unavailable(unavailable, "layers", "via high/low layer not found among electrical stack layers");
        else
        {
            var span = stack[Math.Min(start, stop)..(Math.Max(start, stop) + 1)];
            layers = new JsonArray(span.Select(layer => (JsonNode?)JsonValue.Create(layer.Name)).ToArray());
            var stackObject = via as PCB.IPCB_StackObject;
            if (stackObject is null)
                Unavailable(unavailable, "removed_pad", "IPCB_Via does not expose IPCB_StackObject; removed-pad state per layer unknown");
            foreach (var layer in span.Where(layer => layer.Kind == "signal"))
                if (stackObject is null) unknown.Add(layer.Name);
                else
                    try { if (PCB.IPCB_StackObjectHelper.GetState_IsPadRemoved(stackObject, layer.Layer)) removed.Add(layer.Name); }
                    catch (COMException error) { unknown.Add(layer.Name); Unavailable(unavailable, "removed_pad:" + layer.Name, "native IsPadRemoved failed: " + error.Message); }
        }
        return new JsonObject
        {
            ["unique_id"] = ReadRef(() => Empty(via.GetState_UniqueId()), "unique_id", unavailable),
            ["net"] = ReadRef(() => RoomActions.NetName(via), "net", unavailable),
            ["x_nm"] = Nm(Read(() => via.GetState_XLocation(), "x", unavailable), "x", unavailable),
            ["y_nm"] = Nm(Read(() => via.GetState_YLocation(), "y", unavailable), "y", unavailable),
            ["diameter_nm"] = Nm(Read(() => via.GetState_Size(), "diameter", unavailable), "diameter", unavailable),
            ["hole_nm"] = Nm(Read(() => via.GetState_HoleSize(), "hole", unavailable), "hole", unavailable),
            ["high_layer"] = highName,
            ["low_layer"] = lowName,
            ["layers"] = layers,
            ["removed_layers"] = removed,
            ["unknown_layers"] = unknown,
            ["unavailable"] = unavailable
        };
    }

    private static JsonObject Outline(PCB.IPCB_Board board, JsonArray cutouts, JsonArray notes)
    {
        try
        {
            var outline = OutlineCore(board, cutouts);
            foreach (var note in notes) outline["unavailable"]!.AsArray().Add(note!.DeepClone());
            return outline;
        }
        catch (COMException error)
        {
            var unavailable = new JsonArray();
            Unavailable(unavailable, "outline", "native board outline getter failed: " + error.Message);
            foreach (var note in notes) unavailable.Add(note!.DeepClone());
            return new JsonObject { ["segments"] = new JsonArray(), ["contours"] = new JsonArray(), ["cutouts"] = cutouts, ["unavailable"] = unavailable };
        }
    }

    /// <summary>Raw board outline (segments + contours, native nm) for the shared phantom-cutout predicate; a failed getter gives an empty outline
    /// (then only the board-region identity can exclude a cutout).</summary>
    internal static JsonObject OutlineRaw(PCB.IPCB_Board board)
    {
        try { return OutlineCore(board, new JsonArray()); }
        catch (COMException) { return new JsonObject { ["segments"] = new JsonArray(), ["contours"] = new JsonArray() }; }
    }

    /// <summary>Shared predicate (CopperGeometryCore.PhantomCutoutReason) for one board-cutout-kind region: reason it is the board shape, or null.</summary>
    internal static string? PhantomReason(PCB.IPCB_Board board, PCB.IPCB_Region region, HashSet<nint> boardRegions, JsonObject outlineRaw) =>
        CopperGeometryCore.PhantomCutoutReason(Cutout(board, region, boardRegions), outlineRaw);

    private static JsonObject OutlineCore(PCB.IPCB_Board board, JsonArray cutouts)
    {
        var unavailable = new JsonArray();
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        if (outline is null)
        {
            Unavailable(unavailable, "outline", "IPCB_Board has no board outline");
            return new JsonObject { ["segments"] = new JsonArray(), ["contours"] = new JsonArray(), ["cutouts"] = cutouts, ["unavailable"] = unavailable };
        }
        var segments = Segments(outline, "outline", unavailable);
        var contours = new JsonArray();
        var polygon = PCB.IPCB_BoardOutlineHelper.BoardOutline_GeometricPolygon(outline);
        if (polygon is null)
            Unavailable(unavailable, "contours", "IPCB_BoardOutline.BoardOutline_GeometricPolygon returned null; segments still describe the outline");
        else
            for (var index = 0; index < polygon.GetState_Count(); index++)
                if (PCB.IPCB_GeometricPolygonHelper.GetState_Contour(polygon, index) is { } contour)
                    contours.Add(Contour(contour, polygon.GetState_IsHole(index), unavailable));
                else
                    NullContour(unavailable, "IPCB_GeometricPolygon.Contour", index);
        return new JsonObject { ["segments"] = segments, ["contours"] = contours, ["cutouts"] = cutouts, ["unavailable"] = unavailable };
    }

    /// <summary>Line/arc segments of a polygon-shaped outline (board outline or polygon pour outline) as drawn.</summary>
    private static JsonArray Segments(PCB.IPCB_Polygon outline, string field, JsonArray unavailable)
    {
        var segments = new JsonArray();
        for (var index = 0; index < outline.GetState_PointCount(); index++)
        {
            var segment = PCB.IPCB_PolygonHelper.GetState_Segments(outline, index);
            var line = segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine");
            segments.Add(new JsonObject
            {
                ["kind"] = line ? "line" : "arc",
                ["vertex_nm"] = Point(segment.Vx, segment.Vy, field + ".vertex", unavailable),
                ["center_nm"] = line ? null : Point(segment.Cx, segment.Cy, field + ".center", unavailable),
                ["radius_nm"] = line ? null : Nm(segment.Radius, field + ".radius", unavailable),
                ["start_angle_deg"] = line ? null : segment.Angle1,
                ["end_angle_deg"] = line ? null : segment.Angle2
            });
        }
        return segments;
    }

    /// <summary>One polygon pour: identity, pour state (read only, never repoured) and the poured copper = the polygon group's child
    /// regions as closed contours with holes. Hatched pours consist of tracks/arcs; they are counted, not converted.</summary>
    private static JsonObject Polygon(PCB.IPCB_Board board, PCB.IPCB_Polygon polygon)
    {
        var unavailable = new JsonArray();
        bool? shelved = null;
        try { shelved = PcbPolygonNative.IsShelved(polygon); }
        catch (Exception error) when (error is COMException or InvalidCastException or ApiException) { Unavailable(unavailable, "shelved", "IPCB_Polygon2.GetState_Shelved unavailable: " + error.Message); }
        var segments = new JsonArray();
        try { segments = Segments(polygon, "polygon_outline", unavailable); }
        catch (COMException error) { Unavailable(unavailable, "outline", "native polygon segment getter failed: " + error.Message); }
        var pieces = new JsonArray();
        int regionsSeen = 0, tracks = 0, arcs = 0, other = 0;
        var group = (PCB.IPCB_Group)polygon;
        PCB.IPCB_GroupIterator? iterator = null;
        try { iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group); }
        catch (COMException error) { Unavailable(unavailable, "poured", "polygon group iterator failed: " + error.Message); }
        if (iterator is null)
            Unavailable(unavailable, "poured", "IPCB_Group.GroupIterator_Create returned null; poured copper unknown");
        else
            try
            {
                iterator.SetState_FilterAll();
                for (var child = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); child is not null; child = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    switch (AltiumEnum.NameOf((PCB.TObjectId)child.Internal_GetState_ObjectID()))
                    {
                        case "eRegionObject":
                            regionsSeen++;
                            pieces.Add(new JsonObject { ["unique_id"] = Empty(child.GetState_UniqueId()), ["contours"] = RegionContours((PCB.IPCB_Region)child, unavailable) });
                            break;
                        case "eTrackObject": tracks++; break;
                        case "eArcObject": arcs++; break;
                        default: other++; break;
                    }
            }
            catch (COMException error) { Unavailable(unavailable, "poured", "polygon child iteration failed: " + error.Message); }
            finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return new JsonObject
        {
            ["name"] = ReadRef(() => Empty(polygon.GetState_Name()), "name", unavailable),
            ["unique_id"] = ReadRef(() => Empty(polygon.GetState_UniqueId()), "unique_id", unavailable),
            ["layer"] = ReadRef(() => RoomActions.LayerName(board, polygon), "layer", unavailable),
            ["net"] = ReadRef(() => Empty(PcbPolygonNative.NetName(polygon)), "net", unavailable),
            ["pour_index"] = Read(() => polygon.GetState_PourIndex(), "pour_index", unavailable),
            ["polygon_type"] = ReadRef(() => PCB.IPCB_PolygonHelper.GetState_PolygonType(polygon).ToString(), "polygon_type", unavailable),
            ["hatch_style"] = ReadRef(() => PCB.IPCB_PolygonHelper.GetState_PolyHatchStyle(polygon).ToString(), "hatch_style", unavailable),
            ["poured"] = Read(() => polygon.GetState_Poured(), "poured", unavailable),
            ["copper_pour_invalid"] = Read(() => polygon.GetState_CopperPourInvalid(), "copper_pour_invalid", unavailable),
            ["in_repour"] = Read(() => polygon.GetState_InRepour(), "in_repour", unavailable),
            ["shelved"] = shelved,
            ["native_area_internal"] = Read(() => polygon.GetState_AreaSize(), "native_area", unavailable),
            ["segments"] = segments,
            ["pieces"] = pieces,
            ["child_counts"] = new JsonObject { ["regions"] = regionsSeen, ["tracks"] = tracks, ["arcs"] = arcs, ["other"] = other },
            ["unavailable"] = unavailable
        };
    }

    /// <summary>One region (not a board cutout's outline role): kind, keepout, owner, layer, net and contours. Contours are read only for
    /// regions the shaper can return (copper layer, not owned by a polygon, not a board cutout); the others are counted with a reason.</summary>
    private static JsonObject Region(PCB.IPCB_Board board, PCB.IPCB_Region region, HashSet<string> copperLayers, bool boardCutout)
    {
        var unavailable = new JsonArray();
        var layer = ReadRef(() => RoomActions.LayerName(board, region), "layer", unavailable);
        var inPolygon = Read(() => region.GetState_InPolygon(), "in_polygon", unavailable) == true;
        var component = ReadRef(() => PCB.IPCB_PrimitiveHelper.GetState_Component(region), "owner", unavailable);
        var skipped = boardCutout ? "board_cutout" : inPolygon ? "polygon_owned" : layer is null ? "layer_unavailable" : !copperLayers.Contains(layer) ? "non_copper_layer" : null;
        return new JsonObject
        {
            ["unique_id"] = ReadRef(() => Empty(region.GetState_UniqueId()), "unique_id", unavailable),
            ["name"] = ReadRef(() => Empty(region.GetState_Name()), "name", unavailable),
            ["layer"] = layer,
            ["net"] = ReadRef(() => RoomActions.NetName(region), "net", unavailable),
            ["region_kind"] = ReadRef(() => PCB.IPCB_RegionHelper.GetState_Kind(region).ToString(), "region_kind", unavailable),
            ["keepout"] = Read(() => ((PCB.IPCB_Primitive)region).GetState_IsKeepout(), "keepout", unavailable),
            ["owner"] = inPolygon ? "polygon" : component is not null ? "component" : "free",
            ["designator"] = component is null ? null : ReadRef(() => Empty(component.GetState_SourceDesignator()) ?? Empty(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()), "designator", unavailable),
            ["polygon"] = inPolygon ? ReadRef(() => Empty(PCB.IPCB_PrimitiveHelper.GetState_Polygon(region)?.GetState_Name()), "polygon", unavailable) : null,
            ["skipped"] = skipped,
            ["contours"] = skipped is null ? RegionContours(region, unavailable) : new JsonArray(),
            ["unavailable"] = unavailable
        };
    }

    /// <summary>One fill as a closed 4-point contour: native X1/Y1/X2/Y2 corners rotated about their centre by the fill rotation.</summary>
    private static JsonObject Fill(PCB.IPCB_Board board, PCB.IPCB_Fill fill, HashSet<string> copperLayers)
    {
        var unavailable = new JsonArray();
        var layer = ReadRef(() => RoomActions.LayerName(board, fill), "layer", unavailable);
        var component = ReadRef(() => PCB.IPCB_PrimitiveHelper.GetState_Component(fill), "owner", unavailable);
        var contours = new JsonArray();
        double? rotation = null;
        try
        {
            var rect = (PCB.IPCB_RectangularPrimitive)fill;
            long x1 = rect.GetState_X1Location(), y1 = rect.GetState_Y1Location(), x2 = rect.GetState_X2Location(), y2 = rect.GetState_Y2Location();
            rotation = rect.GetState_Rotation();
            double cx = (x1 + x2) / 2.0, cy = (y1 + y2) / 2.0, cos = Math.Cos(rotation.Value * Math.PI / 180), sin = Math.Sin(rotation.Value * Math.PI / 180);
            var points = new JsonArray();
            foreach (var (px, py) in new[] { (x1, y1), (x2, y1), (x2, y2), (x1, y2) })
            {
                double dx = px - cx, dy = py - cy;
                points.Add(Point((int)Math.Round(cx + dx * cos - dy * sin), (int)Math.Round(cy + dx * sin + dy * cos), "fill.corner", unavailable));
            }
            contours.Add(new JsonObject { ["is_hole"] = false, ["points_nm"] = points });
        }
        catch (Exception error) when (error is COMException or InvalidCastException) { Unavailable(unavailable, "contours", "native fill corner getter failed: " + error.Message); }
        return new JsonObject
        {
            ["unique_id"] = ReadRef(() => Empty(fill.GetState_UniqueId()), "unique_id", unavailable),
            ["layer"] = layer,
            ["net"] = ReadRef(() => RoomActions.NetName(fill), "net", unavailable),
            ["keepout"] = Read(() => ((PCB.IPCB_Primitive)fill).GetState_IsKeepout(), "keepout", unavailable),
            ["owner"] = Read(() => fill.GetState_InPolygon(), "in_polygon", unavailable) == true ? "polygon" : component is not null ? "component" : "free",
            ["designator"] = component is null ? null : ReadRef(() => Empty(component.GetState_SourceDesignator()) ?? Empty(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()), "designator", unavailable),
            ["rotation_deg"] = rotation,
            ["skipped"] = layer is null ? "layer_unavailable" : !copperLayers.Contains(layer) ? "non_copper_layer" : null,
            ["contours"] = contours,
            ["unavailable"] = unavailable
        };
    }

    /// <summary>Shared fields of a track/arc row: identity, layer, net, keepout, owner (polygon = a hatched-pour stroke, component = footprint copper).</summary>
    private static JsonObject LineCommon(PCB.IPCB_Board board, PCB.IPCB_Primitive line, HashSet<string> copperLayers, JsonArray unavailable)
    {
        var layer = ReadRef(() => RoomActions.LayerName(board, line), "layer", unavailable);
        var component = ReadRef(() => PCB.IPCB_PrimitiveHelper.GetState_Component(line), "owner", unavailable);
        var inPolygon = Read(() => line.GetState_InPolygon(), "in_polygon", unavailable);
        return new JsonObject
        {
            ["unique_id"] = ReadRef(() => Empty(line.GetState_UniqueId()), "unique_id", unavailable),
            ["layer"] = layer,
            ["net"] = ReadRef(() => RoomActions.NetName(line), "net", unavailable),
            ["keepout"] = Read(() => line.GetState_IsKeepout(), "keepout", unavailable),
            ["owner"] = inPolygon == true ? "polygon" : inPolygon is null ? null : component is not null ? "component" : "free",
            ["designator"] = component is null ? null : ReadRef(() => Empty(component.GetState_SourceDesignator()) ?? Empty(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()), "designator", unavailable),
            ["skipped"] = layer is null ? "layer_unavailable" : !copperLayers.Contains(layer) ? "non_copper_layer" : inPolygon == true ? "polygon_owned" : null
        };
    }

    private static JsonObject Track(PCB.IPCB_Board board, PCB.IPCB_Track track, HashSet<string> copperLayers)
    {
        var unavailable = new JsonArray();
        var row = LineCommon(board, track, copperLayers, unavailable);
        row["start_nm"] = new JsonArray(Nm(Read(() => track.GetState_X1(), "start.x", unavailable), "start.x", unavailable), Nm(Read(() => track.GetState_Y1(), "start.y", unavailable), "start.y", unavailable));
        row["end_nm"] = new JsonArray(Nm(Read(() => track.GetState_X2(), "end.x", unavailable), "end.x", unavailable), Nm(Read(() => track.GetState_Y2(), "end.y", unavailable), "end.y", unavailable));
        row["width_nm"] = Nm(Read(() => track.GetState_Width(), "width", unavailable), "width", unavailable);
        row["unavailable"] = unavailable;
        return row;
    }

    private static JsonObject Arc(PCB.IPCB_Board board, PCB.IPCB_Arc arc, HashSet<string> copperLayers)
    {
        var unavailable = new JsonArray();
        var row = LineCommon(board, arc, copperLayers, unavailable);
        row["center_nm"] = new JsonArray(Nm(Read(() => arc.GetState_CenterX(), "center.x", unavailable), "center.x", unavailable), Nm(Read(() => arc.GetState_CenterY(), "center.y", unavailable), "center.y", unavailable));
        row["radius_nm"] = Nm(Read(() => arc.GetState_Radius(), "radius", unavailable), "radius", unavailable);
        row["width_nm"] = Nm(Read(() => arc.GetState_LineWidth(), "width", unavailable), "width", unavailable);
        row["start_deg"] = Read(() => arc.GetState_StartAngle(), "start_angle", unavailable);
        row["end_deg"] = Read(() => arc.GetState_EndAngle(), "end_angle", unavailable);
        row["unavailable"] = unavailable;
        return row;
    }

    private static JsonObject Component(PCB.IPCB_Board board, PCB.IPCB_Component component)
    {
        var unavailable = new JsonArray();
        var group = (PCB.IPCB_Group)component;
        JsonArray? bounds = null;
        try
        {
            var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangle(component);
            bounds = new JsonArray(Nm(rectangle.X1, "bounds", unavailable), Nm(rectangle.Y1, "bounds", unavailable), Nm(rectangle.X2, "bounds", unavailable), Nm(rectangle.Y2, "bounds", unavailable));
        }
        catch (COMException error) { Unavailable(unavailable, "bounds", "native BoundingRectangle failed: " + error.Message); }
        return new JsonObject
        {
            ["designator"] = ReadRef(() => Empty(component.GetState_SourceDesignator()) ?? Empty(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()), "designator", unavailable),
            ["unique_id"] = ReadRef(() => Empty(component.GetState_UniqueId()), "unique_id", unavailable),
            ["layer"] = ReadRef(() => RoomActions.LayerName(board, component), "layer", unavailable),
            ["x_nm"] = Nm(Read(() => group.GetState_XLocation(), "x", unavailable), "x", unavailable),
            ["y_nm"] = Nm(Read(() => group.GetState_YLocation(), "y", unavailable), "y", unavailable),
            ["rotation_deg"] = Read(() => component.GetState_Rotation(), "rotation", unavailable),
            ["pattern"] = ReadRef(() => Empty(component.GetState_Pattern()), "pattern", unavailable),
            ["bounds_nm"] = bounds,
            ["unavailable"] = unavailable
        };
    }

    /// <summary>Region copper as closed contours with holes: IPCB_RegionHelper.GetGeometricPolygon, else main contour + holes.</summary>
    internal static JsonArray RegionContours(PCB.IPCB_Region region, JsonArray unavailable)
    {
        var contours = new JsonArray();
        try
        {
            if (PCB.IPCB_RegionHelper.GetGeometricPolygon(region) is { } polygon && polygon.GetState_Count() > 0)
            {
                for (var index = 0; index < polygon.GetState_Count(); index++)
                    if (PCB.IPCB_GeometricPolygonHelper.GetState_Contour(polygon, index) is { } contour)
                        contours.Add(Contour(contour, polygon.GetState_IsHole(index), unavailable));
                    else
                        NullContour(unavailable, "IPCB_GeometricPolygon.Contour", index);
                return contours;
            }
            if (PCB.IPCB_RegionHelper.GetMainContour(region) is { } main)
                contours.Add(Contour(main, false, unavailable));
            else
                Unavailable(unavailable, "contours", "region has neither a geometric polygon nor a main contour");
            for (var index = 0; index < region.GetHoleCount(); index++)
                if (PCB.IPCB_RegionHelper.GetHole(region, index) is { } hole)
                    contours.Add(Contour(hole, true, unavailable));
                else
                    NullContour(unavailable, "IPCB_Region.Hole", index);
        }
        catch (COMException error) { Unavailable(unavailable, "contours", "native region contour getter failed: " + error.Message); }
        return contours;
    }

    /// <summary>COM identities of the board's planning regions (IPCB_BoardEx.BoardRegionManager). A board-cutout-kind region that is one
    /// of them is the board shape itself, not a hole. Interface support alone is not used: AD26 answers QueryInterface(IPCB_BoardRegion)
    /// for real cutouts too (test-board live probe 2026-12-03).</summary>
    internal static HashSet<nint> BoardRegionIdentities(PCB.IPCB_Board board, JsonArray notes)
    {
        var result = new HashSet<nint>();
        try
        {
            var manager = PCB.IPCB_BoardExHelper.GetState_BoardRegionManager((PCB.IPCB_BoardEx)(object)board);
            if (manager is null)
                Unavailable(notes, "board_regions", "IPCB_BoardEx.BoardRegionManager is null; board regions cannot be told apart from cutouts");
            else
                for (var index = 0; index < manager.GetProperty_BoardRegionCount(); index++)
                    if (manager.Internal_GetProperty_BoardRegion(index) is { } region)
                        result.Add(Identity(region));
        }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            Unavailable(notes, "board_regions", "board region manager failed: " + error.Message);
        }
        return result;
    }

    internal static nint Identity(object value)
    {
        var unknown = Marshal.GetIUnknownForObject(value);
        Marshal.Release(unknown);
        return unknown;
    }

    /// <summary>One board-cutout region with the identity needed to judge it (IPCB_BoardRegion, layer, MCAD/ECAD owner, point count).</summary>
    private static JsonObject Cutout(PCB.IPCB_Board board, PCB.IPCB_Region region, HashSet<nint> boardRegions)
    {
        var unavailable = new JsonArray();
        var contours = new JsonArray();
        int? points = null;
        try
        {
            if (PCB.IPCB_RegionHelper.GetMainContour(region) is { } main)
            {
                points = main.GetState_Count();
                contours.Add(Contour(main, false, unavailable));
            }
            else
                Unavailable(unavailable, "contours", "board-cutout region has no main contour");
            for (var index = 0; index < region.GetHoleCount(); index++)
                if (PCB.IPCB_RegionHelper.GetHole(region, index) is { } hole)
                    contours.Add(Contour(hole, true, unavailable));
                else
                    NullContour(unavailable, "IPCB_Region.Hole", index);
        }
        catch (COMException error) { Unavailable(unavailable, "contours", "native region contour getter failed: " + error.Message); }
        return new JsonObject
        {
            ["unique_id"] = Empty(region.GetState_UniqueId()),
            ["is_board_region"] = boardRegions.Contains(Identity(region)),
            ["supports_board_region_interface"] = region is PCB.IPCB_BoardRegion,
            ["layer"] = RoomActions.LayerName(board, region),
            ["owner"] = McadActions.IsMcad(region) ? "mcad" : "ecad",
            ["object_id"] = region.Internal_GetState_ObjectID(),
            ["object_kind"] = AltiumKinds.PcbObject(region.Internal_GetState_ObjectID()),
            ["point_count"] = points,
            ["contours"] = contours,
            ["unavailable"] = unavailable
        };
    }

    /// <summary>A native contour getter returned null: the contour is missing from the result, so say so (field
    /// "contours", which etch copper-at treats as hiding copper) instead of dropping it silently.</summary>
    private static void NullContour(JsonArray unavailable, string getter, int index) =>
        Unavailable(unavailable, "contours", $"{getter}({index}) returned null; that contour is missing from contours");

    private static JsonObject Contour(PCB.IPCB_Contour contour, bool hole, JsonArray unavailable) => new()
    {
        ["is_hole"] = hole,
        ["points_nm"] = new JsonArray(Enumerable.Range(0, contour.GetState_Count()).Select(index => (JsonNode?)Point(contour.GetState_PointX(index), contour.GetState_PointY(index), "contour.point", unavailable)).ToArray())
    };

    private static JsonArray Point(int x, int y, string field, JsonArray unavailable) => new(Nm(x, field + ".x", unavailable), Nm(y, field + ".y", unavailable));

    private static JsonNode? Nm(int? raw, string field, JsonArray unavailable)
    {
        if (raw is null)
            return null;
        if (CopperGeometryCore.IsSentinel(raw.Value))
        {
            Unavailable(unavailable, field, "native sentinel value " + raw.Value);
            return null;
        }
        return NativeUnits.CoordToNanometers(raw.Value);
    }

    /// <summary>Native getter guarded: a COM failure becomes null plus an unavailable entry instead of failing the whole board.</summary>
    private static T? Read<T>(Func<T> read, string field, JsonArray unavailable) where T : struct
    {
        try { return read(); }
        catch (COMException error) { Unavailable(unavailable, field, "native getter failed: " + error.Message); return null; }
    }

    private static T? ReadRef<T>(Func<T?> read, string field, JsonArray unavailable) where T : class
    {
        try { return read(); }
        catch (COMException error) { Unavailable(unavailable, field, "native getter failed: " + error.Message); return null; }
    }

    private static void Unavailable(JsonArray unavailable, string field, string reason)
    {
        if (unavailable.Count < 32)
            unavailable.Add(new JsonObject { ["field"] = field, ["reason"] = reason });
    }

    private static string? Empty(string? value) => string.IsNullOrEmpty(value) ? null : value;

}
