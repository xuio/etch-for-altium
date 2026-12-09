using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>Rigid-flex board regions (X01): split lines on the board outline, the board regions they cut, and the
/// layer sub-stack each region uses. Bending lines and rigid-flex mode stay in pcb.construction.apply.
/// Object API only: IPCB_BoardOutline split lines (regions rebuilt on reopen), IPCB_BoardRegion.SetState_LayerStack.</summary>
internal static partial class PcbHoleActions
{
    const long SplitToleranceNm = 1000;

    internal static object BoardRegionsInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.board_regions.inspect params", "path");
        var context = PcbTopologyActions.Open(client, parameters);
        return new
        {
            schema = "org.etch.pcb-board-regions",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            board_regions = RegionReport(context.Board),
            authority = "AD26 IPCB_BoardOutline split lines, IPCB_BoardRegionsManager regions (layer stack, priority, bending lines), IPCB_MasterLayerStack substacks"
        };
    }

    internal static object BoardRegionsPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.board_regions.plan params", "path", "split_lines", "regions", "layer_stacks");
        var context = PcbTopologyActions.Open(client, parameters);
        return PlanResult("org.etch.pcb-board-regions-plan", context.Path, ComputeRegions(context.Board, parameters), null);
    }

    internal static object BoardRegionsApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.board_regions.apply params", "path", "split_lines", "regions", "layer_stacks", "expected_sha256");
        return ApplyCore(client, parameters, "BOARD_REGIONS", ComputeRegions, (context, plan) => WriteRegions(context.Board, parameters, plan), RegionReport,
            "AD26 IPCB_BoardOutlineHelper.CreateSplitLine/DeleteSplitLine + outline BeginModify/EndModify/Validate (RebuildSplitBoardRegions only for a delete-all: it drops API split lines) + IPCB_MasterLayerStack.CreateSubstack/RemoveSubstack/EnableLayer/DisableLayer + IPCB_LayerStack.SetState_Name/SetState_IsFlex + IPCB_BoardEx2Helper.GetBoardRegionAtPoint + IPCB_BoardRegion.SetState_LayerStack; safe-save/close/reopen, re-plan to empty", reportOnMismatch: true);
    }

    sealed record SplitSpec(long[] From, long[] To);
    sealed record RegionSpec(long[] At, string Stack);
    sealed record StackSpec(string Name, bool? Flex, string[]? Layers);

    static Plan ComputeRegions(PCB.IPCB_Board board, JsonElement parameters)
    {
        var changes = new List<Change>();
        var blockers = new List<string>();
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board) ?? throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", "");
        var (splits, regions) = RegionSpecs(board, parameters);
        if (splits is not null)
        {
            var current = SplitLines(outline).Select(line => (From: Nm(line.From), To: Nm(line.To))).ToList();
            var deletes = current.Where(line => !splits.Any(spec => SameSplit(spec, line.From, line.To))).ToList();
            var creates = splits.Where(spec => !current.Any(line => SameSplit(spec, line.From, line.To))).ToList();
            foreach (var line in deletes)
                changes.Add(new("delete-split-line", "split@" + Mm(board, line.From) + ">" + Mm(board, line.To), new { }));
            foreach (var spec in creates)
                changes.Add(new("create-split-line", "split@" + Mm(board, spec.From) + ">" + Mm(board, spec.To), new { }));
            // A delete needs IPCB_Board.RebuildSplitBoardRegions to merge the cut regions (without it both regions stay after
            // the reopen), and that full rebuild drops every other split line, kept or new (live 2026-12-09: delete-all gives
            // 0 lines + 1 region; deleting 1 of 2 left 0 in memory and rolled back). So a delete must remove all lines.
            if (deletes.Count > 0 && splits.Length > 0)
                blockers.Add("deleting a split line rebuilds the board regions, which drops the other split lines: delete all (split_lines: []) first, then create the lines to keep in a second apply");
        }
        // Regions cut by a new split line exist only after the save/reopen, so a stack assignment in the same apply would
        // land on the parent region: split first, assign in a second apply.
        if (regions.Length > 0 && changes.Count > 0)
            blockers.Add("split lines change in this request: apply split_lines first, then regions in a second apply (new regions exist after the reopen)");
        var creating = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deleting = new HashSet<string>(StringComparer.Ordinal);
        if (StackSpecs(parameters) is { } stackSpecs)
            PlanStacks(board, stackSpecs, changes, blockers, creating, deleting);
        var stacks = Substacks(board);
        foreach (var spec in regions)
        {
            var target = "region@" + Mm(board, spec.At);
            // A new sub-stack gets its native identity on the save/reopen: create it first, assign regions in a second apply.
            if (creating.Contains(spec.Stack))
            {
                blockers.Add($"{target}: layer stack '{spec.Stack}' is created in this request: apply layer_stacks first, then regions in a second apply");
                continue;
            }
            var stack = stacks.FirstOrDefault(value => string.Equals(value.GetState_Name(), spec.Stack, StringComparison.OrdinalIgnoreCase) || string.Equals(value.ID(), spec.Stack, StringComparison.Ordinal));
            if (stack is null)
            {
                blockers.Add($"{target}: no layer stack '{spec.Stack}' (have: {string.Join(", ", stacks.Select(value => value.GetState_Name()))})");
                continue;
            }
            var region = RegionAt(board, spec.At);
            if (region is null)
            {
                // A pending split line may create the region; the parent region must still cover the point.
                blockers.Add(target + ": no board region at this point");
                continue;
            }
            if (deleting.Contains(stack.ID()))
            {
                blockers.Add($"{target}: layer stack '{spec.Stack}' is removed in this request");
                continue;
            }
            var currentStack = PCB.IPCB_BoardRegionHelper.GetState_LayerStack(region);
            if (currentStack?.ID() != stack.ID())
                changes.Add(new("assign-layer-stack", target, new { from = currentStack?.GetState_Name(), to = stack.GetState_Name() }));
        }
        return new(changes.ToArray(), blockers.ToArray());
    }

    static void WriteRegions(PCB.IPCB_Board board, JsonElement parameters, Plan plan)
    {
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board) ?? throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", "");
        var (splits, regions) = RegionSpecs(board, parameters);
        if (splits is not null && plan.Changes.Any(change => change.Op.EndsWith("-split-line", StringComparison.Ordinal)))
        {
            // Split lines are not primitives (no factory, no AddPCBObject): the owning outline primitive carries the modify
            // notifications. No IPCB_Board.RebuildSplitBoardRegions here: its full rebuild drops a split line created through
            // the API (live 2026-12-09: 1 line after create/EndModify/Validate, 0 after the rebuild). The board regions are
            // rebuilt from the saved split lines when the board is reopened, which the safe-save/reopen readback checks.
            var deleted = 0;
            outline.BeginModify();
            try
            {
                foreach (var line in SplitLines(outline).Where(line => !splits.Any(spec => SameSplit(spec, Nm(line.From), Nm(line.To)))).ToList())
                {
                    PCB.IPCB_BoardOutlineHelper.DeleteSplitLine(outline, line.Line);
                    deleted++;
                }
                var current = SplitLines(outline).Select(line => (From: Nm(line.From), To: Nm(line.To))).ToList();
                foreach (var spec in splits.Where(spec => !current.Any(line => SameSplit(spec, line.From, line.To))))
                    if (PCB.IPCB_BoardOutlineHelper.CreateSplitLine(outline, Coord(spec.From), Coord(spec.To)) is null)
                        throw new ApiException(422, "SPLIT_LINE_CREATE_FAILED", "split@" + Mm(board, spec.From) + ">" + Mm(board, spec.To));
            }
            finally { outline.EndModify(); }
            outline.Validate();
            // Delete-all request (the plan refuses a delete that keeps or creates lines): the full rebuild merges the cut
            // regions; the in-memory check below still guards the line count.
            if (deleted > 0)
                board.RebuildSplitBoardRegions(true);
            var inMemory = SplitLines(outline).Count;
            if (inMemory != splits.Length)
                throw new ApiException(422, "SPLIT_LINE_NOT_IN_MEMORY", $"After the edit the outline has {inMemory} split lines, expected {splits.Length}.");
        }
        if (StackSpecs(parameters) is { } stackSpecs)
            WriteStacks(board, stackSpecs, plan);
        var stacks = Substacks(board);
        foreach (var spec in regions)
        {
            var stack = stacks.First(value => string.Equals(value.GetState_Name(), spec.Stack, StringComparison.OrdinalIgnoreCase) || string.Equals(value.ID(), spec.Stack, StringComparison.Ordinal));
            var region = RegionAt(board, spec.At) ?? throw new ApiException(422, "BOARD_REGION_NOT_FOUND", "region@" + Mm(board, spec.At));
            if (PCB.IPCB_BoardRegionHelper.GetState_LayerStack(region)?.ID() != stack.ID())
                region.SetState_LayerStack(stack);
        }
    }

    /// <summary>layer_stacks is the full desired set of sub-stacks, matched by name (a rename is a remove + create). The
    /// first (main) sub-stack and sub-stacks still used by a board region are never removed.</summary>
    static void PlanStacks(PCB.IPCB_Board board, StackSpec[] specs, List<Change> changes, List<string> blockers, HashSet<string> creating, HashSet<string> deleting)
    {
        var layerNames = StackLayers(Master(board)).Select(layer => layer.Name).ToList();
        var existing = Substacks(board);
        foreach (var name in specs.GroupBy(spec => spec.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).Select(group => group.Key))
            blockers.Add($"layer stack '{name}' is listed more than once");
        foreach (var spec in specs)
        {
            var target = "stack:" + spec.Name;
            var unknown = spec.Layers?.Where(layer => !layerNames.Contains(layer, StringComparer.OrdinalIgnoreCase)).ToArray() ?? [];
            if (unknown.Length > 0)
            {
                blockers.Add($"{target}: unknown layers {string.Join(", ", unknown)} (master stack: {string.Join(", ", layerNames)})");
                continue;
            }
            if (spec.Layers is { Length: 0 })
            {
                blockers.Add(target + ": a layer stack needs at least one layer");
                continue;
            }
            var stack = existing.FirstOrDefault(value => string.Equals(value.GetState_Name(), spec.Name, StringComparison.OrdinalIgnoreCase));
            if (stack is null)
            {
                creating.Add(spec.Name);
                changes.Add(new("create-layer-stack", target, new { flex = spec.Flex, layers = spec.Layers }));
                continue;
            }
            if (spec.Flex is { } flex && stack.GetState_IsFlex() != flex)
                changes.Add(new("set-layer-stack-flex", target, new { from = !flex, to = flex }));
            if (spec.Layers is { } wanted)
            {
                var have = StackLayers(stack).Select(layer => layer.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var enable = layerNames.Where(name => wanted.Contains(name, StringComparer.OrdinalIgnoreCase) && !have.Contains(name)).ToArray();
                var disable = layerNames.Where(name => !wanted.Contains(name, StringComparer.OrdinalIgnoreCase) && have.Contains(name)).ToArray();
                if (enable.Length + disable.Length > 0)
                    changes.Add(new("set-layer-stack-layers", target, new { enable, disable }));
            }
        }
        for (var i = 0; i < existing.Count; i++)
        {
            var stack = existing[i];
            if (specs.Any(spec => string.Equals(spec.Name, stack.GetState_Name(), StringComparison.OrdinalIgnoreCase)))
                continue;
            var target = "stack:" + stack.GetState_Name();
            if (i == 0)
            {
                blockers.Add(target + ": the first (main) layer stack cannot be removed; list it in layer_stacks");
                continue;
            }
            var users = RegionsUsing(board, stack);
            if (users.Length > 0)
            {
                blockers.Add($"{target}: used by board regions {string.Join(", ", users)}; assign them another layer stack first");
                continue;
            }
            deleting.Add(stack.ID());
            changes.Add(new("delete-layer-stack", target, new { }));
        }
    }

    static void WriteStacks(PCB.IPCB_Board board, StackSpec[] specs, Plan plan)
    {
        if (!plan.Changes.Any(change => change.Target.StartsWith("stack:", StringComparison.Ordinal)))
            return;
        var master = Master(board);
        var masterLayers = StackLayers(master);
        foreach (var change in plan.Changes.Where(change => change.Op == "delete-layer-stack"))
        {
            var name = change.Target["stack:".Length..];
            var stack = Substacks(board).FirstOrDefault(value => string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ApiException(422, "LAYER_STACK_NOT_FOUND", name);
            if (!PCB.IPCB_MasterLayerStackHelper.RemoveSubstack(master, stack))
                throw new ApiException(422, "LAYER_STACK_REMOVE_FAILED", name);
        }
        foreach (var spec in specs)
        {
            var stack = Substacks(board).FirstOrDefault(value => string.Equals(value.GetState_Name(), spec.Name, StringComparison.OrdinalIgnoreCase));
            if (stack is null)
            {
                stack = PCB.IPCB_MasterLayerStackHelper.CreateSubstack(master) ?? throw new ApiException(422, "LAYER_STACK_CREATE_FAILED", spec.Name);
                stack.SetState_Name(spec.Name);
            }
            if (spec.Flex is { } flex && stack.GetState_IsFlex() != flex)
                stack.SetState_IsFlex(flex);
            if (spec.Layers is not { } wanted)
                continue;
            var have = StackLayers(stack).Select(layer => layer.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (layer, name) in masterLayers)
            {
                var want = wanted.Contains(name, StringComparer.OrdinalIgnoreCase);
                if (want && !have.Contains(name))
                    PCB.IPCB_MasterLayerStackHelper.EnableLayer(master, stack, layer);
                else if (!want && have.Contains(name))
                    PCB.IPCB_MasterLayerStackHelper.DisableLayer(master, stack, layer);
            }
            var after = StackLayers(stack).Select(layer => layer.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!after.SetEquals(wanted))
                throw new ApiException(422, "LAYER_STACK_LAYERS_NOT_APPLIED", $"stack:{spec.Name} has [{string.Join(", ", after)}] after the edit, expected [{string.Join(", ", wanted)}].");
        }
    }

    static PCB.IPCB_MasterLayerStack Master(PCB.IPCB_Board board) =>
        PCB.IPCB_BoardHelper.GetState_MasterStack(board) ?? throw new ApiException(422, "MASTER_STACK_UNAVAILABLE", "");

    /// <summary>Physical layers (copper, dielectric, mask, overlay) of a stack in stack order; bounded walk.</summary>
    static List<(PCB.IPCB_LayerObject Layer, string Name)> StackLayers(PCB.IPCB_LayerStackBase stack)
    {
        var result = new List<(PCB.IPCB_LayerObject, string)>();
        var physical = AltiumEnum.Value<PCB.TLayerClassID>("eLayerClass_Physical");
        for (var layer = PCB.IPCB_LayerStackBaseHelper.First(stack, physical); layer is not null && result.Count < 512;
             layer = PCB.IPCB_LayerStackBaseHelper.Next(stack, physical, layer))
            result.Add((layer, layer.GetState_LayerName()));
        return result;
    }

    static string[] RegionsUsing(PCB.IPCB_Board board, PCB.IPCB_LayerStack stack)
    {
        var manager = PCB.IPCB_BoardExHelper.GetState_BoardRegionManager((PCB.IPCB_BoardEx)(object)board);
        var users = new List<string>();
        for (var i = 0; manager is not null && i < manager.GetProperty_BoardRegionCount(); i++)
            if (PCB.IPCB_BoardRegionsManagerHelper.GetProperty_BoardRegion(manager, i) is { } region && PCB.IPCB_BoardRegionHelper.GetState_LayerStack(region)?.ID() == stack.ID())
                users.Add(region.GetState_Name());
        return [.. users];
    }

    static StackSpec[]? StackSpecs(JsonElement parameters) =>
        parameters.TryGetProperty("layer_stacks", out _)
            ? PcbTopologyActions.Array(parameters, "layer_stacks").Select(spec =>
            {
                JsonFields.Only(spec, "layer stack", "name", "flex", "layers");
                var name = JsonFields.String(spec, "name") ?? throw new ApiException(400, "LAYER_STACK_NAME_REQUIRED", "layer stack needs name");
                bool? flex = spec.TryGetProperty("flex", out var f) ? f.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw new ApiException(400, "FIELD_INVALID", "layer stack flex must be a boolean")
                } : null;
                string[]? layers = spec.TryGetProperty("layers", out var l)
                    ? l.ValueKind == JsonValueKind.Array && l.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        ? l.EnumerateArray().Select(item => item.GetString()!).ToArray()
                        : throw new ApiException(400, "FIELD_INVALID", "layer stack layers must be an array of layer names")
                    : null;
                return new StackSpec(name, flex, layers);
            }).ToArray()
            : null;

    static (SplitSpec[]? Splits, RegionSpec[] Regions) RegionSpecs(PCB.IPCB_Board board, JsonElement parameters)
    {
        SplitSpec[]? splits = null;
        if (parameters.TryGetProperty("split_lines", out _))
            splits = PcbTopologyActions.Array(parameters, "split_lines").Select(spec =>
            {
                JsonFields.Only(spec, "split line", "from_mm", "to_mm");
                return new SplitSpec(PointMm(board, spec, "from_mm"), PointMm(board, spec, "to_mm"));
            }).ToArray();
        var regions = parameters.TryGetProperty("regions", out _)
            ? PcbTopologyActions.Array(parameters, "regions").Select(spec =>
            {
                JsonFields.Only(spec, "board region", "at_mm", "layer_stack");
                return new RegionSpec(AtMm(board, spec) ?? throw new ApiException(400, "POINT_REQUIRED", "board region needs at_mm"),
                    JsonFields.String(spec, "layer_stack") ?? throw new ApiException(400, "LAYER_STACK_REQUIRED", "board region needs layer_stack"));
            }).ToArray()
            : [];
        if (splits is null && regions.Length == 0 && !parameters.TryGetProperty("layer_stacks", out _))
            throw new ApiException(400, "BOARD_REGIONS_EMPTY_REQUEST", "Give split_lines (the full desired set), layer_stacks (the full desired set of sub-stacks) and/or regions.");
        return (splits, regions);
    }

    static long[] PointMm(PCB.IPCB_Board board, JsonElement spec, string name)
    {
        var point = JsonFields.Numbers(spec, name, 2, 2, "POINT_INVALID") ?? throw new ApiException(400, "POINT_REQUIRED", name);
        var origin = RoomActions.BoardOriginNm(board);
        return [(long)Math.Round(point[0] * 1_000_000) + origin[0], (long)Math.Round(point[1] * 1_000_000) + origin[1]];
    }

    static bool SameSplit(SplitSpec spec, long[] from, long[] to) =>
        (Close(spec.From, from) && Close(spec.To, to)) || (Close(spec.From, to) && Close(spec.To, from));

    static bool Close(long[] a, long[] b) => Math.Abs(a[0] - b[0]) <= SplitToleranceNm && Math.Abs(a[1] - b[1]) <= SplitToleranceNm;

    static long[] Nm(PCB.CoordPoint point) => [NativeUnits.CoordToNanometers(point.X), NativeUnits.CoordToNanometers(point.Y)];

    static PCB.CoordPoint Coord(long[] nm) => new() { X = NativeUnits.NanometersToCoord(nm[0]), Y = NativeUnits.NanometersToCoord(nm[1]) };

    static string Mm(PCB.IPCB_Board board, long[] nm) => BoardMm(board, NativeUnits.NanometersToCoord(nm[0]), NativeUnits.NanometersToCoord(nm[1]));

    static List<(PCB.IPCB_SplitBoardRegionLine Line, PCB.CoordPoint From, PCB.CoordPoint To)> SplitLines(PCB.IPCB_BoardOutline outline)
    {
        var result = new List<(PCB.IPCB_SplitBoardRegionLine, PCB.CoordPoint, PCB.CoordPoint)>();
        for (var i = 0; i < outline.GetState_SplitLineCount(); i++)
            if (PCB.IPCB_BoardOutlineHelper.GetState_SplitLine(outline, i) is { } line)
                result.Add((line, PCB.IPCB_SplitBoardRegionLineHelper.GetState_FromPoint(line), PCB.IPCB_SplitBoardRegionLineHelper.GetState_ToPoint(line)));
        return result;
    }

    static List<PCB.IPCB_LayerStack> Substacks(PCB.IPCB_Board board)
    {
        var master = PCB.IPCB_BoardHelper.GetState_MasterStack(board) ?? throw new ApiException(422, "MASTER_STACK_UNAVAILABLE", "");
        var result = new List<PCB.IPCB_LayerStack>();
        for (var i = 0; i < master.SubstackCount(); i++)
            if (PCB.IPCB_MasterLayerStackHelper.GetState_Substacks(master, i) is { } stack)
                result.Add(stack);
        return result;
    }

    static PCB.IPCB_BoardRegion? RegionAt(PCB.IPCB_Board board, long[] at) =>
        PCB.IPCB_BoardEx2Helper.GetBoardRegionAtPoint((PCB.IPCB_BoardEx2)(object)board, NativeUnits.NanometersToCoord(at[0]), NativeUnits.NanometersToCoord(at[1]));

    static object RegionReport(PCB.IPCB_Board board)
    {
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        var manager = PCB.IPCB_BoardExHelper.GetState_BoardRegionManager((PCB.IPCB_BoardEx)(object)board);
        var regions = new List<object>();
        for (var i = 0; manager is not null && i < manager.GetProperty_BoardRegionCount(); i++)
        {
            var region = PCB.IPCB_BoardRegionsManagerHelper.GetProperty_BoardRegion(manager, i);
            if (region is null)
                continue;
            var stack = PCB.IPCB_BoardRegionHelper.GetState_LayerStack(region);
            regions.Add(new
            {
                name = region.GetState_Name(),
                layer_stack = stack?.GetState_Name(),
                flex = stack?.GetState_IsFlex(),
                priority = region.GetState_Priority(),
                locked_3d = region.GetState_Locked3D(),
                bending_lines = region.GetState_BendingLinesCount()
            });
        }
        return new
        {
            rigid_flex_advanced = ((PCB.IPCB_BoardEx2)(object)board).GetState_RigidFlexAdvanced(),
            layer_stacks = Substacks(board).Select(stack => new { name = stack.GetState_Name(), id = stack.ID(), flex = stack.GetState_IsFlex(), layers = StackLayers(stack).Select(layer => layer.Name).ToArray() }).ToArray(),
            regions = regions.ToArray(),
            split_lines = outline is null ? Array.Empty<object>() : SplitLines(outline).Select(line => (object)new { from_mm = Mm(board, Nm(line.From)), to_mm = Mm(board, Nm(line.To)) }).ToArray(),
            outline_bending_lines = outline?.GetState_BendingLinesCount() ?? 0
        };
    }
}
