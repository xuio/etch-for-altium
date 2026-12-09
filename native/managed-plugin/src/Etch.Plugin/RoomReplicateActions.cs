using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>Multi-channel layout replication ("copy room formats"): etch computes the target poses from a source room and
/// writes them through <c>pcb.room.apply</c>. Components are matched across channels by the last segment of their source
/// unique id (the same schematic part in every channel). Translation only: every target keeps the source's relative
/// layout, offset by the difference of the rooms' lower-left corners.</summary>
internal static partial class RoomActions
{
    internal static object ReplicatePlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.layout.replicate.plan params", "path", "source_room", "target_rooms", "placement", "room_shape", "copper");
        var path = RequirePath(parameters);
        var sourceName = RequiredString(parameters, "source_room");
        var placement = JsonFields.Bool(parameters, "placement", true);
        var roomShape = JsonFields.Bool(parameters, "room_shape", true);
        var copper = JsonFields.Bool(parameters, "copper", false);
        var requested = parameters.TryGetProperty("target_rooms", out var targetsElement) && targetsElement.ValueKind == JsonValueKind.Array
            ? targetsElement.EnumerateArray().Select(value => value.GetString() ?? throw new ApiException(400, "STRING_REQUIRED", "target_rooms")).ToArray() : null;
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.layout.replicate.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var board = Board(path);
        var primitives = Objects(board);
        var rooms = PcbRuleActions.Rules(board).Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
            .Cast<PCB.IPCB_ConfinementConstraint>().ToArray();
        var classes = ComponentClasses(primitives);
        var components = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>().ToArray();
        var byDesignator = components.GroupBy(Designator, StringComparer.OrdinalIgnoreCase).ToDictionary(value => value.Key, value => value.First(), StringComparer.OrdinalIgnoreCase);
        var source = rooms.FirstOrDefault(value => (value.GetState_Name() ?? "").Equals(sourceName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(404, "SOURCE_ROOM_NOT_FOUND", sourceName, new { rooms = rooms.Select(value => value.GetState_Name()).ToArray() });
        var sourceMembers = RoomMembers(source, classes, byDesignator);
        if (sourceMembers.Count == 0)
            throw new ApiException(409, "SOURCE_ROOM_HAS_NO_CLASS_MEMBERS", sourceName, new { scope = source.GetState_Scope1Expression() });
        var conflicts = new List<object>();
        var sourceByKey = KeyedMembers(sourceMembers, sourceName, conflicts);
        var targets = requested is null
            ? rooms.Where(value => value != source && RoomMembers(value, classes, byDesignator).Select(ChannelKey).Intersect(sourceByKey.Keys, StringComparer.Ordinal).Any()).ToArray()
            : requested.Select(name => rooms.FirstOrDefault(value => (value.GetState_Name() ?? "").Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ApiException(404, "TARGET_ROOM_NOT_FOUND", name)).ToArray();
        targets = [.. targets.OrderBy(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase)];
        if (targets.Length == 0)
            throw new ApiException(409, "NO_TARGET_ROOMS", "No room shares a channel component with the source room.", new { source_room = sourceName });
        var sourceBox = PCB.IPCB_PrimitiveHelper.BoundingRectangle(source);
        var sourcePads = copper ? PadNets(primitives, sourceMembers) : [];
        var sourceCopper = copper ? RoomCopper(board, primitives, (sourceBox.X1, sourceBox.Y1, sourceBox.X2, sourceBox.Y2)) : [];
        var operations = new List<Dictionary<string, object?>>();
        var summaries = new List<object>();
        foreach (var target in targets)
        {
            var targetName = target.GetState_Name() ?? "";
            if (target == source)
                throw new ApiException(400, "TARGET_IS_SOURCE", targetName);
            var targetBox = PCB.IPCB_PrimitiveHelper.BoundingRectangle(target);
            var dx = NativeUnits.CoordToNanometers(targetBox.X1) - NativeUnits.CoordToNanometers(sourceBox.X1);
            var dy = NativeUnits.CoordToNanometers(targetBox.Y1) - NativeUnits.CoordToNanometers(sourceBox.Y1);
            var targetMembers = RoomMembers(target, classes, byDesignator);
            var targetByKey = KeyedMembers(targetMembers, targetName, conflicts);
            var pairs = sourceByKey.Where(pair => targetByKey.ContainsKey(pair.Key)).Select(pair => (Source: pair.Value, Target: targetByKey[pair.Key])).OrderBy(pair => Designator(pair.Target), StringComparer.OrdinalIgnoreCase).ToArray();
            var moved = 0;
            var locked = new List<string>();
            if (placement)
                foreach (var (from, to) in pairs)
                {
                    var detail = ComponentDetail(from);
                    var now = ComponentDetail(to);
                    var at = new[] { detail.x_nm + dx, detail.y_nm + dy };
                    var rotation = (long)Math.Round(detail.rotation_deg * 1_000_000) % 360_000_000;
                    if (Math.Abs(now.x_nm - at[0]) <= 10 && Math.Abs(now.y_nm - at[1]) <= 10 && Math.Abs(now.rotation_deg - rotation / 1_000_000.0) < 0.000001 && now.bottom_side == detail.bottom_side)
                        continue;
                    if (now.locked)
                        locked.Add(now.designator);
                    moved++;
                    operations.Add(Op("component-placement", $"replicate/{targetName}/component/{now.designator}", targetName, new()
                    {
                        ["designator"] = now.designator,
                        ["source_hierarchical_path"] = to.GetState_SourceHierarchicalPath() ?? "",
                        ["at_nm"] = at,
                        ["rotation_udeg"] = rotation,
                        ["side"] = detail.bottom_side ? "bottom" : "top",
                        ["locked"] = now.locked
                    }));
                }
            var shaped = false;
            if (roomShape)
            {
                var points = RoomPoints(source).Select(point => new[] { point[0] + dx, point[1] + dy }).ToArray();
                var current = RoomPoints(target);
                if (current.Length != points.Length || current.Zip(points).Any(pair => Math.Abs(pair.First[0] - pair.Second[0]) > 10 || Math.Abs(pair.First[1] - pair.Second[1]) > 10))
                {
                    shaped = true;
                    operations.Add(Op("room-shape", $"replicate/{targetName}/room", targetName, new() { ["room"] = targetName, ["points_nm"] = points }));
                }
            }
            var copied = 0;
            var skippedNets = new SortedSet<string>(StringComparer.Ordinal);
            if (copper)
            {
                var targetPads = PadNets(primitives, targetMembers);
                var nets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (from, to) in pairs)
                    foreach (var pad in sourcePads.Where(value => value.Key.Designator.Equals(Designator(from), StringComparison.OrdinalIgnoreCase)))
                        if (targetPads.TryGetValue((Designator(to), pad.Key.Pad), out var targetNet) && !nets.ContainsKey(pad.Value))
                            nets[pad.Value] = targetNet;
                var mappedTargetNets = nets.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var targetCopper = RoomCopper(board, primitives, (targetBox.X1, targetBox.Y1, targetBox.X2, targetBox.Y2)).Where(value => NetName(value) is { } net && mappedTargetNets.Contains(net)
                    && !(value.GetState_UniqueId() ?? "").StartsWith("replicate", StringComparison.OrdinalIgnoreCase) && value.GetState_UnionIndex() < 0x40000000).ToArray();
                if (targetCopper.Length > 0)
                    conflicts.Add(new { code = "target-room-has-copper", room = targetName, count = targetCopper.Length, nets = targetCopper.Select(NetName).Distinct().Order(StringComparer.Ordinal).Take(20).ToArray(), fix = "remove that copper first or plan with copper=false" });
                foreach (var primitive in sourceCopper)
                {
                    var net = NetName(primitive) ?? "";
                    if (!nets.TryGetValue(net, out var targetNet))
                    {
                        skippedNets.Add(net);
                        continue;
                    }
                    copied++;
                    operations.Add(Op(Family(primitive), $"replicate/{targetName}/{Family(primitive)}/{primitive.GetState_UniqueId()}".ToLowerInvariant(), targetName, CopperProps(board, primitive, targetNet, dx, dy)));
                }
            }
            summaries.Add(new
            {
                room = targetName,
                offset_nm = new[] { dx, dy },
                matched = pairs.Length,
                moved,
                locked,
                room_shape = shaped,
                copper_copied = copied,
                copper_skipped_nets = skippedNets.ToArray(),
                unmatched_source = sourceByKey.Keys.Except(targetByKey.Keys, StringComparer.Ordinal).Select(key => Designator(sourceByKey[key])).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                unmatched_target = targetByKey.Keys.Except(sourceByKey.Keys, StringComparer.Ordinal).Select(key => Designator(targetByKey[key])).Order(StringComparer.OrdinalIgnoreCase).ToArray()
            });
        }
        var planHash = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(operations)))).ToLowerInvariant();
        var result = new
        {
            status = operations.Count == 0 ? "no-op" : conflicts.Count == 0 ? "planned" : "blocked",
            path,
            expected_sha256 = HashFile(path),
            source_room = source.GetState_Name(),
            match = "source unique id (last segment), same part in every channel",
            targets = summaries,
            operation_count = operations.Count,
            plan = new
            {
                plan_hash = planHash,
                applicable = conflicts.Count == 0,
                conflicts,
                bind_instance_classes = false,
                operations
            },
            apply_with = operations.Any(value => value["family"] is "component-placement" && ((Dictionary<string, object?>)value["properties"]!)["locked"] is true)
                ? "pcb.room.apply {path, expected_sha256, plan, allow_locked_components: true} (locked parts stay locked)" : "pcb.room.apply {path, expected_sha256, plan}",
            authority = "AD26 typed IPCB_Component/IPCB_ConfinementConstraint/routed-primitive reads; no Altium command"
        };
        return guard.Seal(result);
    }

    private static Dictionary<string, object?> Op(string family, string address, string instance, Dictionary<string, object?> properties) => new()
    {
        ["action"] = "create",
        ["family"] = family,
        ["address"] = address.ToLowerInvariant(),
        ["instance_id"] = instance,
        ["properties"] = properties
    };

    /// <summary>The channel-independent key: the last segment of the source unique id (<c>\2CH\CH-C3</c> -> <c>CH-C3</c>).</summary>
    internal static string ChannelKey(PCB.IPCB_Component component)
    {
        var id = component.GetState_SourceUniqueId() ?? "";
        var cut = id.LastIndexOf('\\');
        return cut >= 0 ? id[(cut + 1)..] : id;
    }

    private static List<PCB.IPCB_Component> RoomMembers(PCB.IPCB_ConfinementConstraint room, PCB.IPCB_ObjectClass[] classes, Dictionary<string, PCB.IPCB_Component> byDesignator)
    {
        var scope = (room.GetState_Scope1Expression() ?? "").Replace(" ", "");
        const string prefix = "InComponentClass('";
        if (!scope.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !scope.EndsWith("')", StringComparison.Ordinal))
            return [];
        var name = scope[prefix.Length..^2];
        var objectClass = classes.FirstOrDefault(value => (value.GetState_Name() ?? "").Replace(" ", "").Equals(name, StringComparison.OrdinalIgnoreCase));
        if (objectClass is null)
            return [];
        var count = ((PCB.IPCB_ObjectClass2)objectClass).GetState_MembersCount();
        return [.. Enumerable.Range(0, count).Select(objectClass.GetState_MemberName).Where(byDesignator.ContainsKey).Select(member => byDesignator[member])];
    }

    private static Dictionary<string, PCB.IPCB_Component> KeyedMembers(List<PCB.IPCB_Component> members, string room, List<object> conflicts)
    {
        var keyed = new Dictionary<string, PCB.IPCB_Component>(StringComparer.Ordinal);
        foreach (var group in members.GroupBy(ChannelKey, StringComparer.Ordinal))
        {
            if (group.Key.Length == 0 || group.Count() > 1)
            {
                conflicts.Add(new { code = group.Key.Length == 0 ? "component-without-source-id" : "channel-key-ambiguous", room, key = group.Key, designators = group.Select(Designator).ToArray() });
                continue;
            }
            keyed[group.Key] = group.First();
        }
        return keyed;
    }

    private static long[][] RoomPoints(PCB.IPCB_ConfinementConstraint room) => [.. Enumerable.Range(0, room.GetState_PointCount()).Select(index =>
    {
        var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(room, index);
        return new[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy) };
    })];

    private static void SetRoomPoints(PCB.IPCB_ConfinementConstraint room, long[][] points)
    {
        room.SetState_PointCount(points.Length);
        for (var index = 0; index < points.Length; index++)
            PCB.IPCB_ConfinementConstraintHelper.SetState_Segments(room, index, new PCB.PolySegment
            {
                Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"),
                Vx = NativeUnits.NanometersToCoord(points[index][0]),
                Vy = NativeUnits.NanometersToCoord(points[index][1])
            });
    }

    private static PCB.IPCB_ConfinementConstraint RoomByName(PCB.IPCB_Board board, string name) => PcbRuleActions.Rules(board)
        .Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
        .Cast<PCB.IPCB_ConfinementConstraint>().FirstOrDefault(value => (value.GetState_Name() ?? "").Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ApiException(404, "ROOM_NOT_FOUND", name);

    private static void ApplyRoomShape(PCB.IPCB_Board board, JsonElement properties)
    {
        var room = RoomByName(board, RequiredString(properties, "room"));
        var points = ParsePoints(properties.GetProperty("points_nm"), "points_nm").Select(value => value.ToArray()).ToArray();
        if (points.Length < 3)
            throw new ApiException(400, "ROOM_SHAPE_POINTS_REQUIRED", "points_nm needs at least 3 points.");
        SetRoomPoints(room, points);
    }

    private static object? RoomShapeDifference(PCB.IPCB_Board board, string address, JsonElement properties)
    {
        var name = RequiredString(properties, "room");
        var room = PcbRuleActions.Rules(board).Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
            .Cast<PCB.IPCB_ConfinementConstraint>().FirstOrDefault(value => (value.GetState_Name() ?? "").Equals(name, StringComparison.OrdinalIgnoreCase));
        if (room is null)
            return new { address, code = "room-missing", room = name };
        var expected = ParsePoints(properties.GetProperty("points_nm"), "points_nm");
        var actual = RoomPoints(room);
        return PointRingsNear(expected, actual) ? null : new { address, code = "room-shape-mismatch", room = name, expected_nm = expected, actual_nm = actual };
    }

    /// <summary>Net of every pad of the given components, by (designator, pad name).</summary>
    private static Dictionary<(string Designator, string Pad), string> PadNets(PCB.IPCB_Primitive[] primitives, List<PCB.IPCB_Component> members)
    {
        var set = members.ToHashSet();
        var nets = new Dictionary<(string, string), string>();
        foreach (var pad in primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")).Cast<PCB.IPCB_Pad>())
            if (pad.Internal_GetState_Component() is PCB.IPCB_Component owner && set.Contains(owner) && NetName(pad) is { Length: > 0 } net)
                nets[(Designator(owner), pad.GetState_Name() ?? "")] = net;
        return nets;
    }

    /// <summary>Free tracks, arcs and vias whose bounding box lies inside the room's bounding box.</summary>
    private static PCB.IPCB_Primitive[] RoomCopper(PCB.IPCB_Board board, PCB.IPCB_Primitive[] primitives, (int X1, int Y1, int X2, int Y2) box) => [.. primitives
        .Where(value => Family(value) is "track" or "arc" or "via" && !value.GetState_InComponent() && !value.GetState_InPolygon())
        .Where(value => { var own = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value); return own.X1 >= box.X1 && own.Y1 >= box.Y1 && own.X2 <= box.X2 && own.Y2 <= box.Y2; })
        .OrderBy(value => value.GetState_UniqueId(), StringComparer.Ordinal)];

    private static Dictionary<string, object?> CopperProps(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, string net, long dx, long dy)
    {
        long[] Shift(int x, int y) => [NativeUnits.CoordToNanometers(x) + dx, NativeUnits.CoordToNanometers(y) + dy];
        var props = new Dictionary<string, object?> { ["net_name"] = net };
        switch (Family(primitive))
        {
            case "track":
                var track = (PCB.IPCB_Track)primitive;
                props["layer"] = LayerName(board, primitive);
                props["start_nm"] = Shift(track.GetState_X1(), track.GetState_Y1());
                props["end_nm"] = Shift(track.GetState_X2(), track.GetState_Y2());
                props["width_nm"] = NativeUnits.CoordToNanometers(track.GetState_Width());
                break;
            case "arc":
                var arc = (PCB.IPCB_Arc)primitive;
                props["layer"] = LayerName(board, primitive);
                props["center_nm"] = Shift(arc.GetState_CenterX(), arc.GetState_CenterY());
                props["radius_nm"] = NativeUnits.CoordToNanometers(arc.GetState_Radius());
                props["line_width_nm"] = NativeUnits.CoordToNanometers(arc.GetState_LineWidth());
                props["start_angle_udeg"] = (long)Math.Round(arc.GetState_StartAngle() * 1_000_000);
                props["end_angle_udeg"] = (long)Math.Round(arc.GetState_EndAngle() * 1_000_000);
                break;
            case "via":
                var via = (PCB.IPCB_Via)primitive;
                props["at_nm"] = Shift(via.GetState_XLocation(), via.GetState_YLocation());
                props["diameter_nm"] = NativeUnits.CoordToNanometers(via.GetState_Size());
                props["hole_diameter_nm"] = NativeUnits.CoordToNanometers(via.GetState_HoleSize());
                props["start_layer"] = ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(via));
                props["stop_layer"] = ViaLayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(via));
                break;
        }
        return props;
    }
}
