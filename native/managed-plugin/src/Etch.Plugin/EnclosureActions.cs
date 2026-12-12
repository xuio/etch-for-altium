using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Enclosure STEP models as free 3D bodies on a board, so the native Component Clearance rule can
/// check parts against the housing. <c>pcb.enclosure.plan</c> (read-only) compares the desired
/// bodies with the etch-owned free bodies on the board and returns hash-bound create, replace and
/// remove operations; <c>pcb.enclosure.apply</c> runs exactly that plan with backup, rollback and a
/// forced close/reopen readback that must re-plan empty. A desired list replaces all etch-owned
/// enclosure bodies (an empty list removes them); bodies authored by anyone else are never touched.
/// Ownership: identifier <c>enclosure:&lt;id&gt;</c> on a body without an owning component, plus the
/// MCAD union-index tag of kind "enclosure". Positions are in nanometres relative to the board
/// origin; the STEP file is loaded headless through the body model factory (no import dialog) and
/// embedded in the board, and its identity is the native model checksum of that load.
/// </summary>
internal static class EnclosureActions
{
    internal const string Schema = "org.etch.pcb-enclosure";
    internal const string Version = "1.0.0";
    internal const string IdentifierPrefix = "enclosure:";
    private const string DefaultLayer = "Mechanical 13";
    private const double AngleTolerance = 0.00002;

    private sealed record Desired(string Id, string StepPath, string StepSha256, uint Checksum, int X, int Y, double[] Rotation, int Dz, int Standoff, string Layer, double? Opacity, JsonElement Row);

    private sealed record Plan(string Path, string SourceSha256, List<object> Ops, List<object> Current, List<PCB.IPCB_ComponentBody> Removals, List<Desired> Creates, string PlanSha256);

