using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>pcb.placement.plan: read-only placement proposal for named components or a room's members inside the room or
/// a rectangle. Reads poses, locks, courtyards (component primitives on the courtyard layers; fallback = pads and 3D
/// bodies grown by the courtyard margin), pins with nets, board outline and board keepouts through the typed API, then
/// runs the SDK-free PlacementPlanCore. Mode native runs Altium's own IPCB_ConfinementConstraint.ArrangeComponents on a
/// scratch copy of the board (never on the target) and scores its result the same way. The target document is never
/// modified; the output is the component pose edits for design.pcb.plan/apply.</summary>
internal static class PcbPlacementActions
{
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.placement.plan params", "path", "room", "rectangle_nm", "designators", "grid_mm", "gap_mm",
            "courtyard_layers", "courtyard_margin_mm", "rotations", "mode", "connectors", "connector_placement", "connector_edge_offset_mm", "artifact_path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var roomName = JsonFields.String(parameters, "room");
        var rectangle = parameters.TryGetProperty("rectangle_nm", out var rect) ? rect.EnumerateArray().Select(value => value.GetInt64()).ToArray() : null;
        if ((roomName is null) == (rectangle is null) || rectangle is { Length: not 4 })
            throw new ApiException(400, "PLACEMENT_REGION_REQUIRED", "Give exactly one of room (name) or rectangle_nm [x1, y1, x2, y2].");
        var mode = JsonFields.String(parameters, "mode", "planner")!;
        if (mode is not ("planner" or "native"))
            throw new ApiException(400, "PLACEMENT_MODE_INVALID", "mode is planner or native.");
        if (mode == "native" && roomName is null)
            throw new ApiException(400, "PLACEMENT_NATIVE_NEEDS_ROOM", "Native arrange works on a room only.");
        var layers = parameters.TryGetProperty("courtyard_layers", out _) ? JsonFields.Strings(parameters, "courtyard_layers") : ["Mechanical 15"];
        var margin = Nm(JsonFields.Double(parameters, "courtyard_margin_mm", 0.25));
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.placement.plan", static (message, details) => new ApiException(500, "READ_ONLY_PLACEMENT_PLAN_MUTATED_DOCUMENT", message, details));
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var read = ReadBoard(board, layers, margin);
        JsonArray vertices;
        string side = "top";
        string[] members = [];
        if (roomName is not null)
        {
            var room = Room(board, roomName);
            vertices = RoomVertices(room);
            side = (int)PCB.IPCB_ConfinementConstraintHelper.GetState_ConstraintLayer(room) == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer") ? "bottom" : "top";
            members = RoomMembers(board, room);
        }
        else
            vertices = new JsonArray(new JsonArray(rectangle![0], rectangle[1]), new JsonArray(rectangle[2], rectangle[1]),
                new JsonArray(rectangle[2], rectangle[3]), new JsonArray(rectangle[0], rectangle[3]));
        var requested = parameters.TryGetProperty("designators", out _) ? JsonFields.Strings(parameters, "designators") : members;
        if (requested.Length == 0)
            throw new ApiException(400, "PLACEMENT_COMPONENTS_REQUIRED", "Name the components (designators) or use a room with members.");
        var known = read.Components.Select(value => value["designator"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var missing = requested.Where(value => !known.Contains(value)).Order(StringComparer.Ordinal).ToArray();
        if (missing.Length != 0)
            throw new ApiException(404, "PCB_COMPONENT_NOT_FOUND", "Requested component designators were not found.", new { missing });
        var selected = requested.ToHashSet(StringComparer.Ordinal);
        foreach (var component in read.Components)
            component["move"] = selected.Contains(component["designator"]!.GetValue<string>());
        var input = new JsonObject
        {
            ["region"] = new JsonObject { ["kind"] = roomName is null ? "rectangle" : "room", ["name"] = roomName, ["vertices_nm"] = vertices },
            ["board_outline_nm"] = read.Outline,
            ["keepouts_nm"] = read.Keepouts,
            ["grid_nm"] = Nm(JsonFields.Double(parameters, "grid_mm", 0.5)),
            ["grid_origin_nm"] = new JsonArray(NativeUnits.CoordToNanometers(board.GetState_XOrigin()), NativeUnits.CoordToNanometers(board.GetState_YOrigin())),
            ["gap_nm"] = Nm(JsonFields.Double(parameters, "gap_mm", 0)),
            ["side"] = side,
            ["rotations"] = JsonFields.String(parameters, "rotations", "any"),
            ["components"] = new JsonArray(read.Components.Select(value => (JsonNode?)value).ToArray())
        };
        if (parameters.TryGetProperty("connectors", out _))
            input["connectors"] = new JsonArray(JsonFields.Strings(parameters, "connectors").Select(value => (JsonNode?)value).ToArray());
        if (JsonFields.String(parameters, "connector_placement") is { } connectorPlacement)
            input["connector_placement"] = connectorPlacement;
        if (parameters.TryGetProperty("connector_edge_offset_mm", out _))
            input["connector_edge_offset_nm"] = Nm(JsonFields.Double(parameters, "connector_edge_offset_mm", 0));
        if (mode == "native")
            input["proposed"] = NativeArrange(client, path, roomName!, selected);
        JsonObject result;
        try { result = PlacementPlanCore.Build(input); }
        catch (PlacementPlanCore.PlanException error) { throw new ApiException(422, error.Code, error.Message); }
        // Snap every proposed origin to Altium's coordinate lattice so the design.pcb round trip is exact.
        foreach (var move in (result["moves"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var at = move["to"]!["at_nm"]!.AsArray();
            move["to"]!["at_nm"] = new JsonArray(Lattice(at[0]!.GetValue<long>()), Lattice(at[1]!.GetValue<long>()));
        }
        result["path"] = path;
        result["native_sha256"] = "sha256:" + guard.HashBefore;
        result["courtyards"] = new JsonObject
        {
            ["layers"] = new JsonArray(layers.Select(value => (JsonNode?)value).ToArray()),
            ["from_layer"] = new JsonArray(read.Components.Where(value => value["courtyard_source"]!.GetValue<string>() == "layer" && value["move"]!.GetValue<bool>())
                .Select(value => (JsonNode?)value["designator"]!.GetValue<string>()).ToArray()),
            ["fallback_margin_mm"] = margin / 1_000_000d,
            ["fallback"] = new JsonArray(read.Components.Where(value => value["courtyard_source"]!.GetValue<string>() != "layer" && value["move"]!.GetValue<bool>())
                .Select(value => (JsonNode?)value["designator"]!.GetValue<string>()).ToArray())
        };
        result["component_clearance_rules"] = new JsonArray(PcbCollisionActions.ComponentClearanceRules(board)
            .Select(rule => JsonSerializer.SerializeToNode(PcbCollisionActions.Describe(rule), JsonOptions.Default)).ToArray());
        result["apply"] = "Write each move's to.at_nm and to.rotation_udeg into the component resource of a design.pcb.pull bundle (match by designator, ownership managed), then design.pcb.plan and design.pcb.apply.";
        result["authority"] = "typed IPCB_Component/IPCB_Pad/courtyard-layer primitives, IPCB_ConfinementConstraint, IPCB_BoardOutline and keepout primitives; deterministic SDK-free planner" + (mode == "native" ? "; native IPCB_ConfinementConstraint.ArrangeComponents on a scratch copy" : "");
        return InspectionArtifacts.Complete(parameters, guard.Seal(result));
    }

    internal sealed record BoardRead(List<JsonObject> Components, JsonArray? Outline, JsonArray Keepouts);

    internal static BoardRead ReadBoard(PCB.IPCB_Board board, string[] courtyardLayers, long margin)
    {
        var layers = courtyardLayers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var courtyard = new Dictionary<string, List<long[]>>(StringComparer.Ordinal);
        var outlineFallback = new Dictionary<string, List<long[]>>(StringComparer.Ordinal);
        var bodies = new Dictionary<string, List<long[]>>(StringComparer.Ordinal);
        var pins = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
        var keepouts = new JsonArray();
        var components = new List<PCB.IPCB_Component>();
        var componentId = (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject");
        var padId = (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject");
        var bodyId = (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject");
        foreach (var value in PcbRuleActions.Objects(board))
        {
            var id = value.Internal_GetState_ObjectID();
            if (id == componentId) { components.Add((PCB.IPCB_Component)value); continue; }
            var owner = Owner(value)?.GetState_UniqueId();
            if (string.IsNullOrEmpty(owner))
            {
                if (PcbKeepoutState.IsKeepout(value))
                {
                    var box = Bounds(value);
                    keepouts.Add(new JsonArray(box[0], box[1], box[2], box[3]));
                }
                continue;
            }
            var layer = RoomActions.LayerName(board, value) ?? "";
            if (layers.Contains(layer) || layer.Contains("Courtyard", StringComparison.OrdinalIgnoreCase))
                Add(courtyard, owner, Bounds(value));
            if (id == padId || id == bodyId)
                Add(outlineFallback, owner, Bounds(value));
            if (id == bodyId)
                Add(bodies, owner, Bounds(value));
            if (id == padId)
            {
                var pad = (PCB.IPCB_Pad)value;
                if (!pins.TryGetValue(owner, out var list))
                    pins[owner] = list = [];
                list.Add(new JsonObject
                {
                    ["pin"] = pad.GetState_Name() ?? "",
                    ["net"] = RoomActions.NetName(value) ?? "",
                    ["at_nm"] = new JsonArray(NativeUnits.CoordToNanometers(pad.GetState_XLocation()), NativeUnits.CoordToNanometers(pad.GetState_YLocation()))
                });
            }
        }
        var rows = new List<JsonObject>();
        foreach (var component in components)
        {
            var placement = PcbMirrorActions.Component(component);
            var uid = component.GetState_UniqueId() ?? "";
            var source = "layer";
            if (!courtyard.TryGetValue(uid, out var boxes) || boxes.Count == 0)
            {
                source = "fallback";
                boxes = outlineFallback.TryGetValue(uid, out var fallback) && fallback.Count > 0 ? fallback : [Bounds((PCB.IPCB_Primitive)component)];
                boxes = boxes.Select(box => new[] { box[0] - margin, box[1] - margin, box[2] + margin, box[3] + margin }).ToList();
            }
            var points = new JsonArray(boxes.SelectMany(box => new JsonNode?[] { new JsonArray(box[0], box[1]), new JsonArray(box[2], box[3]) }).ToArray());
            rows.Add(new JsonObject
            {
                ["designator"] = placement["designator"]!.GetValue<string>(),
                ["address"] = "pcb/component/c-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(placement["correlation_key"]?.GetValue<string>() ?? ""))).ToLowerInvariant()[..20],
                ["at_nm"] = placement["at_nm"]!.DeepClone(),
                ["rotation_udeg"] = placement["rotation_udeg"]!.DeepClone(),
                ["side"] = placement["side"]!.DeepClone(),
                ["locked"] = placement["locked"]!.DeepClone(),
                ["courtyard_source"] = source,
                ["courtyard_points_nm"] = points,
                ["body_points_nm"] = new JsonArray((bodies.TryGetValue(uid, out var bodyBoxes) ? bodyBoxes : [])
                    .SelectMany(box => new JsonNode?[] { new JsonArray(box[0], box[1]), new JsonArray(box[2], box[3]) }).ToArray()),
                ["pins"] = pins.TryGetValue(uid, out var list) ? list : new JsonArray()
            });
        }
        JsonArray? outline = null;
        var raw = PcbCopperActions.OutlineRaw(board);
        if (raw["segments"] is JsonArray segments && segments.Count >= 3)
            outline = new JsonArray(segments.OfType<JsonObject>().Select(segment => segment["vertex_nm"]?.DeepClone()).Where(value => value is JsonArray).ToArray());
        return new BoardRead(rows.OrderBy(row => row["designator"]!.GetValue<string>(), StringComparer.Ordinal).ToList(), outline is { Count: >= 3 } ? outline : null, keepouts);
    }

    /// <summary>Altium's own Arrange Within Room on a scratch copy of the board; returns the new poses of the selected parts.
    /// The scratch copy is closed without saving and deleted; the target is never opened for writing.</summary>
    static JsonObject NativeArrange(IClient client, string path, string roomName, HashSet<string> selected)
    {
        var scratch = Path.Combine(Path.GetDirectoryName(path)!, ".etch-placement-" + Guid.NewGuid().ToString("N")[..12] + ".PcbDoc");
        File.Copy(path, scratch);
        try
        {
            var document = IClientHelper.OpenDocument(client, "PCB", scratch) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", scratch);
            try
            {
                var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, scratch) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", scratch);
                var room = Room(board, roomName);
                bool arranged;
                try { arranged = room.ArrangeComponents(); }
                catch (COMException error) { throw new ApiException(422, "NATIVE_ARRANGE_FAILED", error.Message); }
                var poses = new JsonObject();
                foreach (var component in PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>())
                {
                    var placement = PcbMirrorActions.Component(component);
                    var designator = placement["designator"]!.GetValue<string>();
                    if (selected.Contains(designator))
                        poses[designator] = new JsonObject { ["at_nm"] = placement["at_nm"]!.DeepClone(), ["rotation_udeg"] = placement["rotation_udeg"]!.DeepClone() };
                }
                poses["$arranged"] = arranged;
                return poses;
            }
            finally { PcbEcoActions.Close(client, scratch); }
        }
        finally
        {
            try { File.Delete(scratch); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static PCB.IPCB_ConfinementConstraint Room(PCB.IPCB_Board board, string name)
    {
        var rooms = PcbRuleActions.Rules(board).Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
            .Cast<PCB.IPCB_ConfinementConstraint>().Where(value => string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return rooms.Length switch
        {
            1 => rooms[0],
            0 => throw new ApiException(404, "ROOM_NOT_FOUND", name),
            _ => throw new ApiException(409, "ROOM_AMBIGUOUS", name)
        };
    }

    static JsonArray RoomVertices(PCB.IPCB_ConfinementConstraint room)
    {
        var vertices = new JsonArray();
        for (var index = 0; index < room.GetState_PointCount(); index++)
        {
            var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(room, index);
            vertices.Add(new JsonArray(NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy)));
        }
        if (vertices.Count < 3)
            throw new ApiException(422, "ROOM_SHAPE_UNAVAILABLE", room.GetState_Name() ?? "");
        return vertices;
    }

    static string[] RoomMembers(PCB.IPCB_Board board, PCB.IPCB_ConfinementConstraint room)
    {
        var scope = room.GetState_Scope1Expression() ?? "";
        var match = System.Text.RegularExpressions.Regex.Match(scope, @"^\s*InComponentClass\('(?<name>[^']*)'\)\s*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
            return [];
        var classes = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject"))
            .Cast<PCB.IPCB_ObjectClass>().Where(value => PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) == AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component")
                && string.Equals(value.GetState_Name(), match.Groups["name"].Value, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (classes.Length != 1)
            return [];
        return Enumerable.Range(0, ((PCB.IPCB_ObjectClass2)classes[0]).GetState_MembersCount()).Select(classes[0].GetState_MemberName)
            .Where(value => !string.IsNullOrEmpty(value)).Order(StringComparer.Ordinal).ToArray()!;
    }

    static void Add(Dictionary<string, List<long[]>> map, string key, long[] box)
    {
        if (!map.TryGetValue(key, out var list))
            map[key] = list = [];
        list.Add(box);
    }

    static PCB.IPCB_Component? Owner(PCB.IPCB_Primitive value)
    {
        try { return PCB.IPCB_PrimitiveHelper.GetState_Component(value); }
        catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
    }

    static long[] Bounds(PCB.IPCB_Primitive value)
    {
        var r = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
        return [NativeUnits.CoordToNanometers(Math.Min(r.X1, r.X2)), NativeUnits.CoordToNanometers(Math.Min(r.Y1, r.Y2)),
            NativeUnits.CoordToNanometers(Math.Max(r.X1, r.X2)), NativeUnits.CoordToNanometers(Math.Max(r.Y1, r.Y2))];
    }

    static long Nm(double mm) => (long)Math.Round(mm * 1_000_000d, MidpointRounding.AwayFromZero);

    internal static long Lattice(long nm) => NativeUnits.CoordToNanometers(NativeUnits.NanometersToCoord(nm));
}
