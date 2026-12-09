using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>Typed, view-independent PCB document/grid/guide state for design state.</summary>
internal static class PcbDocumentResources
{
    internal static JsonObject Snapshot(PCB.IPCB_Board board)
    {
        var manager = PCB.IPCB_BoardExHelper.GetState_GridManager((PCB.IPCB_BoardEx)(object)board)
            ?? throw new ApiException(422, "PCB_GRID_MANAGER_UNAVAILABLE", "The board has no grid manager.");
        return new JsonObject
        {
            ["document"] = new JsonObject
            {
                ["units"] = board.Internal_GetState_DisplayUnit() == (int)AltiumEnum.Value<PCB.TUnit>("eMetric") ? "mm" : "mil",
                ["coordinate_origin_nm"] = Point(board.GetState_XOrigin(), board.GetState_YOrigin()),
                ["world_origin_nm"] = Point(board.GetState_WorldXOrigin(), board.GetState_WorldYOrigin()),
                ["draw_dot_grid"] = board.GetState_DrawDotGrid(),
                ["snap_grid_unit"] = Unit(board.Internal_GetState_SnapGridUnit()),
                ["visible_grid_unit"] = Unit(board.Internal_GetState_VisibleGridUnit()),
                ["big_visible_grid_unit"] = Unit(board.Internal_GetState_BigVisibleGridUnit()),
                ["visible_grid_multiplier_ppm"] = Ppm(board.GetState_VisibleGridMultFactor()),
                ["big_visible_grid_multiplier_ppm"] = Ppm(board.GetState_BigVisibleGridMultFactor()),
                ["visible_layer_ids"] = new JsonArray(LayerIds(PCB.IPCB_BoardHelper.VisibleLayers(board)).Select(value => (JsonNode?)(long)value).ToArray()),
                ["standard_grids"] = new JsonObject
                {
                    ["snap_nm"] = Nm(board.GetState_SnapGridSize()),
                    ["snap_x_nm"] = Nm(board.GetState_SnapGridSizeX()),
                    ["snap_y_nm"] = Nm(board.GetState_SnapGridSizeY()),
                    ["visible_nm"] = Nm(board.GetState_VisibleGridSize()),
                    ["big_visible_nm"] = Nm(board.GetState_BigVisibleGridSize()),
                    ["track_nm"] = Nm(board.GetState_TrackGridSize()),
                    ["via_nm"] = Nm(board.GetState_ViaGridSize()),
                    ["component_nm"] = Nm(board.GetState_ComponentGridSize()),
                    ["component_x_nm"] = Nm(board.GetState_ComponentGridSizeX()),
                    ["component_y_nm"] = Nm(board.GetState_ComponentGridSizeY())
                }
            },
            ["user_grids"] = UserGrids(manager),
            ["guides"] = Guides(manager),
            ["layer_sets"] = LayerSets(board)
        };
    }

    internal static void Apply(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject document,
        JsonObject[] grids, JsonObject[] guides, JsonObject[] layerSets, IReadOnlyCollection<string> desiredLayerSetNames, bool documentAffected, bool gridsAffected,
        bool guidesAffected, bool layerSetsAffected, Action changed)
    {
        var manager = PCB.IPCB_BoardExHelper.GetState_GridManager((PCB.IPCB_BoardEx)(object)board)
            ?? throw new ApiException(422, "PCB_GRID_MANAGER_UNAVAILABLE", "The board has no grid manager.");
        if (documentAffected)
            ApplyDocument(board, document["spec"]!.AsObject(), changed);
        if (gridsAffected)
            ApplyGrids(manager, grids, changed);
        if (guidesAffected)
            ApplyGuides(manager, guides, changed);
        if (layerSetsAffected)
            ApplyLayerSets(board, server, layerSets, desiredLayerSetNames, changed);
    }

