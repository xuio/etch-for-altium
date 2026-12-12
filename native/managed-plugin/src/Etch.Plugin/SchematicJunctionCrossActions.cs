using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;
using Round = Etch.Plugin.SchematicCoordRoundActions;

namespace Etch.Plugin;

/// <summary>Cross junctions in document mode (no typed preference key exists for Altium's "Convert Cross-Junctions").
/// The plan lists every 4-way wire crossing (interior of two wires, with or without a junction) from the typed SCH
/// wire vertices and junction locations through <see cref="SchCrossJunctionCore"/>; the apply adds junctions
/// (<c>junction</c>), removes them (<c>unjunction</c>) or converts each junctioned crossing into two T junctions
/// (<c>split_t</c>), with the coords.round.apply write conventions. Read-only plan: hash before/after.</summary>
internal static class SchematicJunctionCrossActions
{
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.junctions.cross.plan params", "path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "INVALID_PARAMS", "path is required."));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        var before = Round.Hash(path);
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        var wasModified = preexisting?.GetModified() ?? false;
        var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var plan = SchCrossJunctionCore.Plan(Input(schematic, path, null, null));
            plan["status"] = "planned";
            plan["path"] = path;
            plan["sha256"] = before;
            plan["grid"] = (long)schematic.GetState_SnapGridSize();
            plan["authority"] = "typed SCH wire vertex and junction location readback; crossings = interiors of two wires meeting at one point";
            return plan;
        }
        finally
        {
            if (preexisting is null)
                IClientHelper.CloseDocument(client, document);
            else
                preexisting.SetModified(wasModified);
            if (!Round.Hash(path).Equals(before, StringComparison.Ordinal))
                throw new ApiException(500, "CROSS_PLAN_MUTATED_FILE", path);
        }
    }

    /// <summary>schematic.junctions.cross.apply: re-plan on the live document, refuse on hash mismatch, bad mode or
    /// conflicts, noop when no crossing qualifies, otherwise add/remove junctions and split wires, safe-save, close,
    /// reopen and compare every wire and junction with the expected set; any failure restores the backup byte-exactly.</summary>
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.junctions.cross.apply params", "path", "if_hash", "mode", "grid", "out_dir", "fault_after");
        var gridParam = JsonFields.LengthString(parameters, "grid");      // H170: a unit string, refused bare before the document opens
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "INVALID_PARAMS", "path is required."));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        var ifHash = JsonFields.String(parameters, "if_hash");
        if (string.IsNullOrWhiteSpace(ifHash))
            throw new ApiException(400, "INVALID_PARAMS", "if_hash (SchDoc sha256 from schematic.junctions.cross.plan) is required.");
        var mode = JsonFields.String(parameters, "mode") ?? throw new ApiException(400, "INVALID_PARAMS", "mode (split_t|junction|unjunction) is required.");
        var outDir = JsonFields.String(parameters, "out_dir") is { Length: > 0 } dir ? config.RequireAllowedPath(dir) : null;
        var fault = JsonFields.String(parameters, "fault_after") ?? (Environment.GetEnvironmentVariable("ETCH_FAULT_CROSS_AFTER_SAVE") == "1" ? "save" : null);
        if (fault is not null && fault != "save" && fault != "readback")
            throw new ApiException(400, "CROSS_FAULT_AFTER_INVALID", fault, new { allowed = new[] { "save", "readback" } });
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var input = Round.Hash(path);
        var document = preexisting ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        SCH.ISch_ServerInterface server;
        SCH.ISch_Document schematic;
        long grid;
        JsonObject decision;
        var located = new Dictionary<string, List<SCH.ISch_GraphicalObject>>(StringComparer.Ordinal);
        var polygons = new Dictionary<string, List<SCH.ISch_Polygon>>(StringComparer.Ordinal);
        try
        {
            if (!input.Equals(ifHash.Trim().ToLowerInvariant(), StringComparison.Ordinal))
                throw new ApiException(409, "SHA256_MISMATCH", path, new { if_hash = ifHash, actual_sha256 = input });
            server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
            schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            grid = gridParam is { } gridLength ? NativeUnits.NanometersToCoord(gridLength.Nm) : schematic.GetState_SnapGridSize();
            var request = Input(schematic, path, located, polygons);
            request["mode"] = mode;
            request["grid"] = grid;
            decision = SchCrossJunctionCore.Decide(request);
            if (decision["status"]?.GetValue<string>() == "refused")
                throw new ApiException(decision["http"]!.GetValue<int>(), decision["code"]!.GetValue<string>(), path, decision);
            var ambiguous = decision["remove_junctions"]!.AsArray().Select(n => n!.GetValue<string>()).Where(id => id.Length == 0 || !located.TryGetValue(id, out var l) || l.Count != 1)
                .Concat(decision["splits"]!.AsArray().Select(n => n!["wire"]!.GetValue<string>()).Where(id => id.Length == 0 || !polygons.TryGetValue(id, out var l) || l.Count != 1)).Distinct().ToArray();
            if (ambiguous.Length > 0)
                throw new ApiException(422, "CROSS_OBJECT_ID_AMBIGUOUS", "Every junction to remove and wire to split needs a unique, non-empty UniqueId.", new { ids = ambiguous });
        }
        catch (Exception) when (preexisting is null)
        {
            IClientHelper.CloseDocument(client, document);
            throw;
        }
        if (decision["status"]!.GetValue<string>() == "noop")
        {
            if (preexisting is null)
                IClientHelper.CloseDocument(client, document);
            return new { status = "noop", path, sha256 = input, mode, target_count = 0, authority = "typed SCH readback: no crossing qualifies for the mode, document not saved" };
        }
        var backup = Round.Backup(path);
        var phase = "edit";
        try
        {
            foreach (var id in decision["remove_junctions"]!.AsArray().Select(n => n!.GetValue<string>()))
                schematic.RemoveSchObject(located[id][0]);
            foreach (var split in decision["splits"]!.AsArray().Select(n => n!.AsObject()))
            {
                var wire = polygons[split["wire"]!.GetValue<string>()][0];
                SetVertices(wire, split["keep"]!.AsArray());
                var added = (SCH.ISch_Polygon)Created(SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eWire"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")), "eWire");
                SetVertices(added, split["add"]!.AsArray());
                // The new wire keeps the source wire's colour and line width (Altium's eCreate_Default style otherwise).
                if (split["style"] is JsonObject style)
                {
                    ((SCH.ISch_GraphicalObject)added).SetState_Color((int)style["color"]!.GetValue<long>());
                    added.SetState_LineWidth((int)style["line_width"]!.GetValue<long>());
                }
                schematic.RegisterSchObjectInContainer(added);
                wire.GraphicallyInvalidate();
            }
            foreach (var at in decision["add_junctions"]!.AsArray())
            {
                var junction = (SCH.ISch_GraphicalObject)Created(SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eJunction"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")), "eJunction");
                var (x, y) = Round.Int32Pair(at!);
                SCH.ISch_GraphicalObjectHelper.SetState_Location(junction, new DXP.Point { X = x, Y = y });
                schematic.RegisterSchObjectInContainer(junction);
            }
            schematic.GraphicallyInvalidate();
            phase = "save";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
            if (fault == "save")
                throw new ApiException(422, "CROSS_FAULT_INJECTED", "Deliberate fault after the SchDoc save.", new { fault_after = fault, saved_sha256 = Round.Hash(path) });
            phase = "close";
            Round.Close(client, path);
            phase = "reopen";
            var reopened = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            phase = "readback";
            var reread = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var verify = SchCrossJunctionCore.Verify(new JsonObject { ["expected"] = decision["expected"]!.DeepClone(), ["readback"] = Input(reread, path, null, null) });
            if (!verify["ok"]!.GetValue<bool>())
                throw new ApiException(422, "CROSS_READBACK_MISMATCH", "Reopened SchDoc wires/junctions/new-wire styles differ from the expected set.", verify);
            if (fault == "readback")
                throw new ApiException(422, "CROSS_FAULT_INJECTED", "Deliberate fault after the reopen readback.", new { fault_after = fault, saved_sha256 = Round.Hash(path) });
            var output = Round.Hash(path);
            var receipt = new JsonObject
            {
                ["action"] = "schematic.junctions.cross.apply", ["path"] = path, ["mode"] = mode, ["grid"] = grid, ["input_sha256"] = input, ["output_sha256"] = output, ["output_content_sha256"] = SchDocContentHash.TrySha256(path), ["backup"] = backup,
                ["targets"] = decision["targets"]!.DeepClone(), ["add_junctions"] = decision["add_junctions"]!.DeepClone(), ["remove_junctions"] = decision["remove_junctions"]!.DeepClone(), ["splits"] = decision["splits"]!.DeepClone(),
                ["new_wires"] = verify["new_wires"]!.DeepClone(),
            };
            string? receiptPath = null;
            if (outDir is not null)
            {
                phase = "receipt";
                Directory.CreateDirectory(outDir);
                receiptPath = Path.Combine(outDir, "cross-receipt.json");
                File.WriteAllText(receiptPath, receipt.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            if (preexisting is null)
            {
                reopened.SetModified(false);
                Round.Close(client, path);
            }
            receipt["status"] = "applied";
            receipt["target_count"] = decision["target_count"]!.GetValue<int>();
            receipt["receipt_path"] = receiptPath;
            receipt["authority"] = "typed SCH RemoveSchObject/SchObjectFactory/SetState_Vertex, safe-save, close/reopen readback of every wire and junction, byte-exact rollback";
            return receipt;
        }
        catch (Exception error)
        {
            try
            {
                // Clear the flag first: closing a modified document raises Altium's save prompt.
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
                Round.Close(client, path);
                SchCoordRoundCore.Restore(path, backup, input);
                if (preexisting is not null)
                    _ = IClientHelper.OpenDocument(client, "SCH", path);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Cross junction apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            throw new ApiException(422, "CROSS_APPLY_ROLLED_BACK", "Cross junction apply failed; the original SchDoc was restored byte-exactly.", new { phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup });
        }
    }

    /// <summary>Core input <c>{ wires: [{id, vertices, color, line_width}], junctions: [{id, x, y}] }</c> from the typed readback.</summary>
    private static JsonObject Input(SCH.ISch_Document schematic, string path, Dictionary<string, List<SCH.ISch_GraphicalObject>>? located, Dictionary<string, List<SCH.ISch_Polygon>>? polygons)
    {
        var (points, wires) = Round.Collect(schematic, path, located, polygons);
        var junctions = new JsonArray(points.Select(n => n!.AsObject()).Where(p => p["kind"]!.GetValue<string>() == "junction")
            .Select(p => (JsonNode)new JsonObject { ["id"] = p["id"]!.GetValue<string>(), ["x"] = p["x"]!.GetValue<long>(), ["y"] = p["y"]!.GetValue<long>() }).ToArray());
        return new JsonObject { ["wires"] = wires, ["junctions"] = junctions };
    }

    private static SCH.ISch_BasicContainer Created(SCH.ISch_BasicContainer? created, string objectId) =>
        created ?? throw new ApiException(422, "CROSS_CREATE_FAILED", objectId);

    private static void SetVertices(SCH.ISch_Polygon wire, JsonArray vertices)
    {
        wire.SetState_VerticesCount(vertices.Count);
        for (var index = 0; index < vertices.Count; index++)
        {
            var (x, y) = Round.Int32Pair(vertices[index]!);
            SCH.ISch_PolygonHelper.SetState_Vertex(wire, index + 1, new DXP.Point { X = x, Y = y });
        }
    }
}
