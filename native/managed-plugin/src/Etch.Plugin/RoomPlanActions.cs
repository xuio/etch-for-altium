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
            "margin_mm", "layer", "line_nm", "new_room", "new_component_class", "empty_class", "rooms", "region_nm", "spacing_mm", "layout", "artifact_path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var op = JsonFields.String(parameters, "op") ?? throw new ApiException(400, "FIELD_REQUIRED", "op");
        if (op is not ("wrap" or "slice" or "arrange"))
            throw new ApiException(400, "ROOM_PLAN_OP_INVALID", "op is wrap, slice or arrange (create/edit/remove: design.pcb.plan room resources; components inside a room: pcb.placement.plan room=<name>).");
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
            result = op switch
            {
                "wrap" => Wrap(parameters, rooms, classes, components),
                "slice" => Slice(parameters, rooms, classes, components),
                _ => Arrange(parameters, board, rooms, classes, components)
            };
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

    /// <summary>op=arrange (Design > Rooms > Arrange Rooms, by typed geometry; no ArrangeComponents process call): each
    /// selected room and its class members move as one rigid block into a grid (or one row) right of the board outline,
    /// or inside region_nm. Rooms not selected are obstacles. Members are written as component poses, rooms as outline
    /// updates; the plan lists the per-room delta. Locked members and members shared by two selected rooms are refused.</summary>
    static JsonObject Arrange(JsonElement parameters, PCB.IPCB_Board board, PCB.IPCB_ConfinementConstraint[] rooms, PCB.IPCB_ObjectClass[] classes,
        Dictionary<string, PCB.IPCB_Component[]> components)
    {
        var spacing = Nm(JsonFields.Double(parameters, "spacing_mm", 1.0));
        var layout = JsonFields.String(parameters, "layout", "grid")!;
        long[]? region = null;
        if (parameters.TryGetProperty("region_nm", out var regionElement))
        {
            var corners = RoomPlanCore.Points(JsonNode.Parse(regionElement.GetRawText()));
            if (corners.Length != 2)
                throw new ApiException(400, "ROOM_ARRANGE_REGION_INVALID", "region_nm is [[x1,y1],[x2,y2]].");
            region = [Math.Min(corners[0].X, corners[1].X), Math.Min(corners[0].Y, corners[1].Y), Math.Max(corners[0].X, corners[1].X), Math.Max(corners[0].Y, corners[1].Y)];
        }
        var selected = parameters.TryGetProperty("rooms", out _)
            ? JsonFields.Strings(parameters, "rooms").Select(name => Single(rooms, name)).ToArray()
            : rooms.Where(room => ComponentClassScope.IsMatch(room.GetState_Scope1Expression() ?? "")).ToArray();
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        var blocks = new List<(PCB.IPCB_ConfinementConstraint Room, string Name, string Class, RoomPlanCore.Point[] Outline, string[] Members, string[] NotOnBoard)>();
        var items = new List<RoomPlanCore.ArrangeItem>();
        foreach (var room in selected)
        {
            var name = room.GetState_Name() ?? "";
            var className = RoomClass(room);
            var all = Members(SingleClass(classes, className));
            var members = all.Where(components.ContainsKey).ToArray();
            foreach (var designator in members)
                if (!owner.TryAdd(designator, name))
                    throw new ApiException(409, "ROOM_ARRANGE_MEMBER_SHARED", designator, new { rooms = new[] { owner[designator], name } });
            var locked = members.Where(designator => PcbMirrorActions.Component(Only(components, designator))["locked"]?.GetValue<bool>() == true).ToArray();
            if (locked.Length > 0)
                throw new ApiException(409, "ROOM_ARRANGE_MEMBER_LOCKED", name, new { locked });
            var outline = Outline(room);
            var box = Bounds(outline.Select(p => new long[] { p.X, p.Y, p.X, p.Y }).Concat(members.Select(designator => Box(components, designator))));
            blocks.Add((room, name, className, outline, members, all.Except(members, StringComparer.Ordinal).ToArray()));
            items.Add(new RoomPlanCore.ArrangeItem(name, box));
        }
        var obstacles = rooms.Except(selected).Select(room => Bounds(Outline(room).Select(p => new long[] { p.X, p.Y, p.X, p.Y }))).ToList();
        var outlineVertices = (PcbCopperActions.OutlineRaw(board)["segments"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(segment => segment["vertex_nm"] as JsonArray).OfType<JsonArray>().Select(v => new long[] { v[0]!.GetValue<long>(), v[1]!.GetValue<long>(), v[0]!.GetValue<long>(), v[1]!.GetValue<long>() }).ToArray();
        var boardBox = outlineVertices.Length >= 3 ? Bounds(outlineVertices) : null;
        var placements = RoomPlanCore.Arrange(items, region, boardBox, obstacles, spacing, layout).ToDictionary(p => p.Name, StringComparer.Ordinal);
        var roomEdits = new JsonArray();
        var moves = new JsonArray();
        var arranged = new JsonArray();
        foreach (var block in blocks.OrderBy(block => block.Name, StringComparer.Ordinal))
        {
            var placement = placements[block.Name];
            arranged.Add(new JsonObject
            {
                ["room"] = block.Name,
                ["delta_nm"] = new JsonArray(placement.Dx, placement.Dy),
                ["to_box_nm"] = new JsonArray(placement.To.Select(v => (JsonNode?)v).ToArray()),
                ["members"] = Array(block.Members),
                ["members_not_on_board"] = Array(block.NotOnBoard)
            });
            if (placement.Dx == 0 && placement.Dy == 0)
                continue;
            var moved = block.Outline.Select(p => new RoomPlanCore.Point(p.X + placement.Dx, p.Y + placement.Dy)).ToArray();
            roomEdits.Add(RoomEdit(block.Name, "update", block.Class, RoomPlanCore.Shape(RoomPlanCore.Canonical(moved)),
                PCB.IPCB_ConfinementConstraintHelper.GetState_ConstraintLayer(block.Room), block.Room));
            foreach (var designator in block.Members)
            {
                var pose = PcbMirrorActions.Component(Only(components, designator));
                var at = pose["at_nm"]!.AsArray();
                moves.Add(new JsonObject
                {
                    ["designator"] = designator,
                    ["room"] = block.Name,
                    ["from"] = new JsonObject { ["at_nm"] = at.DeepClone(), ["rotation_udeg"] = pose["rotation_udeg"]!.DeepClone() },
                    ["to"] = new JsonObject
                    {
                        ["at_nm"] = new JsonArray(at[0]!.GetValue<long>() + placement.Dx, at[1]!.GetValue<long>() + placement.Dy),
                        ["rotation_udeg"] = pose["rotation_udeg"]!.DeepClone()
                    }
                });
            }
        }
        return new JsonObject
        {
            ["status"] = roomEdits.Count == 0 ? "no-change" : "planned",
            ["route"] = "typed geometry (RoomPlanCore.Arrange shelf packing); writer design.pcb.apply (room outline + component pose setters); no ArrangeComponents process call",
            ["target"] = region is null ? "outside-board" : "region",
            ["layout"] = layout,
            ["spacing_nm"] = spacing,
            ["board_box_nm"] = boardBox is null ? null : new JsonArray(boardBox.Select(v => (JsonNode?)v).ToArray()),
            ["arranged"] = arranged,
            ["rooms"] = roomEdits,
            ["moves"] = moves,
            ["component_classes"] = new JsonArray()
        };
    }

    static RoomPlanCore.Point[] Outline(PCB.IPCB_ConfinementConstraint room) => Enumerable.Range(0, room.GetState_PointCount()).Select(index =>
    {
        var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(room, index);
        return new RoomPlanCore.Point(NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy));
    }).ToArray();

    static long[] Bounds(IEnumerable<long[]> boxes)
    {
        var all = boxes.ToArray();
        return [all.Min(b => b[0]), all.Min(b => b[1]), all.Max(b => b[2]), all.Max(b => b[3])];
    }

    static PCB.IPCB_Component Only(Dictionary<string, PCB.IPCB_Component[]> components, string designator) =>
        components[designator].Length == 1 ? components[designator][0] : throw new ApiException(409, "PCB_COMPONENT_AMBIGUOUS", designator);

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
        var oldRoomExists = rooms.Any(value => string.Equals(value.GetState_Name(), roomName, StringComparison.OrdinalIgnoreCase));
        var room = oldRoomExists ? Single(rooms, roomName) : null;
        var boundary = room is not { } found ? null : Enumerable.Range(0, found.GetState_PointCount()).Select(index =>
        {
            var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(found, index);
            if ((int)segment.Kind != (int)AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"))
                throw new ApiException(422, "ROOM_SLICE_ARC_UNSUPPORTED", found.GetState_Name() ?? "");
            return new RoomPlanCore.Point(NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy));
        }).ToArray();
        var className = room is null ? "" : RoomClass(room);
        var classMembers = room is null ? [] : Members(SingleClass(classes, className));
        // An applied slice (new room bound to the new class) re-plans to no-change or the missing class edits; the
        // core decides, including the old room gone (empty_class=remove) or left with an empty class (keep).
        var (decision, reason) = RoomPlanCore.SliceReplan(again, oldRoomExists,
            again && boundary is not null && RoomPlanCore.AlreadySliced(boundary, line), classMembers.Length);
        switch (decision)
        {
            case "room-not-found":
                throw new ApiException(404, "ROOM_NOT_FOUND", roomName);
            case "name-taken":
                throw new ApiException(409, "ROOM_NAME_TAKEN", newRoom + " exists and the slice line still cuts " + roomName);
            case "no-change":
                return new JsonObject
                {
                    ["status"] = "no-change", ["already_sliced"] = reason, ["room"] = roomName, ["new_room"] = newRoom,
                    ["new_component_class"] = newClassName,
                    ["note"] = reason == "room-removed"
                        ? $"Room {roomName} not found; {newRoom} bound to class {newClassName} exists, so this is taken as an applied slice whose emptied room {roomName} was removed. If {roomName} is not the sliced room's name, re-plan with the right name."
                        : $"Class {className} of room {roomName} is empty (empty_class=keep); nothing left to move into {newRoom}.",
                    ["line_nm"] = lineJson, ["members_right_of_line"] = new JsonArray(), ["members_not_on_board"] = new JsonArray(),
                    ["rooms"] = new JsonArray(), ["component_classes"] = new JsonArray(), ["emptied_component_class"] = null
                };
        }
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
            roomEdits.Add(new JsonObject { ["name"] = room!.GetState_Name() ?? "", ["action"] = "remove", ["component_class"] = className });
        if (!again)
        {
            var layer = PCB.IPCB_ConfinementConstraintHelper.GetState_ConstraintLayer(room!);
            var (left, right) = RoomPlanCore.Slice(boundary!, line);
            if (!dropOldRoom)
                roomEdits.Add(RoomEdit(room!.GetState_Name() ?? "", "update", className, RoomPlanCore.Shape(Snap(left)), layer, room));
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
