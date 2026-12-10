using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>pcb.groups.derive / plan / apply / move: component pre-grouping. Derive reads components, pads with nets and
/// component classes through the typed API and runs GroupsCore.Derive (read-only). Plan runs GroupsCore.Plan on the same
/// read (read-only) and returns hash-bound poses. Apply writes exactly those poses (plus optional component classes and
/// confinement rooms) in one native transaction, safe-saves, reopens and reads every pose back; any failure restores the
/// original file. Move translates a set of components rigidly (a normal move of a selection). Nothing is unioned or locked.</summary>
internal static class PcbGroupActions
{
    const string ComponentObject = "eComponentObject";

    internal static object Derive(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.groups.derive params", "path", "connectors", "power_nets", "ground_nets", "courtyard_layers", "courtyard_margin_mm", "artifact_path");
        var (path, guard, components, _) = Read(client, parameters, "pcb.groups.derive");
        var input = new JsonObject { ["components"] = new JsonArray(components.Select(value => (JsonNode?)value.DeepClone()).ToArray()) };
        foreach (var field in new[] { "connectors", "power_nets", "ground_nets" })
            if (parameters.TryGetProperty(field, out _))
                input[field] = new JsonArray(JsonFields.Strings(parameters, field).Select(value => (JsonNode?)value).ToArray());
        JsonObject result;
        try { result = GroupsCore.Derive(input); }
        catch (GroupsCore.GroupsException error) { throw new ApiException(422, error.Code, error.Message); }
        result["path"] = path;
        result["native_sha256"] = "sha256:" + guard.HashBefore;
        result["next"] = "Edit groups (drop, move or add members) and pass them to pcb.groups.plan with a drop rectangle.";
        result["authority"] = "typed IPCB_Component/IPCB_Pad nets and component classes; deterministic SDK-free GroupsCore";
        return InspectionArtifacts.Complete(parameters, guard.Seal(result));
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.groups.plan params", "path", "groups", "rectangle_nm", "gap_mm", "group_gap_mm", "grid_mm", "component_class", "room",
            "allow_locked", "courtyard_layers", "courtyard_margin_mm", "artifact_path");
        if (!parameters.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "FIELD_REQUIRED", "groups (array of {name, anchor, members}) is required.");
        if (!parameters.TryGetProperty("rectangle_nm", out var rectangle) || rectangle.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "FIELD_REQUIRED", "rectangle_nm [x1, y1, x2, y2] is required.");
        var (path, guard, components, _) = Read(client, parameters, "pcb.groups.plan");
        var input = new JsonObject
        {
            ["components"] = new JsonArray(components.Select(value => (JsonNode?)value.DeepClone()).ToArray()),
            ["groups"] = JsonNode.Parse(groups.GetRawText()),
            ["rectangle_nm"] = JsonNode.Parse(rectangle.GetRawText()),
            ["gap_nm"] = Nm(JsonFields.Double(parameters, "gap_mm", 0.2)),
            ["group_gap_nm"] = Nm(JsonFields.Double(parameters, "group_gap_mm", 2)),
            ["grid_nm"] = Nm(JsonFields.Double(parameters, "grid_mm", 0.05)),
            ["component_class"] = JsonFields.Bool(parameters, "component_class", false) || JsonFields.Bool(parameters, "room", false),
            ["room"] = JsonFields.Bool(parameters, "room", false),
            ["allow_locked"] = JsonFields.Bool(parameters, "allow_locked", false),
            ["native_sha256"] = "sha256:" + guard.HashBefore
        };
        JsonObject result;
        try { result = GroupsCore.Plan(input); }
        catch (GroupsCore.GroupsException error) { throw new ApiException(422, error.Code, error.Message); }
        // Snap every target to Altium's coordinate lattice so apply's readback is exact; the hash covers the snapped poses.
        foreach (var move in (result["moves"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var at = move["to"]!["at_nm"]!.AsArray();
            move["to"]!["at_nm"] = new JsonArray(PcbPlacementActions.Lattice(at[0]!.GetValue<long>()), PcbPlacementActions.Lattice(at[1]!.GetValue<long>()));
        }
        result["plan_hash"] = GroupsCore.PlanHash(result);
        result["path"] = path;
        result["apply"] = "pcb.groups.apply with this plan object and expected_sha256 = native_sha256 without the sha256: prefix.";
        result["authority"] = "typed IPCB_Component/IPCB_Pad/courtyard-layer primitives; deterministic SDK-free GroupsCore";
        return InspectionArtifacts.Complete(parameters, guard.Seal(result));
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.groups.apply params", "path", "plan", "expected_sha256", "drc", "designators");
        // Moved parts keep their old designator offsets otherwise, and the texts overlap in dense groups. "auto" re-places
        // the moved parts' designators with the pcb.silkscreen.apply auto placer (measured text boxes, clear of pads,
        // courtyards and other silk); Altium's own AutoPosition_NameComment ignores neighbours and added silk rows.
        var designatorMode = JsonFields.String(parameters, "designators", "auto");
        if (designatorMode is not ("auto" or "keep"))
            throw new ApiException(400, "GROUPS_DESIGNATOR_MODE_INVALID", "designators must be \"auto\" (default) or \"keep\".");
        var context = PcbTopologyActions.Open(client, parameters, true);
        var plan = parameters.TryGetProperty("plan", out var planValue) && planValue.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(planValue.GetRawText())!.AsObject() : throw new ApiException(400, "FIELD_REQUIRED", "plan");
        if (plan["schema"]?.GetValue<string>() != GroupsCore.PlanSchema)
            throw new ApiException(400, "GROUPS_PLAN_SCHEMA_INVALID", plan["schema"]?.GetValue<string>() ?? "");
        if (plan["plan_hash"]?.GetValue<string>() != GroupsCore.PlanHash(plan))
            throw new ApiException(409, "GROUPS_PLAN_HASH_MISMATCH", "The plan was edited after pcb.groups.plan; plan again.");
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        if (!FileSha256.Matches(expected, plan["native_sha256"]?.GetValue<string>()))
            throw new ApiException(409, "GROUPS_PLAN_NOT_FOR_THIS_STATE", "expected_sha256 differs from the plan's native_sha256.");
        PcbTopologyActions.GuardHash(context.Path, expected);
        var runDrc = JsonFields.Bool(parameters, "drc", true);
        var drcBefore = runDrc ? Drc(client, context.Path) : null;
        var moves = (plan["moves"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var groups = (plan["groups"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        // Every part already sits at its planned pose and no class or room is asked for: nothing to write.
        if (moves.Length == 0 && plan["component_class"]?.GetValue<bool>() != true && plan["room"]?.GetValue<bool>() != true)
            return new
            {
                status = "no-op",
                path = context.Path,
                plan_hash = plan["plan_hash"]!.GetValue<string>(),
                moved = 0,
                groups = groups.Select(group => group["name"]!.GetValue<string>()).ToArray(),
                drc = runDrc ? new { before = drcBefore, after = drcBefore } : null,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                authority = "pcb.groups.plan moves (none) against the guarded file hash; nothing saved"
            };
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            var native = Components(context.Board);
            context.Server.PreProcess();
            try
            {
                foreach (var move in moves)
                {
                    var designator = move["designator"]!.GetValue<string>();
                    var component = native.GetValueOrDefault(designator) ?? throw new ApiException(404, "PCB_COMPONENT_NOT_FOUND", designator);
                    var group = (PCB.IPCB_Group)component;
                    var now = PcbMirrorActions.Component(component);
                    var locked = group.GetState_PrimitiveLock();
                    if (locked && plan["allow_locked"]?.GetValue<bool>() != true)
                        throw new ApiException(409, "GROUPS_COMPONENT_LOCKED", designator);
                    if (now["at_nm"]!.ToJsonString() != move["from"]!["at_nm"]!.ToJsonString() || now["rotation_udeg"]!.GetValue<long>() != move["from"]!["rotation_udeg"]!.GetValue<long>())
                        throw new ApiException(409, "GROUPS_COMPONENT_MOVED_SINCE_PLAN", designator);
                    if (locked)
                        group.SetState_PrimitiveLock(false);
                    SetPose(component, move["to"]!.AsObject());
                    if (locked)
                        group.SetState_PrimitiveLock(true);
                }
                if (plan["component_class"]?.GetValue<bool>() == true)
                    foreach (var group in groups)
                        UpsertClass(context.Server, context.Board, group);
                if (plan["room"]?.GetValue<bool>() == true)
                    foreach (var group in groups)
                        CreateRoom(context.Server, context.Board, group);
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var readback = Readback(reopened, moves);
            object? designatorResult = null;
            if (designatorMode == "auto" && moves.Length > 0)
            {
                // The placer keeps each part's own designator height and stroke: one run per size; a size outside the
                // placer's range is clamped and reported in size_changes.
                var classes = SilkPlacementCore.SizeClasses(DesignatorSizes(reopened, moves));
                var runs = new List<object>();
                foreach (var size in classes)
                    runs.Add(PcbBoardFinishActions.SilkscreenApply(client, JsonSerializer.SerializeToElement(new
                    {
                        path = context.Path,
                        expected_sha256 = PcbTopologyActions.Hash(context.Path),
                        components = size.Designators,
                        auto = new { text_height_nm = size.TextHeightNm, stroke_width_nm = size.StrokeWidthNm }
                    }, JsonOptions.Default)));
                designatorResult = new { runs, size_changes = classes.SelectMany(size => size.Changes).ToArray() };
            }
            var drcAfter = runDrc ? Drc(client, context.Path) : null;
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                plan_hash = plan["plan_hash"]!.GetValue<string>(),
                moved = moves.Length,
                groups = groups.Select(group => group["name"]!.GetValue<string>()).ToArray(),
                component_classes = plan["component_class"]?.GetValue<bool>() == true,
                rooms = plan["room"]?.GetValue<bool>() == true,
                designators = new { mode = designatorMode, silkscreen = designatorResult },
                readback,
                drc = runDrc ? new { before = drcBefore, after = drcAfter } : null,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                authority = "IPCB_Component pose setters in one PreProcess/PostProcess transaction; DoSafeFileSave, close, reopen, typed readback; native DRC with the component-clearance pass before and after"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_GROUPS_APPLY_ROLLED_BACK"); throw; }
    }

    internal static object Move(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.groups.move params", "path", "expected_sha256", "designators", "delta_nm", "allow_locked", "drc");
        var context = PcbTopologyActions.Open(client, parameters, true);
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var designators = JsonFields.Strings(parameters, "designators");
        if (designators.Length == 0)
            throw new ApiException(400, "FIELD_REQUIRED", "designators");
        var delta = parameters.TryGetProperty("delta_nm", out var d) && d.ValueKind == JsonValueKind.Array && d.GetArrayLength() == 2
            ? new[] { d[0].GetInt64(), d[1].GetInt64() } : throw new ApiException(400, "FIELD_REQUIRED", "delta_nm [dx, dy]");
        var allowLocked = JsonFields.Bool(parameters, "allow_locked", false);
        var native = Components(context.Board);
        var missing = designators.Where(value => !native.ContainsKey(value)).ToArray();
        if (missing.Length != 0)
            throw new ApiException(404, "PCB_COMPONENT_NOT_FOUND", "Requested component designators were not found.", new { missing });
        var moves = designators.Select(designator =>
        {
            var now = PcbMirrorActions.Component(native[designator]);
            var at = now["at_nm"]!.AsArray();
            if (((PCB.IPCB_Group)native[designator]).GetState_PrimitiveLock() && !allowLocked)
                throw new ApiException(409, "GROUPS_COMPONENT_LOCKED", designator + " is locked; pass allow_locked to move it (it stays locked).");
            return new JsonObject
            {
                ["designator"] = designator,
                ["from"] = new JsonObject { ["at_nm"] = at.DeepClone(), ["rotation_udeg"] = now["rotation_udeg"]!.DeepClone() },
                ["to"] = new JsonObject
                {
                    ["at_nm"] = new JsonArray(PcbPlacementActions.Lattice(at[0]!.GetValue<long>() + delta[0]), PcbPlacementActions.Lattice(at[1]!.GetValue<long>() + delta[1])),
                    ["rotation_udeg"] = now["rotation_udeg"]!.DeepClone(),
                    ["side"] = now["side"]!.DeepClone()
                }
            };
        }).ToArray();
        var runDrc = JsonFields.Bool(parameters, "drc", true);
        var drcBefore = runDrc ? Drc(client, context.Path) : null;
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var move in moves)
                {
                    var component = native[move["designator"]!.GetValue<string>()];
                    var group = (PCB.IPCB_Group)component;
                    var locked = group.GetState_PrimitiveLock();
                    if (locked)
                        group.SetState_PrimitiveLock(false);
                    SetPose(component, move["to"]!.AsObject());
                    if (locked)
                        group.SetState_PrimitiveLock(true);
                }
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var readback = Readback(reopened, moves);
            var drcAfter = runDrc ? Drc(client, context.Path) : null;
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                moved = moves.Length,
                delta_nm = delta,
                readback,
                drc = runDrc ? new { before = drcBefore, after = drcAfter } : null,
                output_sha256 = PcbTopologyActions.Hash(context.Path)
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_GROUPS_MOVE_ROLLED_BACK"); throw; }
    }

    // ---------- helpers ----------

    static (string Path, ReadOnlyDocumentGuard Guard, List<JsonObject> Components, PCB.IPCB_Board Board) Read(IClient client, JsonElement parameters, string action)
    {
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, action, static (message, details) => new ApiException(500, "READ_ONLY_GROUPS_MUTATED_DOCUMENT", message, details));
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var layers = parameters.TryGetProperty("courtyard_layers", out _) ? JsonFields.Strings(parameters, "courtyard_layers") : ["Mechanical 15"];
        var read = PcbPlacementActions.ReadBoard(board, layers, Nm(JsonFields.Double(parameters, "courtyard_margin_mm", 0.25)));
        // Component classes (ECO makes one per schematic sheet); the built-in "All/Inside/Outside/Side" classes are excluded.
        var classes = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in ConnectivityActions.ClassSpecs(board).Select(value => JsonSerializer.SerializeToNode(value, JsonOptions.Default)!.AsObject())
            .Where(value => value["kind"]?.GetValue<string>() == "upsert-component-class"))
            foreach (var member in (spec["members"] as JsonArray ?? []).Select(value => value!.GetValue<string>()))
            {
                if (!classes.TryGetValue(member, out var list))
                    classes[member] = list = [];
                list.Add(spec["name"]!.GetValue<string>());
            }
        var native = Components(board);
        foreach (var row in read.Components)
        {
            var designator = row["designator"]!.GetValue<string>();
            if (native.TryGetValue(designator, out var component))
            {
                row["comment"] = PCB.IPCB_ComponentHelper.GetState_Comment(component)?.GetState_Text() ?? "";
                row["footprint"] = component.GetState_Pattern() ?? "";
            }
            row["classes"] = new JsonArray((classes.GetValueOrDefault(designator) ?? []).Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
        }
        return (path, guard, read.Components, board);
    }

    internal static Dictionary<string, PCB.IPCB_Component> Components(PCB.IPCB_Board board)
    {
        var id = (int)AltiumEnum.Value<PCB.TObjectId>(ComponentObject);
        var result = new Dictionary<string, PCB.IPCB_Component>(StringComparer.Ordinal);
        foreach (var component in PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == id).Cast<PCB.IPCB_Component>())
        {
            var designator = PcbMirrorActions.Component(component)["designator"]!.GetValue<string>();
            if (!result.TryAdd(designator, component))
                throw new ApiException(409, "PCB_DESIGNATOR_AMBIGUOUS", designator);
        }
        return result;
    }

    /// <summary>Rotation first, anchor last (the rotation setter may rebuild the transform); side is never changed here.</summary>
    static void SetPose(PCB.IPCB_Component component, JsonObject to)
    {
        var primitive = (PCB.IPCB_Primitive)component;
        var group = (PCB.IPCB_Group)component;
        var at = to["at_nm"]!.AsArray();
        primitive.BeginModify();
        try
        {
            component.SetState_Rotation(to["rotation_udeg"]!.GetValue<long>() / 1_000_000d);
            group.SetState_XLocation(NativeUnits.NanometersToCoord(at[0]!.GetValue<long>()));
            group.SetState_YLocation(NativeUnits.NanometersToCoord(at[1]!.GetValue<long>()));
        }
        finally { primitive.EndModify(); }
    }

    /// <summary>Current designator text height and stroke (nm) of the moved parts, in move order.</summary>
    static IEnumerable<(string, long, long)> DesignatorSizes(PCB.IPCB_Board board, JsonObject[] moves)
    {
        var native = Components(board);
        foreach (var move in moves)
        {
            var designator = move["designator"]!.GetValue<string>();
            if (native.GetValueOrDefault(designator) is not { } component || PCB.IPCB_ComponentHelper.GetState_Name(component) is not { } text)
                continue;
            yield return (designator, NativeUnits.CoordToNanometers(text.GetState_Size()), NativeUnits.CoordToNanometers(text.GetState_Width()));
        }
    }

    static object[] Readback(PCB.IPCB_Board board, JsonObject[] moves)
    {
        var native = Components(board);
        var wrong = new List<object>();
        foreach (var move in moves)
        {
            var designator = move["designator"]!.GetValue<string>();
            var now = PcbMirrorActions.Component(native.GetValueOrDefault(designator) ?? throw new ApiException(500, "GROUPS_READBACK_MISSING", designator));
            var at = now["at_nm"]!.AsArray();
            var want = move["to"]!["at_nm"]!.AsArray();
            if (Math.Abs(at[0]!.GetValue<long>() - want[0]!.GetValue<long>()) > 5 || Math.Abs(at[1]!.GetValue<long>() - want[1]!.GetValue<long>()) > 5
                || now["rotation_udeg"]!.GetValue<long>() != move["to"]!["rotation_udeg"]!.GetValue<long>())
                wrong.Add(new { designator, want = move["to"]!.DeepClone(), got = new { at_nm = at.DeepClone(), rotation_udeg = now["rotation_udeg"]!.GetValue<long>() } });
        }
        if (wrong.Count != 0)
            throw new ApiException(500, "GROUPS_READBACK_MISMATCH", "Reopened poses differ from the plan.", new { wrong });
        return [new { checked_components = moves.Length, exact = true }];
    }

    static void UpsertClass(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, JsonObject group)
    {
        var name = group["name"]!.GetValue<string>();
        var kind = AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component");
        var classId = (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject");
        var cls = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == classId).Cast<PCB.IPCB_ObjectClass>()
            .FirstOrDefault(value => string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase));
        if (cls is null)
        {
            cls = PCB.IPCB_ServerInterfaceHelper.PCBClassFactoryByClassMember(server, kind) ?? throw new ApiException(422, "CLASS_CREATE_FAILED", name);
            cls.SetState_Name(name);
            board.AddPCBObject(cls);
        }
        else if ((int)PCB.IPCB_ObjectClassHelper.GetState_MemberKind(cls) != (int)kind)
            throw new ApiException(409, "CLASS_KIND_MISMATCH", name);
        cls.RemoveAllMembers();
        foreach (var member in (group["members"] as JsonArray ?? []).Select(value => value!.GetValue<string>()))
            cls.AddMemberByName(member);
    }

    /// <summary>A confinement room around the group box (+0.5 mm), scoped to the group's component class, on the top layer.</summary>
    static void CreateRoom(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, JsonObject group)
    {
        var name = group["name"]!.GetValue<string>();
        var ruleId = (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject");
        if (PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == ruleId).Cast<PCB.IPCB_Rule>()
            .Any(value => string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(409, "ROOM_NAME_COLLISION", name);
        var box = group["box_nm"]!.AsArray().Select(value => value!.GetValue<long>()).ToArray();
        const long margin = 500_000;
        var points = new[] { (box[0] - margin, box[1] - margin), (box[2] + margin, box[1] - margin), (box[2] + margin, box[3] + margin), (box[0] - margin, box[3] + margin) };
        var room = (PCB.IPCB_ConfinementConstraint)(PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
            ?? throw new ApiException(422, "ROOM_CREATE_FAILED", name));
        room.SetState_Name(name);
        room.SetState_Scope1Expression("InComponentClass('" + name + "')");
        room.SetState_Scope2Expression("All");
        room.SetState_DRCEnabled(true);
        room.SetState_Comment("");
        PCB.IPCB_ConfinementConstraintHelper.SetState_ConstraintLayer(room, AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"));
        room.SetState_PointCount(points.Length);
        for (var index = 0; index < points.Length; index++)
            PCB.IPCB_ConfinementConstraintHelper.SetState_Segments(room, index, new PCB.PolySegment
            {
                Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"),
                Vx = NativeUnits.NanometersToCoord(points[index].Item1),
                Vy = NativeUnits.NanometersToCoord(points[index].Item2)
            });
        board.AddPCBObject(room);
    }

    /// <summary>Native DRC (pcb.drc, with its component-clearance pass): counts by violation name. Never changes the file.</summary>
    internal static object Drc(IClient client, string path)
    {
        var raw = JsonSerializer.SerializeToNode(PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new { path })), JsonOptions.Default)!.AsObject();
        var byName = (raw["violations"] as JsonArray ?? []).OfType<JsonObject>()
            // Count by rule (description head) and object kinds (violation names are "<serial>: <kinds>").
            .GroupBy(value => ((value["description"]?.GetValue<string>() ?? "").Split(':', 2)[0] is var head && System.Text.RegularExpressions.Regex.Replace(head, @"\s*\[[^\]]*\]", "").Trim() is { Length: > 0 } rule ? rule + " | " : "")
                + System.Text.RegularExpressions.Regex.Replace(value["name"]?.GetValue<string>() ?? "?", @"^\d+:\s*", ""), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count());
        var collision = new JsonObject();
        if (raw["collision"] is JsonObject block)
            foreach (var (key, value) in block)
                if (value is JsonValue scalar && !key.EndsWith("path", StringComparison.Ordinal))
                    collision[key] = scalar.DeepClone();
        return new
        {
            drc_passed = raw["drc_passed"]?.GetValue<bool>(),
            native_violation_count = raw["native_violation_count"]?.GetValue<int>(),
            by_name = byName,
            // Silkscreen rows grouping can add: violations of the silk-to-silk and silk-to-solder-mask rule kinds.
            silk_rows = (raw["violations"] as JsonArray ?? []).OfType<JsonObject>().Count(value => value["rule"]?["rule_kind"]?.GetValue<string>() is "eRule_SilkToSilkClearance" or "eRule_SilkToSolderMaskClearance"),
            collision
        };
    }

    static long Nm(double mm) => (long)Math.Round(mm * 1_000_000d, MidpointRounding.AwayFromZero);
}
