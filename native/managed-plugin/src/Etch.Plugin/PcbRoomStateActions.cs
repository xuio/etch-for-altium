using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>Typed, read-only native room state. Reusable-block rooms remain a separate API.</summary>
internal static class PcbRoomStateActions
{
    private static readonly Regex ComponentClassScope = new(
        "^InComponentClass\\('(?<name>.*)'\\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.rooms.inspect params", "path", "artifact_path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.rooms.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        {
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path)
                ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var primitives = PcbRuleActions.Objects(board);
            var classes = primitives.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject"))
                .Cast<PCB.IPCB_ObjectClass>().Where(value =>
                    PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) == AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component"))
                .GroupBy(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
            var rules = PcbRuleActions.Rules(board);
            var rooms = rules.Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
                .Cast<PCB.IPCB_ConfinementConstraint>().OrderBy(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase)
                .Select(value => Detail(board, value, classes, rules)).ToArray();
            var result = new
            {
                status = "inspected",
                path,
                native_sha256 = "sha256:" + Hash(path),
                room_count = rooms.Length,
                rooms,
                oddities = rooms.SelectMany(value => value.oddities).ToArray(),
                authority = "single serial typed IPCB_ConfinementConstraint/IPCB_ObjectClass/IPCB_Rule readback; no setters, save, focus, geometric inference or DRC interpretation"
            };
            return InspectionArtifacts.Complete(parameters, guard.Seal(result));
        }
    }

    private static RoomDetail Detail(PCB.IPCB_Board board, PCB.IPCB_ConfinementConstraint room,
        Dictionary<string, PCB.IPCB_ObjectClass[]> classes, PCB.IPCB_Rule[] rules)
    {
        var name = room.GetState_Name() ?? "";
        var scope1 = room.GetState_Scope1Expression() ?? "";
        var scope2 = room.GetState_Scope2Expression() ?? "";
        var match = ComponentClassScope.Match(scope1);
        var className = match.Success ? match.Groups["name"].Value : "";
        classes.TryGetValue(className, out var matches);
        var members = matches is { Length: 1 }
            ? Enumerable.Range(0, ((PCB.IPCB_ObjectClass2)matches[0]).GetState_MembersCount())
                .Select(matches[0].GetState_MemberName).Order(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        var nativeSegments = new JsonArray();
        var vertices = new List<long[]>();
        for (var index = 0; index < room.GetState_PointCount(); index++)
        {
            var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(room, index);
            var vertex = new[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy) };
            vertices.Add(vertex);
            nativeSegments.Add(new JsonObject
            {
                ["index"] = index,
                ["kind"] = (int)segment.Kind,
                ["vertex_nm"] = new JsonArray(vertex[0], vertex[1]),
                ["center_nm"] = new JsonArray(NativeUnits.CoordToNanometers(segment.Cx), NativeUnits.CoordToNanometers(segment.Cy)),
                ["radius_nm"] = NativeUnits.CoordToNanometers(segment.Radius),
                ["angle1_udeg"] = (long)Math.Round(segment.Angle1 * 1_000_000d),
                ["angle2_udeg"] = (long)Math.Round(segment.Angle2 * 1_000_000d)
            });
        }
        var distinctX = vertices.Select(point => point[0]).Distinct().Order().ToArray();
        var distinctY = vertices.Select(point => point[1]).Distinct().Order().ToArray();
        var axisAligned = vertices.Count == 4 && distinctX.Length == 2 && distinctY.Length == 2
            && vertices.Zip(vertices.Skip(1).Append(vertices[0])).All(edge => edge.First[0] == edge.Second[0] || edge.First[1] == edge.Second[1]);
        var shape = axisAligned
            ? new JsonObject { ["kind"] = "rectangle", ["bounds_nm"] = new JsonArray(distinctX[0], distinctY[0], distinctX[1], distinctY[1]), ["vertices_nm"] = Vertices(vertices) }
            : new JsonObject { ["kind"] = "polygon", ["vertices_nm"] = Vertices(vertices) };
        var boundRules = rules.Where(rule => !ReferenceEquals(rule, room) &&
            (ReferencesRoom(rule.GetState_Scope1Expression(), name) || ReferencesRoom(rule.GetState_Scope2Expression(), name)))
            .OrderBy(rule => rule.GetState_Name(), StringComparer.OrdinalIgnoreCase)
            .Select(rule => new
            {
                name = rule.GetState_Name() ?? "",
                rule_kind = PcbRuleActions.KindName(PCB.IPCB_RuleHelper.GetState_RuleKind(rule)),
                native_kind = (int)PCB.IPCB_RuleHelper.GetState_RuleKind(rule),
                priority = rule.Priority(),
                enabled = rule.GetState_DRCEnabled(),
                scope1 = rule.GetState_Scope1Expression() ?? "",
                scope2 = rule.GetState_Scope2Expression() ?? ""
            }).ToArray();
        var oddities = new List<object>();
        if (!match.Success)
            oddities.Add(new
            {
                code = "ROOM_SCOPE_NOT_COMPONENT_CLASS",
                room = name,
                scope1
            });
        if (match.Success && matches is not { Length: 1 })
            oddities.Add(new
            {
                code = "ROOM_COMPONENT_CLASS_NOT_UNIQUE",
                room = name,
                component_class = className,
                native_count = matches?.Length ?? 0
            });
        if (nativeSegments.OfType<JsonObject>().Any(segment => segment["kind"]!.GetValue<int>() != (int)AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine")))
            oddities.Add(new
            {
                code = "ROOM_NONLINEAR_SEGMENT_RETAINED",
                room = name,
                native_segments = nativeSegments.DeepClone()
            });
        var layer = PCB.IPCB_ConfinementConstraintHelper.GetState_ConstraintLayer(room);
        return new RoomDetail(
            name, Mint("pcb/room/", name), room.GetState_UniqueId() ?? "", shape,
            new
            {
                native_id = (int)layer,
                native_name = layer.ToString()
            },
            room.GetState_LockComponents(),
            new
            {
                scope1,
                scope2,
                component_class = className,
                component_designators = members,
                native_class_count = matches?.Length ?? 0
            },
            boundRules, room.GetState_DRCEnabled(), room.Priority(),
            (int)PCB.IPCB_ConfinementConstraintHelper.GetState_Kind(room),
            new
            {
                x_internal = room.GetState_XLocation(),
                y_internal = room.GetState_YLocation(),
                point_count = room.GetState_PointCount(),
                segments = nativeSegments
            },
            oddities.ToArray());
    }

    private static bool ReferencesRoom(string? scope, string name) =>
        !string.IsNullOrWhiteSpace(scope) && scope.IndexOf("InRoom('" + name + "')", StringComparison.OrdinalIgnoreCase) >= 0;

    private static JsonArray Vertices(IEnumerable<long[]> points) =>
        new(points.Select(point => (JsonNode?)new JsonArray(point[0], point[1])).ToArray());

    private static string Mint(string prefix, string seed) =>
        prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant()[..20];
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private sealed record RoomDetail(string name, string address, string native_unique_id, JsonObject shape, object layer,
        bool locked, object membership_rule, object[] room_bound_rules, bool enabled, int priority, int confinement_style,
        object native_storage, object[] oddities);
}