    internal static object PlanAction(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.enclosure.plan params", "path", "bodies");
        var path = McadActions.OpenPath(client, parameters, "pcb.enclosure.plan");
        var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.enclosure.plan", static (message, details) => new ApiException(500, "ENCLOSURE_PLAN_MUTATED_FILE", message, details));
        var plan = Build(path, guard.HashBefore, parameters);
        return guard.Seal(Result(plan, "planned"));
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.enclosure.apply params", "path", "bodies", "expected_sha256", "plan_sha256");
        var prior = PcbRuleActions.PriorDocumentState.Capture(client, McadActions.AllowedPath(parameters, "pcb.enclosure.apply"));
        var path = McadActions.OpenPath(client, parameters, "pcb.enclosure.apply");
        var expected = JsonFields.String(parameters, "expected_sha256") ?? throw new ApiException(400, "EXPECTED_SHA256_REQUIRED", "");
        var expectedPlan = JsonFields.String(parameters, "plan_sha256") ?? throw new ApiException(400, "PLAN_SHA256_REQUIRED", "Run pcb.enclosure.plan first and send its plan_sha256.");
        var input = McadActions.Sha256(path);
        if (!FileSha256.Matches(expected, input))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new { expected, actual = input });
        var document = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var plan = Build(path, input, parameters);
        if (!plan.PlanSha256.Equals(expectedPlan, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "ENCLOSURE_PLAN_STALE", "The board or the desired bodies changed since the plan.", new { expected = expectedPlan, actual = plan.PlanSha256 });
        if (plan.Ops.Count == 0)
            return Result(plan, "unchanged");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = McadActions.Board(path);
        var backup = McadActions.Backup(path);
        try
        {
            server.PreProcess();
            try
            {
                foreach (var stale in plan.Removals)
                    board.RemovePCBObject(stale);
                foreach (var body in plan.Creates)
                    board.AddPCBObject(Create(server, board, body));
            }
            finally { server.PostProcess(); }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            PcbRuleActions.Close(client, path);
            IClientHelper.OpenDocument(client, "PCB", path);
            if (prior.WasOpen) prior.Settle(client);
            var output = McadActions.Sha256(path);
            var readback = Build(path, output, parameters);
            if (readback.Ops.Count != 0)
                throw new ApiException(422, "ENCLOSURE_READBACK_MISMATCH", "The reopened board does not match the desired bodies.", new { ops = readback.Ops });
            return new
            {
                schema = Schema,
                version = Version,
                status = "applied",
                path,
                backup,
                input_sha256 = input,
                output_sha256 = output,
                plan_sha256 = plan.PlanSha256,
                ops = plan.Ops,
                bodies = readback.Current,
                authority = "PCBObjectFactory(eComponentBodyObject) + IPCB_ComponentBodyHelper.ModelFactory_FromFilename/SetModel (embedded) + IPCB_Model origin/state + SetState_FromModel, IPCB_Board.AddPCBObject/RemovePCBObject; forced close/reopen re-plan is empty"
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                PcbRuleActions.Close(client, path);
                File.Copy(backup, path, true);
                if (McadActions.Sha256(path) != input)
                    throw new IOException("restored hash mismatch");
                reloaded &= prior.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                prior.Settle(client);
                rollbackVerified &= prior.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Enclosure apply and rollback failed.", new { error = error.Message, rollback = rollback.Message }); }
            var api = error as ApiException;
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES2
            throw new ApiException(422, "PCB_ENCLOSURE_APPLY_ROLLED_BACK", "Enclosure apply failed; original restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, error = error.Message, code = api?.Code, details = api?.Details });
        }
    }

    private static object Result(Plan plan, string status) => new
    {
        schema = Schema,
        version = Version,
        status,
        path = plan.Path,
        source_sha256 = plan.SourceSha256,
        plan_sha256 = plan.PlanSha256,
        changed = plan.Ops.Count > 0,
        ops = plan.Ops,
        bodies = plan.Current,
        frame = "nanometres relative to the board origin; z = model dz above the body layer side",
        authority = "etch-owned free component bodies (identifier enclosure:<id>, no owning component) read through IPCB_ComponentBodyHelper.GetModel; STEP identity = native model checksum of a headless detached load"
    };

    private static Plan Build(string path, string source, JsonElement parameters)
    {
        if (!parameters.TryGetProperty("bodies", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "ENCLOSURE_BODIES_REQUIRED", "bodies must be an array (an empty array removes every etch-owned enclosure body).");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = McadActions.Board(path);
        var originX = board.GetState_XOrigin();
        var originY = board.GetState_YOrigin();
        var desired = new List<Desired>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            var body = Parse(server, path, row, originX, originY);
            if (!ids.Add(body.Id))
                throw new ApiException(400, "ENCLOSURE_DUPLICATE_ID", body.Id);
            desired.Add(body);
        }
        var owned = ObjectRecords.PcbObjects(board).Where(IsOwned).Cast<PCB.IPCB_ComponentBody>().ToList();
        var current = owned.Select(body => Read(board, body, originX, originY)).ToList();
        var ops = new List<object>();
        var removals = new List<PCB.IPCB_ComponentBody>();
        var creates = new List<Desired>();
        var byId = owned.GroupBy(Id).ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        foreach (var want in desired)
        {
            if (!byId.TryGetValue(want.Id, out var have))
            {
                creates.Add(want);
                ops.Add(new { op = "create", id = want.Id, step_path = want.StepPath, step_sha256 = want.StepSha256, model_checksum = want.Checksum });
                continue;
            }
            var differences = have.Count == 1 ? Differences(board, have[0], want) : ["duplicate_owned_bodies"];
            if (differences.Count == 0)
                continue;
            removals.AddRange(have);
            creates.Add(want);
            ops.Add(new { op = "replace", id = want.Id, step_path = want.StepPath, step_sha256 = want.StepSha256, model_checksum = want.Checksum, differences });
        }
        foreach (var (id, have) in byId)
            if (!ids.Contains(id))
            {
                removals.AddRange(have);
                ops.Add(new { op = "remove", id, count = have.Count });
            }
        var planSha = CanonicalJson.Hash(new { source_sha256 = source, ops, desired = desired.Select(value => value.Row).ToArray() });
        return new Plan(path, source, ops, current, removals, creates, planSha);
    }

    private static Desired Parse(PCB.IPCB_ServerInterface server, string path, JsonElement row, int originX, int originY)
    {
        JsonFields.Only(row, "enclosure body", "id", "step_path", "at_nm", "rotation_deg", "z_nm", "standoff_nm", "layer", "opacity");
        var id = JsonFields.String(row, "id");
        if (string.IsNullOrWhiteSpace(id) || id.Length > 32 || id.Any(char.IsControl))
            throw new ApiException(400, "ENCLOSURE_ID_INVALID", "Every body needs an id of 1-32 printable characters.");
        var step = StepPath(path, JsonFields.String(row, "step_path") ?? throw new ApiException(400, "ENCLOSURE_STEP_PATH_REQUIRED", id));
        var at = row.TryGetProperty("at_nm", out var atValue) && atValue.ValueKind == JsonValueKind.Array && atValue.GetArrayLength() == 2
            ? new[] { atValue[0].GetInt64(), atValue[1].GetInt64() } : [0L, 0L];
        var rotation = new double[] { 0, 0, 0 };
        if (row.TryGetProperty("rotation_deg", out var rotationValue))
        {
            if (rotationValue.ValueKind != JsonValueKind.Array || rotationValue.GetArrayLength() != 3)
                throw new ApiException(400, "ENCLOSURE_ROTATION_INVALID", id);
            rotation = rotationValue.EnumerateArray().Select(value => value.GetDouble()).ToArray();
            if (rotation.Any(value => !double.IsFinite(value)))
                throw new ApiException(400, "ENCLOSURE_ROTATION_INVALID", id);
        }
        double? opacity = row.TryGetProperty("opacity", out _) ? JsonFields.Double(row, "opacity", 1) : null;
        if (opacity is { } alpha && (alpha < 0 || alpha > 1))
            throw new ApiException(400, "ENCLOSURE_OPACITY_INVALID", id);
        var (sha, checksum) = Identity(server, step);
        return new Desired(id, step, sha, checksum,
            originX + NativeUnits.NanometersToCoord(at[0]), originY + NativeUnits.NanometersToCoord(at[1]), rotation,
            NativeUnits.NanometersToCoord(JsonFields.Long(row, "z_nm", 0)), NativeUnits.NanometersToCoord(JsonFields.Long(row, "standoff_nm", 0)),
            JsonFields.String(row, "layer") ?? DefaultLayer, opacity,
            CanonicalJson.Element(new { id, step_path = step, step_sha256 = sha, at_nm = at, rotation_deg = rotation, z_nm = JsonFields.Long(row, "z_nm", 0), standoff_nm = JsonFields.Long(row, "standoff_nm", 0), layer = JsonFields.String(row, "layer") ?? DefaultLayer, opacity }));
    }

    /// <summary>The STEP file must be a .step/.stp inside an allowed root and inside the board's own
    /// folder tree (the project), so a plan can never pull a model from elsewhere on the host.</summary>
    internal static string StepPath(string boardPath, string supplied)
    {
        var step = ServerConfig.Load().RequireAllowedPath(supplied);
        var extension = Path.GetExtension(step);
        if (!extension.Equals(".step", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".stp", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "ENCLOSURE_STEP_EXTENSION_INVALID", step);
        var project = Path.GetFullPath(Path.GetDirectoryName(boardPath)!).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(step).StartsWith(project, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(403, "ENCLOSURE_STEP_OUTSIDE_PROJECT", "The STEP file must live in the board's folder or below it.", new { step, project });
        if (!File.Exists(step))
            throw new ApiException(404, "ENCLOSURE_STEP_NOT_FOUND", step);
        if ((File.GetAttributes(step) & FileAttributes.ReparsePoint) != 0)
            throw new ApiException(403, "ENCLOSURE_STEP_REPARSE_POINT", step);
        return step;
    }

    /// <summary>File hash plus the native checksum of a headless load into a detached body (never added to a board).</summary>
    private static (string Sha, uint Checksum) Identity(PCB.IPCB_ServerInterface server, string step)
    {
        string sha;
        using (var stream = File.OpenRead(step))
            sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        var probe = NewBody(server);
        var model = PCB.IPCB_ComponentBodyHelper.ModelFactory_FromFilename(probe, step, false) ?? throw new ApiException(422, "STEP_MODEL_LOAD_FAILED", step);
        PCB.IPCB_ComponentBodyHelper.SetModel(probe, model);
        var adopted = PCB.IPCB_ComponentBodyHelper.GetModel(probe) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", step);
        return (sha, adopted.GetChecksum());
    }

    private static PCB.IPCB_ComponentBody NewBody(PCB.IPCB_ServerInterface server) =>
        PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_ComponentBody
        ?? throw new ApiException(422, "COMPONENT_BODY_CREATE_FAILED", "");

    private static PCB.IPCB_ComponentBody Create(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, Desired want)
    {
        var body = NewBody(server);
        RoomActions.SetLayer(board, body, want.Layer);
        var imported = PCB.IPCB_ComponentBodyHelper.ModelFactory_FromFilename(body, want.StepPath, false) ?? throw new ApiException(422, "STEP_MODEL_LOAD_FAILED", want.StepPath);
        PCB.IPCB_ComponentBodyHelper.SetModel(body, imported);
        // SetModel adopts a copy: transform the body-owned model, then sync the body from it, then the standoff.
        var model = PCB.IPCB_ComponentBodyHelper.GetModel(body) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", want.StepPath);
        PCB.IPCB_ModelHelper.SetOrigin(model, new PCB.CoordPoint { X = want.X, Y = want.Y });
        model.SetRotation(0);
        model.SetState(want.Rotation[0], want.Rotation[1], want.Rotation[2], want.Dz);
        model.SetEmbed(true);
        body.SetState_FromModel();
        body.SetStandoffHeight(want.Standoff);
        if (want.Opacity is { } opacity)
            body.SetBodyOpacity3D((float)opacity);
        body.SetState_Identifier(IdentifierPrefix + want.Id);
        body.SetState_UnionIndex(McadActions.OwnershipIndex("enclosure", want.Id));
        return body;
    }

    internal static bool IsFreeBody(PCB.IPCB_Primitive value)
    {
        if (value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
            return false;
        try { return PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null; }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidCastException) { return true; }
    }

    private static bool IsOwned(PCB.IPCB_Primitive value) => IsFreeBody(value) && (value.GetState_Identifier() ?? "").StartsWith(IdentifierPrefix, StringComparison.Ordinal);

    private static string Id(PCB.IPCB_ComponentBody body) => (body.GetState_Identifier() ?? "")[IdentifierPrefix.Length..];

    private static List<string> Differences(PCB.IPCB_Board board, PCB.IPCB_ComponentBody body, Desired want)
    {
        var result = new List<string>();
        var model = PCB.IPCB_ComponentBodyHelper.GetModel(body);
        if (model is null)
            return ["model_missing"];
        if (model.GetChecksum() != want.Checksum)
            result.Add("model_checksum");
        var origin = PCB.IPCB_ModelHelper.GetOrigin(model);
        if (origin.X != want.X || origin.Y != want.Y)
            result.Add("at_nm");
        model.GetState(out var rx, out var ry, out var rz, out var dz);
        if (!Near(rx, want.Rotation[0]) || !Near(ry, want.Rotation[1]) || !Near(rz + model.GetRotation(), want.Rotation[2]))
            result.Add("rotation_deg");
        if (dz != want.Dz)
            result.Add("z_nm");
        if (body.GetStandoffHeight() != want.Standoff)
            result.Add("standoff_nm");
        if (!string.Equals(Normalize(RoomActions.LayerName(board, body)), Normalize(want.Layer), StringComparison.Ordinal))
            result.Add("layer");
        if (want.Opacity is { } opacity && Math.Abs(body.GetBodyOpacity3D() - opacity) > 0.002)
            result.Add("opacity");
        if (!model.GetEmbed())
            result.Add("embedded");
        return result;
    }

    private static string Normalize(string? layer) => (layer ?? "").Replace(" ", "").Replace("-", "").ToLowerInvariant();

    private static bool Near(double a, double b)
    {
        var delta = ((a - b) % 360 + 540) % 360 - 180;
        return Math.Abs(delta) <= AngleTolerance;
    }

    private static object Read(PCB.IPCB_Board board, PCB.IPCB_ComponentBody body, int originX, int originY)
    {
        var model = PCB.IPCB_ComponentBodyHelper.GetModel(body);
        var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(body);
        double rx = 0, ry = 0, rz = 0;
        var dz = 0;
        model?.GetState(out rx, out ry, out rz, out dz);
        var origin = model is null ? null : (PCB.CoordPoint?)PCB.IPCB_ModelHelper.GetOrigin(model);
        long Rel(int value, int zero) => NativeUnits.CoordToNanometers(value - zero);
        return new
        {
            id = Id(body),
            identifier = body.GetState_Identifier(),
            unique_id = body.GetState_UniqueId(),
            union_tag = body.GetState_UnionIndex() == McadActions.OwnershipIndex("enclosure", Id(body)),
            layer = RoomActions.LayerName(board, body),
            at_nm = origin is { } at ? new[] { Rel(at.X, originX), Rel(at.Y, originY) } : null,
            rotation_deg = new[] { rx, ry, rz + (model?.GetRotation() ?? 0) },
            z_nm = NativeUnits.CoordToNanometers(dz),
            standoff_nm = NativeUnits.CoordToNanometers(body.GetStandoffHeight()),
            overall_height_nm = NativeUnits.CoordToNanometers(body.GetOverallHeight()),
            opacity = body.GetBodyOpacity3D(),
            model = model is null ? null : new { checksum = model.GetChecksum(), embedded = model.GetEmbed(), file_name = model.GetFileName(), model_type = model.Internal_GetState_ModelType() },
            bounds_nm = new[] { Rel(Math.Min(box.X1, box.X2), originX), Rel(Math.Min(box.Y1, box.Y2), originY), Rel(Math.Max(box.X1, box.X2), originX), Rel(Math.Max(box.Y1, box.Y2), originY) }
        };
    }
}
