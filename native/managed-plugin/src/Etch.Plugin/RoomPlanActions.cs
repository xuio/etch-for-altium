using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>pcb.room.plan: read-only computed room edits (Design &gt; Rooms wrap/fit and slice). Reads the room, its
/// component class and the members' own footprint bounds through the typed API, runs the SDK-free RoomPlanCore and
/// returns room (and new component-class) edits for the one room writer, design.pcb.plan/apply. Never writes.</summary>
internal static class RoomPlanActions
{
    static readonly Regex ComponentClassScope = new("^\\s*InComponentClass\\('(?<name>[^']*)'\\)\\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.room.plan params", "path", "op", "room", "component_class", "designators", "name", "shape",
            "margin_mm", "layer", "line_nm", "new_room", "new_component_class", "empty_class", "artifact_path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var op = JsonFields.String(parameters, "op") ?? throw new ApiException(400, "FIELD_REQUIRED", "op");
        if (op is not ("wrap" or "slice"))
            throw new ApiException(400, "ROOM_PLAN_OP_INVALID", "op is wrap or slice (create/edit/remove: design.pcb.plan room resources; arrange: pcb.placement.plan room=<name>).");
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.room.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var rooms = PcbRuleActions.Rules(board).Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
            .Cast<PCB.IPCB_ConfinementConstraint>().ToArray();
        var classes = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject"))
            .Cast<PCB.IPCB_ObjectClass>().Where(value => PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) == AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component"))
            .ToArray();
        var components = LibraryModelActions.BoardComponents(board)
            .GroupBy(Designator, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        JsonObject result;
        try
        {
            result = op == "wrap" ? Wrap(parameters, rooms, classes, components) : Slice(parameters, rooms, classes, components);
        }
        catch (RoomPlanCore.PlanException error) { throw new ApiException(422, error.Code, error.Message); }
        result["schema"] = RoomPlanCore.Schema;
        result["version"] = RoomPlanCore.Version;
        result["op"] = op;
        result["path"] = path;
        result["native_sha256"] = "sha256:" + Hash(path);
        result["next"] = "design.pcb.pull, then etch_for_altium.room_edits.apply_room_plan(collections, plan), then design.pcb.plan/apply";
        result["authority"] = "typed IPCB_ConfinementConstraint/IPCB_ObjectClass/IPCB_Component footprint-primitive bounds; SDK-free RoomPlanCore geometry; no setters, save or focus";
        return InspectionArtifacts.Complete(parameters, guard.Seal(result));
    }

    static JsonObject Wrap(JsonElement parameters, PCB.IPCB_ConfinementConstraint[] rooms, PCB.IPCB_ObjectClass[] classes,
        Dictionary<string, PCB.IPCB_Component[]> components)
    {
        var roomName = JsonFields.String(parameters, "room");
        var className = JsonFields.String(parameters, "component_class");
        var designators = parameters.TryGetProperty("designators", out _) ? JsonFields.Strings(parameters, "designators").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() : null;
        if ((roomName is null) == (className is null))
            throw new ApiException(400, "ROOM_WRAP_TARGET_REQUIRED", "Give exactly one of room (resize an existing room to its members) or component_class (with designators for a new class).");
        if (roomName is not null && (designators is not null || JsonFields.String(parameters, "name") is not null))
            throw new ApiException(400, "ROOM_WRAP_TARGET_REQUIRED", "room wraps the room's own members; designators and name go with component_class.");
        var shape = JsonFields.String(parameters, "shape", "rectangle")!;
        var margin = Nm(JsonFields.Double(parameters, "margin_mm", RoomActions.RoomMarginNm / 1e6));
        PCB.IPCB_ConfinementConstraint? room = null;
        JsonObject? newClass = null;
        string[] members;
        if (roomName is not null)
        {
            room = Single(rooms, roomName);
            className = RoomClass(room);
            members = Members(SingleClass(classes, className));
        }
        else
        {
            var matches = classes.Where(value => string.Equals(value.GetState_Name(), className, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1)
                throw new ApiException(409, "ROOM_COMPONENT_CLASS_AMBIGUOUS", className!);
            if (matches.Length == 1)
            {
                members = Members(matches[0]);
                if (designators is not null && !members.SequenceEqual(designators, StringComparer.Ordinal))
                    throw new ApiException(409, "ROOM_COMPONENT_CLASS_MEMBERS_DIFFER", className!, new { class_members = members, designators });
            }
            else
            {
                members = designators ?? throw new ApiException(404, "ROOM_COMPONENT_CLASS_NOT_FOUND", className + " (give designators to create it)");
                newClass = new JsonObject { ["name"] = className, ["action"] = "create", ["members"] = Array(members) };
            }
            var name = JsonFields.String(parameters, "name") ?? className!;
            var named = rooms.Where(value => string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (named.Length > 1)
                throw new ApiException(409, "ROOM_AMBIGUOUS", name);
            if (named.Length == 1)
            {
                room = named[0];
                if (!string.Equals(RoomClass(room), className, StringComparison.OrdinalIgnoreCase))
                    throw new ApiException(409, "ROOM_NAME_BOUND_TO_OTHER_CLASS", name, new { room_class = RoomClass(room), component_class = className });
            }
            roomName = name;
        }
        // Altium keeps stale names in a class (parts deleted or renamed since): like its own wrap, skip and report them.
        var notOnBoard = newClass is null ? members.Where(designator => !components.ContainsKey(designator)).ToArray() : [];
        members = OnBoard(members, notOnBoard, className!);
        var boxes = members.Select(designator => Box(components, designator)).ToArray();
        var piece = RoomPlanCore.Shape(Snap(RoomPlanCore.Wrap(boxes, shape, margin)));
        var layer = room is null ? Layer(JsonFields.String(parameters, "layer", "top")!) : PCB.IPCB_ConfinementConstraintHelper.GetState_ConstraintLayer(room);
        var edit = RoomEdit(roomName!, room is null ? "create" : "update", className!, piece, layer, room);
        var noChange = room is not null && SameOutline(room, piece);
        return new JsonObject
        {
            ["status"] = noChange ? "no-change" : "planned",
            ["shape"] = shape,
            ["margin_nm"] = margin,
            ["members"] = Array(members),
            ["members_not_on_board"] = Array(notOnBoard),
            ["rooms"] = noChange ? new JsonArray() : new JsonArray(edit),
            ["component_classes"] = newClass is null ? new JsonArray() : new JsonArray(newClass)
        };
    }

    static JsonObject Slice(JsonElement parameters, PCB.IPCB_ConfinementConstraint[] rooms, PCB.IPCB_ObjectClass[] classes,
        Dictionary<string, PCB.IPCB_Component[]> components)
    {
        var roomName = JsonFields.String(parameters, "room") ?? throw new ApiException(400, "FIELD_REQUIRED", "room");
        var newRoom = JsonFields.String(parameters, "new_room") ?? throw new ApiException(400, "FIELD_REQUIRED", "new_room");
        var newClassName = JsonFields.String(parameters, "new_component_class") ?? newRoom;
        if (!parameters.TryGetProperty("line_nm", out var lineElement))
            throw new ApiException(400, "FIELD_REQUIRED", "line_nm");
        var line = RoomPlanCore.Points(JsonNode.Parse(lineElement.GetRawText()));
        var lineJson = new JsonArray(line.Select(p => (JsonNode?)new JsonArray(p.X, p.Y)).ToArray());
        var existing = classes.Where(value => string.Equals(value.GetState_Name(), newClassName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (existing.Length > 1)
            throw new ApiException(409, "ROOM_COMPONENT_CLASS_AMBIGUOUS", newClassName);
        // A re-plan of an applied slice: the new room exists bound to the new class. Anything else under that name is taken.
        var taken = rooms.Where(value => string.Equals(value.GetState_Name(), newRoom, StringComparison.OrdinalIgnoreCase)).ToArray();
        var again = taken.Length == 1 && string.Equals(RoomClass(taken[0]), newClassName, StringComparison.OrdinalIgnoreCase);
        if (taken.Length > 0 && !again)
            throw new ApiException(409, "ROOM_NAME_TAKEN", newRoom);
        if (again && !rooms.Any(value => string.Equals(value.GetState_Name(), roomName, StringComparison.OrdinalIgnoreCase)))
            return new JsonObject  // the default empty_class=remove dropped the emptied old room
            {
                ["status"] = "no-change", ["already_sliced"] = "room-removed", ["line_nm"] = lineJson,
                ["members_right_of_line"] = new JsonArray(), ["members_not_on_board"] = new JsonArray(),
                ["rooms"] = new JsonArray(), ["component_classes"] = new JsonArray(), ["emptied_component_class"] = null
            };
        var room = Single(rooms, roomName);
        var boundary = Enumerable.Range(0, room.GetState_PointCount()).Select(index =>
        {
            var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(room, index);
            if ((int)segment.Kind != (int)AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"))
                throw new ApiException(422, "ROOM_SLICE_ARC_UNSUPPORTED", room.GetState_Name() ?? "");
            return new RoomPlanCore.Point(NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy));
        }).ToArray();
        if (again && !RoomPlanCore.AlreadySliced(boundary, line))
            throw new ApiException(409, "ROOM_NAME_TAKEN", newRoom + " exists and the slice line still cuts " + roomName);
        var className = RoomClass(room);
        var classMembers = Members(SingleClass(classes, className));
        var notOnBoard = classMembers.Where(designator => !components.ContainsKey(designator)).ToArray();
        var members = OnBoard(classMembers, notOnBoard, className);
        var rightMembers = members.Where(designator =>
        {
            var box = Box(components, designator);
            return RoomPlanCore.Side(line, new RoomPlanCore.Point((box[0] + box[2]) / 2, (box[1] + box[3]) / 2)) < 0;
        }).ToArray();
        var classPlan = RoomPlanCore.SliceClasses(className, classMembers, newClassName, existing.Length == 1 ? Members(existing[0]) : null,
            rightMembers, JsonFields.String(parameters, "empty_class"));
        var dropOldRoom = classPlan["emptied_component_class"] is not null && (string?)classPlan["empty_class"] == "remove";
        var roomEdits = new JsonArray();
        if (dropOldRoom)  // a class still bound to a room cannot be deleted, so the emptied room goes first
            roomEdits.Add(new JsonObject { ["name"] = room.GetState_Name() ?? "", ["action"] = "remove", ["component_class"] = className });
        if (!again)
        {
            var layer = PCB.IPCB_ConfinementConstraintHelper.GetState_ConstraintLayer(room);
            var (left, right) = RoomPlanCore.Slice(boundary, line);
            if (!dropOldRoom)
                roomEdits.Add(RoomEdit(room.GetState_Name() ?? "", "update", className, RoomPlanCore.Shape(Snap(left)), layer, room));
            roomEdits.Add(RoomEdit(newRoom, "create", newClassName, RoomPlanCore.Shape(Snap(right)), layer, room));
        }
        var classEdits = (JsonArray)classPlan["component_classes"]!.DeepClone();
        return new JsonObject
        {
            ["status"] = roomEdits.Count == 0 && classEdits.Count == 0 ? "no-change" : "planned",
            ["already_sliced"] = again ? "room-left-of-line" : null,
            ["line_nm"] = lineJson,
            ["members_right_of_line"] = Array(rightMembers),
            ["members_not_on_board"] = Array(notOnBoard),
            ["rooms"] = roomEdits,
            ["component_classes"] = classEdits,
            ["emptied_component_class"] = classPlan["emptied_component_class"]?.DeepClone(),
            ["empty_class"] = classPlan["empty_class"]!.DeepClone()
        };
    }

    static JsonObject RoomEdit(string name, string action, string className, JsonObject piece, PCB.TV6_Layer layer, PCB.IPCB_ConfinementConstraint? template)
    {
        var edit = new JsonObject
        {
            ["name"] = name,
            ["action"] = action,
            ["component_class"] = className,
            ["boundary_nm"] = piece["boundary_nm"]!.DeepClone(),
            ["shape_kind"] = piece["shape_kind"]!.DeepClone(),
            ["rectangle_nm"] = piece["rectangle_nm"]?.DeepClone(),
            ["area_mm2"] = piece["area_mm2"]!.DeepClone(),
            ["constraint_layer_id"] = (int)layer,
            ["constraint_layer_name"] = layer.ToString(),
            ["confinement_style"] = template is null ? (int)AltiumEnum.Value<PCB.TConfinementStyle>("eConfineIn") : (int)PCB.IPCB_ConfinementConstraintHelper.GetState_Kind(template),
            ["lock_components"] = template?.GetState_LockComponents() ?? false,
            ["enabled"] = template?.GetState_DRCEnabled() ?? true
        };
        return edit;
    }

    static bool SameOutline(PCB.IPCB_ConfinementConstraint room, JsonObject piece)
    {
        var current = RoomPlanCore.Canonical(Enumerable.Range(0, room.GetState_PointCount()).Select(index =>
        {
            var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(room, index);
            return new RoomPlanCore.Point(NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy));
        }).ToArray());
        var wanted = RoomPlanCore.Points(piece["boundary_nm"]);
        return RoomPlanCore.Canonical(wanted).SequenceEqual(current);
    }

    /// <summary>Every vertex on Altium's coordinate lattice, so the design.pcb round trip reads back exactly.</summary>
    static RoomPlanCore.Point[] Snap(RoomPlanCore.Point[] points) =>
        RoomPlanCore.Canonical(points.Select(p => new RoomPlanCore.Point(NativeUnits.CoordToNanometers(NativeUnits.NanometersToCoord(p.X)),
            NativeUnits.CoordToNanometers(NativeUnits.NanometersToCoord(p.Y)))).ToArray());

    static string[] OnBoard(string[] members, string[] notOnBoard, string className)
    {
        var present = members.Except(notOnBoard, StringComparer.Ordinal).ToArray();
        return present.Length > 0 ? present
            : throw new ApiException(422, "ROOM_COMPONENT_CLASS_NO_BOARD_MEMBERS", className, new { members_not_on_board = notOnBoard });
    }

    static long[] Box(Dictionary<string, PCB.IPCB_Component[]> components, string designator)
    {
        if (!components.TryGetValue(designator, out var matches))
            throw new ApiException(404, "PCB_COMPONENT_NOT_FOUND", designator);
        if (matches.Length != 1)
            throw new ApiException(409, "PCB_COMPONENT_AMBIGUOUS", designator);
        var box = McadActions.FootprintBounds(matches[0]);
        return [NativeUnits.CoordToNanometers(box.X1), NativeUnits.CoordToNanometers(box.Y1), NativeUnits.CoordToNanometers(box.X2), NativeUnits.CoordToNanometers(box.Y2)];
    }

    static PCB.IPCB_ConfinementConstraint Single(PCB.IPCB_ConfinementConstraint[] rooms, string name)
    {
        var matches = rooms.Where(value => string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ApiException(404, "ROOM_NOT_FOUND", name),
            _ => throw new ApiException(409, "ROOM_AMBIGUOUS", name)
        };
    }

    static string RoomClass(PCB.IPCB_ConfinementConstraint room)
    {
        var match = ComponentClassScope.Match(room.GetState_Scope1Expression() ?? "");
        if (!match.Success)
            throw new ApiException(422, "ROOM_SCOPE_NOT_COMPONENT_CLASS", room.GetState_Name() ?? "", new { scope = room.GetState_Scope1Expression() });
        return match.Groups["name"].Value;
    }

    static PCB.IPCB_ObjectClass SingleClass(PCB.IPCB_ObjectClass[] classes, string name)
    {
        var matches = classes.Where(value => string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ApiException(404, "ROOM_COMPONENT_CLASS_NOT_FOUND", name),
            _ => throw new ApiException(409, "ROOM_COMPONENT_CLASS_AMBIGUOUS", name)
        };
    }

    static string[] Members(PCB.IPCB_ObjectClass value) => Enumerable.Range(0, ((PCB.IPCB_ObjectClass2)value).GetState_MembersCount())
        .Select(value.GetState_MemberName).Where(name => !string.IsNullOrEmpty(name)).Select(name => name!).Order(StringComparer.Ordinal).ToArray();

    static PCB.TV6_Layer Layer(string side) => side switch
    {
        "top" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"),
        "bottom" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"),
        _ => throw new ApiException(400, "ROOM_LAYER_INVALID", "layer is top or bottom.")
    };

    static string Designator(PCB.IPCB_Component component) => PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";

    static JsonArray Array(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)value).ToArray());

    static long Nm(double mm) => (long)Math.Round(mm * 1_000_000);

    static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
