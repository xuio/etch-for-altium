using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Opt-in DFM copper fixes through public routes. <c>pcb.dfm_fix.plan</c> reads the board (typed primitives, dominant
/// unary rules for annular ring / acute angle / via style, dominant pair clearance rules) into a snapshot and lets
/// <see cref="DfmFixCore"/> plan the safe fixes. <c>pcb.dfm_fix.apply</c> never runs by default: it needs
/// allow_copper_changes=true, the reviewed plan hash and the file hash, re-plans, writes only the selected fixes with
/// typed setters, re-checks every new piece of copper with the native clearance rule (ActualCheck) before saving, then
/// saves, reopens and re-plans (fixed findings gone, no new findings), else restores the backup.
/// </summary>
internal static class PcbDfmFixActions
{
    internal const string PlanAction = "pcb.dfm_fix.plan";
    internal const string ApplyAction = "pcb.dfm_fix.apply";
    const string Authority = "typed IPCB_Via/IPCB_Track/IPCB_Pad/IPCB_Region state; IPCB_Board.Internal_FindDominantRuleForObject (MinimumAnnularRing, AcuteAngle, RoutingViaStyle) and Internal_FindDominantRuleForObjectPair (Clearance) with CheckUnaryScope/CheckBinaryScope";

    sealed class Snap
    {
        public JsonObject Json = new();
        public Dictionary<string, PCB.IPCB_Primitive> ById = new(StringComparer.Ordinal);
        public List<(string Id, PCB.IPCB_Primitive Primitive, string? Net, long[] Box)> Copper = [];
        public double MaxGapNm;
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, PlanAction + " params", "path");
        var context = PcbTopologyActions.Open(client, parameters);
        var plan = DfmFixCore.Plan(Snapshot(context.Board).Json);
        plan["path"] = context.Path;
        plan["sha256"] = PcbTopologyActions.Hash(context.Path);
        plan["apply"] = "Opt-in: review the fixes, then pcb.dfm_fix.apply with allow_copper_changes=true, expected_sha256, expected_plan_sha256 and optionally fixes=[ids].";
        plan["authority"] = Authority;
        return plan;
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, ApplyAction + " params", "path", "expected_sha256", "expected_plan_sha256", "allow_copper_changes", "fixes");
        bool? allow = parameters.TryGetProperty("allow_copper_changes", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : null;
        if (allow != true)
            throw new ApiException(400, "DFM_FIX_OPT_IN_REQUIRED", "DFM copper fixes are opt-in: pass allow_copper_changes=true after reviewing pcb.dfm_fix.plan.");
        string[]? selected = null;
        if (parameters.TryGetProperty("fixes", out var list) && list.ValueKind != JsonValueKind.Null)
            selected = list.ValueKind == JsonValueKind.Array && list.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String)
                ? list.EnumerateArray().Select(v => v.GetString()!).ToArray()
                : throw new ApiException(400, "FIELD_INVALID", "fixes must be an array of fix ids from pcb.dfm_fix.plan.");
        var context = PcbTopologyActions.Open(client, parameters, true);
        var inputSha = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, inputSha);
        var snap = Snapshot(context.Board);
        var plan = DfmFixCore.Plan(snap.Json);
        var gate = DfmFixCore.ApplyGate(allow, JsonFields.String(parameters, "expected_plan_sha256"), plan, selected);
        if (gate.Code is not null)
            throw new ApiException(gate.Status, gate.Code, gate.Message ?? gate.Code, new { plan_sha256 = plan["plan_sha256"]!.GetValue<string>() });
        var chosen = (plan["fixes"] as JsonArray)!.Select(n => (JsonObject)n!).Where(f => gate.Selected.Contains(f["id"]!.GetValue<string>())).ToArray();
        var findingsBefore = Findings(plan);
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            var created = new List<PCB.IPCB_Primitive>();
            context.Server.PreProcess();
            try
            {
                foreach (var fix in chosen)
                    created.Add(Write(context, snap, fix));
            }
            finally { context.Server.PostProcess(); }
            // Native DRC subset on the written geometry, before anything is saved: every new piece of copper against
            // all nearby copper with the dominant clearance rule (ActualCheck only where the rule is enabled and in scope).
            var clearance = AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance");
            foreach (var piece in created)
            {
                var box = Box(piece);
                foreach (var (otherId, other, _, otherBox) in snap.Copper)
                {
                    if (ReferenceEquals(other, piece) || !Near(box, otherBox, snap.MaxGapNm))
                        continue;
                    var check = GeometryDistanceActions.GatedActualCheck(context.Board, piece, other, clearance, "DFM_FIX_CHECK_MUTATED");
                    if (check.Violation is not null)
                        throw new ApiException(422, "DFM_FIX_NATIVE_CLEARANCE_FAILED", "A planned fix breaks the native clearance rule on the written geometry.",
                            new { obstacle = otherId, rule = check.Rule?.GetState_Name() });
                }
            }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var readback = DfmFixCore.Plan(Snapshot(reopened).Json);
            var findingsAfter = Findings(readback);
            var residual = gate.Selected.Where(findingsAfter.Contains).ToArray();
            var added = findingsAfter.Where(id => !findingsBefore.Contains(id)).ToArray();
            if (residual.Length > 0 || added.Length > 0)
                throw new ApiException(422, "DFM_FIX_READBACK_MISMATCH", "After save/reopen a fixed finding remains or a new finding appeared.", new { residual, added });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = inputSha,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                plan_sha256 = plan["plan_sha256"]!.GetValue<string>(),
                applied = chosen.Select(f => f["id"]!.GetValue<string>()).ToArray(),
                remaining = new { fixes = readback["fixes"], refused = readback["refused"], reported = readback["reported"] },
                authority = Authority + "; IPCB_Via.SetState_Size, IPCB_Track.SetState_X1/Y1/X2/Y2, PCBObjectFactory(eTrackObject) + AddPCBObject; IPCB_Rule.ActualCheck on new copper before save; save/close/reopen re-plan"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_DFM_FIX_ROLLED_BACK"); throw; }
    }

    static HashSet<string> Findings(JsonObject plan) =>
        new[] { "fixes", "refused", "reported" }.SelectMany(key => (plan[key] as JsonArray ?? []).Select(n => n!["id"]!.GetValue<string>())).ToHashSet(StringComparer.Ordinal);

    static PCB.IPCB_Primitive Write(PcbTopologyActions.Context context, Snap snap, JsonObject fix)
    {
        var target = (JsonObject)fix["object"]!;
        if (fix["rule"]!.GetValue<string>() == DfmFixCore.AnnularRing)
        {
            var via = (PCB.IPCB_Via)snap.ById[target["id"]!.GetValue<string>()];
            var nm = fix["after"]!["diameter_nm"]!.GetValue<long>();
            var coord = NativeUnits.NanometersToCoord(nm);
            if (NativeUnits.CoordToNanometers(coord) < nm)
                coord++;   // never below the rule minimum after rounding to the coordinate grid
            via.BeginModify();
            via.SetState_Size(coord);
            via.EndModify();
            ((PCB.IPCB_Primitive)via).GraphicallyInvalidate();
            return via;
        }
        var after = (JsonObject)fix["after"]!;
        PCB.IPCB_Track? first = null;
        foreach (var moved in (after["tracks"] as JsonArray)!.Select(n => (JsonObject)n!))
        {
            var track = (PCB.IPCB_Track)snap.ById[moved["id"]!.GetValue<string>()];
            first ??= track;
            var point = moved[moved["moved_end"]!.GetValue<string>() == "start" ? "start_nm" : "end_nm"]!.AsArray();
            track.BeginModify();
            if (moved["moved_end"]!.GetValue<string>() == "start")
            {
                track.SetState_X1(NativeUnits.NanometersToCoord(point[0]!.GetValue<long>()));
                track.SetState_Y1(NativeUnits.NanometersToCoord(point[1]!.GetValue<long>()));
            }
            else
            {
                track.SetState_X2(NativeUnits.NanometersToCoord(point[0]!.GetValue<long>()));
                track.SetState_Y2(NativeUnits.NanometersToCoord(point[1]!.GetValue<long>()));
            }
            track.EndModify();
            ((PCB.IPCB_Primitive)track).GraphicallyInvalidate();
        }
        var add = (JsonObject)after["add_track"]!;
        var primitive = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(context.Server, AltiumEnum.Value<PCB.TObjectId>("eTrackObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default"))
            ?? throw new ApiException(422, "DFM_FIX_TRACK_CREATE_FAILED", fix["id"]!.GetValue<string>());
        RoomActions.SetLayer(context.Board, primitive, add["layer"]!.GetValue<string>());
        var chamfer = (PCB.IPCB_Track)primitive;
        var start = add["start_nm"]!.AsArray();
        var end = add["end_nm"]!.AsArray();
        chamfer.SetState_X1(NativeUnits.NanometersToCoord(start[0]!.GetValue<long>()));
        chamfer.SetState_Y1(NativeUnits.NanometersToCoord(start[1]!.GetValue<long>()));
        chamfer.SetState_X2(NativeUnits.NanometersToCoord(end[0]!.GetValue<long>()));
        chamfer.SetState_Y2(NativeUnits.NanometersToCoord(end[1]!.GetValue<long>()));
        chamfer.SetState_Width(NativeUnits.NanometersToCoord(add["width_nm"]!.GetValue<long>()));
        if (((PCB.IPCB_Primitive)first!).Internal_GetState_Net() is { } net)
            primitive.SetState_Net((PCB.IPCB_Net)net);
        context.Board.AddPCBObject(primitive);
        primitive.GraphicallyInvalidate();
        return primitive;
    }

    // ------------------------------------------------------------------ snapshot

    static Snap Snapshot(PCB.IPCB_Board board)
    {
        var snap = new Snap();
        var signal = PcbCopperActions.Stack(board).Where(l => l.Kind == "signal").Select(l => l.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ringKind = AltiumEnum.Value<PCB.TRuleKind>("eRule_MinimumAnnularRing");
        var angleKind = AltiumEnum.Value<PCB.TRuleKind>("eRule_AcuteAngle");
        var viaStyleKind = AltiumEnum.Value<PCB.TRuleKind>("eRule_RoutingViaStyle");
        var clearanceKind = AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance");
        snap.MaxGapNm = PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("eRuleObject")).Cast<PCB.IPCB_Rule>()
            .Where(r => PCB.IPCB_RuleHelper.GetState_RuleKind(r) == clearanceKind && r.GetState_DRCEnabled())
            .Select(r => (double)NativeUnits.CoordToNanometers(((PCB.IPCB_ClearanceConstraint)r).GetState_Gap())).DefaultIfEmpty(0).Max();
        var vias = new JsonArray();
        var tracks = new JsonArray();
        var pads = new JsonArray();
        var copper = new JsonArray();
        var candidates = new List<(string Id, PCB.IPCB_Primitive Primitive, string? Net, long[] Box, double Grow)>();
        string Id(PCB.IPCB_Primitive p)
        {
            var id = p.GetState_UniqueId() is { Length: > 0 } uid ? uid : RoomActions.StableId(p) ?? "object";
            var unique = id;
            for (var n = 2; snap.ById.ContainsKey(unique); n++)
                unique = id + "#" + n;
            snap.ById[unique] = p;
            return unique;
        }
        void AddCopper(string id, PCB.IPCB_Primitive p, string? net, JsonObject shape)
        {
            shape["id"] = id;
            shape["net"] = net;
            copper.Add(shape);
            snap.Copper.Add((id, p, net, Box(p)));
        }
        JsonArray Layers(string? layer) => layer is null ? [] : string.Equals(layer, "Multi-Layer", StringComparison.OrdinalIgnoreCase) ? ["*"] : signal.Contains(layer) ? [layer] : [];

        foreach (var p in Kind(board, AltiumEnum.Value<PCB.TObjectId>("eViaObject")))
        {
            var via = (PCB.IPCB_Via)p;
            var id = Id(p);
            var net = RoomActions.NetName(p);
            var layers = PcbCopperActions.ViaLayerNames(board, via) ?? [];
            var diameter = Nm(via.GetState_Size());
            var hole = Nm(via.GetState_HoleSize());
            var ring = Unary(board, p, ringKind);
            var style = Unary(board, p, viaStyleKind);
            var row = new JsonObject
            {
                ["id"] = id, ["net"] = net, ["x"] = Nm(via.GetState_XLocation()), ["y"] = Nm(via.GetState_YLocation()),
                ["diameter"] = diameter, ["hole"] = hole, ["layers"] = new JsonArray(layers.Select(l => (JsonNode?)l).ToArray()),
                ["simple_stack"] = (int)via.Internal_GetState_Mode() == (int)AltiumEnum.Value<PCB.TPadMode>("ePadMode_Simple"),
                ["locked"] = !p.GetState_Moveable(),
                ["min_ring"] = ring is null ? null : Nm(((PCB.IPCB_MinimumAnnularRing)ring).GetState_Minimum()),
                ["ring_rule"] = ring?.GetState_Name(),
                ["max_diameter"] = style is null ? null : Nm(((PCB.IPCB_RoutingViaStyleRule)style).GetState_MaxWidth())
            };
            vias.Add(row);
            AddCopper(id, p, net, new JsonObject { ["layers"] = new JsonArray(layers.Select(l => (JsonNode?)l).ToArray()), ["shape"] = "circle", ["x"] = row["x"]!.DeepClone(), ["y"] = row["y"]!.DeepClone(), ["r"] = diameter / 2.0 });
            if (row["min_ring"] is JsonValue min && (diameter - hole) / 2 < min.GetValue<long>())
                candidates.Add((id, p, net, Box(p), min.GetValue<long>() - (diameter - hole) / 2.0));
        }
        foreach (var p in Kind(board, AltiumEnum.Value<PCB.TObjectId>("eTrackObject")).Concat(PolygonChildren(board, AltiumEnum.Value<PCB.TObjectId>("eTrackObject"))).Distinct())
        {
            var track = (PCB.IPCB_Track)p;
            var id = Id(p);
            var net = RoomActions.NetName(p);
            var layer = RoomActions.LayerName(board, p);
            if (!signal.Contains(layer ?? ""))
                continue;
            var shape = new JsonObject
            {
                ["layers"] = new JsonArray(layer), ["shape"] = "capsule",
                ["x1"] = Nm(track.GetState_X1()), ["y1"] = Nm(track.GetState_Y1()), ["x2"] = Nm(track.GetState_X2()), ["y2"] = Nm(track.GetState_Y2()), ["width"] = Nm(track.GetState_Width())
            };
            AddCopper(id, p, net, shape);
            if (p.GetState_InPolygon() || PCB.IPCB_PrimitiveHelper.GetState_Component(p) is not null)
                continue;   // poured copper and footprint copper are never fix candidates
            var rule = Unary(board, p, angleKind);
            tracks.Add(new JsonObject
            {
                ["id"] = id, ["net"] = net, ["layer"] = layer,
                ["x1"] = shape["x1"]!.DeepClone(), ["y1"] = shape["y1"]!.DeepClone(), ["x2"] = shape["x2"]!.DeepClone(), ["y2"] = shape["y2"]!.DeepClone(), ["width"] = shape["width"]!.DeepClone(),
                ["locked"] = !p.GetState_Moveable(),
                ["min_angle"] = rule is null ? null : ((PCB.IPCB_AcuteAngle)rule).GetState_Minimum(),
                ["angle_rule"] = rule?.GetState_Name()
            });
            if (rule is not null)
                candidates.Add((id, p, net, Box(p), 0));
        }
        foreach (var p in Kind(board, AltiumEnum.Value<PCB.TObjectId>("ePadObject")))
        {
            var pad = (PCB.IPCB_Pad)p;
            var id = Id(p);
            var net = RoomActions.NetName(p);
            var layers = Layers(RoomActions.ContextLayerName(board, p));
            var simple = (int)pad.Internal_GetState_Mode() == (int)AltiumEnum.Value<PCB.TPadMode>("ePadMode_Simple");
            var round = simple && pad.GetState_TopXSize() == pad.GetState_TopYSize() && pad.Internal_GetState_TopShape().ToString() == "eRounded";
            AddCopper(id, p, net, round
                ? new JsonObject { ["layers"] = layers, ["shape"] = "circle", ["x"] = Nm(pad.GetState_XLocation()), ["y"] = Nm(pad.GetState_YLocation()), ["r"] = Nm(pad.GetState_TopXSize()) / 2.0 }
                : BoxShape(p, layers));
            // Plated holes only: a non-plated hole has no ring (Altium's DRC skips it too).
            if (simple && pad.GetState_HoleSize() > 0 && pad.GetState_Plated() && Unary(board, p, ringKind) is { } ring)
                pads.Add(new JsonObject
                {
                    ["id"] = id, ["net"] = net, ["pin"] = pad.GetState_Name(),
                    ["designator"] = PCB.IPCB_PrimitiveHelper.GetState_Component(p) is { } component ? component.GetState_SourceDesignator() : null,
                    ["size_min"] = Nm(Math.Min(pad.GetState_TopXSize(), pad.GetState_TopYSize())), ["hole"] = Nm(pad.GetState_HoleSize()),
                    ["min_ring"] = Nm(((PCB.IPCB_MinimumAnnularRing)ring).GetState_Minimum()), ["ring_rule"] = ring.GetState_Name()
                });
        }
        foreach (var p in Kind(board, AltiumEnum.Value<PCB.TObjectId>("eArcObject")).Concat(PolygonChildren(board, AltiumEnum.Value<PCB.TObjectId>("eArcObject"))).Concat(Kind(board, AltiumEnum.Value<PCB.TObjectId>("eFillObject"))).Distinct())
            if (Layers(RoomActions.ContextLayerName(board, p)) is { Count: > 0 } layers && !p.GetState_IsKeepout())
                AddCopper(Id(p), p, RoomActions.NetName(p), BoxShape(p, layers));
        foreach (var p in Kind(board, AltiumEnum.Value<PCB.TObjectId>("eRegionObject")).Concat(PolygonChildren(board, AltiumEnum.Value<PCB.TObjectId>("eRegionObject"))).Distinct())
            if (Layers(RoomActions.ContextLayerName(board, p)) is { Count: > 0 } layers && !p.GetState_IsKeepout()
                && PCB.IPCB_RegionHelper.GetState_Kind((PCB.IPCB_Region)p).ToString() == "eRegionKind_Copper")
                AddCopper(Id(p), p, RoomActions.NetName(p), new JsonObject { ["layers"] = layers, ["shape"] = "contours", ["contours"] = PcbCopperActions.RegionContours((PCB.IPCB_Region)p, []) });

        // Pair clearances for every candidate against nearby other-net copper (dominant native rule; null = no applicable rule).
        var clearances = new JsonObject();
        foreach (var (id, p, net, box, grow) in candidates)
            foreach (var (otherId, other, otherNet, otherBox) in snap.Copper)
            {
                if (otherId == id || (otherNet is not null && otherNet == net) || !Near(box, otherBox, snap.MaxGapNm + grow))
                    continue;
                var found = board.Internal_FindDominantRuleForObjectPair(p, other, (int)clearanceKind);
                var rule = found is null ? null : (PCB.IPCB_Rule)found;
                var applies = rule is not null && rule.GetState_DRCEnabled() && ((RT_PCB.IPCB_Rule)(object)rule).CheckBinaryScope((RT_PCB.IPCB_Primitive)(object)p, (RT_PCB.IPCB_Primitive)(object)other);
                // A matrix clearance rule can hold object pairs to more than its base gap: held to the largest gap instead.
                clearances[id + "|" + otherId] = !applies ? null
                    : ((RT_PCB.IPCB_ClearanceConstraint)(object)rule!).GetState_IsMatrix() ? (JsonNode)snap.MaxGapNm
                    : NativeUnits.CoordToNanometers(((PCB.IPCB_ClearanceConstraint)rule!).GetState_Gap());
            }
        snap.Json = new JsonObject { ["vias"] = vias, ["tracks"] = tracks, ["pads"] = pads, ["copper"] = copper, ["clearances"] = clearances, ["max_gap"] = snap.MaxGapNm };
        return snap;
    }

    static PCB.IPCB_Rule? Unary(PCB.IPCB_Board board, PCB.IPCB_Primitive p, PCB.TRuleKind kind)
    {
        var found = board.Internal_FindDominantRuleForObject(p, (int)kind);
        if (found is null)
            return null;
        var rule = (PCB.IPCB_Rule)found;
        return rule.GetState_DRCEnabled() && ((RT_PCB.IPCB_Rule)(object)rule).CheckUnaryScope((RT_PCB.IPCB_Primitive)(object)p) ? rule : null;
    }

    static IEnumerable<PCB.IPCB_Primitive> Kind(PCB.IPCB_Board board, PCB.TObjectId kind) => PcbRuleActions.ObjectsOfKind(board, kind);

    static IEnumerable<PCB.IPCB_Primitive> PolygonChildren(PCB.IPCB_Board board, PCB.TObjectId kind)
    {
        var result = new List<PCB.IPCB_Primitive>();
        foreach (var polygon in Kind(board, AltiumEnum.Value<PCB.TObjectId>("ePolyObject")))
        {
            var group = (PCB.IPCB_Group)polygon;
            var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
            if (iterator is null)
                continue;
            try
            {
                iterator.SetState_FilterAll();
                for (var child = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); child is not null; child = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    if (child.Internal_GetState_ObjectID() == (int)kind)
                        result.Add(child);
            }
            finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        }
        return result;
    }

    static JsonObject BoxShape(PCB.IPCB_Primitive p, JsonArray layers)
    {
        var box = Box(p);
        return new JsonObject { ["layers"] = layers, ["shape"] = "box", ["l"] = box[0], ["b"] = box[1], ["r"] = box[2], ["t"] = box[3] };
    }

    static long[] Box(PCB.IPCB_Primitive p)
    {
        var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle(p);
        return [Nm(rect.Left), Nm(rect.Bottom), Nm(rect.Right), Nm(rect.Top)];
    }

    static bool Near(long[] a, long[] b, double margin) =>
        a[0] - margin <= b[2] && b[0] <= a[2] + margin && a[1] - margin <= b[3] && b[1] <= a[3] + margin;

    static long Nm(int coord) => NativeUnits.CoordToNanometers(coord);
}
