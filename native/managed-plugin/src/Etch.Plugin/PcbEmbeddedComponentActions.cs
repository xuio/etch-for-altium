using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>X03 embedded components (read-only): per signal layer the stack ComponentPlacement (None/BodyUp/BodyDown),
/// regions of kind Cavity (board-level and footprint-owned: height, layer, owner, IsEmbeddedComponentCavity) and the
/// components placed on inner signal layers. Object API only: IPCB_SignalLayer.GetState_ComponentPlacement,
/// IPCB_Region kind + GetState_CavityHeight, IPCB_Primitive2.GetState_IsEmbeddedComponentCavity.</summary>
internal static class PcbEmbeddedComponentActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.embedded_components.inspect params", "path");
        var context = PcbTopologyActions.Open(client, parameters);
        // Read-only guard: a detected change (bytes or modified flag) fails the call; the flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(context.Document, context.Path, "pcb.embedded_components.inspect", static (message, details) => new ApiException(500, "EMBEDDED_COMPONENTS_INSPECT_MUTATED_FILE", message, details));
        var board = context.Board;
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var signal = new List<(int Id, string Name, string Placement)>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            if (!IsPlaneLayer((int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer)) && layer is PCB.IPCB_SignalLayer signalLayer && layer is PCB.IPCB_LayerObject named)
                signal.Add(((int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer), named.GetState_LayerName() ?? "", PCB.IPCB_SignalLayerHelper.GetState_ComponentPlacement(signalLayer).ToString()));
        var inner = new HashSet<string>(signal.Skip(1).Take(Math.Max(0, signal.Count - 2)).Select(value => value.Name), StringComparer.OrdinalIgnoreCase);
        var objects = ConnectivityActions.Objects(board);
        var componentKind = (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject");
        var regionKind = (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject");
        var components = objects.Where(value => value.Internal_GetState_ObjectID() == componentKind).Cast<PCB.IPCB_Component>().ToArray();
        var cavities = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var component in components)
            foreach (var child in Children(component).Where(value => value.Internal_GetState_ObjectID() == regionKind))
                AddCavity(board, (PCB.IPCB_Region)child, Designator(component), component.GetState_SourceDesignator(), cavities);
        foreach (var value in objects.Where(value => value.Internal_GetState_ObjectID() == regionKind))
            AddCavity(board, (PCB.IPCB_Region)value, null, null, cavities);
        var embedded = components
            .Select(component => (Designator: Designator(component), Source: component.GetState_SourceDesignator() ?? "", Layer: RoomActions.LayerName(board, component) ?? "", Flipped: component.GetState_FlippedOnLayer() || (PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Mirror() ?? false)))
            .Where(value => inner.Contains(value.Layer))
            .OrderBy(value => value.Designator, StringComparer.OrdinalIgnoreCase)
            .ThenBy(value => value.Layer, StringComparer.OrdinalIgnoreCase)
            .Select(value => new { designator = value.Designator, source_designator = value.Source, layer = value.Layer, flipped = value.Flipped })
            .ToArray();
        return guard.Seal(new
        {
            schema = "org.etch.pcb-embedded-components",
            version = "1.2.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            signal_layers = signal.Select(value => new { layer_id = value.Id, name = value.Name, component_placement = value.Placement, inner = inner.Contains(value.Name) }).ToArray(),
            cavity_count = cavities.Count,
            cavities = cavities.Values.ToArray(),
            embedded_component_count = embedded.Length,
            embedded_components = embedded,
            authority = "AD26 IPCB_SignalLayerHelper.GetState_ComponentPlacement, IPCB_Region kind eRegionKind_Cavity + GetState_CavityHeight, IPCB_Primitive2.GetState_IsEmbeddedComponentCavity, component layer"
        });
    }

    /// <summary>X03 apply: ops set_component_placement (inner signal layer None/BodyUp/BodyDown), embed_component (move a
    /// component, by its own designator, onto an inner layer whose placement is not None) and add_cavity (board-level region
    /// of kind Cavity on such a layer). if_hash -> refusals before any change -> backup -> PreProcess/change/PostProcess ->
    /// save, close, reopen -> native re-plan must be empty; anything else restores the backup byte-exactly (Rollback closes
    /// the document). fault_after "readback" forces the mismatch path (rollback canary).</summary>
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.embedded_components.apply params", "path", "if_hash", "operations", "fault_after");
        var fault = JsonFields.String(parameters, "fault_after");
        if (fault is not null && fault != "readback")
            throw new ApiException(400, "EMBEDDED_FAULT_AFTER_INVALID", "fault_after accepts only \"readback\".");
        var context = PcbTopologyActions.Open(client, parameters, true);
        var expected = PcbTopologyActions.Required(parameters, "if_hash");
        PcbTopologyActions.GuardHash(context.Path, expected.StartsWith("sha256:", StringComparison.Ordinal) ? expected[7..] : expected);
        var ops = Operations(parameters);
        var layers = SignalLayers(context.Board);
        var planned = layers.ToDictionary(value => value.Name, value => value.Placement, StringComparer.OrdinalIgnoreCase);
        var components = Components(context.Board);
        foreach (var op in ops)
        {
            var layer = InnerLayer(layers, op.Layer);
            if (op.Kind == "set_component_placement")
            {
                if (op.Placement == None && components.Any(value => string.Equals(RoomActions.LayerName(context.Board, value), layer.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new ApiException(409, "EMBEDDED_LAYER_HAS_COMPONENTS", layer.Name, new { layer = layer.Name });
                planned[layer.Name] = op.Placement!;
                continue;
            }
            if (planned[layer.Name] == None)
                throw new ApiException(422, "EMBEDDED_TARGET_PLACEMENT_NONE", layer.Name, new { layer = layer.Name, op = op.Kind });
            if (op.Kind == "embed_component")
                Resolve(components, op.Designator!);
            else
            {
                var limit = AdjacentDielectric(context.Board, layer.Name);
                if (op.HeightNm <= 0 || (limit > 0 && op.HeightNm > limit))
                    throw new ApiException(422, "CAVITY_HEIGHT_INVALID", layer.Name, new { height_nm = op.HeightNm, max_height_nm = limit });
                if (OutlineProblem(op.Points!) is { } problem)
                    throw new ApiException(422, "CAVITY_OUTLINE_INVALID", problem, new { points = op.Points!.Length });
            }
        }
        var pending = Pending(context.Board, ops);
        if (pending.Count == 0)
            return new { status = "noop", path = context.Path, operations = ops.Length, output_sha256 = PcbTopologyActions.Hash(context.Path) };
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                var placement = layers.ToDictionary(value => value.Name, value => value.Placement, StringComparer.OrdinalIgnoreCase);
                foreach (var op in pending)
                    Change(context, layers, op, placement);
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var replan = Pending(reopened, ops);
            if (replan.Count != 0 || fault == "readback")
                throw new ApiException(500, "EMBEDDED_APPLY_READBACK_MISMATCH", "Reopened board does not match the applied operations.", new { pending = replan.Select(value => value.Kind + ":" + value.Layer).ToArray(), forced = fault == "readback" });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = PcbTopologyActions.Hash(backup),
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                applied = pending.Select(value => new { op = value.Kind, layer = value.Layer, designator = value.Designator }).ToArray(),
                replan = Array.Empty<object>()
            };
        }
        catch (Exception error)
        {
            var mismatch = error is ApiException { Code: "EMBEDDED_APPLY_READBACK_MISMATCH" };
            try { PcbTopologyActions.Rollback(client, context.Path, backup, error, mismatch ? "EMBEDDED_APPLY_READBACK_MISMATCH" : "EMBEDDED_APPLY_ROLLED_BACK"); }
            catch (ApiException rolled) when (mismatch && rolled.Code == "EMBEDDED_APPLY_READBACK_MISMATCH")
            { throw new ApiException(500, rolled.Code, rolled.Message, rolled.Details, error); }
            throw;
        }
    }

    const string None = "eComponentPlacement_None";
    internal sealed record Op(string Kind, string Layer, string? Placement, string? Designator, long HeightNm, long[][]? Points);
    sealed record SignalLayer(string Name, int Id, bool Inner, string Placement, PCB.IPCB_SignalLayer Native, PCB.IPCB_LayerObject_V7 Object);

    static Op[] Operations(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("operations", out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 64)
            throw new ApiException(400, "EMBEDDED_OPERATIONS_INVALID", "operations must be an array of 1..64 objects.");
        var ops = new List<Op>();
        foreach (var item in array.EnumerateArray())
        {
            var kind = item.ValueKind == JsonValueKind.Object ? JsonFields.String(item, "op") : null;
            switch (kind)
            {
                case "set_component_placement":
                    JsonFields.Only(item, "set_component_placement", "op", "layer", "placement");
                    var placement = JsonFields.String(item, "placement") switch
                    {
                        "None" => None, "BodyUp" => "eComponentPlacement_BodyUp", "BodyDown" => "eComponentPlacement_BodyDown",
                        _ => throw new ApiException(400, "EMBEDDED_PLACEMENT_INVALID", "placement is None, BodyUp or BodyDown.")
                    };
                    ops.Add(new Op(kind, Text(item, "layer"), placement, null, 0, null));
                    break;
                case "embed_component":
                    JsonFields.Only(item, "embed_component", "op", "layer", "designator");
                    ops.Add(new Op(kind, Text(item, "layer"), null, Text(item, "designator"), 0, null));
                    break;
                case "add_cavity":
                    JsonFields.Only(item, "add_cavity", "op", "layer", "points_mm", "height_mm");
                    if (!item.TryGetProperty("points_mm", out var points) || points.ValueKind != JsonValueKind.Array
                        || points.EnumerateArray().Any(point => point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2 || point.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.Number)))
                        throw new ApiException(422, "CAVITY_OUTLINE_INVALID", "points_mm is an array of [x, y] numbers.");
                    if (!item.TryGetProperty("height_mm", out var height) || height.ValueKind != JsonValueKind.Number)
                        throw new ApiException(422, "CAVITY_HEIGHT_INVALID", "height_mm is a number.");
                    ops.Add(new Op(kind, Text(item, "layer"), null, null, Nm(height.GetDouble()),
                        points.EnumerateArray().Select(point => point.EnumerateArray().Select(value => Nm(value.GetDouble())).ToArray()).ToArray()));
                    break;
                default:
                    throw new ApiException(400, "EMBEDDED_OPERATIONS_INVALID", "op is set_component_placement, embed_component or add_cavity.");
            }
        }
        return ops.ToArray();
    }

    static string Text(JsonElement item, string name) => JsonFields.String(item, name) is { Length: > 0 } value ? value : throw new ApiException(400, "EMBEDDED_OPERATIONS_INVALID", name + " is required.");
    static long Nm(double mm) => (long)Math.Round(mm * 1_000_000.0);

    // The layer-stack iterator yields signal and internal-plane layers; Altium answers every `is` test with yes,
    // so planes are told apart by layer id before the signal-layer cast.
    static bool IsPlaneLayer(int id) => id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");

    static List<SignalLayer> SignalLayers(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var values = new List<(string Name, int Id, string Placement, PCB.IPCB_SignalLayer Native, PCB.IPCB_LayerObject_V7 Object)>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            if (!IsPlaneLayer((int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer)) && layer is PCB.IPCB_SignalLayer signalLayer && layer is PCB.IPCB_LayerObject named)
                values.Add((named.GetState_LayerName() ?? "", (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer), PCB.IPCB_SignalLayerHelper.GetState_ComponentPlacement(signalLayer).ToString(), signalLayer, layer));
        return values.Select((value, index) => new SignalLayer(value.Name, value.Id, index > 0 && index < values.Count - 1, value.Placement, value.Native, value.Object)).ToList();
    }

    static SignalLayer InnerLayer(List<SignalLayer> layers, string name)
    {
        var layer = layers.FirstOrDefault(value => string.Equals(value.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(422, "EMBEDDED_LAYER_NOT_SIGNAL", name, new { layer = name, signal_layers = layers.Select(value => value.Name).ToArray() });
        return layer.Inner ? layer : throw new ApiException(422, "EMBEDDED_LAYER_NOT_INNER", name, new { layer = name });
    }

    static PCB.IPCB_Component[] Components(PCB.IPCB_Board board)
    {
        var componentKind = (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject");
        return ConnectivityActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == componentKind).Cast<PCB.IPCB_Component>().ToArray();
    }

    static PCB.IPCB_Component Resolve(PCB.IPCB_Component[] components, string designator)
    {
        var found = components.Where(value => string.Equals(Designator(value), designator, StringComparison.Ordinal)).ToArray();
        return found.Length switch
        {
            0 => throw new ApiException(404, "EMBEDDED_COMPONENT_NOT_FOUND", designator, new { designator }),
            1 => found[0],
            _ => throw new ApiException(409, "EMBEDDED_COMPONENT_AMBIGUOUS", designator, new { designator, count = found.Length })
        };
    }

    /// <summary>Thickest dielectric next to the layer (its own and the one of the signal layer above), nanometres; 0 = unknown.</summary>
    static long AdjacentDielectric(PCB.IPCB_Board board, string name)
    {
        var layers = SignalLayers(board);
        var index = layers.FindIndex(value => string.Equals(value.Name, name, StringComparison.OrdinalIgnoreCase));
        long Height(SignalLayer layer) => PCB.IPCB_LayerObject_V7Helper.Dielectric(layer.Object) is { } dielectric ? NativeUnits.CoordToNanometers(dielectric.GetState_DielectricHeight()) : 0;
        return Math.Max(Height(layers[index]), index > 0 ? Height(layers[index - 1]) : 0);
    }

    /// <summary>Null when the outline is a simple polygon of at least 3 points with non-zero area.</summary>
    internal static string? OutlineProblem(long[][] points)
    {
        if (points.Length < 3)
            return "an outline needs at least 3 points";
        double area = 0;
        for (var i = 0; i < points.Length; i++)
        {
            var j = (i + 1) % points.Length;
            area += (double)points[i][0] * points[j][1] - (double)points[j][0] * points[i][1];
        }
        if (Math.Abs(area) < 1.0)
            return "the outline has zero area";
        for (var i = 0; i < points.Length; i++)
            for (var k = i + 1; k < points.Length; k++)
            {
                var i2 = (i + 1) % points.Length;
                var k2 = (k + 1) % points.Length;
                if (i2 == k || k2 == i)
                    continue;
                if (Crosses(points[i], points[i2], points[k], points[k2]))
                    return "the outline crosses itself";
            }
        return null;
    }

    static bool Crosses(long[] a, long[] b, long[] c, long[] d)
    {
        static int Side(long[] p, long[] q, long[] r) => Math.Sign((double)(q[0] - p[0]) * (r[1] - p[1]) - (double)(q[1] - p[1]) * (r[0] - p[0]));
        return Side(a, b, c) * Side(a, b, d) <= 0 && Side(c, d, a) * Side(c, d, b) <= 0;
    }

    /// <summary>The operations the board does not satisfy yet (in order); empty after a correct apply.</summary>
    static List<Op> Pending(PCB.IPCB_Board board, Op[] ops)
    {
        var layers = SignalLayers(board);
        var components = Components(board);
        var regionKind = (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject");
        var cavity = (int)AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_Cavity");
        var cavities = ConnectivityActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == regionKind).Cast<PCB.IPCB_Region>()
            .Where(value => (int)value.Internal_GetState_Kind() == cavity).ToArray();
        var pending = new List<Op>();
        foreach (var op in ops)
        {
            var layer = layers.First(value => string.Equals(value.Name, op.Layer, StringComparison.OrdinalIgnoreCase));
            var done = op.Kind switch
            {
                "set_component_placement" => layer.Placement == op.Placement,
                "embed_component" => string.Equals(RoomActions.LayerName(board, Resolve(components, op.Designator!)), layer.Name, StringComparison.OrdinalIgnoreCase),
                _ => cavities.Any(region => CavityMatches(board, region, layer.Name, op))
            };
            if (!done)
                pending.Add(op);
        }
        return pending;
    }

    static bool CavityMatches(PCB.IPCB_Board board, PCB.IPCB_Region region, string layer, Op op)
    {
        if (!string.Equals(RoomActions.LayerName(board, region), layer, StringComparison.OrdinalIgnoreCase)
            || Math.Abs(NativeUnits.CoordToNanometers(region.GetState_CavityHeight()) - op.HeightNm) > 10)
            return false;
        var contour = PCB.IPCB_RegionHelper.GetMainContour(region);
        if (contour is null || contour.GetState_Count() != op.Points!.Length)
            return false;
        var actual = Enumerable.Range(0, contour.GetState_Count()).Select(index => new[] { NativeUnits.CoordToNanometers(contour.GetState_PointX(index)), NativeUnits.CoordToNanometers(contour.GetState_PointY(index)) }).ToArray();
        return op.Points.All(point => actual.Any(value => Math.Abs(value[0] - point[0]) <= 10 && Math.Abs(value[1] - point[1]) <= 10));
    }

    /// <summary>Applies one op. <paramref name="placement"/> is the running per-layer placement of this call: a
    /// set_component_placement updates it, so a later embed_component flips by the planned placement, not the old one.</summary>
    static void Change(PcbTopologyActions.Context context, List<SignalLayer> layers, Op op, Dictionary<string, string> placement)
    {
        var layer = layers.First(value => string.Equals(value.Name, op.Layer, StringComparison.OrdinalIgnoreCase));
        switch (op.Kind)
        {
            case "set_component_placement":
                PCB.IPCB_SignalLayerHelper.SetState_ComponentPlacement(layer.Native, op.Placement switch
                {
                    "eComponentPlacement_BodyUp" => AltiumEnum.Value<PCB.TComponentPlacementType>("eComponentPlacement_BodyUp"),
                    "eComponentPlacement_BodyDown" => AltiumEnum.Value<PCB.TComponentPlacementType>("eComponentPlacement_BodyDown"),
                    _ => AltiumEnum.Value<PCB.TComponentPlacementType>("eComponentPlacement_None")
                });
                placement[layer.Name] = op.Placement!;
                break;
            case "embed_component":
            {
                var component = Resolve(Components(context.Board), op.Designator!);
                var current = RoomActions.LayerName(context.Board, component) ?? "";
                var from = layers.FirstOrDefault(value => string.Equals(value.Name, current, StringComparison.OrdinalIgnoreCase));
                var target = SidePlacement(layers, layer, placement);
                if (from is not null && SidePlacement(layers, from, placement) != target)
                    component.FlipComponent();
                ((PCB.IPCB_Primitive)component).SetState_Layer(layer.Id);
                break;
            }
            default:
            {
                var region = (PCB.IPCB_Region)(PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(context.Server, AltiumEnum.Value<PCB.TObjectId>("eRegionObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default"))
                    ?? throw new ApiException(422, "CAVITY_CREATE_FAILED", op.Layer));
                var contour = PCB.IPCB_ServerInterfaceHelper.PCBContourFactory(context.Server) ?? throw new ApiException(422, "CONTOUR_CREATE_FAILED", "cavity");
                foreach (var point in op.Points!)
                    contour.AddPoint(NativeUnits.NanometersToCoord(point[0]), NativeUnits.NanometersToCoord(point[1]));
                PCB.IPCB_RegionHelper.SetOutlineContour(region, contour);
                PCB.IPCB_RegionHelper.SetState_Kind(region, AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_Cavity"));
                ((PCB.IPCB_Primitive)region).SetState_Layer(layer.Id);
                region.SetState_CavityHeight(NativeUnits.NanometersToCoord(op.HeightNm));
                context.Board.AddPCBObject(region);
                break;
            }
        }
    }

    /// <summary>BodyUp for the top layer, BodyDown for the bottom layer, else the inner layer's planned placement.</summary>
    static string SidePlacement(List<SignalLayer> layers, SignalLayer layer, Dictionary<string, string> placement) =>
        layer == layers[0] ? "eComponentPlacement_BodyUp" : layer == layers[^1] ? "eComponentPlacement_BodyDown" : placement[layer.Name];

    static string Designator(PCB.IPCB_Component component) =>
        PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";

    static void AddCavity(PCB.IPCB_Board board, PCB.IPCB_Region region, string? owner, string? ownerSource, Dictionary<string, object> cavities)
    {
        if ((int)region.Internal_GetState_Kind() != (int)AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_Cavity"))
            return;
        var id = region.GetState_UniqueId() ?? "";
        if (cavities.ContainsKey(id))
            return;
        cavities[id] = new
        {
            unique_id = id,
            owner_designator = owner,
            owner_source_designator = ownerSource,
            layer = RoomActions.LayerName(board, region),
            cavity_height_mm = NativeUnits.CoordToMillimeters(region.GetState_CavityHeight()),
            is_embedded_component_cavity = ((PCB.IPCB_Primitive2)region).GetState_IsEmbeddedComponentCavity()
        };
    }

    static List<PCB.IPCB_Primitive> Children(PCB.IPCB_Component component)
    {
        var group = (PCB.IPCB_Group)component;
        var values = new List<PCB.IPCB_Primitive>();
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "COMPONENT_ITERATOR_UNAVAILABLE", component.GetState_SourceDesignator() ?? "");
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                values.Add(value);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return values;
    }
}
