using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Hash-bound advanced PCB construction edits that are durable in AD26.</summary>
internal static class PcbConstructionActions
{
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.construction.apply params", "path", "expected_sha256", "rigid_flex_advanced", "replace_bending_lines", "bending_lines", "pad_stacks", "via_stacks", "polygons", "repour");
        var path = Path(parameters);
        var expected = Required(parameters, "expected_sha256");
        var input = Hash(path);
        if (!FileSha256.Matches(expected, input))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual = input
            });
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT1: a rollback reopens/re-shows an operator-open board
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var backup = Backup(path);
        var applied = new List<object>();
        try
        {
            server.PreProcess();
            try
            {
                if (parameters.TryGetProperty("rigid_flex_advanced", out _))
                {
                    var value = JsonFields.Bool(parameters, "rigid_flex_advanced", false);
                    ((PCB.IPCB_BoardEx2)board).SetState_RigidFlexAdvanced(value);
                    applied.Add(new
                    {
                        kind = "rigid-flex-mode",
                        value
                    });
                }
                var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
                if (outline is null)
                    throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", path);
                if (JsonFields.Bool(parameters, "replace_bending_lines", false))
                {
                    for (var i = outline.GetState_BendingLinesCount() - 1; i >= 0; i--)
                    {
                        var existing = PCB.IPCB_BoardOutlineHelper.GetState_BendingLine(outline, i);
                        if (existing is not null)
                            PCB.IPCB_BoardOutlineHelper.DeleteBendingLine(outline, existing);
                    }
                    applied.Add(new
                    {
                        kind = "delete-bending-lines"
                    });
                }
                if (parameters.TryGetProperty("bending_lines", out var lines))
                {
                    if (lines.ValueKind != JsonValueKind.Array)
                        throw new ApiException(400, "INVALID_FIELD_TYPE", "bending_lines must be an array.");
                    var fold = 0;
                    foreach (var line in lines.EnumerateArray())
                    {
                        JsonFields.Only(line, "bending line", "from_nm", "to_nm", "radius_nm", "angle_deg", "regions");
                        var from = Point(line, "from_nm");
                        var to = Point(line, "to_nm");
                        var bending = PCB.IPCB_BoardOutlineHelper.CreateBendingLine(outline, new PCB.CoordPoint { X = NativeUnits.NanometersToCoord(from[0]), Y = NativeUnits.NanometersToCoord(from[1]) }, new PCB.CoordPoint { X = NativeUnits.NanometersToCoord(to[0]), Y = NativeUnits.NanometersToCoord(to[1]) }, NativeUnits.NanometersToCoord(Long(line, "radius_nm")), fold++, JsonFields.Double(line, "angle_deg", 180));
                        if (bending is null)
                            throw new ApiException(422, "BENDING_LINE_CREATE_FAILED", fold.ToString());
                        if (line.TryGetProperty("regions", out _))
                            foreach (var region in JsonFields.Strings(line, "regions"))
                                bending.AddRegion(region);
                        applied.Add(new
                        {
                            kind = "bending-line",
                            fold_index = fold - 1
                        });
                    }
                }
                var objects = Objects(board).Where(v => !string.IsNullOrWhiteSpace(v.GetState_UniqueId())).GroupBy(v => v.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
                foreach (var spec in Array(parameters, "pad_stacks"))
                {
                    JsonFields.Only(spec, "pad stack", "unique_id", "top_size_nm", "mid_size_nm", "bottom_size_nm", "hole_size_nm", "hole_width_nm", "hole_rotation_deg", "rotation_deg", "plated");
                    var id = Required(spec, "unique_id");
                    if (!objects.TryGetValue(id, out var raw) || AltiumCast.Pcb<PCB.IPCB_Pad>(raw, "ePadObject") is not { } pad)
                        throw new ApiException(404, "PAD_NOT_FOUND", id);
                    Size(spec, "top_size_nm", out var x, out var y);
                    pad.SetState_TopXSize(x);
                    pad.SetState_TopYSize(y);
                    Size(spec, "mid_size_nm", out x, out y);
                    pad.SetState_MidXSize(x);
                    pad.SetState_MidYSize(y);
                    Size(spec, "bottom_size_nm", out x, out y);
                    pad.SetState_BotXSize(x);
                    pad.SetState_BotYSize(y);
                    if (spec.TryGetProperty("hole_size_nm", out _))
                        pad.SetState_HoleSize(NativeUnits.NanometersToCoord(Long(spec, "hole_size_nm")));
                    if (spec.TryGetProperty("hole_width_nm", out _))
                        pad.SetState_HoleWidth(NativeUnits.NanometersToCoord(Long(spec, "hole_width_nm")));
                    if (spec.TryGetProperty("hole_rotation_deg", out _))
                        pad.SetState_HoleRotation(JsonFields.Double(spec, "hole_rotation_deg", 0));
                    if (spec.TryGetProperty("rotation_deg", out _))
                        pad.SetState_Rotation(JsonFields.Double(spec, "rotation_deg", 0));
                    if (spec.TryGetProperty("plated", out _))
                        pad.SetState_Plated(JsonFields.Bool(spec, "plated", true));
                    applied.Add(new
                    {
                        kind = "pad-stack",
                        unique_id = id
                    });
                }
                foreach (var spec in Array(parameters, "via_stacks"))
                {
                    JsonFields.Only(spec, "via stack", "unique_id", "diameter_nm", "hole_size_nm", "hole_tolerance_negative_nm", "hole_tolerance_positive_nm");
                    var id = Required(spec, "unique_id");
                    if (!objects.TryGetValue(id, out var raw) || AltiumCast.Pcb<PCB.IPCB_Via>(raw, "eViaObject") is not { } via)
                        throw new ApiException(404, "VIA_NOT_FOUND", id);
                    if (spec.TryGetProperty("diameter_nm", out _))
                        via.SetState_Size(NativeUnits.NanometersToCoord(Long(spec, "diameter_nm")));
                    if (spec.TryGetProperty("hole_size_nm", out _))
                        via.SetState_HoleSize(NativeUnits.NanometersToCoord(Long(spec, "hole_size_nm")));
                    if (spec.TryGetProperty("hole_tolerance_negative_nm", out _))
                        via.SetState_HoleNegativeTolerance(NativeUnits.NanometersToCoord(Long(spec, "hole_tolerance_negative_nm")));
                    if (spec.TryGetProperty("hole_tolerance_positive_nm", out _))
                        via.SetState_HolePositiveTolerance(NativeUnits.NanometersToCoord(Long(spec, "hole_tolerance_positive_nm")));
                    applied.Add(new
                    {
                        kind = "via-stack",
                        unique_id = id
                    });
                }
                foreach (var spec in Array(parameters, "polygons"))
                {
                    JsonFields.Only(spec, "polygon", "unique_id", "pour_index", "remove_dead");
                    var id = Required(spec, "unique_id");
                    if (!objects.TryGetValue(id, out var raw) || AltiumCast.Pcb<PCB.IPCB_Polygon>(raw, "ePolyObject") is not { } polygon)
                        throw new ApiException(404, "POLYGON_NOT_FOUND", id);
                    if (spec.TryGetProperty("pour_index", out _))
                        polygon.SetState_PourIndex(JsonFields.Int(spec, "pour_index"));
                    if (spec.TryGetProperty("remove_dead", out _))
                        polygon.SetState_RemoveDead(JsonFields.Bool(spec, "remove_dead", true));
                    applied.Add(new
                    {
                        kind = "polygon",
                        unique_id = id
                    });
                }
                if (JsonFields.Bool(parameters, "repour", false))
                {
                    ((RT_PCB.IPCB_BoardEx2)(object)board).RepourAllPolygons();
                    applied.Add(new
                    {
                        kind = "repour-all"
                    });
                }
            }
            finally { server.PostProcess(); }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            Close(client, path);
            if (IClientHelper.OpenDocument(client, "PCB", path) is null)
                throw new ApiException(422, "PCBDOC_REOPEN_FAILED", path);
            var readback = PcbAdvancedActions.Inspect(client, JsonSerializer.SerializeToElement(new
            {
                path,
                sample_limit = 10000
            }, JsonOptions.Default));
            var state = JsonSerializer.SerializeToElement(readback, JsonOptions.Default);
            if (parameters.TryGetProperty("rigid_flex_advanced", out _) && state.GetProperty("rigid_flex_advanced").GetBoolean() != JsonFields.Bool(parameters, "rigid_flex_advanced", false))
                throw new ApiException(422, "CONSTRUCTION_READBACK_MISMATCH", "rigid_flex_advanced");
            if (JsonFields.Bool(parameters, "replace_bending_lines", false) && state.GetProperty("bending_line_count").GetInt32() != (parameters.TryGetProperty("bending_lines", out var requestedLines) ? requestedLines.GetArrayLength() : 0))
                throw new ApiException(422, "CONSTRUCTION_READBACK_MISMATCH", "bending_lines");
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = input,
                output_sha256 = Hash(path),
                applied,
                readback,
                topology_policy = "Copper/dielectric and drill-pair topology must originate from the selected native initialization template; this action manages durable per-board construction state.",
                authority = "AD26 typed board/pad/via/polygon/bending-line mutation, optional native repour, safe-save and close/reopen inspection"
            };
        }
        catch (Exception error) { var reloaded = true; var rollbackVerified = true; /* CLOSEAUDIT6: ROLLBACKVERIFY pattern */ try { Close(client, path); File.Copy(backup, path, true); reloaded &= priorDoc.ReloadRestored(client); priorDoc.Settle(client); rollbackVerified &= priorDoc.RollbackVerified(client, reloaded); } catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "PCB construction and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); } var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT6D */ throw new ApiException(422, "PCB_CONSTRUCTION_ROLLED_BACK", "PCB construction failed; original restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup }); }
    }
    private static PCB.IPCB_Primitive[] Objects(PCB.IPCB_Board board)
        => BoardWalkCache.Walk(board);
    private static JsonElement[] Array(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var value))
            return [];
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_FIELD_TYPE", name + " must be an array.");
        return value.EnumerateArray().Select(v => v.Clone()).ToArray();
    }
    private static long[] Point(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 2 || !v[0].TryGetInt64(out var x) || !v[1].TryGetInt64(out var y))
            throw new ApiException(400, "INVALID_POINT", name);
        return [x, y];
    }
    private static void Size(JsonElement p, string name, out int x, out int y)
    {
        var v = Point(p, name);
        if (v[0] <= 0 || v[1] <= 0)
            throw new ApiException(400, "INVALID_SIZE", name);
        x = NativeUnits.NanometersToCoord(v[0]);
        y = NativeUnits.NanometersToCoord(v[1]);
    }
    private static long Long(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : throw new ApiException(400, "INTEGER_REQUIRED", name); private static string Path(JsonElement p)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(p, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        return path;
    }
    private static string Required(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Backup(string path)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = System.IO.Path.Combine(root, System.IO.Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var doc = IClientHelper.GetDocumentByPath(client, path);
            if (doc is null)
                return;
            IClientHelper.CloseDocument(client, doc);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }
}