    private static void ApplyDocument(PCB.IPCB_Board board, JsonObject spec, Action changed)
    {
        var units = Required(spec, "units");
        if (units is not ("mm" or "mil"))
            throw new ApiException(422, "PCB_DOCUMENT_UNIT_INVALID", units);
        board.SetState_DisplayUnit(units == "mm" ? (int)AltiumEnum.Value<PCB.TUnit>("eMetric") : (int)AltiumEnum.Value<PCB.TUnit>("eImperial"));
        changed();
        SetPoint(spec, "coordinate_origin_nm", board.SetState_XOrigin, board.SetState_YOrigin);
        changed();
        SetPoint(spec, "world_origin_nm", board.SetState_WorldXOrigin, board.SetState_WorldYOrigin);
        changed();
        board.SetState_DrawDotGrid(Bool(spec, "draw_dot_grid"));
        changed();
        board.SetState_SnapGridUnit(Unit(Required(spec, "snap_grid_unit")));
        board.SetState_VisibleGridUnit(Unit(Required(spec, "visible_grid_unit")));
        board.SetState_BigVisibleGridUnit(Unit(Required(spec, "big_visible_grid_unit")));
        changed();
        board.SetState_VisibleGridMultFactor(Ratio(spec, "visible_grid_multiplier_ppm"));
        board.SetState_BigVisibleGridMultFactor(Ratio(spec, "big_visible_grid_multiplier_ppm"));
        changed();
        var grids = spec["standard_grids"]?.AsObject() ?? throw new ApiException(422, "STANDARD_GRIDS_REQUIRED", "document.spec.standard_grids");
        var visible = spec["visible_layer_ids"]?.AsArray().Select(value => value!.GetValue<uint>()).Order().ToArray()
            ?? throw new ApiException(422, "VISIBLE_LAYER_IDS_REQUIRED", "document.spec.visible_layer_ids");
        var currentVisible = LayerIds(PCB.IPCB_BoardHelper.VisibleLayers(board));
        foreach (var id in currentVisible.Union(visible).Distinct())
            PCB.IPCB_BoardHelper.SetState_LayerIsDisplayed(board, new PCB.V7_LayerBase { ID = id }, visible.Contains(id));
        board.SetState_SnapGridSize(Coord(grids, "snap_nm"));
        board.SetState_SnapGridSizeX(Coord(grids, "snap_x_nm"));
        board.SetState_SnapGridSizeY(Coord(grids, "snap_y_nm"));
        // AD persists zero for the visible-grid bases when their effective
        // spacing is expressed solely by the multiplier fields.
        board.SetState_VisibleGridSize(CoordZero(grids, "visible_nm"));
        board.SetState_BigVisibleGridSize(CoordZero(grids, "big_visible_nm"));
        board.SetState_TrackGridSize(Coord(grids, "track_nm"));
        board.SetState_ViaGridSize(Coord(grids, "via_nm"));
        var component = Positive(grids, "component_nm");
        var componentX = Positive(grids, "component_x_nm");
        var componentY = Positive(grids, "component_y_nm");
        if (Nm(board.GetState_ComponentGridSize()) != component)
            board.SetState_ComponentGridSize(NativeUnits.NanometersToCoord(component));
        // AD's generic component-grid setter owns both axes. The axis-specific
        // setters are used only when the desired axes genuinely differ.
        if (componentX != component && Nm(board.GetState_ComponentGridSizeX()) != componentX)
            board.SetState_ComponentGridSizeX(NativeUnits.NanometersToCoord(componentX));
        if (componentY != component && Nm(board.GetState_ComponentGridSizeY()) != componentY)
            board.SetState_ComponentGridSizeY(NativeUnits.NanometersToCoord(componentY));
        changed();
    }

