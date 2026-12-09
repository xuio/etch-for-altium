using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Convert/explode on the object API: a free pad to a via and back, and a track outline around a primitive on a
/// chosen layer. Plan lists every created and removed object; apply re-plans, mutates in one PreProcess/PostProcess bracket,
/// safe-saves, closes, reopens, reads the created objects back and restores the original bytes on any failure.</summary>
internal static class PcbConvertActions
{
    private const int MaxOperations = 512;

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.convert.plan params", "path", "expected_sha256", "operations");
        var path = ConnectivityActions.RequirePath(parameters);
        var expected = ConnectivityActions.RequiredString(parameters, "expected_sha256");
        ConnectivityActions.RequireHash(path, expected);
        if (!parameters.TryGetProperty("operations", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > MaxOperations)
            throw new ApiException(400, "OPERATIONS_REQUIRED", $"operations must be an array of 1-{MaxOperations} objects.");
        var operations = list.EnumerateArray().Select(v => v.Clone()).ToArray();
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.convert.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        object[] effects;
        {
            var board = ConnectivityActions.Board(path);
            var objects = ConnectivityActions.Objects(board);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            effects = operations.Select(op => Effect(board, objects, op, seen)).ToArray();
            guard.Verify();
        }
        var counts = JsonSerializer.SerializeToElement(effects, JsonOptions.Default).EnumerateArray().Select(e => (e.GetProperty("created").GetArrayLength(), e.GetProperty("removed").GetArrayLength())).ToArray();
        var plan = new { schema = "org.etch.pcb-convert-plan", version = "1.0.0", path, input_sha256 = expected, operations, effects };
        return new
        {
            plan,
            plan_hash = ConnectivityActions.HashJson(JsonSerializer.SerializeToElement(plan, JsonOptions.Default)),
            created_count = counts.Sum(c => c.Item1),
            removed_count = counts.Sum(c => c.Item2),
            authority = "hash-bound typed AD26 PCB convert planning"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.convert.apply params", "path", "expected_sha256", "expected_plan_hash", "operations");
        var planned = JsonSerializer.SerializeToElement(Plan(client, JsonSerializer.SerializeToElement(new
        {
            path = ConnectivityActions.RequiredString(parameters, "path"),
            expected_sha256 = ConnectivityActions.RequiredString(parameters, "expected_sha256"),
            operations = parameters.GetProperty("operations")
        }, JsonOptions.Default)), JsonOptions.Default);
        var planHash = planned.GetProperty("plan_hash").GetString()!;
        if (!ConnectivityActions.FixedHash(ConnectivityActions.RequiredString(parameters, "expected_plan_hash"), planHash))
            throw new ApiException(409, "CONVERT_PLAN_STALE", "Convert plan no longer matches native state.", new { expected = ConnectivityActions.RequiredString(parameters, "expected_plan_hash"), actual = planHash });
        var path = ConnectivityActions.RequirePath(parameters);
        var inputHash = ConnectivityActions.HashFile(path);
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is not null && open.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified PcbDoc.", new { path });
        var backup = ConnectivityActions.Backup(path);
        var operations = planned.GetProperty("plan").GetProperty("operations").EnumerateArray().ToArray();
        var effects = planned.GetProperty("plan").GetProperty("effects").EnumerateArray().ToArray();
        var phase = "open";
        try
        {
            var document = open ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
            var board = ConnectivityActions.Board(path);
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var touchedNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var preprocessed = false;
            try
            {
                server.PreProcess();
                preprocessed = true;
                for (var i = 0; i < operations.Length; i++)
                {
                    phase = ConnectivityActions.RequiredString(operations[i], "kind");
                    Execute(server, board, operations[i], effects[i], touchedNets);
                }
                phase = "connectivity";
                PcbConnectionLines.ValidateNetsForSave(board, touchedNets);
                server.PostProcess();
                preprocessed = false;
            }
            catch { if (preprocessed) server.PostProcess(); throw; }
            phase = "save";
            document.SetModified(true);
            document.DoSafeFileSave("");
            phase = "close";
            ConnectivityActions.Close(client, path);
            phase = "reopen";
            _ = IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_REOPEN_FAILED", path);
            phase = "readback";
            var after = ConnectivityActions.Objects(ConnectivityActions.Board(path));
            var ids = after.Select(v => v.GetState_UniqueId()).Where(v => !string.IsNullOrEmpty(v)).ToHashSet(StringComparer.Ordinal);
            foreach (var effect in effects)
            {
                foreach (var created in effect.GetProperty("created").EnumerateArray())
                    if (!ids.Contains(created.GetProperty("unique_id").GetString()!))
                        throw new ApiException(422, "CONVERT_READBACK_MISMATCH", "created object missing after reopen", new { created });
                foreach (var removed in effect.GetProperty("removed").EnumerateArray())
                    if (ids.Contains(removed.GetProperty("unique_id").GetString()!))
                        throw new ApiException(422, "CONVERT_READBACK_MISMATCH", "removed object still present after reopen", new { removed });
            }
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = inputHash,
                output_sha256 = ConnectivityActions.HashFile(path),
                plan_hash = planHash,
                created_count = planned.GetProperty("created_count").GetInt32(),
                removed_count = planned.GetProperty("removed_count").GetInt32(),
                authority = "AD26 typed object conversion, safe-save, close/reopen readback and rollback"
            };
        }
        catch (Exception error)
        {
            try
            {
                ConnectivityActions.Close(client, path);
                File.Copy(backup, path, true);
                if (!ConnectivityActions.HashFile(path).Equals(inputHash, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Convert apply failed and rollback verification failed.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            throw new ApiException(422, "CONVERT_APPLY_ROLLED_BACK", "Convert apply failed; original PcbDoc restored.", new { phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup });
        }
    }

    private sealed record Created(string unique_id, string family, string? layer, string? net, long x_nm, long y_nm, long size_nm, long hole_nm, long width_nm, long? x2_nm = null, long? y2_nm = null);
    private sealed record Removed(string unique_id, string family);

    /// <summary>What one operation creates and removes, from the board as planned. Ids of created objects derive from the
    /// source id, the operation index within its kind and the shape, so a re-plan of the same file lists the same objects.</summary>
    private static object Effect(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, JsonElement op, HashSet<string> seen)
    {
        var kind = ConnectivityActions.RequiredString(op, "kind");
        var id = ConnectivityActions.RequiredString(op, "unique_id");
        if (!seen.Add(id))
            throw new ApiException(400, "CONVERT_SOURCE_REPEATED", id);
        var matches = objects.Where(v => v.GetState_UniqueId() == id).ToArray();
        if (matches.Length != 1)
            throw new ApiException(matches.Length == 0 ? 404 : 409, matches.Length == 0 ? "PRIMITIVE_NOT_FOUND" : "PRIMITIVE_ID_AMBIGUOUS", id, new { count = matches.Length });
        var source = matches[0];
        var family = AltiumEnum.NameOf((PCB.TObjectId)source.Internal_GetState_ObjectID());
        var net = ConnectivityActions.NetName(source);
        switch (kind)
        {
            case "pad-to-via":
            {
                JsonFields.Only(op, kind, "kind", "unique_id");
                if (family != "ePadObject")
                    throw new ApiException(409, "CONVERT_SOURCE_KIND", $"{id} is {family}, not a pad.");
                var pad = (PCB.IPCB_Pad)source;
                if (source.GetState_InComponent())
                    throw new ApiException(409, "CONVERT_PAD_IN_COMPONENT", $"{id} belongs to a component; only free pads convert to vias.");
                if (source.Internal_GetState_Layer() != (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer") || pad.GetState_HoleSize() <= 0)
                    throw new ApiException(409, "CONVERT_PAD_NOT_THROUGH_HOLE", $"{id} is not a multi-layer pad with a hole.");
                var size = Math.Min(pad.GetState_TopXSize(), pad.GetState_TopYSize());
                return new { kind, created = new[] { new Created(NewId(id, "via"), "via", "Multi-Layer", net, Nm(pad.GetState_XLocation()), Nm(pad.GetState_YLocation()), Nm(size), Nm(pad.GetState_HoleSize()), 0) }, removed = new[] { new Removed(id, "pad") } };
            }
            case "via-to-pad":
            {
                JsonFields.Only(op, kind, "kind", "unique_id");
                if (family != "eViaObject")
                    throw new ApiException(409, "CONVERT_SOURCE_KIND", $"{id} is {family}, not a via.");
                var via = (PCB.IPCB_Via)source;
                return new { kind, created = new[] { new Created(NewId(id, "pad"), "pad", "Multi-Layer", net, Nm(via.GetState_XLocation()), Nm(via.GetState_YLocation()), Nm(via.GetState_Size()), Nm(via.GetState_HoleSize()), 0) }, removed = new[] { new Removed(id, "via") } };
            }
            case "outline":
            {
                JsonFields.Only(op, kind, "kind", "unique_id", "layer", "width_nm");
                var layer = ConnectivityActions.RequiredString(op, "layer");
                var width = op.TryGetProperty("width_nm", out var w) && w.TryGetInt64(out var wv) && wv > 0 ? wv : 100_000;
                var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle(source);
                if (family is "eViaObject" || (family is "ePadObject" && IsRound((PCB.IPCB_Pad)source)))
                {
                    var (cx, cy, r) = family == "eViaObject"
                        ? (((PCB.IPCB_Via)source).GetState_XLocation(), ((PCB.IPCB_Via)source).GetState_YLocation(), ((PCB.IPCB_Via)source).GetState_Size() / 2)
                        : (((PCB.IPCB_Pad)source).GetState_XLocation(), ((PCB.IPCB_Pad)source).GetState_YLocation(), ((PCB.IPCB_Pad)source).GetState_TopXSize() / 2);
                    return new { kind, created = new[] { new Created(NewId(id, "outline-arc:" + layer), "arc", layer, null, Nm(cx), Nm(cy), Nm(r) * 2 + width, 0, width) }, removed = Array.Empty<Removed>() };
                }
                if (family is not ("ePadObject" or "eFillObject" or "eTrackObject" or "eRegionObject" or "eTextObject" or "eComponentObject"))
                    throw new ApiException(409, "CONVERT_OUTLINE_UNSUPPORTED", $"{id}: outline covers pads, vias, fills, tracks, regions, texts and components (bounding outline).", new { family });
                var half = NativeUnits.NanometersToCoord(width) / 2;
                long x1 = Nm(rect.X1 - half), y1 = Nm(rect.Y1 - half), x2 = Nm(rect.X2 + half), y2 = Nm(rect.Y2 + half);
                var corners = new[] { (x1, y1), (x2, y1), (x2, y2), (x1, y2) };
                var tracks = Enumerable.Range(0, 4).Select(k => new Created(NewId(id, $"outline-{k}:" + layer), "track", layer, null, corners[k].Item1, corners[k].Item2, 0, 0, width, corners[(k + 1) % 4].Item1, corners[(k + 1) % 4].Item2)).ToArray();
                return new { kind, created = tracks, removed = Array.Empty<Removed>() };
            }
            default:
                if (kind.StartsWith("explode", StringComparison.Ordinal) || kind.Contains("polygon", StringComparison.Ordinal) || kind.Contains("region", StringComparison.Ordinal))
                    throw new ApiException(409, "CONVERT_OPERATION_NOT_PROMOTED", $"{kind} is not promoted yet; this action converts pad-to-via, via-to-pad and outline.", new { kind });
                throw new ApiException(400, "CONVERT_OPERATION_UNKNOWN", kind);
        }
    }

    private static void Execute(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, JsonElement op, JsonElement effect, HashSet<string> touchedNets)
    {
        var objects = ConnectivityActions.Objects(board);
        var source = objects.Single(v => v.GetState_UniqueId() == ConnectivityActions.RequiredString(op, "unique_id"));
        var net = source.Internal_GetState_Net() as PCB.IPCB_Net;
        foreach (var c in effect.GetProperty("created").EnumerateArray())
        {
            var family = c.GetProperty("family").GetString()!;
            var objectId = family switch { "via" => AltiumEnum.Value<PCB.TObjectId>("eViaObject"), "pad" => AltiumEnum.Value<PCB.TObjectId>("ePadObject"), "arc" => AltiumEnum.Value<PCB.TObjectId>("eArcObject"), _ => AltiumEnum.Value<PCB.TObjectId>("eTrackObject") };
            var value = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, objectId, AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default"))
                ?? throw new ApiException(422, "CONVERT_CREATE_FAILED", family);
            int X(string k) => NativeUnits.NanometersToCoord(c.GetProperty(k).GetInt64());
            switch (value)
            {
                case PCB.IPCB_Via via:
                    via.SetState_XLocation(X("x_nm"));
                    via.SetState_YLocation(X("y_nm"));
                    via.SetState_Size(X("size_nm"));
                    via.SetState_HoleSize(X("hole_nm"));
                    break;
                case PCB.IPCB_Pad pad:
                    pad.SetState_Layer((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"));
                    pad.SetState_XLocation(X("x_nm"));
                    pad.SetState_YLocation(X("y_nm"));
                    var size = X("size_nm");
                    pad.SetState_TopXSize(size); pad.SetState_TopYSize(size);
                    pad.SetState_MidXSize(size); pad.SetState_MidYSize(size);
                    pad.SetState_BotXSize(size); pad.SetState_BotYSize(size);
                    pad.SetState_TopShape((int)AltiumEnum.Value<PCB.TShape>("eRounded"));
                    pad.SetState_MidShape((int)AltiumEnum.Value<PCB.TShape>("eRounded"));
                    pad.SetState_BotShape((int)AltiumEnum.Value<PCB.TShape>("eRounded"));
                    pad.SetState_HoleSize(X("hole_nm"));
                    pad.SetState_Plated(true);
                    break;
                case PCB.IPCB_Arc arc:
                    RoomActions.SetLayer(board, arc, c.GetProperty("layer").GetString()!);
                    arc.SetState_CenterX(X("x_nm"));
                    arc.SetState_CenterY(X("y_nm"));
                    arc.SetState_Radius((X("size_nm") - X("width_nm")) / 2);
                    arc.SetState_LineWidth(X("width_nm"));
                    arc.SetState_StartAngle(0);
                    arc.SetState_EndAngle(360);
                    break;
                case PCB.IPCB_Track track:
                    RoomActions.SetLayer(board, track, c.GetProperty("layer").GetString()!);
                    track.SetState_X1(X("x_nm"));
                    track.SetState_Y1(X("y_nm"));
                    track.SetState_X2(X("x2_nm"));
                    track.SetState_Y2(X("y2_nm"));
                    track.SetState_Width(X("width_nm"));
                    break;
            }
            value.SetState_UniqueID(c.GetProperty("unique_id").GetString()!);
            board.AddPCBObject(value);
            if (family is ("via" or "pad") && net is not null)
            {
                ConnectivityActions.Reassign(value, net);
                touchedNets.Add(net.GetState_Name());
            }
        }
        if (effect.GetProperty("removed").GetArrayLength() > 0)
        {
            if (net is not null)
                touchedNets.Add(net.GetState_Name());
            board.RemovePCBObject(source);
        }
    }

    private static bool IsRound(PCB.IPCB_Pad pad)
        => pad.Internal_GetState_TopShape() == (int)AltiumEnum.Value<PCB.TShape>("eRounded") && pad.GetState_TopXSize() == pad.GetState_TopYSize();
    private static long Nm(double coord) => NativeUnits.CoordToNanometers((int)Math.Round(coord));
    private static string NewId(string source, string salt)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("etch-convert:" + source + ":" + salt)))[..8];
}
