using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>pcb.components.rotation.plan / apply (Altium's Optimize Selected Rotations). Plan reads every placed component
/// with its netted pads through the typed API and runs RotationCore.Plan (read-only): each named or selected part takes the
/// rotation (steps of 90 or 45 degrees) with the shortest ratsnest length; ties keep the current rotation. Apply writes
/// exactly the planned rotations in one native transaction (rotation, then the unchanged anchor through MoveToXY so pads
/// follow), safe-saves, reopens and reads every pose back; any failure restores the original file byte for byte. Locked
/// parts are refused in plan and again in apply.</summary>
internal static class PcbComponentRotationActions
{
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.components.rotation.plan params", "path", "designators", "selection", "steps", "objective");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var named = parameters.TryGetProperty("designators", out _);
        var selection = JsonFields.Bool(parameters, "selection", false);
        if (named == selection)
            throw new ApiException(400, "ROT_TARGET_REQUIRED", "Give exactly one of designators (array) or selection: true.");
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.components.rotation.plan", static (message, details) => new ApiException(500, "READ_ONLY_ROTATION_MUTATED_DOCUMENT", message, details));
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var designators = selection
            ? PcbGroupActions.Components(board).Where(pair => ((PCB.IPCB_Primitive)pair.Value).GetState_Selected()).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray()
            : JsonFields.Strings(parameters, "designators");
        var read = PcbPlacementActions.ReadBoard(board, ["Mechanical 15"], 250_000);
        var input = new JsonObject
        {
            ["native_sha256"] = "sha256:" + guard.HashBefore,
            ["designators"] = new JsonArray(designators.Select(value => (JsonNode?)value).ToArray()),
            ["steps"] = parameters.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Number ? steps.GetInt32() : 90,
            ["objective"] = JsonFields.String(parameters, "objective") ?? "ratsnest_length",
            ["components"] = new JsonArray(read.Components.Select(value => (JsonNode?)value.DeepClone()).ToArray())
        };
        JsonObject result;
        try { result = RotationCore.Plan(input); }
        catch (RotationCore.RotationException error)
        {
            throw new ApiException(error.Code switch { "ROT_COMPONENT_LOCKED" => 409, "ROT_COMPONENT_NOT_FOUND" => 404, _ => 400 }, error.Code, error.Message);
        }
        result["path"] = path;
        result["target"] = selection ? "selection" : "designators";
        result["apply"] = "pcb.components.rotation.apply with this plan object and expected_sha256 = native_sha256 without the sha256: prefix.";
        result["authority"] = "typed IPCB_Component pose/lock state and IPCB_Pad nets; deterministic SDK-free RotationCore";
        return guard.Seal(result);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.components.rotation.apply params", "path", "plan", "expected_sha256", "drc", "fault_after");
        var fault = AnnotateTransaction.FaultAfter(parameters, "save")
            ?? (Environment.GetEnvironmentVariable("ETCH_FAULT_ROT_AFTER_SAVE") == "1" ? "save" : null);
        var context = PcbTopologyActions.Open(client, parameters, true);
        var plan = parameters.TryGetProperty("plan", out var planValue) && planValue.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(planValue.GetRawText())!.AsObject() : throw new ApiException(400, "FIELD_REQUIRED", "plan");
        if (plan["schema"]?.GetValue<string>() != RotationCore.PlanSchema)
            throw new ApiException(400, "ROT_PLAN_SCHEMA_INVALID", plan["schema"]?.GetValue<string>() ?? "");
        if (plan["plan_hash"]?.GetValue<string>() != RotationCore.PlanHash(plan))
            throw new ApiException(409, "ROT_PLAN_HASH_MISMATCH", "The plan was edited after pcb.components.rotation.plan; plan again.");
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        if ("sha256:" + expected != plan["native_sha256"]?.GetValue<string>())
            throw new ApiException(409, "ROT_PLAN_NOT_FOR_THIS_STATE", "expected_sha256 differs from the plan's native_sha256.");
        PcbTopologyActions.GuardHash(context.Path, expected);
        var moves = (plan["moves"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var native = PcbGroupActions.Components(context.Board);
        var missing = moves.Select(move => move["designator"]!.GetValue<string>()).Where(value => !native.ContainsKey(value)).ToArray();
        if (missing.Length != 0)
            throw new ApiException(404, "ROT_COMPONENT_NOT_FOUND", "Planned designators are not on the board.", new { missing });
        var locked = moves.Select(move => move["designator"]!.GetValue<string>()).Where(value => ((PCB.IPCB_Group)native[value]).GetState_PrimitiveLock()).ToArray();
        if (locked.Length != 0)
            throw new ApiException(409, "ROT_COMPONENT_LOCKED", "Locked parts are never rotated; unlock them first.", new { locked });
        var runDrc = JsonFields.Bool(parameters, "drc", true);
        if (moves.Length == 0)
            return new { status = "no-op", path = context.Path, plan_hash = plan["plan_hash"]!.GetValue<string>(), rotated = 0, output_sha256 = PcbTopologyActions.Hash(context.Path) };
        var drcBefore = runDrc ? PcbGroupActions.Drc(client, context.Path) : null;
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var move in moves)
                    SetRotation(native[move["designator"]!.GetValue<string>()], move["to"]!.AsObject());
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            AnnotateTransaction.Fault(fault, "save");
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var readback = Readback(reopened, moves);
            var drcAfter = runDrc ? PcbGroupActions.Drc(client, context.Path) : null;
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                plan_hash = plan["plan_hash"]!.GetValue<string>(),
                rotated = moves.Length,
                total_length_before_nm = plan["total_length_before_nm"]?.DeepClone(),
                total_length_after_nm = plan["total_length_after_nm"]?.DeepClone(),
                receipt = moves.Select(move => new { designator = move["designator"]!.GetValue<string>(), before = move["from"]!.DeepClone(), after = move["to"]!.DeepClone() }).ToArray(),
                readback,
                drc = runDrc ? new { before = drcBefore, after = drcAfter } : null,
                output_sha256 = PcbTopologyActions.Hash(context.Path)
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_COMPONENTS_ROTATION_ROLLED_BACK"); throw; }
    }

    /// <summary>Rotation, then the unchanged anchor through MoveToXY so the pads follow in the DRC cache (as swap does).</summary>
    static void SetRotation(PCB.IPCB_Component component, JsonObject to)
    {
        var primitive = (PCB.IPCB_Primitive)component;
        var at = to["at_nm"]!.AsArray();
        primitive.BeginModify();
        try
        {
            component.SetState_Rotation(to["rotation_udeg"]!.GetValue<long>() / 1_000_000d);
            primitive.MoveToXY(NativeUnits.NanometersToCoord(at[0]!.GetValue<long>()), NativeUnits.NanometersToCoord(at[1]!.GetValue<long>()));
        }
        finally { primitive.EndModify(); }
    }

    static object Readback(PCB.IPCB_Board board, JsonObject[] moves)
    {
        var native = PcbGroupActions.Components(board);
        var wrong = new List<object>();
        foreach (var move in moves)
        {
            var designator = move["designator"]!.GetValue<string>();
            var now = PcbMirrorActions.Component(native.GetValueOrDefault(designator) ?? throw new ApiException(500, "ROT_READBACK_MISSING", designator));
            var at = now["at_nm"]!.AsArray();
            var want = move["to"]!;
            if (Math.Abs(at[0]!.GetValue<long>() - want["at_nm"]![0]!.GetValue<long>()) > ToleranceNm
                || Math.Abs(at[1]!.GetValue<long>() - want["at_nm"]![1]!.GetValue<long>()) > ToleranceNm
                || now["rotation_udeg"]!.GetValue<long>() != want["rotation_udeg"]!.GetValue<long>()
                || now["side"]!.GetValue<string>() != want["side"]!.GetValue<string>())
                wrong.Add(new { designator, want = want.DeepClone(), got = new { at_nm = at.DeepClone(), rotation_udeg = now["rotation_udeg"]!.GetValue<long>(), side = now["side"]!.GetValue<string>() } });
        }
        if (wrong.Count != 0)
            throw new ApiException(500, "ROT_READBACK_MISMATCH", "Reopened poses differ from the plan.", new { wrong });
        return new { checked_components = moves.Length, exact = true };
    }

    const long ToleranceNm = 5;
}