    private static void ApplyGrids(PCB.IPCB_GridManager manager, JsonObject[] resources, Action changed)
    {
        manager.BeginUpdate();
        try
        {
            foreach (var grid in EnumerateGrids(manager).Where(value => !value.GetProperty_IsDefault()).ToArray())
                if (!manager.DeleteGrid(grid))
                    throw new ApiException(422, "PCB_GRID_DELETE_FAILED", grid.GetProperty_NameW());
            foreach (var resource in resources.OrderBy(value => value["address"]!.GetValue<string>(), StringComparer.Ordinal))
            {
                var spec = resource["spec"]!.AsObject();
                var kind = Required(spec, "kind");
                PCB.IPCB_PlacementGrid grid = kind switch
                {
                    "cartesian" => PCB.IPCB_GridManagerHelper.AddCartesianGrid(manager),
                    "polar" => PCB.IPCB_GridManagerHelper.AddPolarGrid(manager),
                    _ => throw new ApiException(422, "PCB_GRID_KIND_UNSUPPORTED", kind)
                };
                grid.SetProperty_NameW(Required(spec, "name"));
                grid.SetProperty_Enabled(Bool(spec, "enabled"));
                grid.SetProperty_ComponentGrid(Bool(spec, "component_grid"));
                grid.SetProperty_Priority((uint)NonNegative(spec, "priority"));
                grid.SetProperty_DisplayUnit(Unit(Required(spec, "units")));
                grid.SetProperty_Color((uint)NonNegative(spec, "color"));
                grid.SetProperty_ColorLarge((uint)NonNegative(spec, "color_large"));
                grid.SetProperty_ShowOrigin(Bool(spec, "show_origin"));
                grid.SetProperty_DrawMode((int)NonNegative(spec, "draw_mode"));
                grid.SetProperty_DrawModeLarge((int)NonNegative(spec, "draw_mode_large"));
                grid.SetProperty_DrawMultiplier((int)Positive(spec, "draw_multiplier"));
                grid.SetProperty_DrawMultiplierLarge((int)Positive(spec, "draw_multiplier_large"));
                var origin = RequiredPoint(spec, "origin_nm");
                PCB.IPCB_PlacementGridHelper.SetProperty_Origin(grid, new PCB.CoordPoint { X = C(origin[0]), Y = C(origin[1]) });
                if (kind == "cartesian")
                {
                    var cartesian = (PCB.IPCB_CartesianGrid)(object)grid;
                    cartesian.SetProperty_GridStepX(Coord(spec, "step_x_nm"));
                    cartesian.SetProperty_GridStepY(Coord(spec, "step_y_nm"));
                    cartesian.SetProperty_QuadrantSizeX(C(Positive(spec, "extent_x_nm")));
                    cartesian.SetProperty_QuadrantSizeY(C(Positive(spec, "extent_y_nm")));
                    cartesian.SetProperty_Rotation(Microdegrees(spec, "rotation_udeg") / 1_000_000d);
                    var quadrants = NonNegative(spec, "valid_quadrants");
                    if (quadrants > 15)
                        throw new ApiException(422, "PCB_GRID_QUADRANTS_INVALID", quadrants.ToString());
                    for (uint index = 1; index <= 4; index++)
                        cartesian.SetProperty_ValidQuadrant(index, (quadrants & (1L << (int)(index - 1))) != 0);
                }
                else
                {
                    var polar = (PCB.IPCB_PolarGrid)(object)grid;
                    polar.SetProperty_RadialStep(Coord(spec, "radial_step_nm"));
                    polar.SetProperty_AngularStep(Microdegrees(spec, "angular_step_udeg") / 1_000_000d);
                    polar.SetProperty_MinRadius(CoordZero(spec, "min_radius_nm"));
                    polar.SetProperty_MaxRadius(C(Positive(spec, "max_radius_nm")));
                    polar.SetProperty_StartAngle(Microdegrees(spec, "start_angle_udeg") / 1_000_000d);
                    polar.SetProperty_EndAngle(Microdegrees(spec, "end_angle_udeg") / 1_000_000d);
                }
                changed();
            }
            manager.ResolveGridPriorities();
        }
        finally { manager.EndUpdate(); }
    }

    private static void ApplyGuides(PCB.IPCB_GridManager manager, JsonObject[] resources, Action changed)
    {
        manager.BeginUpdate();
        try
        {
            foreach (var guide in EnumerateGuides(manager).ToArray())
                if (!manager.DeleteGuide(guide))
                    throw new ApiException(422, "PCB_GUIDE_DELETE_FAILED", guide.GetType().FullName ?? "guide");
            foreach (var resource in resources.OrderBy(value => value["address"]!.GetValue<string>(), StringComparer.Ordinal))
            {
                var spec = resource["spec"]!.AsObject();
                if (spec["source_unique_id"] is not null)
                    throw new ApiException(422, "PCB_GUIDE_SOURCE_UNSUPPORTED", "Source-bound guides are observe-only until primitive correlation is promoted.");
                var point = RequiredPoint(spec, "origin_nm");
                var x = C(point[0]);
                var y = C(point[1]);
                var kind = Required(spec, "kind");
                PCB.IPCB_PlacementGuide guide = kind switch
                {
                    "horizontal" => PCB.IPCB_GridManagerHelper.AddHorizontalGuide(manager, y, true, null!),
                    "vertical" => PCB.IPCB_GridManagerHelper.AddVerticalGuide(manager, x, true, null!),
                    "plus-45" => PCB.IPCB_GridManagerHelper.AddPlus45DegreeGuide(manager, x, y, true, null!),
                    "minus-45" => PCB.IPCB_GridManagerHelper.AddMinus45DegreeGuide(manager, x, y, true, null!),
                    "point" => PCB.IPCB_GridManagerHelper.AddSnapPoint(manager, x, y, true, null!),
                    _ => throw new ApiException(422, "PCB_GUIDE_KIND_UNSUPPORTED", kind)
                };
                if (kind != "point")
                    ((PCB.IPCB_PlacementGuideLine)(object)guide).SetOrigin(x, y);
                guide.SetProperty_Color((uint)NonNegative(spec, "color"));
                if (guide is PCB.IPCB_RealPlacementGuide real)
                    real.SetProperty_Enabled(Bool(spec, "enabled"));
                changed();
            }
        }
        finally { manager.EndUpdate(); }
    }

