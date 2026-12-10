using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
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
        JsonFields.Only(parameters, "pcb.silkscreen.plan params", "path", "designator", "comment", "components", "clip", "placements", "auto", "designator_visibility");
        var context = PcbTopologyActions.Open(client, parameters);
        var request = SilkRequest(parameters);
        var auto = request.Auto is null ? null : AutoPlace(context.Board, request, null);
        return new
        {
            schema = "org.etch.pcb-silkscreen-plan",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            changes = PlanSilk(context.Board, request),
            designator_visibility = request.DesignatorVisible is null ? null : VisibilityRows(context.Board, request),
            placements = auto is null ? PlanPlacements(context.Board, request) : PlanPlacements(context.Board, request with { Placements = auto.Placements }, AutoTolerance),
            auto = auto?.Report,
            clip = request.Clip is null ? null : new { requested = request.Clip, current = ClipState(context.Board) },
            authority = "AD26 IPCB_Component name/comment autoposition readback, designator text bounds and IPCB_SilkscreenClipperSettings; auto: board iterator geometry (BoundingRectangle, layer, owner, mask mode/tenting, silk/mask rules) placed by SilkPlacementCore"
        };
    }

    internal static object SilkscreenApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.silkscreen.apply params", "path", "expected_sha256", "designator", "comment", "components", "clip", "autoposition_route", "placements", "auto", "designator_visibility");
        var setRoute = JsonFields.String(parameters, "autoposition_route", "change") == "set";
        var context = PcbTopologyActions.Open(client, parameters, true);
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var request = SilkRequest(parameters);
        var plan = PlanSilk(context.Board, request);
        var visibility = request.DesignatorVisible is null ? null : VisibilityRows(context.Board, request);
        var backup = PcbTopologyActions.Backup(context.Path);
        AutoResult? auto = null;
        try
        {
            // H187: visibility first, so an auto pass in the same call already skips the hidden designators.
            if (visibility is not null)
                _ = PcbDesignatorVisibility.Apply(Components(context.Board, request.Components), request.DesignatorVisible!.Value);
            if (request.Auto is not null)
            {
                // Bring every target designator to manual autoposition, the profile size and stroke at its current
                // centre and rotation, measuring its unrotated box on the way; then place from those measured boxes.
                var measured = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
                var settings = AutoSettings(context.Board, request.Auto).Parsed;
                context.Server.PreProcess();
                try
                {
                    foreach (var component in Components(context.Board, request.Components))
                    {
                        var text = PCB.IPCB_ComponentHelper.GetState_Name(component);
                        if (text is null || !component.GetState_NameOn())
                            continue;
                        var raw = (RT_PCB.IPCB_Component)(object)component;
                        var rectangular = (PCB.IPCB_RectangularPrimitive)text;
                        // The text box follows a size change only after EndModify: measure between modify blocks.
                        var centre = TextCentre(text);
                        var rotation = rectangular.GetState_Rotation();
                        component.BeginModify();
                        raw.ChangeNameAutoposition(AutoPos("eAutoPos_Manual"));
                        text.BeginModify();
                        text.SetState_Size(NativeUnits.NanometersToCoord(settings.TextHeightNm));
                        text.SetState_Width(NativeUnits.NanometersToCoord(settings.StrokeWidthNm));
                        rectangular.SetState_Rotation(0);
                        text.EndModify();
                        component.EndModify();
                        var box = Rect((PCB.IPCB_Primitive)text);
                        measured[DesignatorOf(component)] = [Ceil10(box[2] - box[0]), Ceil10(box[3] - box[1])];
                        component.BeginModify();
                        text.BeginModify();
                        rectangular.SetState_Rotation(rotation);
                        text.EndModify();
                        var now = TextCentre(text);
                        text.BeginModify();
                        ((PCB.IPCB_Primitive)text).MoveByXY(centre[0] - now[0], centre[1] - now[1]);
                        text.EndModify();
                        component.EndModify();
                        ((PCB.IPCB_Primitive)text).GraphicallyInvalidate();
                    }
                }
                finally { context.Server.PostProcess(); }
                auto = AutoPlace(context.Board, request, measured);
                request = request with { Placements = auto.Placements };
            }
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
                        // Size changes reach the text box only after EndModify: measure the centre between modify blocks.
                        text.EndModify();
                        var centre = TextCentre(text);
                        text.BeginModify();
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
            var tolerance = auto is null ? 2_000 : AutoTolerance;
            var residual = PlanSilk(reopened, request).Where(change => change.Op != "noop").Cast<object>()
                .Concat(PlanPlacements(reopened, request, tolerance).Where(change => change.Op != "noop")).ToArray();
            if (residual.Length > 0)
                throw new ApiException(422, "SILKSCREEN_READBACK_MISMATCH", "Autoposition did not survive save/reopen.", new { residual });
            var visibilityResidual = visibility is null ? [] : VisibilityRows(reopened, request).Where(row => row.Op != "noop").ToArray();
            if (visibilityResidual.Length > 0)
                throw new ApiException(422, "SILKSCREEN_READBACK_MISMATCH", "Designator visibility did not survive save/reopen.", new { residual = visibilityResidual });
            if (auto is not null)
            {
                // The re-plan from the reopened board must find the same places, and the placed texts must lint clean.
                var replan = AutoPlace(reopened, request with { Placements = [] }, null);
                var moved = PlanPlacements(reopened, request with { Placements = replan.Placements }, AutoTolerance).Where(change => change.Op != "noop").ToArray();
                var placedNames = auto.Placements.Select(value => value.Designator).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var rows = replan.CurrentCheck.Where(row => placedNames.Contains(row!["designator"]!.GetValue<string>())).Select(row => row!.DeepClone()).ToArray();
                if (moved.Length > 0 || rows.Length > 0)
                    throw new ApiException(422, "SILKSCREEN_AUTO_READBACK", "The reopened board does not re-plan to the applied designator places, or a placed designator breaks a silk gap.", new { moved, check = new JsonArray(rows) });
                auto = auto with { Report = replan.Report };
            }
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = PcbTopologyActions.Required(parameters, "expected_sha256"),
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                changes = plan,
                designator_visibility = visibility,
                placements = PlanPlacements(reopened, request, tolerance),
                auto = auto?.Report,
                clip = request.Clip is null ? null : ClipState(reopened),
                authority = "AD26 IPCB_Component.ChangeNameAutoposition/ChangeCommentAutoposition, designator text rotation + MoveByXY at manual autoposition, IPCB_BoardEx2.ClipSilkscreenObjects; save/close/reopen readback"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_SILKSCREEN_ROLLED_BACK"); throw; }
    }

    internal sealed record ClipRequest(long DistanceToMaskNm, long MinimumLengthNm, long DistanceToBoardNm, bool MoveText, bool IncludeLocked, bool UseRules, string SilkRegions);
    internal sealed record SilkRequestRecord(string? Designator, string? Comment, HashSet<string>? Components, ClipRequest? Clip, PlacementRequest[] Placements, JsonObject? Auto = null, bool? DesignatorVisible = null);
    private static DesignatorVisibilityCore.Row[] VisibilityRows(PCB.IPCB_Board board, SilkRequestRecord request) =>
        PcbDesignatorVisibility.Rows(board, request.Components, request.DesignatorVisible!.Value);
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
    private static PlacementChange[] PlanPlacements(PCB.IPCB_Board board, SilkRequestRecord request, long toleranceNm = 2_000) => request.Placements.Select(placement =>
    {
        var component = Components(board, new HashSet<string>([placement.Designator], StringComparer.OrdinalIgnoreCase))[0];
        var raw = (RT_PCB.IPCB_Component)(object)component;
        var text = PCB.IPCB_ComponentHelper.GetState_Name(component) ?? throw new ApiException(422, "COMPONENT_OVERLAY_TEXT_MISSING", placement.Designator);
        var centre = TextCentre(text);
        long[] from = [NativeUnits.CoordToNanometers(centre[0]), NativeUnits.CoordToNanometers(centre[1])];
        var rotation = ((PCB.IPCB_RectangularPrimitive)text).GetState_Rotation();
        var autopos = AltiumEnum.NameOf(raw.GetState_NameAutoPos());
        var same = autopos == "eAutoPos_Manual" && Math.Abs(from[0] - placement.CentreNm[0]) <= toleranceNm && Math.Abs(from[1] - placement.CentreNm[1]) <= toleranceNm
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
        JsonObject? auto = null;
        if (parameters.TryGetProperty("auto", out var autoSpec))
        {
            if (autoSpec.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "auto must be an object (an empty object takes every default).");
            auto = JsonNode.Parse(autoSpec.GetRawText())!.AsObject();
            _ = ParseAutoSettings(auto);
        }
        var visibilityText = JsonFields.String(parameters, DesignatorVisibilityCore.VisibilityParameter);
        var (visible, visibilityValid) = DesignatorVisibilityCore.Parse(visibilityText);
        if (!visibilityValid)
            throw new ApiException(400, "DESIGNATOR_VISIBILITY_INVALID", visibilityText ?? "", new { allowed = DesignatorVisibilityCore.Allowed });
        var request = new SilkRequestRecord(Position("designator"), Position("comment"), components, clip, [.. placements], auto, visible);
        if (request.Designator is null && request.Comment is null && request.Clip is null && request.Placements.Length == 0 && request.Auto is null && request.DesignatorVisible is null)
            throw new ApiException(400, "SILKSCREEN_NOTHING_REQUESTED", "Name designator, comment, clip, placements, auto or designator_visibility.");
        if (request.Auto is not null && (request.Designator is not null || request.Comment is not null || request.Placements.Length > 0))
            throw new ApiException(400, "SILKSCREEN_AUTO_CONFLICT", "auto places the designators itself: do not combine it with designator, comment or placements.");
        if (request.Components is not null && request.Placements.Any(value => request.Components.Contains(value.Designator)) && request.Designator is not null)
            throw new ApiException(400, "PLACEMENT_AUTOPOSITION_CONFLICT", "A component cannot get both an autoposition and an explicit placement in one call.");
        return request;
    }

    // ------------------------------------------------------------------ auto designator placement

    /// <summary>An auto placement counts as unchanged within 25 µm: re-measuring a rotated stroke text moves its box by a few µm.</summary>
    internal const long AutoTolerance = 25_000;
    private static long Ceil10(long nm) => (nm + 9_999) / 10_000 * 10_000;
    internal sealed record AutoResult(PlacementRequest[] Placements, JsonArray CurrentCheck, JsonObject Report);
    internal sealed record AutoSettingsRecord(JsonObject Effective, SilkPlacementCore.Settings Parsed, long MaskExpansionNm, bool UseBoardRules);

    private static SilkPlacementCore.Settings ParseAutoSettings(JsonObject auto)
    {
        var core = (JsonObject)auto.DeepClone();
        core.Remove("use_board_rules");
        try { return SilkPlacementCore.ParseSettings(core); }
        catch (SilkPlacementCore.InputException error) { throw new ApiException(400, error.Code, error.Message); }
        catch (Exception error) when (error is InvalidOperationException or FormatException) { throw new ApiException(400, "SILK_AUTO_FIELD_TYPE", error.Message); }
    }

    /// <summary>The requested settings, with the silk gaps raised to the largest enabled Altium Silk To Silk / Silk To
    /// Solder Mask Clearance rule (use_board_rules, default true) and the largest Solder Mask Expansion rule for pads
    /// and vias whose expansion follows the rules.</summary>
    private static AutoSettingsRecord AutoSettings(PCB.IPCB_Board board, JsonObject auto)
    {
        var parsed = ParseAutoSettings(auto);
        var useRules = auto["use_board_rules"]?.GetValue<bool>() ?? true;
        long silk = parsed.SilkToSilkNm, mask = parsed.SilkToMaskNm, expansion = 0;
        foreach (var rule in PcbRuleActions.Rules(board))
        {
            var kind = PCB.IPCB_RuleHelper.GetState_RuleKind(rule);
            if (kind == AltiumEnum.Value<PCB.TRuleKind>("eRule_SolderMaskExpansion"))
                expansion = Math.Max(expansion, NativeUnits.CoordToNanometers(((PCB.IPCB_SolderMaskExpansionRule)rule).GetState_Expansion()));
            else if (useRules && rule.GetState_DRCEnabled() && kind == AltiumEnum.Value<PCB.TRuleKind>("eRule_SilkToSilkClearance"))
                silk = Math.Max(silk, NativeUnits.CoordToNanometers(((PCB.IPCB_SilkToSilkClearanceRule)rule).GetState_SilkToSilkClearance()));
            else if (useRules && rule.GetState_DRCEnabled() && kind == AltiumEnum.Value<PCB.TRuleKind>("eRule_SilkToSolderMaskClearance"))
                mask = Math.Max(mask, NativeUnits.CoordToNanometers(((PCB.IPCB_SilkToSolderMaskClearanceRule)rule).GetState_SilkToMaskGap()));
        }
        var effective = (JsonObject)auto.DeepClone();
        effective.Remove("use_board_rules");
        effective["silk_to_silk_nm"] = silk;
        effective["silk_to_mask_nm"] = mask;
        return new(effective, SilkPlacementCore.ParseSettings(effective), expansion, useRules);
    }

    private static long[] Rect(PCB.IPCB_Primitive primitive)
    {
        var r = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
        return [NativeUnits.CoordToNanometers(r.X1), NativeUnits.CoordToNanometers(r.Y1), NativeUnits.CoordToNanometers(r.X2), NativeUnits.CoordToNanometers(r.Y2)];
    }

    private static void Union(Dictionary<string, long[]> map, string key, long[] r)
        => map[key] = map.TryGetValue(key, out var a) ? [Math.Min(a[0], r[0]), Math.Min(a[1], r[1]), Math.Max(a[2], r[2]), Math.Max(a[3], r[3])] : r;

    private static JsonObject Obstacle(string side, string kind, long[] r, string? owner, string what)
        => new() { ["side"] = side, ["kind"] = kind, ["box_nm"] = new JsonArray(r[0], r[1], r[2], r[3]), ["owner"] = owner, ["what"] = what };

    private static string DesignatorOf(PCB.IPCB_Component component) => PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? "";

    /// <summary>Unrotated text box [w, h] at the profile size: measured when the text already has that size and stroke,
    /// otherwise scaled from the measured box by the height ratio (marked "scaled"; apply measures it exactly).</summary>
    private static (long[] Dims, string Source) TextDims(PCB.IPCB_Text text, SilkPlacementCore.Settings settings)
    {
        var r = Rect((PCB.IPCB_Primitive)text);
        double bw = r[2] - r[0], bh = r[3] - r[1];
        var angle = ((((PCB.IPCB_RectangularPrimitive)text).GetState_Rotation() % 180) + 180) % 180 * Math.PI / 180;
        double c = Math.Abs(Math.Cos(angle)), s = Math.Abs(Math.Sin(angle)), det = c * c - s * s, w, h;
        if (Math.Abs(det) < 0.2)
        {
            // Near 45°: the box does not separate width and height; estimate from the character height.
            h = NativeUnits.CoordToNanometers(text.GetState_Size());
            w = Math.Max(h, Math.Max(bw, bh) * 1.414 - h);
        }
        else
        {
            w = (bw * c - bh * s) / det;
            h = (bh * c - bw * s) / det;
        }
        var size = NativeUnits.CoordToNanometers(text.GetState_Size());
        var stroke = NativeUnits.CoordToNanometers(text.GetState_Width());
        if (Math.Abs(size - settings.TextHeightNm) <= 10 && Math.Abs(stroke - settings.StrokeWidthNm) <= 10)
            return ([Ceil10((long)Math.Round(w)), Ceil10((long)Math.Round(h))], "measured");
        var factor = (double)settings.TextHeightNm / Math.Max(1, size);
        return ([Ceil10((long)Math.Round(w * factor)), Ceil10((long)Math.Round(h * factor))], "scaled");
    }

    /// <summary>Gathers the core input from the board iterator and places the target designators. Obstacles per side:
    /// silkscreen (every overlay object except the target designators and hidden designator/comment texts), solder mask
    /// openings (pads and vias by tenting and mask mode, plus objects on the solder layers) and every component's extent
    /// (its primitives without designator/comment text). measured: exact boxes from apply, else measured or scaled.</summary>
    private static AutoResult AutoPlace(PCB.IPCB_Board board, SilkRequestRecord request, Dictionary<string, long[]>? measured)
    {
        var settings = AutoSettings(board, request.Auto!);
        var targets = Components(board, request.Components);
        var targetNames = targets.Select(DesignatorOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = Components(board, null);
        var componentId = (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject");
        var textId = (int)AltiumEnum.Value<PCB.TObjectId>("eTextObject");
        var padId = (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject");
        var viaId = (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject");
        var bodyId = (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject");
        var topOverlay = AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopOverlay");
        var bottomOverlay = AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomOverlay");
        var topSolder = AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopSolder");
        var bottomSolder = AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomSolder");
        var topLayer = AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer");
        var bottomLayer = AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");
        var multiLayer = AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer");
        var noMask = (int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask");
        var manualMask = (int)AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual");
        var extent = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
        var body = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
        var obstacles = new JsonArray();
        foreach (var primitive in PcbTopologyActions.Objects(board))
        {
            var id = primitive.Internal_GetState_ObjectID();
            if (id == componentId)
                continue;
            PCB.TV6_Layer layer;
            try { layer = PCB.IPCB_PrimitiveHelper.GetState_Layer(primitive); }
            catch (Exception error) when (error is COMException or InvalidCastException) { continue; }
            PCB.IPCB_Component? owner = null;
            try { owner = PCB.IPCB_PrimitiveHelper.GetState_Component(primitive); }
            catch (Exception error) when (error is COMException or InvalidCastException) { }
            var ownerName = owner is null ? null : DesignatorOf(owner);
            var text = id == textId ? (PCB.IPCB_Text)primitive : null;
            var isName = text is not null && owner is not null && text.IsDesignator();
            var isComment = text is not null && owner is not null && text.IsComment();
            var overlay = layer == topOverlay ? "top" : layer == bottomOverlay ? "bottom" : null;
            var solder = layer == topSolder ? "top" : layer == bottomSolder ? "bottom" : null;
            var copper = id == padId || id == viaId;
            if (overlay is null && solder is null && !copper && ownerName is null)
                continue;
            long[] r;
            try { r = Rect(primitive); }
            catch (COMException) { continue; }
            if (ownerName is not null && !isName && !isComment)
            {
                Union(extent, ownerName, r);
                if (id == bodyId)
                    Union(body, ownerName, r);
            }
            if (overlay is not null)
            {
                if ((isName && (targetNames.Contains(ownerName!) || !owner!.GetState_NameOn())) || (isComment && !owner!.GetState_CommentOn()))
                    continue;
                var what = isName ? "designator " + ownerName : isComment ? "comment " + ownerName : ownerName is null ? "free silk" : "silk of " + ownerName;
                obstacles.Add(Obstacle(overlay, "silk", r, ownerName, what));
            }
            else if (solder is not null)
                obstacles.Add(Obstacle(solder, "mask", r, ownerName, "solder mask object" + (ownerName is null ? "" : " of " + ownerName)));
            else if (copper)
            {
                var primitive2 = (PCB.IPCB_Primitive2)primitive;
                var mode = (int)PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2);
                if (mode == noMask)
                    continue;
                var grow = mode == manualMask ? NativeUnits.CoordToNanometers(primitive2.GetState_SolderMaskExpansion()) : settings.MaskExpansionNm;
                long[] opening = [r[0] - grow, r[1] - grow, r[2] + grow, r[3] + grow];
                bool tentTop, tentBottom;
                string[] sides;
                if (id == padId)
                {
                    var pad = (PCB.IPCB_Pad)primitive;
                    (tentTop, tentBottom) = (pad.GetState_IsTenting_Top(), pad.GetState_IsTenting_Bottom());
                    sides = layer == topLayer ? ["top"] : layer == bottomLayer ? ["bottom"] : layer == multiLayer ? ["top", "bottom"] : [];
                }
                else
                {
                    var via = (PCB.IPCB_Via)primitive;
                    (tentTop, tentBottom) = (via.GetState_IsTenting_Top(), via.GetState_IsTenting_Bottom());
                    sides = ["top", "bottom"];
                }
                var name = id == padId ? "pad " + (ownerName is null ? "" : ownerName + "-") + ((PCB.IPCB_Pad)primitive).GetState_Name() : "via";
                foreach (var side in sides)
                    if (!(side == "top" ? tentTop : tentBottom))
                        obstacles.Add(Obstacle(side, "mask", opening, ownerName, name));
            }
        }
        var components = new JsonArray();
        var skipped = new JsonArray();
        var texts = new JsonArray();
        var sources = new JsonObject();
        foreach (var component in all)
        {
            var name = DesignatorOf(component);
            var placement = PcbMirrorActions.Component(component);
            var side = placement["side"]?.GetValue<string>() == "bottom" ? "bottom" : "top";
            if (!extent.TryGetValue(name, out var box))
                box = Rect((PCB.IPCB_Primitive)component);
            obstacles.Add(Obstacle(side, "extent", box, name, "component " + name));
            if (!targetNames.Contains(name))
                continue;
            var text = PCB.IPCB_ComponentHelper.GetState_Name(component);
            if (text is null || !component.GetState_NameOn())
            {
                skipped.Add(new JsonObject { ["designator"] = name, ["reason"] = "designator hidden" });
                continue;
            }
            var textLayer = PCB.IPCB_PrimitiveHelper.GetState_Layer((PCB.IPCB_Primitive)text);
            var textSide = textLayer == bottomOverlay ? "bottom" : textLayer == topOverlay ? "top" : side;
            var (dims, source) = measured is not null && measured.TryGetValue(name, out var exact) ? (exact, "measured") : TextDims(text, settings.Parsed);
            sources[name] = source;
            components.Add(new JsonObject
            {
                ["designator"] = name, ["side"] = textSide, ["extent_nm"] = new JsonArray(box[0], box[1], box[2], box[3]),
                ["body_nm"] = body.TryGetValue(name, out var b) ? new JsonArray(b[0], b[1], b[2], b[3]) : null, ["text_nm"] = new JsonArray(dims[0], dims[1])
            });
            var current = Rect((PCB.IPCB_Primitive)text);
            texts.Add(new JsonObject { ["designator"] = name, ["side"] = textSide, ["box_nm"] = new JsonArray(current[0], current[1], current[2], current[3]) });
        }
        var contours = PcbCopperActions.OutlineRaw(board)["contours"]?.AsArray() ?? [];
        var outline = contours.FirstOrDefault(contour => contour?["is_hole"]?.GetValue<bool>() != true)?["points_nm"]?.DeepClone();
        var input = new JsonObject { ["settings"] = settings.Effective.DeepClone(), ["outline_nm"] = outline, ["components"] = components, ["obstacles"] = obstacles };
        JsonObject core;
        JsonArray check;
        try
        {
            core = SilkPlacementCore.Place(input);
            check = SilkPlacementCore.Check(new JsonObject { ["settings"] = settings.Effective.DeepClone(), ["outline_nm"] = outline?.DeepClone(), ["obstacles"] = obstacles.DeepClone(), ["texts"] = texts });
        }
        catch (SilkPlacementCore.InputException error) { throw new ApiException(422, error.Code, error.Message); }
        var placements = core["placements"]!.AsArray().Select(row => new PlacementRequest(row!["designator"]!.GetValue<string>(),
            [row["centre_nm"]![0]!.GetValue<long>(), row["centre_nm"]![1]!.GetValue<long>()], row["rotation_deg"]!.GetValue<int>() * 1_000_000L,
            settings.Parsed.TextHeightNm, settings.Parsed.StrokeWidthNm)).ToArray();
        var report = new JsonObject
        {
            ["schema"] = "org.etch.pcb-silkscreen-auto",
            ["settings"] = core["settings"]!.DeepClone(),
            ["use_board_rules"] = settings.UseBoardRules,
            ["solder_mask_expansion_rule_nm"] = settings.MaskExpansionNm,
            ["placements"] = core["placements"]!.DeepClone(),
            ["unplaceable"] = core["unplaceable"]!.DeepClone(),
            ["skipped"] = skipped,
            ["text_box_source"] = sources,
            ["check_current"] = check.DeepClone(),
            ["check_planned"] = core["check"]!.DeepClone(),
            ["obstacle_count"] = obstacles.Count,
            ["outline"] = outline is null ? "unavailable: board edge not checked" : "board outline contour"
        };
        return new AutoResult(placements, check, report);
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
