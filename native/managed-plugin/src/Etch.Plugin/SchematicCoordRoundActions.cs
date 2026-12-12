using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Round schematic coordinates to a grid (Altium's Round Coordinates is a process command only; this is the
/// typed equivalent). The plan reads part, port, net label, junction and power object locations and wire vertices
/// through the typed SCH API, snaps them in <see cref="SchCoordRoundCore"/> and reports the conflicts (collapsed
/// segments, wire overlaps, new wire touches) that an apply must refuse. Read-only: hash before/after.</summary>
internal static class SchematicCoordRoundActions
{
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.coords.round.plan params", "path", "grid");
        var gridParam = JsonFields.LengthString(parameters, "grid");      // H170: a unit string, refused bare before the document opens
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "INVALID_PARAMS", "path is required."));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        var before = Hash(path);
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        var wasModified = preexisting?.GetModified() ?? false;
        var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            long grid = gridParam is { } gridLength ? NativeUnits.NanometersToCoord(gridLength.Nm) : schematic.GetState_SnapGridSize();
            if (grid <= 0)
                throw new ApiException(400, "ROUND_GRID_INVALID", "grid must be a positive internal SCH coordinate.");
            var (points, wires) = Collect(schematic, path, null, null);
            var plan = SchCoordRoundCore.Plan(new JsonObject { ["grid"] = grid, ["points"] = points, ["wires"] = wires });
            plan["status"] = "planned";
            plan["path"] = path;
            plan["sha256"] = before;
            plan["grid_source"] = gridParam is not null ? "param" : "document snap grid";
            plan["authority"] = "typed SCH location and wire vertex readback; component pins move with the part and are not snapped separately";
            return plan;
        }
        finally
        {
            if (preexisting is null)
                IClientHelper.CloseDocument(client, document);
            else
                preexisting.SetModified(wasModified);
            if (!Hash(path).Equals(before, StringComparison.Ordinal))
                throw new ApiException(500, "ROUND_PLAN_MUTATED_FILE", path);
        }
    }

    /// <summary>schematic.coords.round.apply: re-plan on the live document, refuse on hash mismatch or conflicts, noop
    /// when nothing is off grid, otherwise move parts (MoveToXY, pins follow), ports/labels/junctions/power objects
    /// (SetState_Location) and wire vertices (SetState_Vertex), safe-save, close, reopen and verify every target;
    /// any failure restores the backup byte-exactly.</summary>
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.coords.round.apply params", "path", "if_hash", "grid", "out_dir", "fault_after");
        var gridParam = JsonFields.LengthString(parameters, "grid");      // H170: a unit string, refused bare before the document opens
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "INVALID_PARAMS", "path is required."));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        var ifHash = JsonFields.String(parameters, "if_hash");
        if (string.IsNullOrWhiteSpace(ifHash))
            throw new ApiException(400, "INVALID_PARAMS", "if_hash (SchDoc sha256 from schematic.coords.round.plan) is required.");
        var outDir = JsonFields.String(parameters, "out_dir") is { Length: > 0 } dir ? config.RequireAllowedPath(dir) : null;
        var fault = JsonFields.String(parameters, "fault_after") ?? (Environment.GetEnvironmentVariable("ETCH_FAULT_ROUND_AFTER_SAVE") == "1" ? "save" : null);
        if (fault is not null && fault != "save" && fault != "readback")
            throw new ApiException(400, "ROUND_FAULT_AFTER_INVALID", fault, new { allowed = new[] { "save", "readback" } });
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var input = Hash(path);
        var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        SCH.ISch_ServerInterface server;
        long grid;
        JsonObject plan;
        var located = new Dictionary<string, List<SCH.ISch_GraphicalObject>>(StringComparer.Ordinal);
        var polygons = new Dictionary<string, List<SCH.ISch_Polygon>>(StringComparer.Ordinal);
        SCH.ISch_Document schematic;
        try
        {
            server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            grid = gridParam is { } gridLength ? NativeUnits.NanometersToCoord(gridLength.Nm) : schematic.GetState_SnapGridSize();
            if (grid <= 0)
                throw new ApiException(400, "ROUND_GRID_INVALID", "grid must be a positive internal SCH coordinate.");
            var (points, wires) = Collect(schematic, path, located, polygons);
            plan = SchCoordRoundCore.Plan(new JsonObject { ["grid"] = grid, ["points"] = points, ["wires"] = wires });
            var decision = SchCoordRoundCore.Decide(new JsonObject { ["if_hash"] = ifHash, ["actual_sha256"] = input, ["plan"] = plan.DeepClone() });
            if (decision["decision"]!.GetValue<string>() == "refuse")
                throw new ApiException(decision["http"]!.GetValue<int>(), decision["code"]!.GetValue<string>(), path, decision);
            var ambiguous = plan["points"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).Where(id => id.Length == 0 || located[id].Count != 1)
                .Concat(plan["wire_vertices"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).Where(id => id.Length == 0 || polygons[id].Count != 1)).Distinct().ToArray();
            if (ambiguous.Length > 0)
                throw new ApiException(422, "ROUND_OBJECT_ID_AMBIGUOUS", "Every object to move needs a unique, non-empty UniqueId.", new { ids = ambiguous });
        }
        catch (Exception) when (preexisting is null)
        {
            IClientHelper.CloseDocument(client, document);
            throw;
        }
        if (plan["off_grid_count"]!.GetValue<int>() == 0)
        {
            if (preexisting is null)
                IClientHelper.CloseDocument(client, document);
            return new { status = "noop", path, sha256 = input, grid, off_grid_count = 0, authority = "typed SCH readback: nothing off grid, document not saved" };
        }
        var backup = Backup(path);
        var phase = "move";
        try
        {
            var componentId = (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent");
            foreach (var moved in plan["points"]!.AsArray().Select(n => n!.AsObject()))
            {
                var target = located[moved["id"]!.GetValue<string>()][0];
                var (x, y) = Int32Pair(moved["to"]!);
                if (target.Internal_GetState_ObjectId() == componentId)
                    ((SCHInterfaces.ISchComponent)target).MoveToXY(x, y);
                else
                    SCH.ISch_GraphicalObjectHelper.SetState_Location(target, new DXP.Point { X = x, Y = y });
            }
            foreach (var moved in plan["wire_vertices"]!.AsArray().Select(n => n!.AsObject()))
            {
                var (x, y) = Int32Pair(moved["to"]!);
                SCH.ISch_PolygonHelper.SetState_Vertex(polygons[moved["id"]!.GetValue<string>()][0], moved["index"]!.GetValue<int>(), new DXP.Point { X = x, Y = y });
            }
            schematic.GraphicallyInvalidate();
            phase = "save";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
            if (fault == "save")
                throw new ApiException(422, "ROUND_FAULT_INJECTED", "Deliberate fault after the SchDoc save.", new { fault_after = fault, saved_sha256 = Hash(path) });
            phase = "close";
            Close(client, path);
            phase = "reopen";
            var reopened = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            phase = "readback";
            var reread = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var (readPoints, readWires) = Collect(reread, path, null, null);
            var verify = SchCoordRoundCore.Verify(new JsonObject { ["plan"] = plan.DeepClone(), ["readback"] = new JsonObject { ["points"] = readPoints, ["wires"] = readWires } });
            if (verify["mismatch_count"]!.GetValue<int>() > 0)
                throw new ApiException(422, "ROUND_READBACK_MISMATCH", "Reopened SchDoc differs from the plan targets.", verify);
            if (fault == "readback")
                throw new ApiException(422, "ROUND_FAULT_INJECTED", "Deliberate fault after the reopen readback.", new { fault_after = fault, saved_sha256 = Hash(path) });
            var output = Hash(path);
            var moves = new JsonArray(plan["points"]!.AsArray().Select(n => n!.DeepClone()).Concat(plan["wire_vertices"]!.AsArray().Select(n => n!.DeepClone())).ToArray());
            var receipt = new JsonObject { ["action"] = "schematic.coords.round.apply", ["path"] = path, ["grid"] = grid, ["input_sha256"] = input, ["output_sha256"] = output, ["output_content_sha256"] = SchDocContentHash.TrySha256(path), ["backup"] = backup, ["moved"] = moves };
            string? receiptPath = null;
            if (outDir is not null)
            {
                phase = "receipt";
                Directory.CreateDirectory(outDir);
                receiptPath = Path.Combine(outDir, "round-receipt.json");
                File.WriteAllText(receiptPath, receipt.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            if (preexisting is null)
            {
                reopened.SetModified(false);
                Close(client, path);
            }
            receipt["status"] = "applied";
            receipt["moved_count"] = moves.Count;
            receipt["receipt_path"] = receiptPath;
            receipt["authority"] = "typed SCH MoveToXY/SetState_Location/SetState_Vertex, safe-save, close/reopen readback against the plan targets, byte-exact rollback";
            return receipt;
        }
        catch (Exception error)
        {
            try
            {
                // Clear the flag first: closing a modified document raises Altium's save prompt.
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
                Close(client, path);
                SchCoordRoundCore.Restore(path, backup, input);
                if (preexisting is not null)
                    _ = IClientHelper.OpenDocument(client, "SCH", path);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Round apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            throw new ApiException(422, "ROUND_APPLY_ROLLED_BACK", "Round apply failed; the original SchDoc was restored byte-exactly.", new { phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup });
        }
    }

    /// <summary>Typed readback of locations and wire vertices; optionally indexes the native objects by UniqueId.</summary>
    internal static (JsonArray Points, JsonArray Wires) Collect(SCH.ISch_Document schematic, string path, Dictionary<string, List<SCH.ISch_GraphicalObject>>? located, Dictionary<string, List<SCH.ISch_Polygon>>? polygons)
    {
        var ids = new Dictionary<int, string>
        {
            [(int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent")] = "component",
            [(int)AltiumEnum.Value<SCH.TObjectId>("ePort")] = "port",
            [(int)AltiumEnum.Value<SCH.TObjectId>("eNetLabel")] = "netlabel",
            [(int)AltiumEnum.Value<SCH.TObjectId>("eJunction")] = "junction",
            [(int)AltiumEnum.Value<SCH.TObjectId>("ePowerObject")] = "powerobject",
        };
        var wireId = (int)AltiumEnum.Value<SCH.TObjectId>("eWire");
        var points = new JsonArray();
        var wires = new JsonArray();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var objectId = item.Internal_GetState_ObjectId();
                var handle = item.GetState_UniqueId() ?? "";
                if (ids.TryGetValue(objectId, out var kind))
                {
                    var graphical = (SCH.ISch_GraphicalObject)item;
                    var at = SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical);
                    points.Add(new JsonObject { ["kind"] = kind, ["id"] = handle, ["x"] = (long)at.X, ["y"] = (long)at.Y });
                    if (located is not null)
                        (located.TryGetValue(handle, out var list) ? list : located[handle] = []).Add(graphical);
                }
                else if (objectId == wireId)
                {
                    var wire = (SCH.ISch_Polygon)item;
                    var vertices = new JsonArray();
                    for (var index = 1; index <= wire.GetState_VerticesCount(); index++)
                    {
                        var vertex = SCH.ISch_PolygonHelper.GetState_Vertex(wire, index);
                        vertices.Add(new JsonArray((long)vertex.X, (long)vertex.Y));
                    }
                    // Colour and line width ride along for schematic.junctions.cross split_t (the round core ignores them).
                    wires.Add(new JsonObject
                    {
                        ["id"] = handle, ["vertices"] = vertices,
                        ["color"] = (long)SCH.ISch_GraphicalObjectHelper.GetState_Color(wire), ["line_width"] = (long)SCH.ISch_PolygonHelper.GetState_LineWidth(wire),
                    });
                    if (polygons is not null)
                        (polygons.TryGetValue(handle, out var list) ? list : polygons[handle] = []).Add(wire);
                }
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return (points, wires);
    }

    internal static (int X, int Y) Int32Pair(JsonNode pair) =>
        (checked((int)pair[0]!.GetValue<long>()), checked((int)pair[1]!.GetValue<long>()));

    internal static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "SCHDOC_CLOSE_FAILED", path);
    }

    internal static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        File.Copy(path, backup, false);
        Etch.ProviderData.RestartRollbackCore.Track(path, backup);
        return backup;
    }

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