    // resources: the managed sets to write (updated in place by name, created when new). desiredNames: every set the
    // desired root names, observed ones included, so a sparse patch that manages one set deletes none of the others.
    private static void ApplyLayerSets(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources,
        IReadOnlyCollection<string> desiredNames, Action changed)
    {
        var manager = PCB.IPCB_BoardHelper.GetState_BoardLayerSetManager(board) ?? throw new ApiException(422, "PCB_LAYER_SET_MANAGER_UNAVAILABLE", "board");
        var nativeNames = Enumerable.Range(0, manager.GetState_Count()).Select(i => PCB.IPCB_BoardLayerSetManagerHelper.GetState_LayerSetByIndex(manager, i)?.GetName() ?? "").Where(v => v.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removals = nativeNames.Except(desiredNames.Concat(resources.Select(r => Required(r["spec"]!.AsObject(), "name"))),
            StringComparer.OrdinalIgnoreCase).ToArray();
        if (removals.Length > 0)
            throw new ApiException(422, "PCB_LAYER_SET_DELETE_UNAVAILABLE", "Native API cannot delete named layer sets.", removals);
        var active = resources.Where(r => Bool(r["spec"]!.AsObject(), "active")).ToArray();
        // Zero active is the state the reader reports when no set is the unique
        // visible-layer match (live: a set made current came back inactive after
        // save/reopen), so a desired state with no active set must be writable.
        if (active.Length > 1)
            throw new ApiException(422, "PCB_LAYER_SET_ACTIVE_INVALID", "At most one desired layer set may be active.");
        // Altium's built-in sets ("&All Layers", "&Signal Layers", "&Mechanical Layers", ...) are regenerated from the
        // layer stack on save/reopen (live 2026-12-09: an in-place membership update did not survive and the apply
        // rolled back on convergence). Refuse before any write instead of failing late.
        var builtIn = resources.Select(r => Required(r["spec"]!.AsObject(), "name"))
            .Where(name => name.StartsWith('&') && nativeNames.Contains(name)).Order(StringComparer.Ordinal).ToArray();
        if (builtIn.Length > 0)
            throw new ApiException(422, "PCB_LAYER_SET_BUILTIN_READONLY",
                "Altium regenerates its built-in layer sets from the layer stack; change the stack or a user layer set instead.", builtIn);
        // A per-set active layer cannot be read back, so a desired value could never converge on re-plan.
        var unreadable = resources.Where(r => r["spec"]!.AsObject().ContainsKey("active_layer_id"))
            .Select(r => Required(r["spec"]!.AsObject(), "name")).Order(StringComparer.Ordinal).ToArray();
        if (unreadable.Length > 0)
            throw new ApiException(422, "PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE",
                "Altium reads no per-set active layer back; drop active_layer_id from the layer-set spec.", unreadable);
        var utils = PCB.IPCB_ServerInterfaceHelper.LayerSet(server);
        foreach (var resource in resources.OrderBy(r => NonNegative(r["spec"]!.AsObject(), "position")))
        {
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            var set = PCB.IPCB_LayerSetUtilsHelper.CreateLayerSet(utils);
            foreach (var id in spec["layer_ids"]?.AsArray().Select(v => v!.GetValue<uint>()) ?? [])
                PCB.IPCB_LayerSetHelper.Include(set, new PCB.V7_LayerBase { ID = id });
            var current = Bool(spec, "active");
            // Altium reads no per-set active layer back (IPCB_BoardLayerSet exposes GetName + GetLayers only), so the
            // write argument is derived: the board's current layer when the set includes it, else the set's first layer.
            var memberIds = spec["layer_ids"]?.AsArray().Select(v => v!.GetValue<uint>()).ToArray() ?? [];
            var boardLayer = PCB.IPCB_BoardHelper.GetState_CurrentLayerV7(board).ID;
            var activeLayer = new PCB.V7_LayerBase { ID = memberIds.Length == 0 || memberIds.Contains(boardLayer) ? boardLayer : memberIds[0] };
            int nativeIndex;
            if (nativeNames.Contains(name))
            {
                if (!PCB.IPCB_BoardLayerSetManagerHelper.UpdateLayerSetV7(manager, name, activeLayer, set, false))
                    throw new ApiException(422, "PCB_LAYER_SET_UPDATE_FAILED", name);
                nativeIndex = Enumerable.Range(0, manager.GetState_Count()).First(index => (PCB.IPCB_BoardLayerSetManagerHelper.GetState_LayerSetByIndex(manager, index)?.GetName() ?? "").Equals(name, StringComparison.OrdinalIgnoreCase));
            }
            else
                nativeIndex = PCB.IPCB_BoardLayerSetManagerHelper.NewLayerSetV7(manager, name, set, activeLayer, false, current, (int)NonNegative(spec, "position"));
            if (current)
                manager.MakeCurrent(nativeIndex);
            changed();
        }
    }

    private static JsonArray UserGrids(PCB.IPCB_GridManager manager) => new(EnumerateGrids(manager).Where(g => !g.GetProperty_IsDefault()).Select(g => (JsonNode?)Grid(g)).OrderBy(v => v!.ToJsonString(), StringComparer.Ordinal).ToArray());
    private static JsonObject Grid(PCB.IPCB_PlacementGrid grid)
    {
        var origin = PCB.IPCB_PlacementGridHelper.GetProperty_Origin(grid);
        var result = new JsonObject { ["name"] = grid.GetProperty_NameW(), ["enabled"] = grid.GetProperty_Enabled(), ["component_grid"] = grid.GetProperty_ComponentGrid(), ["priority"] = (long)grid.GetProperty_Priority(), ["origin_nm"] = Point(origin.X, origin.Y), ["units"] = Unit((int)PCB.IPCB_PlacementGridHelper.GetProperty_DisplayUnit(grid)), ["color"] = (long)grid.GetProperty_Color(), ["color_large"] = (long)grid.GetProperty_ColorLarge(), ["show_origin"] = grid.GetProperty_ShowOrigin(), ["draw_mode"] = grid.Internal_GetProperty_DrawMode(), ["draw_mode_large"] = grid.Internal_GetProperty_DrawModeLarge(), ["draw_multiplier"] = grid.GetProperty_DrawMultiplier(), ["draw_multiplier_large"] = grid.GetProperty_DrawMultiplierLarge(), ["scope"] = "all-layers" };
        try
        {
            var p = (PCB.IPCB_PolarGrid)(object)grid;
            var radial = p.GetProperty_RadialStep();
            result["kind"] = "polar";
            result["radial_step_nm"] = Nm(radial);
            result["angular_step_udeg"] = Udeg(p.GetProperty_AngularStep());
            result["min_radius_nm"] = Nm(p.GetProperty_MinRadius());
            result["max_radius_nm"] = Nm(p.GetProperty_MaxRadius());
            result["start_angle_udeg"] = Udeg(p.GetProperty_StartAngle());
            result["end_angle_udeg"] = Udeg(p.GetProperty_EndAngle());
            return result;
        }
        catch (System.Runtime.InteropServices.COMException) { }
        try
        {
            var c = (PCB.IPCB_CartesianGrid)(object)grid;
            var stepX = c.GetProperty_GridStepX();
            result["kind"] = "cartesian";
            result["step_x_nm"] = Nm(stepX);
            result["step_y_nm"] = Nm(c.GetProperty_GridStepY());
            result["extent_x_nm"] = Nm(c.GetProperty_QuadrantSizeX());
            result["extent_y_nm"] = Nm(c.GetProperty_QuadrantSizeY());
            result["rotation_udeg"] = Udeg(c.GetProperty_Rotation());
            var quadrants = 0;
            for (uint index = 1; index <= 4; index++)
                if (c.GetProperty_ValidQuadrant(index))
                    quadrants |= 1 << (int)(index - 1);
            result["valid_quadrants"] = quadrants;
            return result;
        }
        catch (System.Runtime.InteropServices.COMException) { }
        throw new ApiException(422, "PCB_GRID_KIND_UNSUPPORTED", grid.GetType().FullName ?? "grid");
    }

    private static JsonArray Guides(PCB.IPCB_GridManager manager) => new(EnumerateGuides(manager).Select(g => (JsonNode?)Guide(g)).OrderBy(v => v!.ToJsonString(), StringComparer.Ordinal).ToArray());
    private static JsonObject Guide(PCB.IPCB_RealPlacementGuide guide)
    {
        var source = PCB.IPCB_RealPlacementGuideHelper.GetState_SourceObject(guide);
        var result = new JsonObject { ["enabled"] = guide.GetProperty_Enabled(), ["color"] = (long)guide.GetProperty_Color(), ["scope"] = "all-layers", ["source_unique_id"] = source?.GetState_UniqueId() };
        try
        {
            var l = (PCB.IPCB_PlacementGuideLine)(object)guide;
            result["kind"] = l.IsHorizontal() ? "horizontal" : l.IsVertical() ? "vertical" : l.IsPlus45Degrees() ? "plus-45" : l.IsMinus45Degrees() ? "minus-45" : throw new ApiException(422, "PCB_GUIDE_ANGLE_UNSUPPORTED", "Only native horizontal, vertical and ±45° guides are losslessly supported.");
            result["origin_nm"] = Point(l.GetProperty_X(), l.GetProperty_Y());
            return result;
        }
        catch (System.Runtime.InteropServices.COMException) { }
        try
        {
            var p = (PCB.IPCB_PlacementGuideSnapPoint)(object)guide;
            result["kind"] = "point";
            result["origin_nm"] = Point(p.GetProperty_X(), p.GetProperty_Y());
            return result;
        }
        catch (System.Runtime.InteropServices.COMException) { }
        throw new ApiException(422, "PCB_GUIDE_KIND_UNSUPPORTED", guide.GetType().FullName ?? "guide");
    }

    private static JsonArray LayerSets(PCB.IPCB_Board board)
    {
        var manager = PCB.IPCB_BoardHelper.GetState_BoardLayerSetManager(board) ?? throw new ApiException(422, "PCB_LAYER_SET_MANAGER_UNAVAILABLE", "board");
        var visible = PCB.IPCB_BoardHelper.VisibleLayers(board);
        var visibleIds = LayerIds(visible);
        var physicalIds = PhysicalLayerIds(board);
        var visiblePhysical = visibleIds.Intersect(physicalIds).Order().ToArray();
        var matches = new List<int>();
        var rows = new JsonArray();
        for (var i = 0; i < manager.GetState_Count(); i++)
        {
            var native = PCB.IPCB_BoardLayerSetManagerHelper.GetState_LayerSetByIndex(manager, i) ?? throw new ApiException(422, "PCB_LAYER_SET_READ_FAILED", i.ToString());
            var set = PCB.IPCB_BoardLayerSetHelper.GetLayers(native);
            var ids = LayerIds(set);
            if (ids.Intersect(physicalIds).Order().SequenceEqual(visiblePhysical))
                matches.Add(i);
            rows.Add(new JsonObject { ["name"] = native.GetName(), ["position"] = i, ["layer_ids"] = new JsonArray(ids.Select(v => (JsonNode?)(long)v).ToArray()), ["active"] = false });
        }
        // Multiple presets may legitimately carry the same physical-layer
        // membership. In that state the object model exposes no durable
        // current-set identity, so none is claimed active. A selective set
        // is active only when it is the unique physical-membership match.
        if (matches.Count == 1)
            rows[matches[0]]!["active"] = true;
        return rows;
    }

    private static uint[] LayerIds(PCB.IPCB_LayerSet set)
    {
        var iterator = PCB.IPCB_LayerSetHelper.LayerIterator(set);
        var rows = new List<uint>();
        for (var ok = iterator.First(); ok; ok = iterator.Next())
            rows.Add(PCB.IPCB_LayerIteratorHelper.Layer(iterator).ID);
        return rows.Order().ToArray();
    }
    private static uint[] PhysicalLayerIds(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "PCB_LAYER_STACK_UNAVAILABLE", "board");
        var rows = new List<uint>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            rows.Add((uint)PCB.IPCB_LayerObject_V7Helper.LayerId(layer));
        return rows.Order().ToArray();
    }
    private static PCB.IPCB_PlacementGrid[] EnumerateGrids(PCB.IPCB_GridManager manager)
    {
        var it = PCB.IPCB_GridManagerHelper.CreatePlacementGridIterator(manager);
        it.SetFilter_IncludeGrids(true);
        it.SetFilter_IncludeStaticGuides(false);
        it.SetFilter_IncludeDynamicGuides(false);
        var rows = new List<PCB.IPCB_PlacementGrid>();
        for (var value = PCB.IPCB_PlacementGridIteratorHelper.First(it); value is not null; value = PCB.IPCB_PlacementGridIteratorHelper.Next(it))
            rows.Add(value);
        return rows.ToArray();
    }
    private static PCB.IPCB_RealPlacementGuide[] EnumerateGuides(PCB.IPCB_GridManager manager)
    {
        var it = PCB.IPCB_GridManagerHelper.CreateRealPlacementGuideIterator(manager);
        var rows = new List<PCB.IPCB_RealPlacementGuide>();
        for (var value = PCB.IPCB_RealPlacementGuideIteratorHelper.First(it); value is not null; value = PCB.IPCB_RealPlacementGuideIteratorHelper.Next(it))
            rows.Add(value);
        return rows.ToArray();
    }
    private static JsonArray Point(double x, double y) => new((JsonNode?)Nm(x), Nm(y));
    private static long Nm(double value) => NativeUnits.CoordToNanometers(checked((int)Math.Round(value)));
    private static int C(long nm) => NativeUnits.NanometersToCoord(nm);
    private static double Coord(JsonObject value, string name)
    {
        var nm = Positive(value, name);
        return NativeUnits.NanometersToCoord(nm);
    }
    private static double CoordZero(JsonObject value, string name)
    {
        var nm = NonNegative(value, name);
        return NativeUnits.NanometersToCoord(nm);
    }
    private static long Ppm(double value) => checked((long)Math.Round(value * 1_000_000d));
    private static double Ratio(JsonObject value, string name) => NonNegative(value, name) / 1_000_000d;
    private static long Udeg(double value) => checked((long)Math.Round(value * 1_000_000d));
    private static long Microdegrees(JsonObject value, string name) => value[name]?.GetValue<long>() is long v ? v : throw new ApiException(422, "MICRODEGREES_REQUIRED", name);
    private static string Unit(int value) => value == (int)AltiumEnum.Value<PCB.TUnit>("eMetric") ? "mm" : value == (int)AltiumEnum.Value<PCB.TUnit>("eImperial") ? "mil" : throw new ApiException(422, "PCB_GRID_UNIT_UNSUPPORTED", value.ToString());
    private static int Unit(string value) => value switch { "mm" => (int)AltiumEnum.Value<PCB.TUnit>("eMetric"), "mil" => (int)AltiumEnum.Value<PCB.TUnit>("eImperial"), _ => throw new ApiException(422, "PCB_GRID_UNIT_UNSUPPORTED", value) };
    private static void SetPoint(JsonObject value, string name, Action<int> x, Action<int> y)
    {
        var p = RequiredPoint(value, name);
        x(C(p[0]));
        y(C(p[1]));
    }
    private static long[] RequiredPoint(JsonObject value, string name) => value[name]?.AsArray().Select(v => v!.GetValue<long>()).ToArray() is { Length: 2 } p ? p : throw new ApiException(422, "POINT_REQUIRED", name);
    private static bool Bool(JsonObject value, string name) => value[name]?.GetValue<bool>() is bool v ? v : throw new ApiException(422, "BOOLEAN_REQUIRED", name);
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is string v && v.Length > 0 ? v : throw new ApiException(422, "FIELD_REQUIRED", name);
    private static long Positive(JsonObject value, string name) => value[name]?.GetValue<long>() is long v && v > 0 ? v : throw new ApiException(422, "POSITIVE_INTEGER_REQUIRED", name);
    private static long NonNegative(JsonObject value, string name) => value[name]?.GetValue<long>() is long v && v >= 0 ? v : throw new ApiException(422, "NONNEGATIVE_INTEGER_REQUIRED", name);
}
