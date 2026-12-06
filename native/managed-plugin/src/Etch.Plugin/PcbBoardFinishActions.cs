using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Board finishing through public routes: native union census (ownership safety), via stitching smart unions
/// and designator/comment autoposition with silkscreen clipping.
/// </summary>
internal static class PcbBoardFinishActions
{
    // ------------------------------------------------------------------ unions

    internal static object UnionsInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.unions.inspect params", "path", "artifact_path");
        var context = PcbTopologyActions.Open(client, parameters);
        return InspectionArtifacts.Complete(parameters, UnionCensus(context.Board, context.Path));
    }

    /// <summary>Creates one native simple union (Altium's own allocator) from primitives named by etch stable_id. Test/setup route.</summary>
    internal static object UnionsCreate(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.unions.create params", "path", "expected_sha256", "stable_ids", "union_index");
        var context = PcbTopologyActions.Open(client, parameters, true);
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var ids = PcbTopologyActions.Array(parameters, "stable_ids").Select(value => value.GetString() ?? "").ToHashSet(StringComparer.Ordinal);
        if (ids.Count < 2)
            throw new ApiException(400, "UNION_NEEDS_TWO_PRIMITIVES", "A union needs at least two primitives.");
        var members = PcbTopologyActions.Objects(context.Board).Where(value => ids.Contains(RoomActions.StableId(value) ?? "")).ToArray();
        if (members.Length != ids.Count)
            throw new ApiException(404, "UNION_MEMBER_NOT_FOUND", "Every stable_id must name one primitive.", new { requested = ids.Count, found = members.Length });
        if (members.Any(value => value.GetState_UnionIndex() != 0))
            throw new ApiException(409, "UNION_MEMBER_ALREADY_IN_UNION", "A member already belongs to a union.");
        var manager = UnionManager(context.Board) ?? throw new ApiException(422, "UNION_MANAGER_UNAVAILABLE", "The board does not expose IPCB_BoardUnionManager.");
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            int index;
            context.Server.PreProcess();
            try
            {
                index = parameters.TryGetProperty("union_index", out _) ? JsonFields.Int(parameters, "union_index") : manager.FindUnusedUnionIndex();
                if (index <= 0 || PcbTopologyActions.Objects(context.Board).Any(value => value.GetState_UnionIndex() == index))
                    throw new ApiException(409, "UNION_INDEX_IN_USE", index.ToString());
                foreach (var member in members)
                    manager.AddPrimitiveToUnion(index, (RT_PCB.IPCB_Primitive)(object)member);
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var persisted = PcbTopologyActions.Objects(reopened).Where(value => ids.Contains(RoomActions.StableId(value) ?? "")).Select(value => value.GetState_UnionIndex()).Distinct().ToArray();
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                union_index = index,
                persisted_union_indexes = persisted,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                census = UnionCensus(reopened, context.Path)
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_UNION_CREATE_ROLLED_BACK"); throw; }
    }

    internal static RT_PCB.IPCB_BoardUnionManager? UnionManager(PCB.IPCB_Board board)
    {
        try { return (RT_PCB.IPCB_BoardUnionManager)(object)board; }
        catch (InvalidCastException) { return null; }
    }

    internal static object UnionCensus(PCB.IPCB_Board board, string path)
    {
        var objects = PcbTopologyActions.Objects(board);
        var manager = UnionManager(board);
        var table = new List<object>();
        var types = new Dictionary<int, string>();
        int? unused = null;
        string? tableError = null;
        if (manager is not null)
        {
            try
            {
                unused = manager.FindUnusedUnionIndex();
                var count = manager.GetState_UnionCount();
                for (var i = 0; i < count; i++)
                {
                    var union = manager.GetState_Unions(i);
                    if (union is null)
                        continue;
                    var type = AltiumEnum.NameOf(union.GetState_Type()) ?? union.GetState_Type().ToString();
                    types[union.GetState_UnionIndex()] = type;
                    table.Add(new { union_index = union.GetState_UnionIndex(), type, name = union.GetState_Name() });
                }
            }
            catch (Exception error) { tableError = error.GetType().Name + ": " + error.Message; }
        }
        var nativeSmart = EtchOwnership.NativeSmartUnionIndexes(board);
        var smartNext = new Dictionary<string, int>();
        if (manager is not null)
            foreach (var kind in new[] { "eViaStitching", "eViaShielding", "eDrillTable" })
                try { smartNext[kind] = manager.GetUnusedUnionIndexForSmartUnion(SmartKind(kind)); } catch (Exception) { }
        var groups = objects.Where(value => value.GetState_UnionIndex() != 0).GroupBy(value => value.GetState_UnionIndex()).OrderBy(group => group.Key).Select(group =>
        {
            var owner = EtchOwnership.Classify(group.Key, nativeSmart);
            var members = group.Select(value => Fingerprint(board, value)).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            return new
            {
                union_index = group.Key,
                union_index_hex = group.Key.ToString("x8"),
                native_type = types.GetValueOrDefault(group.Key),
                etch_owner = owner,
                member_count = group.Count(),
                kinds = group.GroupBy(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) ?? "?").ToDictionary(kind => kind.Key, kind => kind.Count()),
                fingerprint = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", members)))).ToLowerInvariant()[..16]
            };
        }).ToArray();
        return new
        {
            schema = "org.etch.pcb-unions",
            version = "1.0.0",
            path,
            union_manager = manager is null ? "unavailable" : "IPCB_BoardUnionManager",
            union_table_error = tableError,
            next_native_union_index = unused,
            next_smart_union_index = smartNext,
            union_table = table,
            union_groups = groups,
            native_union_count = groups.Count(group => group.etch_owner is null),
            etch_owned_union_count = groups.Count(group => group.etch_owner is not null),
            authority = "AD26 IPCB_BoardUnionManager union table plus per-primitive UnionIndex; etch ownership classified by EtchOwnership"
        };
    }

    private static RT_PCB.TSmartUnionObjectType SmartKind(string name) => name switch
    {
        "eViaStitching" => AltiumEnum.Value<RT_PCB.TSmartUnionObjectType>("eViaStitching"),
        "eViaShielding" => AltiumEnum.Value<RT_PCB.TSmartUnionObjectType>("eViaShielding"),
        _ => AltiumEnum.Value<RT_PCB.TSmartUnionObjectType>("eDrillTable")
    };

    internal static bool IsVia(PCB.IPCB_Primitive value) => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject");

    internal static string Fingerprint(PCB.IPCB_Board board, PCB.IPCB_Primitive value)
    {
        var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
        var parts = new List<string>
        {
            value.GetState_UniqueId() ?? RoomActions.StableId(value) ?? "",
            AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) ?? "?",
            value.GetState_UnionIndex().ToString(),
            RoomActions.LayerName(board, value) ?? "",
            RoomActions.NetName(value) ?? "",
            $"{rect.Left},{rect.Bottom},{rect.Right},{rect.Top}"
        };
        if (IsVia(value) && value is PCB.IPCB_Via via)
            parts.Add($"{via.GetState_XLocation()},{via.GetState_YLocation()},{via.GetState_Size()},{via.GetState_HoleSize()}");
        return string.Join("|", parts);
    }

    // ------------------------------------------------------------------ via stitching

    internal static object StitchingInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.stitching.inspect params", "path", "artifact_path");
        var context = PcbTopologyActions.Open(client, parameters);
        return InspectionArtifacts.Complete(parameters, StitchingState(context.Board, context.Path));
    }

    internal static object StitchingPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.stitching.plan params", "path", "stitching");
        var context = PcbTopologyActions.Open(client, parameters);
        var specs = StitchSpecs(parameters, PcbTopologyActions.Nets(context.Board));
        var state = StitchingGroups(context.Board);
        return new
        {
            schema = "org.etch.pcb-stitching-plan",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            changes = PlanStitching(specs, state),
            authority = "desired stitching groups (one per net) compared with native IPCB_ViaStitchingSU options readback"
        };
    }

    /// <summary>Audited structure of Altium's one-button VCL "Information" box (TMessageForm, OK).</summary>
    internal const string StitchInformationAlias = "sha256:6bac2d565315faaa4fdffb15c0dd4b3ac6742acd732d59a9ae6308245f843cea";

    internal static object StitchingApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.stitching.apply params", "path", "expected_sha256", "stitching", "fill_route");
        var fillRoute = JsonFields.String(parameters, "fill_route", "auto");
        if (fillRoute is not ("auto" or "rebuild" or "flood"))
            throw new ApiException(400, "FILL_ROUTE_INVALID", fillRoute ?? "");
        var context = PcbTopologyActions.Open(client, parameters, true);
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var nets = PcbTopologyActions.Nets(context.Board);
        var specs = StitchSpecs(parameters, nets);
        var plan = PlanStitching(specs, StitchingGroups(context.Board));
        if (plan.All(change => change.Op == "noop"))
            return new { status = "noop", path = context.Path, changes = plan, output_sha256 = PcbTopologyActions.Hash(context.Path) };
        var manager = UnionManager(context.Board) ?? throw new ApiException(422, "UNION_MANAGER_UNAVAILABLE", "The board does not expose IPCB_BoardUnionManager.");
        var board2 = (PCBInterfaces.IPCB_Board2)(object)context.Board;
        var backup = PcbTopologyActions.Backup(context.Path);
        var steps = new List<object>();
        try
        {
            foreach (var change in plan.Where(change => change.Op != "noop"))
            {
                var spec = specs.Single(value => value.NetName.Equals(change.NetName, StringComparison.OrdinalIgnoreCase));
                if (change.Op is "replace" or "delete")
                    RemoveStitchingGroup(context, manager, change.UnionIndex!.Value);
                if (change.Op == "delete")
                {
                    steps.Add(new { op = "delete", net = spec.NetName, union_index = change.UnionIndex });
                    continue;
                }
                var su = (RT_PCB.IPCB_ViaStitchingSU)(object)manager.CreateSmartUnion(AltiumEnum.Value<RT_PCB.TSmartUnionObjectType>("eViaStitching"));
                var options = su.GetState_Options();
                options.SetState_Board((RT_PCB.IPCB_Board)(object)context.Board);
                options.SetState_Net((RT_PCB.IPCB_Net)(object)nets[spec.NetName]);
                options.SetState_NetName(nets[spec.NetName].GetState_Name());
                options.SetState_Step(NativeUnits.NanometersToCoord(spec.StepNm));
                options.SetState_ViaPadClearance(NativeUnits.NanometersToCoord(spec.ClearanceNm));
                options.SetState_Pullback(NativeUnits.NanometersToCoord(spec.PullbackNm));
                options.SetState_Stagger(spec.Stagger);
                var template = options.GetState_TemplateVia();
                if (template is not null)
                {
                    template.SetState_Size(NativeUnits.NanometersToCoord(spec.DiameterNm));
                    template.SetState_HoleSize(NativeUnits.NanometersToCoord(spec.HoleNm));
                }
                su.SetState_IsConstrainArea(false);
                bool flooded;
                var method = fillRoute == "flood" ? "ViaStitching_PerformFlood" : "RebuildAfterUpdate";
                var before = PcbTopologyActions.Objects(context.Board).Count(IsVia);
                ActionDialogPolicy.Event[] dialogEvents;
                // Altium's stitching fill ends with a one-button "Information" box (TMessageForm, text not
                // readable through UI Automation). It is acknowledged with its only button (OK) inside this
                // scope, for this action only, and recorded in the receipt; any other dialog fails as usual.
                using (var dialogs = ActionDialogPolicy.Start("pcb.stitching.apply",
                    [new ActionDialogPolicy.Allow(StitchInformationAlias, "TMessageForm", "Information", "TXPBitBtn", "OK", ActionDialogPolicy.ControlActivation.UiaInvoke)], TimeSpan.FromSeconds(180)))
                {
                    context.Server.PreProcess();
                    try
                    {
                        // The quiet route first: register the smart union and rebuild it without the prompt. PerformFlood
                        // (the command's own route) raises the Information box when it finishes.
                        flooded = false;
                        if (fillRoute != "flood")
                        {
                            board2.UnionManager_RegisterUnion(su);
                            su.RebuildAfterUpdate(false);
                            flooded = PcbTopologyActions.Objects(context.Board).Count(IsVia) > before;
                        }
                        if (!flooded && fillRoute != "rebuild")
                        {
                            method = "ViaStitching_PerformFlood";
                            flooded = board2.ViaStitching_PerformFlood(su);
                        }
                    }
                    finally { context.Server.PostProcess(); }
                    dialogEvents = dialogs.Complete(TimeSpan.FromMilliseconds(500));
                }
                var acknowledged = dialogEvents.Where(value => value.Status == "handled").Select(value => new
                {
                    dialog_class = value.DialogClass, dialog_title = value.DialogTitle, control = value.ControlText,
                    structural_identity_sha256 = value.StructuralIdentitySha256, observed_utc = value.ObservedUtc
                }).ToArray();
                steps.Add(new { op = change.Op, net = spec.NetName, flooded, method, union_index = su.GetState_UnionIndex(), template_via = template is not null, acknowledged_dialogs = acknowledged });
                if (!flooded)
                    throw new ApiException(422, "VIA_STITCHING_FLOOD_FAILED", "Altium placed no stitching vias for the net.", new { net = spec.NetName });
            }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = PlanStitching(specs, StitchingGroups(reopened));
            if (after.Any(change => change.Op != "noop"))
                throw new ApiException(422, "VIA_STITCHING_READBACK_MISMATCH", "Stitching groups did not match the desired state after save/reopen.", new { residual = after, steps, groups = StitchingGroups(reopened) });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = PcbTopologyActions.Required(parameters, "expected_sha256"),
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                changes = plan,
                steps,
                readback = StitchingState(reopened, context.Path),
                authority = "AD26 public IPCB_BoardUnionManager.CreateSmartUnion(eViaStitching) + IPCB_Board2.ViaStitching_PerformFlood; save/close/reopen readback"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_STITCHING_ROLLED_BACK"); throw; }
    }

    private static void RemoveStitchingGroup(PcbTopologyActions.Context context, RT_PCB.IPCB_BoardUnionManager manager, int unionIndex)
    {
        var members = PcbTopologyActions.Objects(context.Board).Where(value => value.GetState_UnionIndex() == unionIndex).ToArray();
        context.Server.PreProcess();
        try
        {
            var su = manager.GetSmartUnionByIndex(unionIndex);
            foreach (var member in members)
                context.Board.RemovePCBObject(member);
            if (su is not null)
                manager.RemoveSmartUnion(su);
        }
        finally { context.Server.PostProcess(); }
    }

    internal sealed record StitchSpec(string NetName, long StepNm, long DiameterNm, long HoleNm, long ClearanceNm, long PullbackNm, bool Stagger, bool Present);
    internal sealed record StitchGroup(int UnionIndex, string? NetName, int ViaCount, long? StepNm, long? DiameterNm, long? HoleNm, long? ClearanceNm, long? PullbackNm, bool? Stagger, string? OptionsError);
    internal sealed record StitchChange(string Op, string NetName, int? UnionIndex, string[] Differences);

    private static StitchSpec[] StitchSpecs(JsonElement parameters, Dictionary<string, PCB.IPCB_Net> nets)
    {
        var specs = PcbTopologyActions.Array(parameters, "stitching").Select(spec =>
        {
            JsonFields.Only(spec, "stitching", "net_name", "step_nm", "via_diameter_nm", "via_hole_nm", "via_clearance_nm", "pullback_nm", "stagger", "present");
            var net = PcbTopologyActions.Required(spec, "net_name");
            if (!nets.ContainsKey(net))
                throw new ApiException(404, "NET_NOT_FOUND", net);
            var result = new StitchSpec(nets[net].GetState_Name(), JsonFields.Long(spec, "step_nm"), JsonFields.Long(spec, "via_diameter_nm"), JsonFields.Long(spec, "via_hole_nm"),
                JsonFields.Long(spec, "via_clearance_nm", 254_000), JsonFields.Long(spec, "pullback_nm", 0), JsonFields.Bool(spec, "stagger", false), JsonFields.Bool(spec, "present", true));
            if (result.StepNm < 100_000 || result.DiameterNm <= result.HoleNm || result.HoleNm <= 0)
                throw new ApiException(400, "STITCHING_GEOMETRY_INVALID", net, new { result.StepNm, result.DiameterNm, result.HoleNm });
            return result;
        }).ToArray();
        if (specs.GroupBy(value => value.NetName, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new ApiException(400, "DUPLICATE_STITCHING_NET", "One stitching group per net.");
        return specs;
    }

    // One native coordinate is 2.54 nm, so nanometre values round-trip within 3 nm.
    private static bool SameLength(long? native, long desired) => native is not null && Math.Abs(native.Value - desired) <= 3;

    private static StitchChange[] PlanStitching(StitchSpec[] specs, StitchGroup[] groups)
    {
        var changes = new List<StitchChange>();
        foreach (var spec in specs)
        {
            var existing = groups.Where(group => string.Equals(group.NetName, spec.NetName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (!spec.Present)
            {
                changes.AddRange(existing.Select(group => new StitchChange("delete", spec.NetName, group.UnionIndex, [])));
                if (existing.Length == 0)
                    changes.Add(new StitchChange("noop", spec.NetName, null, []));
                continue;
            }
            if (existing.Length == 0)
            {
                changes.Add(new StitchChange("create", spec.NetName, null, []));
                continue;
            }
            var group = existing[0];
            var differences = new List<string>();
            if (!SameLength(group.StepNm, spec.StepNm)) differences.Add("step_nm");
            if (!SameLength(group.DiameterNm, spec.DiameterNm)) differences.Add("via_diameter_nm");
            if (!SameLength(group.HoleNm, spec.HoleNm)) differences.Add("via_hole_nm");
            if (!SameLength(group.ClearanceNm, spec.ClearanceNm)) differences.Add("via_clearance_nm");
            if (!SameLength(group.PullbackNm, spec.PullbackNm)) differences.Add("pullback_nm");
            if (group.Stagger != spec.Stagger) differences.Add("stagger");
            if (group.ViaCount == 0) differences.Add("via_count");
            changes.Add(new StitchChange(differences.Count == 0 && existing.Length == 1 ? "noop" : "replace", spec.NetName, group.UnionIndex, differences.ToArray()));
            changes.AddRange(existing.Skip(1).Select(extra => new StitchChange("delete", spec.NetName, extra.UnionIndex, ["duplicate-group"])));
        }
        return changes.ToArray();
    }

    internal static StitchGroup[] StitchingGroups(PCB.IPCB_Board board)
    {
        var manager = UnionManager(board);
        if (manager is null)
            return [];
        var stitchingType = AltiumEnum.Value<RT_PCB.TUnionTypeID>("eUnionTypeID_ViaStitching");
        var indexes = new List<int>();
        for (var i = 0; i < manager.GetState_UnionCount(); i++)
        {
            var union = manager.GetState_Unions(i);
            if (union is not null && union.GetState_Type().Equals(stitchingType))
                indexes.Add(union.GetState_UnionIndex());
        }
        var objects = PcbTopologyActions.Objects(board);
        return indexes.Select(index =>
        {
            var vias = objects.Where(value => value.GetState_UnionIndex() == index && IsVia(value)).Cast<PCB.IPCB_Via>().ToArray();
            try
            {
                var su = (RT_PCB.IPCB_ViaStitchingSU?)(object?)manager.GetSmartUnionByIndex(index);
                var options = su?.GetState_Options();
                var template = options?.GetState_TemplateVia();
                var netName = options?.GetState_NetName();
                if (string.IsNullOrEmpty(netName))
                    netName = vias.Select(value => RoomActions.NetName(value)).FirstOrDefault(value => value is not null);
                long? Nm(int? coord) => coord is null ? null : NativeUnits.CoordToNanometers(coord.Value);
                var sizes = vias.Select(value => value.GetState_Size()).Distinct().ToArray();
                var holes = vias.Select(value => value.GetState_HoleSize()).Distinct().ToArray();
                // Geometry truth is the member vias; the template only speaks for an empty group.
                int? size = vias.Length == 0 ? template?.GetState_Size() : sizes.Length == 1 ? sizes[0] : null;
                int? hole = vias.Length == 0 ? template?.GetState_HoleSize() : holes.Length == 1 ? holes[0] : null;
                return new StitchGroup(index, netName, vias.Length, Nm(options?.GetState_Step()), Nm(size), Nm(hole),
                    Nm(options?.GetState_ViaPadClearance()), Nm(options?.GetState_Pullback()), options?.GetState_Stagger(), su is null ? "smart-union-missing" : null);
            }
            catch (Exception error)
            {
                return new StitchGroup(index, vias.Select(value => RoomActions.NetName(value)).FirstOrDefault(), vias.Length, null, null, null, null, null, null, error.GetType().Name + ": " + error.Message);
            }
        }).ToArray();
    }

    private static object StitchingState(PCB.IPCB_Board board, string path) => new
    {
        schema = "org.etch.pcb-stitching",
        version = "1.0.0",
        path,
        sha256 = PcbTopologyActions.Hash(path),
        groups = StitchingGroups(board),
        authority = "AD26 IPCB_BoardUnionManager unions of type eUnionTypeID_ViaStitching with IPCB_ViaStitchingSU options readback"
    };

    // ------------------------------------------------------------------ silkscreen / designators

    internal static object SilkscreenPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.silkscreen.plan params", "path", "designator", "comment", "components", "clip", "placements");
        var context = PcbTopologyActions.Open(client, parameters);
        var request = SilkRequest(parameters);
        return new
        {
            schema = "org.etch.pcb-silkscreen-plan",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            changes = PlanSilk(context.Board, request),
            placements = PlanPlacements(context.Board, request),
            clip = request.Clip is null ? null : new { requested = request.Clip, current = ClipState(context.Board) },
            authority = "AD26 IPCB_Component name/comment autoposition readback, designator text bounds and IPCB_SilkscreenClipperSettings"
        };
    }

    internal static object SilkscreenApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.silkscreen.apply params", "path", "expected_sha256", "designator", "comment", "components", "clip", "autoposition_route", "placements");
        var setRoute = JsonFields.String(parameters, "autoposition_route", "change") == "set";
        var context = PcbTopologyActions.Open(client, parameters, true);
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var request = SilkRequest(parameters);
        var plan = PlanSilk(context.Board, request);
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var component in Components(context.Board, request.Components))
                {
                    var raw = (RT_PCB.IPCB_Component)(object)component;
                    if (setRoute)
                    {
                        // Set the anchor, then let Altium place both texts (AutoPosition_NameComment).
                        if (request.Designator is not null)
                            raw.SetState_NameAutoPos(AutoPos(request.Designator));
                        if (request.Comment is not null)
                            raw.SetState_CommentAutoPos(AutoPos(request.Comment));
                        raw.AutoPosition_NameComment();
                        continue;
                    }
                    if (request.Designator is not null)
                        raw.ChangeNameAutoposition(AutoPos(request.Designator));
                    if (request.Comment is not null)
                        raw.ChangeCommentAutoposition(AutoPos(request.Comment));
                }
            }
            finally { context.Server.PostProcess(); }
            if (request.Placements.Length > 0)
            {
                // Explicit designator positions: the text goes to manual autoposition first (otherwise Altium puts it
                // back on its anchor), then rotation, then a translation of the whole text so its bounding-box centre
                // lands on the requested point. Inside BeginModify/EndModify so the spatial index follows.
                context.Server.PreProcess();
                try
                {
                    foreach (var placement in request.Placements)
                    {
                        var component = Components(context.Board, new HashSet<string>([placement.Designator], StringComparer.OrdinalIgnoreCase))[0];
                        var raw = (RT_PCB.IPCB_Component)(object)component;
                        var text = PCB.IPCB_ComponentHelper.GetState_Name(component) ?? throw new ApiException(422, "COMPONENT_OVERLAY_TEXT_MISSING", placement.Designator);
                        component.BeginModify();
                        raw.ChangeNameAutoposition(AutoPos("eAutoPos_Manual"));
                        text.BeginModify();
                        if (placement.TextHeightNm is { } height)
                            text.SetState_Size(NativeUnits.NanometersToCoord(height));
                        if (placement.StrokeWidthNm is { } stroke)
                            text.SetState_Width(NativeUnits.NanometersToCoord(stroke));
                        if (placement.RotationUdeg is { } rotation)
                            ((PCB.IPCB_RectangularPrimitive)text).SetState_Rotation(rotation / 1_000_000.0);
                        var centre = TextCentre(text);
                        ((PCB.IPCB_Primitive)text).MoveByXY(NativeUnits.NanometersToCoord(placement.CentreNm[0]) - centre[0], NativeUnits.NanometersToCoord(placement.CentreNm[1]) - centre[1]);
                        text.EndModify();
                        component.EndModify();
                        ((PCB.IPCB_Primitive)text).GraphicallyInvalidate();
                    }
                }
                finally { context.Server.PostProcess(); }
            }
            if (request.Clip is not null)
            {
                var board = (RT_PCB.IPCB_BoardEx2)(object)context.Board;
                var settings = board.GetState_SilkscreenClipperSettings();
                settings.SetDistanceToSolderMask(NativeUnits.NanometersToCoord(request.Clip.DistanceToMaskNm));
                settings.SetMinimumLength(NativeUnits.NanometersToCoord(request.Clip.MinimumLengthNm));
                settings.SetDistanceToBoardShape(NativeUnits.NanometersToCoord(request.Clip.DistanceToBoardNm));
                settings.SetSelectedOnly(false);
                settings.SetIncludeLockedPrims(request.Clip.IncludeLocked);
                settings.SetMoveText(request.Clip.MoveText);
                settings.SetUseBoardClearanceRule(request.Clip.UseRules);
                settings.SetUseToSolderHoleRule(request.Clip.UseRules);
                settings.SetUseClearanceToExposedCopper(true);
                settings.SetDeleteOutside(false);
                // Silk regions (logos, filled shapes): clip by default, like silk tracks.
                settings.SetFillRegionAction(request.Clip.SilkRegions switch
                {
                    "none" => AltiumEnum.Value<RT_PCB.TProcessAction>("paNone"),
                    "move" => AltiumEnum.Value<RT_PCB.TProcessAction>("paMove"),
                    _ => AltiumEnum.Value<RT_PCB.TProcessAction>("paClip")
                });
                context.Server.PreProcess();
                try { board.ClipSilkscreenObjects(); }
                finally { context.Server.PostProcess(); }
            }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var residual = PlanSilk(reopened, request).Where(change => change.Op != "noop").Cast<object>()
                .Concat(PlanPlacements(reopened, request).Where(change => change.Op != "noop")).ToArray();
            if (residual.Length > 0)
                throw new ApiException(422, "SILKSCREEN_READBACK_MISMATCH", "Autoposition did not survive save/reopen.", new { residual });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = PcbTopologyActions.Required(parameters, "expected_sha256"),
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                changes = plan,
                placements = PlanPlacements(reopened, request),
                clip = request.Clip is null ? null : ClipState(reopened),
                authority = "AD26 IPCB_Component.ChangeNameAutoposition/ChangeCommentAutoposition, designator text rotation + MoveByXY at manual autoposition, IPCB_BoardEx2.ClipSilkscreenObjects; save/close/reopen readback"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_SILKSCREEN_ROLLED_BACK"); throw; }
    }

    internal sealed record ClipRequest(long DistanceToMaskNm, long MinimumLengthNm, long DistanceToBoardNm, bool MoveText, bool IncludeLocked, bool UseRules, string SilkRegions);
    internal sealed record SilkRequestRecord(string? Designator, string? Comment, HashSet<string>? Components, ClipRequest? Clip, PlacementRequest[] Placements);
    internal sealed record PlacementRequest(string Designator, long[] CentreNm, long? RotationUdeg, long? TextHeightNm, long? StrokeWidthNm);
    internal sealed record PlacementChange(string Op, string Designator, long[] CentreFromNm, long[] CentreToNm, double RotationFromDeg, double? RotationToDeg, string AutopositionFrom);

    /// <summary>Bounding-box centre of a text in native coordinates.</summary>
    private static int[] TextCentre(PCB.IPCB_Text text)
    {
        var r = PCB.IPCB_PrimitiveHelper.BoundingRectangle((PCB.IPCB_Primitive)text);
        return [(int)(((long)r.X1 + r.X2) / 2), (int)(((long)r.Y1 + r.Y2) / 2)];
    }

    /// <summary>One row per requested placement: noop when the designator is at manual autoposition, its bounding-box
    /// centre is within 2 µm of the request and the rotation matches.</summary>
    private static PlacementChange[] PlanPlacements(PCB.IPCB_Board board, SilkRequestRecord request) => request.Placements.Select(placement =>
    {
        var component = Components(board, new HashSet<string>([placement.Designator], StringComparer.OrdinalIgnoreCase))[0];
        var raw = (RT_PCB.IPCB_Component)(object)component;
        var text = PCB.IPCB_ComponentHelper.GetState_Name(component) ?? throw new ApiException(422, "COMPONENT_OVERLAY_TEXT_MISSING", placement.Designator);
        var centre = TextCentre(text);
        long[] from = [NativeUnits.CoordToNanometers(centre[0]), NativeUnits.CoordToNanometers(centre[1])];
        var rotation = ((PCB.IPCB_RectangularPrimitive)text).GetState_Rotation();
        var autopos = AltiumEnum.NameOf(raw.GetState_NameAutoPos());
        var same = autopos == "eAutoPos_Manual" && Math.Abs(from[0] - placement.CentreNm[0]) <= 2_000 && Math.Abs(from[1] - placement.CentreNm[1]) <= 2_000
            && (placement.RotationUdeg is null || Math.Abs(((rotation - placement.RotationUdeg.Value / 1_000_000.0) % 360 + 360) % 360) < 0.001)
            && (placement.TextHeightNm is null || Math.Abs(NativeUnits.CoordToNanometers(text.GetState_Size()) - placement.TextHeightNm.Value) <= 10)
            && (placement.StrokeWidthNm is null || Math.Abs(NativeUnits.CoordToNanometers(text.GetState_Width()) - placement.StrokeWidthNm.Value) <= 10);
        return new PlacementChange(same ? "noop" : "update", placement.Designator, from, placement.CentreNm, rotation, placement.RotationUdeg / 1_000_000.0, Friendly(autopos) ?? autopos ?? "");
    }).ToArray();
    internal sealed record SilkChange(string Op, string Designator, string? NameFrom, string? NameTo, string? CommentFrom, string? CommentTo);

    private static readonly Dictionary<string, string> Positions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["manual"] = "eAutoPos_Manual", ["top-left"] = "eAutoPos_TopLeft", ["center-left"] = "eAutoPos_CenterLeft", ["bottom-left"] = "eAutoPos_BottomLeft",
        ["top-center"] = "eAutoPos_TopCenter", ["center"] = "eAutoPos_CenterCenter", ["bottom-center"] = "eAutoPos_BottomCenter",
        ["top-right"] = "eAutoPos_TopRight", ["center-right"] = "eAutoPos_CenterRight", ["bottom-right"] = "eAutoPos_BottomRight"
    };

    private static RT_PCB.TTextAutoposition AutoPos(string native) => native switch
    {
        "eAutoPos_Manual" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_Manual"),
        "eAutoPos_TopLeft" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_TopLeft"),
        "eAutoPos_CenterLeft" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_CenterLeft"),
        "eAutoPos_BottomLeft" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_BottomLeft"),
        "eAutoPos_TopCenter" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_TopCenter"),
        "eAutoPos_CenterCenter" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_CenterCenter"),
        "eAutoPos_BottomCenter" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_BottomCenter"),
        "eAutoPos_TopRight" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_TopRight"),
        "eAutoPos_CenterRight" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_CenterRight"),
        "eAutoPos_BottomRight" => AltiumEnum.Value<RT_PCB.TTextAutoposition>("eAutoPos_BottomRight"),
        _ => throw new ApiException(400, "AUTOPOSITION_INVALID", native)
    };

    private static SilkRequestRecord SilkRequest(JsonElement parameters)
    {
        string? Position(string name)
        {
            var value = JsonFields.String(parameters, name);
            if (value is null)
                return null;
            return Positions.TryGetValue(value, out var native) ? native : throw new ApiException(400, "AUTOPOSITION_INVALID", value, new { allowed = Positions.Keys.Order().ToArray() });
        }
        HashSet<string>? components = parameters.TryGetProperty("components", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(value => value.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        ClipRequest? clip = null;
        if (parameters.TryGetProperty("clip", out var spec) && spec.ValueKind == JsonValueKind.Object)
        {
            JsonFields.Only(spec, "clip", "distance_to_mask_nm", "minimum_length_nm", "distance_to_board_nm", "move_text", "include_locked", "use_rules", "silk_regions");
            clip = new ClipRequest(JsonFields.Long(spec, "distance_to_mask_nm", 101_600), JsonFields.Long(spec, "minimum_length_nm", 254_000), JsonFields.Long(spec, "distance_to_board_nm", 0),
                JsonFields.Bool(spec, "move_text", false), JsonFields.Bool(spec, "include_locked", false), JsonFields.Bool(spec, "use_rules", true),
                JsonFields.String(spec, "silk_regions", "clip") ?? "clip");
            if (clip.SilkRegions is not ("none" or "clip" or "move"))
                throw new ApiException(400, "SILK_REGION_ACTION_INVALID", clip.SilkRegions);
        }
        var placements = new List<PlacementRequest>();
        if (parameters.TryGetProperty("placements", out var rows))
        {
            if (rows.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "placements must be an array.");
            foreach (var row in rows.EnumerateArray())
            {
                JsonFields.Only(row, "placement", "designator", "centre_nm", "rotation_udeg", "text_height_nm", "stroke_width_nm");
                var designator = JsonFields.String(row, "designator") ?? throw new ApiException(400, "FIELD_REQUIRED", "placements[].designator");
                if (!row.TryGetProperty("centre_nm", out var at) || at.ValueKind != JsonValueKind.Array || at.GetArrayLength() != 2)
                    throw new ApiException(400, "INVALID_POINT", "placements[].centre_nm must be [x, y] in nm.", new { designator });
                long? rotation = row.TryGetProperty("rotation_udeg", out var r) ? r.GetInt64() : null;
                if (placements.Any(value => value.Designator.Equals(designator, StringComparison.OrdinalIgnoreCase)))
                    throw new ApiException(400, "PLACEMENT_DUPLICATE", designator);
                long? height = row.TryGetProperty("text_height_nm", out var h) ? h.GetInt64() : null;
                long? stroke = row.TryGetProperty("stroke_width_nm", out var w) ? w.GetInt64() : null;
                placements.Add(new PlacementRequest(designator, [at[0].GetInt64(), at[1].GetInt64()], rotation, height, stroke));
            }
        }
        var request = new SilkRequestRecord(Position("designator"), Position("comment"), components, clip, [.. placements]);
        if (request.Designator is null && request.Comment is null && request.Clip is null && request.Placements.Length == 0)
            throw new ApiException(400, "SILKSCREEN_NOTHING_REQUESTED", "Name designator, comment, clip or placements.");
        if (request.Components is not null && request.Placements.Any(value => request.Components.Contains(value.Designator)) && request.Designator is not null)
            throw new ApiException(400, "PLACEMENT_AUTOPOSITION_CONFLICT", "A component cannot get both an autoposition and an explicit placement in one call.");
        return request;
    }

    private static PCB.IPCB_Component[] Components(PCB.IPCB_Board board, HashSet<string>? names)
    {
        var all = PcbTopologyActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>().ToArray();
        if (names is null)
            return all;
        var chosen = all.Where(value => names.Contains(PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text() ?? "")).ToArray();
        if (chosen.Length != names.Count)
            throw new ApiException(404, "COMPONENT_NOT_FOUND", "Every listed designator must exist.", new { missing = names.Except(chosen.Select(value => PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text() ?? ""), StringComparer.OrdinalIgnoreCase).ToArray() });
        return chosen;
    }

    private static SilkChange[] PlanSilk(PCB.IPCB_Board board, SilkRequestRecord request) => Components(board, request.Components).Select(component =>
    {
        var raw = (RT_PCB.IPCB_Component)(object)component;
        var name = AltiumEnum.NameOf(raw.GetState_NameAutoPos());
        var comment = AltiumEnum.NameOf(raw.GetState_CommentAutoPos());
        var changed = (request.Designator is not null && request.Designator != name) || (request.Comment is not null && request.Comment != comment);
        return new SilkChange(changed ? "update" : "noop", PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "", Friendly(name), Friendly(request.Designator ?? name), Friendly(comment), Friendly(request.Comment ?? comment));
    }).OrderBy(value => value.Designator, StringComparer.Ordinal).ToArray();

    private static string? Friendly(string? native) => native is null ? null : Positions.FirstOrDefault(pair => pair.Value == native).Key ?? native;

    private static object ClipState(PCB.IPCB_Board board)
    {
        var settings = ((RT_PCB.IPCB_BoardEx2)(object)board).GetState_SilkscreenClipperSettings();
        return new
        {
            distance_to_mask_nm = NativeUnits.CoordToNanometers(settings.GetDistanceToSolderMask()),
            minimum_length_nm = NativeUnits.CoordToNanometers(settings.GetMinimumLength()),
            distance_to_board_nm = NativeUnits.CoordToNanometers(settings.GetDistanceToBoardShape()),
            move_text = settings.GetMoveText(),
            include_locked = settings.GetIncludeLockedPrims(),
            use_rules = settings.GetUseBoardClearanceRule(),
            silk_regions = AltiumEnum.NameOf(settings.GetFillRegionAction())
        };
    }
}

/// <summary>
/// etch's ownership bands inside the native UnionIndex, and Altium's own union allocation (proven on 26.12): simple unions
/// are numbered from 1 (FindUnusedUnionIndex returns the smallest free index), smart unions such as via stitching from
/// 0x00100000. etch tags stay at or above 0x20000000.
/// </summary>
internal static class EtchOwnership
{
    internal const int TopologyBand = 0x20000000;
    internal const int RoomBand = 0x40000000;
    internal const int KeepoutTag = 0x6B4F0000;
    internal const int McadTag = 0x6D430000;

    /// <summary>Union indexes Altium registered as smart unions (stitching, shielding, tables, tuning, reuse): never etch-owned.</summary>
    internal static HashSet<int> NativeSmartUnionIndexes(PCB.IPCB_Board board)
    {
        var result = new HashSet<int>();
        var manager = PcbBoardFinishActions.UnionManager(board);
        if (manager is null)
            return result;
        var simple = AltiumEnum.Value<RT_PCB.TUnionTypeID>("eUnionTypeID_SimpleUnion");
        for (var i = 0; i < manager.GetState_UnionCount(); i++)
        {
            var union = manager.GetState_Unions(i);
            if (union is not null && !union.GetState_Type().Equals(simple))
                result.Add(union.GetState_UnionIndex());
        }
        return result;
    }

    internal static string? Classify(int unionIndex, HashSet<int> nativeSmart)
    {
        if (unionIndex == 0 || nativeSmart.Contains(unionIndex))
            return null;
        if ((unionIndex & 0x7FFF0000) == KeepoutTag)
            return "keepout";
        if ((unionIndex & 0x7FFF0000) == McadTag)
            return "mcad";
        if (unionIndex >= RoomBand)
            return "room";
        if (unionIndex >= TopologyBand)
            return "topology";
        if (unionIndex >= 0x00010000)
            return "topology-legacy";
        return null;
    }
}
