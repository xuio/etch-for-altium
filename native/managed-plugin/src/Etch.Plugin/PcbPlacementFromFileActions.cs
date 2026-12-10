using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>pcb.placement.from_file.plan / apply (Altium's Place From File). Route: object API. Altium's own command is a
/// UI process that opens a file dialog and has no typed entry point, so plan reads the pick-and-place file itself
/// (PlaceFileCore: Altium Pick Place CSV/TXT or a plain designator,x,y[,rotation][,side] CSV, explicit units) against every
/// placed component read through the typed API (pose plus the pad centres, whose bounding-box midpoint is Altium's own
/// Pick Place Center-X/Y; the BoundingRectangleForSelection centre only for a padless part) and returns a hash-bound delta plan (read-only). Apply writes exactly the planned poses in one native
/// transaction (flip, rotation, then MoveToXY so pads follow), safe-saves, reopens and reads every pose back; any failure
/// restores the original file byte for byte. Locked parts are refused in plan and again in apply.</summary>
internal static class PcbPlacementFromFileActions
{
    const long MaxFileBytes = 16L * 1024 * 1024;
    const long ToleranceNm = 3;
    const long RotationToleranceUdeg = 1;

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.placement.from_file.plan params", "path", "file", "units", "anchor", "skip_refused");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var file = config.RequireAllowedPath(JsonFields.String(parameters, "file") ?? throw new ApiException(400, "FIELD_REQUIRED", "file"));
        if (!File.Exists(file))
            throw new ApiException(404, "PLACEFILE_NOT_FOUND", file);
        if (new FileInfo(file).Length > MaxFileBytes)
            throw new ApiException(413, "PLACEFILE_TOO_LARGE", "Pick-and-place files above 16 MiB are refused.");
        var bytes = File.ReadAllBytes(file);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.placement.from_file.plan", static (message, details) => new ApiException(500, "READ_ONLY_PLACEFILE_MUTATED_DOCUMENT", message, details));
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var components = new JsonArray();
        foreach (var component in PcbGroupActions.Components(board).Values)
        {
            var record = PcbMirrorActions.Component(component);
            var bounds = PCB.IPCB_PrimitiveHelper.BoundingRectangleForSelection((PCB.IPCB_Primitive)component);
            record["center_nm"] = new JsonArray(
                NativeUnits.CoordToNanometers((bounds.X1 + bounds.X2) / 2),
                NativeUnits.CoordToNanometers((bounds.Y1 + bounds.Y2) / 2));
            // Altium's Pick Place centre comes from the pad centres (PlaceFileCore.Center); center_nm is the padless fallback.
            var pads = new JsonArray();
            foreach (var pad in GeometryDistanceActions.ComponentPads(component))
                pads.Add((JsonNode)new JsonArray(NativeUnits.CoordToNanometers(pad.GetState_XLocation()), NativeUnits.CoordToNanometers(pad.GetState_YLocation())));
            record["pad_centers_nm"] = pads;
            components.Add((JsonNode)record);
        }
        var input = new JsonObject
        {
            ["native_sha256"] = "sha256:" + guard.HashBefore,
            ["file_sha256"] = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            ["text"] = new StreamReader(new MemoryStream(bytes), detectEncodingFromByteOrderMarks: true).ReadToEnd(),
            ["units"] = JsonFields.String(parameters, "units"),
            ["anchor"] = JsonFields.String(parameters, "anchor") ?? "auto",
            ["skip_refused"] = JsonFields.Bool(parameters, "skip_refused", false),
            ["components"] = components
        };
        JsonObject plan;
        try { plan = PlaceFileCore.Plan(input); }
        catch (PlaceFileCore.PlaceFileException error)
        {
            throw new ApiException(error.Code is "PLACEFILE_INPUT_INVALID" or "PLACEFILE_VALUE_INVALID" or "PLACEFILE_UNITS_UNKNOWN"
                or "PLACEFILE_UNITS_CONFLICT" or "PLACEFILE_ANCHOR_UNAVAILABLE" or "PLACEFILE_HEADER_NOT_FOUND" ? 422 : 413, error.Code, error.Message);
        }
        plan["path"] = path;
        plan["file"] = file;
        return guard.Seal(plan);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.placement.from_file.apply params", "path", "plan", "expected_sha256", "drc", "fault_after");
        var fault = AnnotateTransaction.FaultAfter(parameters, "save")
            ?? (Environment.GetEnvironmentVariable("ETCH_FAULT_PLACEFILE_AFTER_SAVE") == "1" ? "save" : null);
        var context = PcbTopologyActions.Open(client, parameters, true);
        var plan = parameters.TryGetProperty("plan", out var planValue) && planValue.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(planValue.GetRawText())!.AsObject() : throw new ApiException(400, "FIELD_REQUIRED", "plan");
        if (plan["schema"]?.GetValue<string>() != PlaceFileCore.PlanSchema)
            throw new ApiException(400, "PLACEFILE_PLAN_SCHEMA_INVALID", plan["schema"]?.GetValue<string>() ?? "");
        if (plan["plan_hash"]?.GetValue<string>() != PlaceFileCore.PlanHash(plan))
            throw new ApiException(409, "PLACEFILE_PLAN_HASH_MISMATCH", "The plan was edited after pcb.placement.from_file.plan; plan again.");
        if (plan["applicable"]?.GetValue<bool>() != true)
            throw new ApiException(409, "PLACEFILE_PLAN_HAS_REFUSED_ROWS", "The plan lists refused rows; fix the file or plan again with skip_refused true.", new { refused = plan["refused"]?.DeepClone() });
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        if ("sha256:" + expected != plan["native_sha256"]?.GetValue<string>())
            throw new ApiException(409, "PLACEFILE_PLAN_NOT_FOR_THIS_STATE", "expected_sha256 differs from the plan's native_sha256.");
        PcbTopologyActions.GuardHash(context.Path, expected);
        var moves = (plan["moves"] as JsonArray ?? []).OfType<JsonObject>().ToArray();
        var native = PcbGroupActions.Components(context.Board);
        var missing = moves.Select(move => move["designator"]!.GetValue<string>()).Where(value => !native.ContainsKey(value)).ToArray();
        if (missing.Length != 0)
            throw new ApiException(404, "PLACEFILE_COMPONENT_NOT_FOUND", "Planned designators are not on the board.", new { missing });
        var locked = moves.Select(move => move["designator"]!.GetValue<string>()).Where(value => ((PCB.IPCB_Group)native[value]).GetState_PrimitiveLock()).ToArray();
        if (locked.Length != 0)
            throw new ApiException(409, "PLACEFILE_COMPONENT_LOCKED", "Locked parts are never moved; unlock them first.", new { locked });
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
                file_sha256 = plan["file_sha256"]?.GetValue<string>(),
                moved = moves.Length,
                receipt = moves.Select(move => new { designator = move["designator"]!.GetValue<string>(), before = move["from"]!.DeepClone(), after = move["to"]!.DeepClone() }).ToArray(),
                readback,
                drc = runDrc ? new { before = drcBefore, after = drcAfter } : null,
                output_sha256 = PcbTopologyActions.Hash(context.Path)
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_PLACEMENT_FROM_FILE_ROLLED_BACK"); throw; }
    }

    /// <summary>Side first (FlipComponent mirrors the part about its anchor), then rotation, then the anchor through MoveToXY
    /// so the pads move with the component in the DRC cache (as pcb.room.apply places parts).</summary>
    static void SetPose(PCB.IPCB_Component component, JsonObject to)
    {
        var primitive = (PCB.IPCB_Primitive)component;
        var at = to["at_nm"]!.AsArray();
        primitive.BeginModify();
        try
        {
            if (component.GetState_FlippedOnLayer() != (to["side"]!.GetValue<string>() == "bottom"))
                component.FlipComponent();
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
            var now = PcbMirrorActions.Component(native.GetValueOrDefault(designator) ?? throw new ApiException(500, "PLACEFILE_READBACK_MISSING", designator));
            var at = now["at_nm"]!.AsArray();
            var want = move["to"]!;
            var turn = Math.Abs(now["rotation_udeg"]!.GetValue<long>() - want["rotation_udeg"]!.GetValue<long>()) % 360_000_000;
            if (Math.Abs(at[0]!.GetValue<long>() - want["at_nm"]![0]!.GetValue<long>()) > ToleranceNm
                || Math.Abs(at[1]!.GetValue<long>() - want["at_nm"]![1]!.GetValue<long>()) > ToleranceNm
                || Math.Min(turn, 360_000_000 - turn) > RotationToleranceUdeg
                || now["side"]!.GetValue<string>() != want["side"]!.GetValue<string>())
                wrong.Add(new { designator, want = want.DeepClone(), got = new { at_nm = at.DeepClone(), rotation_udeg = now["rotation_udeg"]!.GetValue<long>(), side = now["side"]!.GetValue<string>() } });
        }
        if (wrong.Count != 0)
            throw new ApiException(500, "PLACEFILE_READBACK_MISMATCH", "Reopened poses differ from the plan.", new { wrong });
        return new { checked_components = moves.Length, exact = true };
    }
}
