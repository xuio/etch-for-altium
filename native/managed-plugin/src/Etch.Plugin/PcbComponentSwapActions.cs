using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>pcb.components.swap.plan / apply (Altium's Swap Components). Plan reads every placed component through the
/// typed API and runs SwapCore.Plan (read-only): the declared designators form a cycle, each takes the next one's pose
/// (location, rotation, side). Apply writes exactly those poses in one native transaction (flip, rotation, then location
/// with MoveToXY so pads follow), safe-saves, reopens and reads every pose back; any failure restores the original file
/// byte for byte. Locked parts are refused in plan and again in apply.</summary>
internal static class PcbComponentSwapActions
{
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.components.swap.plan params", "path", "designators");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.components.swap.plan", static (message, details) => new ApiException(500, "READ_ONLY_SWAP_MUTATED_DOCUMENT", message, details));
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var input = new JsonObject
        {
            ["native_sha256"] = "sha256:" + guard.HashBefore,
            ["designators"] = new JsonArray(JsonFields.Strings(parameters, "designators").Select(value => (JsonNode?)value).ToArray()),
            ["components"] = new JsonArray(PcbGroupActions.Components(board).Values.Select(value => (JsonNode?)PcbMirrorActions.Component(value)).ToArray())
        };
        JsonObject result;
        try { result = SwapCore.Plan(input); }
        catch (SwapCore.SwapException error) { throw new ApiException(error.Code == "SWAP_COMPONENT_LOCKED" ? 409 : error.Code == "SWAP_COMPONENT_NOT_FOUND" ? 404 : 400, error.Code, error.Message); }
        result["path"] = path;
        result["apply"] = "pcb.components.swap.apply with this plan object and expected_sha256 = native_sha256 without the sha256: prefix.";
        result["authority"] = "typed IPCB_Component pose/lock state; deterministic SDK-free SwapCore";
        return guard.Seal(result);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.components.swap.apply params", "path", "plan", "expected_sha256", "drc", "fault_after");
        var fault = AnnotateTransaction.FaultAfter(parameters, "save")
            ?? (Environment.GetEnvironmentVariable("ETCH_FAULT_PL4_AFTER_SAVE") == "1" ? "save" : null);
        var context = PcbTopologyActions.Open(client, parameters, true);
        var plan = parameters.TryGetProperty("plan", out var planValue) && planValue.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(planValue.GetRawText())!.AsObject() : throw new ApiException(400, "FIELD_REQUIRED", "plan");
        if (plan["schema"]?.GetValue<string>() != SwapCore.PlanSchema)
            throw new ApiException(400, "SWAP_PLAN_SCHEMA_INVALID", plan["schema"]?.GetValue<string>() ?? "");
        if (plan["plan_hash"]?.GetValue<string>() != SwapCore.PlanHash(plan))
            throw new ApiException(409, "SWAP_PLAN_HASH_MISMATCH", "The plan was edited after pcb.components.swap.plan; plan again.");
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        if ("sha256:" + expected != plan["native_sha256"]?.GetValue<string>())
            throw new ApiException(409, "SWAP_PLAN_NOT_FOR_THIS_STATE", "expected_sha256 differs from the plan's native_sha256.");
        PcbTopologyActions.GuardHash(context.Path, expected);
        var moves = (plan["moves"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var native = PcbGroupActions.Components(context.Board);
        var missing = moves.Select(move => move["designator"]!.GetValue<string>()).Where(value => !native.ContainsKey(value)).ToArray();
        if (missing.Length != 0)
            throw new ApiException(404, "SWAP_COMPONENT_NOT_FOUND", "Planned designators are not on the board.", new { missing });
        var locked = moves.Select(move => move["designator"]!.GetValue<string>()).Where(value => ((PCB.IPCB_Group)native[value]).GetState_PrimitiveLock()).ToArray();
        if (locked.Length != 0)
            throw new ApiException(409, "SWAP_COMPONENT_LOCKED", "Locked parts are never swapped; unlock them first.", new { locked });
        var runDrc = JsonFields.Bool(parameters, "drc", true);
        if (moves.Length == 0)
            return new { status = "no-op", path = context.Path, plan_hash = plan["plan_hash"]!.GetValue<string>(), moved = 0, output_sha256 = PcbTopologyActions.Hash(context.Path) };
        var drcBefore = runDrc ? PcbGroupActions.Drc(client, context.Path) : null;
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var move in moves)
                    SetPose(native[move["designator"]!.GetValue<string>()], move["to"]!.AsObject());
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
                moved = moves.Length,
                receipt = moves.Select(move => new { designator = move["designator"]!.GetValue<string>(), before = move["from"]!.DeepClone(), after = move["to"]!.DeepClone() }).ToArray(),
                readback,
                drc = runDrc ? new { before = drcBefore, after = drcAfter } : null,
                output_sha256 = PcbTopologyActions.Hash(context.Path)
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_COMPONENTS_SWAP_ROLLED_BACK"); throw; }
    }

    static bool BottomLayer(PCB.IPCB_Component component)
        => PCB.IPCB_PrimitiveHelper.GetState_Layer((PCB.IPCB_Primitive)component) == AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");

    /// <summary>Authoritative side (FlipCore.Side): AD26 normalizes FlippedOnLayer to false on reopen and keeps the Bottom Layer.</summary>
    internal static string Side(PCB.IPCB_Component component) => FlipCore.Side(component.GetState_FlippedOnLayer(), BottomLayer(component));

    /// <summary>Inspection fields: native layer (top/bottom), mirrored (FlipCore.Mirrored) and the raw FlippedOnLayer flag.</summary>
    internal static void AddSideFields(JsonObject record, PCB.IPCB_Component component)
    {
        var flag = component.GetState_FlippedOnLayer();
        var bottom = BottomLayer(component);
        record["layer"] = bottom ? "bottom" : "top";
        record["mirrored"] = FlipCore.Mirrored(flag, bottom);
        record["flipped_on_layer"] = flag;
    }

    /// <summary>Declared side then rotation, inside the caller's Begin/EndModify. A side change is Altium's native flip
    /// (FlipComponent: layer and mirror together; it maps rotation t to 180 - t); the declared rotation is written after it,
    /// so readback compares side and rotation literally. Fails closed when the flip did not change the side.</summary>
    internal static void SetSideAndRotation(PCB.IPCB_Component component, string side, long rotationUdeg)
    {
        try
        {
            if (FlipCore.NeedsFlip(component.GetState_FlippedOnLayer(), BottomLayer(component), side))
            {
                component.FlipComponent();
                if (Side(component) != side)
                    throw new ApiException(500, "COMPONENT_FLIP_FAILED", "Native FlipComponent did not move the component to the declared side.", new { side, side_after = Side(component) });
            }
        }
        catch (FlipCore.FlipException error) { throw new ApiException(422, error.Code, error.Message); }
        component.SetState_Rotation(FlipCore.Normalize(rotationUdeg) / 1_000_000d);
    }

    /// <summary>Side first (SetSideAndRotation: native flip only on a real side change), then rotation, then the anchor
    /// through MoveToXY so the pads move with the component in the DRC cache (as pcb.room.apply places parts).</summary>
    static void SetPose(PCB.IPCB_Component component, JsonObject to)
    {
        var primitive = (PCB.IPCB_Primitive)component;
        var at = to["at_nm"]!.AsArray();
        primitive.BeginModify();
        try
        {
            SetSideAndRotation(component, to["side"]!.GetValue<string>(), to["rotation_udeg"]!.GetValue<long>());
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
            var now = PcbMirrorActions.Component(native.GetValueOrDefault(designator) ?? throw new ApiException(500, "SWAP_READBACK_MISSING", designator));
            var at = now["at_nm"]!.AsArray();
            var want = move["to"]!;
            if (Math.Abs(at[0]!.GetValue<long>() - want["at_nm"]![0]!.GetValue<long>()) > SwapToleranceNm
                || Math.Abs(at[1]!.GetValue<long>() - want["at_nm"]![1]!.GetValue<long>()) > SwapToleranceNm
                || now["rotation_udeg"]!.GetValue<long>() != want["rotation_udeg"]!.GetValue<long>()
                || now["side"]!.GetValue<string>() != want["side"]!.GetValue<string>())
                wrong.Add(new { designator, want = want.DeepClone(), got = new { at_nm = at.DeepClone(), rotation_udeg = now["rotation_udeg"]!.GetValue<long>(), side = now["side"]!.GetValue<string>() } });
        }
        if (wrong.Count != 0)
            throw new ApiException(500, "SWAP_READBACK_MISMATCH", "Reopened poses differ from the plan.", new { wrong });
        return new { checked_components = moves.Length, exact = true };
    }

    const long SwapToleranceNm = 5;
}
