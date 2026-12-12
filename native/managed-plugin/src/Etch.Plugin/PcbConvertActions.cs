using System.Text.Json.Nodes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Convert/explode on the object API: a free pad to a via and back, a track outline around a primitive on a
/// chosen layer, and a component or polygon exploded to free primitives (IPCB_Group.FreePrimitives, then the empty group
/// is removed; no process command, so no dialog: any modal fails closed through the global monitor). Plan lists every created and removed object; apply re-plans, mutates in one PreProcess/PostProcess bracket,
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
        var counts = JsonSerializer.SerializeToElement(effects, JsonOptions.Default).EnumerateArray().Select(e => (e.GetProperty("created").GetArrayLength(), e.GetProperty("removed").GetArrayLength(), e.TryGetProperty("freed", out var f) ? f.GetArrayLength() : 0)).ToArray();
        var plan = new { schema = "org.etch.pcb-convert-plan", version = "1.0.0", path, input_sha256 = expected, operations, effects };
        return new
        {
            plan,
            plan_hash = ConnectivityActions.HashJson(JsonSerializer.SerializeToElement(plan, JsonOptions.Default)),
            created_count = counts.Sum(c => c.Item1),
            removed_count = counts.Sum(c => c.Item2),
            freed_count = counts.Sum(c => c.Item3),
            authority = "hash-bound typed AD26 PCB convert planning"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.convert.apply params", "path", "expected_sha256", "expected_plan_hash", "operations", "explode_route");
        var route = ExplodeRoute(parameters);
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
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is not null && open.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified PcbDoc.", new { path });
        var operations = planned.GetProperty("plan").GetProperty("operations").EnumerateArray().ToArray();
        var effects = planned.GetProperty("plan").GetProperty("effects").EnumerateArray().ToArray();
        // Every op converged (already applied): nothing to write, the file keeps its hash (no backup, no save).
        if (effects.Length > 0 && effects.Select((e, i) => NetEditRulesCore.NoChange(ConnectivityActions.RequiredString(operations[i], "kind"), e.TryGetProperty("already_applied", out _), null, null)).All(v => v))
            return new { status = "unchanged", path, input_sha256 = inputHash, output_sha256 = inputHash, plan_hash = planHash, created_count = 0, removed_count = 0, created_read_back_by_geometry = 0, created_geometry = Array.Empty<object>(), authority = "AD26 typed object conversion plan: every operation already applied, nothing written" };
        var backup = ConnectivityActions.Backup(path);
        var phase = "open";
        try
        {
            var document = open ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
            var board = ConnectivityActions.Board(path);
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var touchedNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // explode-*: free primitives per geometry key before the mutation, so a free twin that already existed is not
            // taken for a freed child at readback (NetEditRulesCore.ExplodeMissing).
            var freedKeys = effects.SelectMany(e => e.TryGetProperty("freed", out var f) ? f.EnumerateArray().Select(v => v.GetProperty("geometry_key").GetString()!) : Enumerable.Empty<string>()).ToArray();
            var freeBefore = FreeKeyCounts(ConnectivityActions.Objects(board), freedKeys);
            var preprocessed = false;
            // Route probe (C06): free-primitives-unwrapped runs the explode outside PreProcess/PostProcess.
            var reanalyzeGeometry = new List<JsonObject>(); // REANALYZE1D H1: the guard reports into the reply
            var wrap = route != "free-primitives-unwrapped";
            try
            {
                if (wrap) { server.PreProcess(); preprocessed = true; }
                for (var i = 0; i < operations.Length; i++)
                {
                    phase = ConnectivityActions.RequiredString(operations[i], "kind");
                    Execute(server, board, operations[i], effects[i], touchedNets, route, ref phase);
                }
                phase = "connectivity";
                PcbConnectionLines.ValidateNetsForSave(board, touchedNets, reanalyzeGeometry);
                if (wrap) server.PostProcess();
                preprocessed = false;
            }
            // After a failed explode the live board is not touched again (no PostProcess connectivity rebuild): the
            // rollback closes it unsaved and reopens the pre-job backup.
            catch { if (preprocessed && !phase.StartsWith("explode", StringComparison.Ordinal)) server.PostProcess(); throw; }
            phase = "save";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            phase = "close";
            ConnectivityActions.Close(client, path);
            phase = "reopen";
            _ = IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_REOPEN_FAILED", path);
            phase = "readback";
            var afterBoard = ConnectivityActions.Board(path);
            var after = ConnectivityActions.Objects(afterBoard);
            var keys = after.Select(v => NetEditRulesCore.MemberKey(v.GetState_UniqueId(), null)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            HashSet<string>? geometry = null;
            var byGeometry = 0;
            var missingFreed = NetEditRulesCore.ExplodeMissing(freedKeys, freeBefore, FreeKeyCounts(after, freedKeys));
            if (missingFreed.Length > 0)
                throw new ApiException(422, "CONVERT_READBACK_MISMATCH", "freed primitives missing after reopen", new { missing = missingFreed.Take(20).ToArray(), missing_count = missingFreed.Length });
            var createdGeometry = new List<object>();
            foreach (var effect in effects)
            {
                foreach (var created in effect.GetProperty("created").EnumerateArray())
                {
                    var c = JsonSerializer.Deserialize<Created>(created.GetRawText(), JsonOptions.Default)!;
                    var hit = keys.Contains("uid:" + c.unique_id) ? after.First(v => v.GetState_UniqueId() == c.unique_id) : FindByGeometry(afterBoard, after, c);
                    if (hit is null)
                        throw new ApiException(422, "CONVERT_READBACK_MISMATCH", "created object missing after reopen", new { created });
                    if (hit.GetState_UniqueId() != c.unique_id)
                        byGeometry++;
                    var mask = effect.TryGetProperty("via_mask", out var maskValue) ? ParseViaMask(maskValue) : null;
                    if (mask is not null && c.family == "via" && ReadViaMask((PCB.IPCB_Via)hit) is var actualMask && !NetEditRulesCore.ViaMaskMatches(mask, actualMask))
                        throw new ApiException(422, "CONVERT_READBACK_MISMATCH", "restored via mask differs after reopen", new { created, expected = MaskJson(mask), actual = MaskJson(actualMask) });
                    // Receipt key for a converged re-plan (op field applied_geometry) once the derived unique id is gone; via_mask
                    // (via-to-pad: the removed via's solder mask) goes back on pad-to-via to restore the via's mask and tenting.
                    createdGeometry.Add(new { c.unique_id, c.family, geometry_key = "geo:" + GeoKey(hit), via_mask = mask is null ? null : MaskJson(mask) });
                }
                foreach (var removed in effect.GetProperty("removed").EnumerateArray())
                {
                    var key = removed.GetProperty("key").GetString()!;
                    if (key.StartsWith("geo:", StringComparison.Ordinal))
                        geometry ??= after.Select(v => "geo:" + GeoKey(v)).ToHashSet(StringComparer.Ordinal);
                    if (keys.Contains(key) || (geometry?.Contains(key) ?? false))
                        throw new ApiException(422, "CONVERT_READBACK_MISMATCH", "removed object still present after reopen", new { removed });
                }
            }
            return new
            {
                reanalyze_geometry = PcbConnectionLines.GeometryJson(reanalyzeGeometry),
                warnings = PcbConnectionLines.Warnings(reanalyzeGeometry),
                status = "applied",
                path,
                backup,
                input_sha256 = inputHash,
                output_sha256 = ConnectivityActions.HashFile(path),
                plan_hash = planHash,
                created_count = planned.GetProperty("created_count").GetInt32(),
                removed_count = planned.GetProperty("removed_count").GetInt32(),
                freed_count = freedKeys.Length,
                created_read_back_by_geometry = byGeometry,
                created_geometry = createdGeometry,
                authority = "AD26 typed object conversion, safe-save, close/reopen readback and rollback"
            };
        }
        catch (Exception error)
        {
            // Rollback floor (C06 ruling 10:44): after an Altium exception inside an explode the board may be poisoned (a
            // rollback close/reopen hit an access violation twice). No further Altium call on it: no save, no close, no
            // reopen. Nothing was saved, so the file on disk is unchanged; the host latches the hard-stop on the
            // *_INSTANCE_UNSAFE code (ReloadableWorkerHost.Decode) so the instance is restarted before the next job.
            if (phase.StartsWith("explode", StringComparison.Ordinal) && error is not ApiException)
                throw new ApiException(500, "PCB_EXPLODE_INSTANCE_UNSAFE", "Altium failed inside the explode; the board is not touched again and the instance needs a restart.", new
                {
                    phase, route, error = error.Message, error_type = error.GetType().Name, path, backup,
                    input_sha256 = inputHash, backup_sha256 = ConnectivityActions.HashFile(backup), file_sha256 = ConnectivityActions.HashFile(path),
                    saved = false, instance_restart_required = true
                });
            string reopened;
            try { reopened = RollbackFromBackup(client, path, backup, inputHash); }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Convert apply failed and rollback verification failed.", new { phase, apply_error = error.Message, error_type = error.GetType().Name, rollback_error = rollback.Message, rollback_error_type = rollback.GetType().Name, backup }); }
            throw new ApiException(422, "CONVERT_APPLY_ROLLED_BACK", "Convert apply failed; original PcbDoc restored.", new { phase, error = error.Message, error_type = error.GetType().Name, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup, reopened_from_backup = reopened });
        }
    }

    /// <summary>File-level rollback: never repairs live objects. Clears the modified flag so the close cannot save, closes,
    /// restores the pre-job backup bytes, checks the hash, reopens the restored file and checks the hash again.</summary>
    private static string RollbackFromBackup(IClient client, string path, string backup, string inputHash)
    {
        IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
        ConnectivityActions.Close(client, path);
        File.Copy(backup, path, true);
        if (!ConnectivityActions.HashFile(path).Equals(inputHash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("restored hash mismatch");
        _ = IClientHelper.OpenDocument(client, "PCB", path) ?? throw new IOException("restored PcbDoc did not reopen");
        if (!ConnectivityActions.HashFile(path).Equals(inputHash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("reopened hash mismatch");
        return path;
    }

    private sealed record Created(string unique_id, string family, string? layer, string? net, long x_nm, long y_nm, long size_nm, long hole_nm, long width_nm, long? x2_nm = null, long? y2_nm = null);
    private sealed record Removed(string key, string family);
    private sealed record Freed(string family, int layer, string geometry_key, string? net);

    /// <summary>What one operation creates and removes, from the board as planned. Ids of created objects derive from the
    /// source id, the operation index within its kind and the shape, so a re-plan of the same file lists the same objects.</summary>
    private static object Effect(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, JsonElement op, HashSet<string> seen)
    {
        var kind = ConnectivityActions.RequiredString(op, "kind");
        var (found, sourceRef) = FindSource(board, objects, op);
        var id = sourceRef.Value;
        if (!seen.Add(sourceRef.Key))
            throw new ApiException(400, "CONVERT_SOURCE_REPEATED", sourceRef.Key);
        if (found is null)
        {
            // Converged re-plan: the source was converted by an earlier apply (its replacement carries the derived id).
            var replacement = kind switch { "pad-to-via" => "via", "via-to-pad" => "pad", _ => null };
            if (replacement is not null && objects.Any(v => v.GetState_UniqueId() == NewId(id, replacement)))
                return new { kind, already_applied = true, created = Array.Empty<Created>(), removed = Array.Empty<Removed>() };
            // Free vias lose the derived unique id on save: the apply receipt's created_geometry key, passed back as
            // applied_geometry, finds the replacement by type, layer and bounding rectangle; 2+ matches refuse.
            if (replacement is not null && op.TryGetProperty("applied_geometry", out var applied))
            {
                var key = applied.ValueKind == JsonValueKind.String ? applied.GetString() : "";
                var replacementId = replacement == "via" ? (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject") : (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject");
                int matches = objects.Where(v => v.Internal_GetState_ObjectID() == replacementId).Count(v => "geo:" + GeoKey(v) == key);
                NetEditRulesCore.ConvertReplan decision;
                try { decision = NetEditRulesCore.ConvertReplanDecision(key, replacementId, matches); }
                catch (NetEditRulesCore.RuleException error) { throw new ApiException(400, error.Code, error.Message); }
                if (decision == NetEditRulesCore.ConvertReplan.AlreadyApplied)
                    return new { kind, already_applied = true, created = Array.Empty<Created>(), removed = Array.Empty<Removed>() };
                if (decision == NetEditRulesCore.ConvertReplan.Ambiguous)
                    throw new ApiException(409, "PRIMITIVE_ID_AMBIGUOUS", key!, new { field = "applied_geometry", matches });
            }
            throw new ApiException(404, "PRIMITIVE_NOT_FOUND", sourceRef.Key);
        }
        var source = found;
        var family = AltiumEnum.NameOf((PCB.TObjectId)source.Internal_GetState_ObjectID());
        var net = ConnectivityActions.NetName(source);
        switch (kind)
        {
            case "pad-to-via":
            {
                JsonFields.Only(op, kind, "kind", "unique_id", "guid", "fingerprint", "applied_geometry", "via_mask");
                var restoreMask = op.TryGetProperty("via_mask", out var maskParam) ? ParseViaMask(maskParam) : null;
                if (family != "ePadObject")
                    throw new ApiException(409, "CONVERT_SOURCE_KIND", $"{id} is {family}, not a pad.");
                var pad = (PCB.IPCB_Pad)source;
                if (source.GetState_InComponent())
                    throw new ApiException(409, "CONVERT_PAD_IN_COMPONENT", $"{id} belongs to a component; only free pads convert to vias.");
                if (source.Internal_GetState_Layer() != (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer") || pad.GetState_HoleSize() <= 0)
                    throw new ApiException(409, "CONVERT_PAD_NOT_THROUGH_HOLE", $"{id} is not a multi-layer pad with a hole.");
                var size = Math.Min(pad.GetState_TopXSize(), pad.GetState_TopYSize());
                var createdVia = new[] { new Created(NewId(id, "via"), "via", "Multi-Layer", net, Nm(pad.GetState_XLocation()), Nm(pad.GetState_YLocation()), Nm(size), Nm(pad.GetState_HoleSize()), 0) };
                var removedPad = new[] { new Removed(RemovedKey(sourceRef, source), "pad") };
                return restoreMask is null ? new { kind, created = createdVia, removed = removedPad } : new { kind, created = createdVia, removed = removedPad, via_mask = MaskJson(restoreMask) };
            }
            case "via-to-pad":
            {
                JsonFields.Only(op, kind, "kind", "unique_id", "guid", "fingerprint", "applied_geometry");
                if (family != "eViaObject")
                    throw new ApiException(409, "CONVERT_SOURCE_KIND", $"{id} is {family}, not a via.");
                var via = (PCB.IPCB_Via)source;
                return new { kind, created = new[] { new Created(NewId(id, "pad"), "pad", "Multi-Layer", net, Nm(via.GetState_XLocation()), Nm(via.GetState_YLocation()), Nm(via.GetState_Size()), Nm(via.GetState_HoleSize()), 0) }, removed = new[] { new Removed(RemovedKey(sourceRef, source), "via") }, via_mask = MaskJson(ReadViaMask(via)) };
            }
            case "outline":
            {
                JsonFields.Only(op, kind, "kind", "unique_id", "guid", "fingerprint", "layer", "width_nm");
                var layer = ConnectivityActions.RequiredString(op, "layer");
                var width = op.TryGetProperty("width_nm", out var w) && w.TryGetInt64(out var wv) && wv > 0 ? wv : 100_000;
                var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle(source);
                if (family is "eViaObject" || (family is "ePadObject" && IsRound((PCB.IPCB_Pad)source)))
                {
                    var (cx, cy, r) = family == "eViaObject"
                        ? (((PCB.IPCB_Via)source).GetState_XLocation(), ((PCB.IPCB_Via)source).GetState_YLocation(), ((PCB.IPCB_Via)source).GetState_Size() / 2)
                        : (((PCB.IPCB_Pad)source).GetState_XLocation(), ((PCB.IPCB_Pad)source).GetState_YLocation(), ((PCB.IPCB_Pad)source).GetState_TopXSize() / 2);
                    return Outline(kind, board, objects, new[] { new Created(NewId(id, "outline-arc:" + layer), "arc", layer, null, Nm(cx), Nm(cy), Nm(r) * 2 + width, 0, width) });
                }
                if (family is not ("ePadObject" or "eFillObject" or "eTrackObject" or "eRegionObject" or "eTextObject" or "eComponentObject"))
                    throw new ApiException(409, "CONVERT_OUTLINE_UNSUPPORTED", $"{id}: outline covers pads, vias, fills, tracks, regions, texts and components (bounding outline).", new { family });
                var half = NativeUnits.NanometersToCoord(width) / 2;
                long x1 = Nm(rect.X1 - half), y1 = Nm(rect.Y1 - half), x2 = Nm(rect.X2 + half), y2 = Nm(rect.Y2 + half);
                var corners = new[] { (x1, y1), (x2, y1), (x2, y2), (x1, y2) };
                var tracks = Enumerable.Range(0, 4).Select(k => new Created(NewId(id, $"outline-{k}:" + layer), "track", layer, null, corners[k].Item1, corners[k].Item2, 0, 0, width, corners[(k + 1) % 4].Item1, corners[(k + 1) % 4].Item2)).ToArray();
                return Outline(kind, board, objects, tracks);
            }
            case "explode-component":
            case "explode-polygon":
            {
                JsonFields.Only(op, kind, "kind", "unique_id", "guid", "fingerprint");
                // C06 ruling 11:23: no explode route is proven for polygons; the default route crashed Altium at close
                // (live par2 job 44457b7e, rolled back), so plan and apply refuse before touching the group.
                if (kind == "explode-polygon")
                    throw new ApiException(501, "CONVERT_EXPLODE_POLYGON_UNSUPPORTED", $"{id}: explode-polygon is not supported: route free-primitives crashed Altium at close (live par2 job 44457b7e, rolled back); free-primitives-unwrapped and typed-copy were tested on components only.",
                        new { kind, tested_routes = new[] { "free-primitives" }, untested_routes = new[] { "free-primitives-unwrapped", "typed-copy" } });
                // Cast to the group only for a group family: an interface cast of another primitive raises in AD26.
                var children = family is "eComponentObject" or "ePolyObject" ? GroupChildren((PCB.IPCB_Group)source) : Array.Empty<PCB.IPCB_Primitive>();
                string group;
                try { group = NetEditRulesCore.ExplodeSource(kind, family ?? "", !source.GetState_Moveable(), children.Length); }
                catch (NetEditRulesCore.RuleException error) { throw new ApiException(409, error.Code, $"{id}: {error.Message}", new { family }); }
                var freed = children.Select(c => new Freed(AltiumEnum.NameOf((PCB.TObjectId)c.Internal_GetState_ObjectID()) ?? "unknown", c.Internal_GetState_Layer(), "geo:" + GeoKey(c), ConnectivityActions.NetName(c))).ToArray();
                var removedGroup = new[] { new Removed(RemovedKey(sourceRef, source), group) };
                return group == "polygon"
                    ? new { kind, created = Array.Empty<Created>(), removed = removedGroup, freed = freed, pour_style = (string?)AltiumEnum.NameOf(PCB.IPCB_PolygonHelper.GetState_PolyHatchStyle((PCB.IPCB_Polygon)source)) }
                    : new { kind, created = Array.Empty<Created>(), removed = removedGroup, freed = freed, pour_style = (string?)null };
            }
            default:
                if (kind.Contains("polygon", StringComparison.Ordinal) || kind.Contains("region", StringComparison.Ordinal))
                    throw new ApiException(409, "CONVERT_OPERATION_NOT_PROMOTED", $"{kind} is not promoted yet; this action converts pad-to-via, via-to-pad, outline, explode-component and explode-polygon.", new { kind });
                throw new ApiException(400, "CONVERT_OPERATION_UNKNOWN", kind);
        }
    }

    internal static readonly string[] ExplodeRoutes = ["typed-copy", "free-primitives", "free-primitives-unwrapped"];

    /// <summary>Default explode route (C06 ruling 11:23): typed copy, proven live on par2 (job 48b1599e); FreePrimitives
    /// raised "Dead primitive" (jobs 49aad1a4, c93639e3).</summary>
    internal const string DefaultExplodeRoute = "typed-copy";

    /// <summary>Internal option for the explode route (C06 route probe); default <see cref="DefaultExplodeRoute"/> inside PreProcess.</summary>
    private static string ExplodeRoute(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("explode_route", out var value))
            return DefaultExplodeRoute;
        var route = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return route is not null && ExplodeRoutes.Contains(route, StringComparer.Ordinal) ? route
            : throw new ApiException(422, "CONVERT_EXPLODE_ROUTE_INVALID", "explode_route must be one of " + string.Join(", ", ExplodeRoutes) + ".");
    }

    private static void Execute(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, JsonElement op, JsonElement effect, HashSet<string> touchedNets, string route, ref string phase)
    {
        var objects = ConnectivityActions.Objects(board);
        if (effect.TryGetProperty("already_applied", out _))
            return;
        var source = FindSource(board, objects, op).Source ?? throw new ApiException(404, "PRIMITIVE_NOT_FOUND", "convert source vanished between plan and apply");
        if (effect.TryGetProperty("freed", out var freedList))
        {
            var group = (PCB.IPCB_Group)source;
            var kind = phase;
            var sourceUid = source.GetState_UniqueId();
            var sourceKind = source.Internal_GetState_ObjectID();
            foreach (var f in freedList.EnumerateArray())
                if (f.TryGetProperty("net", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(n.GetString()))
                    touchedNets.Add(n.GetString()!);
            if (route == "typed-copy")
            {
                // Typed copy route: a free replica of every child primitive, then the component/polygon (with its
                // children) is removed, all inside the one PreProcess/PostProcess block.
                phase = kind + ":typed-copy";
                // Live par2 (job 03b6f32d): bare replicas kept the component as owner and vanished with it (18 of
                // 18 missing after reopen). Each replica is made free (no component) and registered on the board,
                // the LibraryModelActions clone pattern.
                foreach (var child in GroupChildren(group))
                {
                    var clone = (PCB.IPCB_Primitive)child.Internal_Replicate();
                    PCB.IPCB_PrimitiveHelper.SetState_Board(clone, board);
                    PCB.IPCB_PrimitiveHelper.SetState_Component(clone, null);
                    board.AddPCBObject(clone);
                    PCB.IPCB_BoardHelper.DispatchMessage(board, clone, null, 2, clone);
                }
                phase = kind + ":typed-copy-remove";
                board.RemovePCBObject(source);
                phase = kind;
                return;
            }
            phase = kind + ":free-primitives";
            group.FreePrimitives();
            phase = kind + ":free-primitives-check";
            if (GroupChildren(group).Length > 0)
                throw new ApiException(422, "CONVERT_EXPLODE_INCOMPLETE", "IPCB_Group.FreePrimitives left child primitives in the group.");
            // The emptied group goes only if FreePrimitives left it on the board; the reopen readback (removed key) proves it.
            phase = kind + ":remove-group";
            if (StillOnBoard(board, sourceUid, sourceKind))
                board.RemovePCBObject(source);
            phase = kind;
            return;
        }
        var net = source.Internal_GetState_Net() as PCB.IPCB_Net;
        foreach (var c in effect.GetProperty("created").EnumerateArray())
        {
            var family = c.GetProperty("family").GetString()!;
            var objectId = family switch { "via" => AltiumEnum.Value<PCB.TObjectId>("eViaObject"), "pad" => AltiumEnum.Value<PCB.TObjectId>("ePadObject"), "arc" => AltiumEnum.Value<PCB.TObjectId>("eArcObject"), _ => AltiumEnum.Value<PCB.TObjectId>("eTrackObject") };
            var value = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, objectId, AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default"))
                ?? throw new ApiException(422, "CONVERT_CREATE_FAILED", family);
            int X(string k) => NativeUnits.NanometersToCoord(c.GetProperty(k).GetInt64());
            // Dispatch on the planned family with direct casts: an interface type test of a new pad against IPCB_Via raises
            // "Interface not supported" in AD26 (live: via-to-pad rolled back) instead of failing the test.
            switch (family)
            {
                case "via":
                    var via = (PCB.IPCB_Via)value;
                    via.SetState_XLocation(X("x_nm"));
                    via.SetState_YLocation(X("y_nm"));
                    via.SetState_Size(X("size_nm"));
                    via.SetState_HoleSize(X("hole_nm"));
                    if (effect.TryGetProperty("via_mask", out var mask))
                        SetViaMask(via, ParseViaMask(mask));
                    break;
                case "pad":
                    var pad = (PCB.IPCB_Pad)value;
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
                case "arc":
                    var arc = (PCB.IPCB_Arc)value;
                    RoomActions.SetLayer(board, arc, c.GetProperty("layer").GetString()!);
                    arc.SetState_CenterX(X("x_nm"));
                    arc.SetState_CenterY(X("y_nm"));
                    arc.SetState_Radius((X("size_nm") - X("width_nm")) / 2);
                    arc.SetState_LineWidth(X("width_nm"));
                    arc.SetState_StartAngle(0);
                    arc.SetState_EndAngle(360);
                    break;
                default:
                    var track = (PCB.IPCB_Track)value;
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
                ConnectivityActions.Reassign(board, value, net, []);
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

    /// <summary>The source an operation names by exactly one of unique_id, guid or fingerprint (pcb.query locator fields).
    /// Vias and other free primitives have no unique id on real boards and their guid regenerates on every open (live 1.8.6),
    /// so the reopen-stable locator fingerprint_sha256 (ObjectRecords) is their working identity. Null when absent;
    /// ambiguous names refuse.</summary>
    private static (PCB.IPCB_Primitive? Source, NetEditRulesCore.SourceRef Ref) FindSource(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, JsonElement op)
    {
        NetEditRulesCore.SourceRef sourceRef;
        try
        {
            string? guid = op.TryGetProperty("guid", out var g) ? (g.ValueKind == JsonValueKind.String ? g.GetString() : "") : null;
            sourceRef = NetEditRulesCore.Source(JsonFields.String(op, "unique_id"), guid, JsonFields.String(op, "fingerprint"));
        }
        catch (NetEditRulesCore.RuleException error) { throw new ApiException(400, error.Code, error.Message); }
        var matches = sourceRef.Field switch
        {
            "guid" => objects.Where(v => NetEditRulesCore.CanonicalGuid(PrimitiveGuid(v)) == sourceRef.Value).Take(2).ToArray(),
            "fingerprint" => objects.Where(ObjectRecords.IsPcbSelectable).Where(v => ObjectRecords.Pcb(board, v, "", "").locator.fingerprint_sha256 == sourceRef.Value).Take(2).ToArray(),
            _ => objects.Where(v => v.GetState_UniqueId() == sourceRef.Value).Take(2).ToArray()
        };
        if (matches.Length > 1)
            throw new ApiException(409, "PRIMITIVE_ID_AMBIGUOUS", sourceRef.Key, new { field = sourceRef.Field });
        return (matches.FirstOrDefault(), sourceRef);
    }

    private static bool StillOnBoard(PCB.IPCB_Board board, string uniqueId, int objectId) =>
        ConnectivityActions.Objects(board).Any(v => v.Internal_GetState_ObjectID() == objectId && v.GetState_UniqueId() == uniqueId);

    /// <summary>The child primitives of a component or polygon (IPCB_GroupIterator, all object kinds).</summary>
    private static PCB.IPCB_Primitive[] GroupChildren(PCB.IPCB_Group group)
    {
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "CONVERT_GROUP_ITERATOR_FAILED", "IPCB_Group.GroupIterator_Create returned null.");
        var children = new List<PCB.IPCB_Primitive>();
        try
        {
            iterator.SetState_FilterAll();
            for (var child = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); child is not null; child = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                children.Add(child);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return children.ToArray();
    }

    /// <summary>Free primitives (in no component, in no polygon) per geometry key, for the object types of <paramref name="keys"/>.</summary>
    private static Dictionary<string, int> FreeKeyCounts(PCB.IPCB_Primitive[] objects, string[] keys)
    {
        if (keys.Length == 0)
            return new Dictionary<string, int>(StringComparer.Ordinal);
        var types = keys.Select(k => int.Parse(k[4..k.IndexOf(':', 4)], System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
        return objects.Where(v => types.Contains(v.Internal_GetState_ObjectID()) && !v.GetState_InComponent() && !v.GetState_InPolygon())
            .GroupBy(v => "geo:" + GeoKey(v), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    }

    /// <summary>Removed-object key for the reopen readback: the unique id, else the geometry key (guids regenerate per open).</summary>
    private static string RemovedKey(NetEditRulesCore.SourceRef sourceRef, PCB.IPCB_Primitive source)
        => sourceRef.Field == "unique_id" ? sourceRef.Key : "geo:" + GeoKey(source);

    /// <summary>Reopen-stable, net-independent geometry key (NetEditRulesCore.GeometryKey).</summary>
    internal static string GeoKey(PCB.IPCB_Primitive primitive)
    {
        var rect = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
        return NetEditRulesCore.GeometryKey(primitive.Internal_GetState_ObjectID(), primitive.Internal_GetState_Layer(), rect.X1, rect.Y1, rect.X2, rect.Y2);
    }

    internal static string? PrimitiveGuid(PCB.IPCB_Primitive primitive)
    {
        try { return ((PCB.IPCB_Primitive2)primitive).GetGUID(); }
        catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
    }

    /// <summary>Outline effect without the outline objects that already exist (converged re-plan).</summary>
    private static object Outline(string kind, PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, Created[] created)
    {
        var missing = created.Where(c => !objects.Any(v => v.GetState_UniqueId() == c.unique_id) && !PresentByGeometry(board, objects, c)).ToArray();
        return missing.Length == 0
            ? new { kind, already_applied = true, created = missing, removed = Array.Empty<Removed>() }
            : new { kind, created = missing, removed = Array.Empty<Removed>() };
    }

    /// <summary>A created object found by family, layer and geometry (10 nm), for when a free primitive's unique id does not
    /// survive save/reopen.</summary>
    private static bool PresentByGeometry(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, Created c)
        => FindByGeometry(board, objects, c) is not null;

    private static PCB.IPCB_Primitive? FindByGeometry(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, Created c)
    {
        static bool Near(double coord, long nm) => Math.Abs(Nm(coord) - nm) <= 10;
        var layer = c.family is "arc" or "track" && c.layer is not null ? RoomActions.ResolveLayer(board, c.layer) : (RoomActions.LayerTarget?)null;
        foreach (var v in objects)
        {
            var hit = c.family switch
            {
                "via" => AltiumCast.Pcb<PCB.IPCB_Via>(v, "eViaObject") is { } via && Near(via.GetState_XLocation(), c.x_nm) && Near(via.GetState_YLocation(), c.y_nm) && Near(via.GetState_HoleSize(), c.hole_nm),
                "pad" => !v.GetState_InComponent() && AltiumCast.Pcb<PCB.IPCB_Pad>(v, "ePadObject") is { } pad && Near(pad.GetState_XLocation(), c.x_nm) && Near(pad.GetState_YLocation(), c.y_nm) && Near(pad.GetState_HoleSize(), c.hole_nm),
                "arc" => AltiumCast.Pcb<PCB.IPCB_Arc>(v, "eArcObject") is { } arc && RoomActions.OnLayer(v, layer!.Value) && Near(arc.GetState_CenterX(), c.x_nm) && Near(arc.GetState_CenterY(), c.y_nm) && Near(arc.GetState_LineWidth(), c.width_nm) && Near(arc.GetState_Radius() * 2 + arc.GetState_LineWidth(), c.size_nm),
                _ => AltiumCast.Pcb<PCB.IPCB_Track>(v, "eTrackObject") is { } t && RoomActions.OnLayer(v, layer!.Value) && Near(t.GetState_Width(), c.width_nm)
                    && ((Near(t.GetState_X1(), c.x_nm) && Near(t.GetState_Y1(), c.y_nm) && Near(t.GetState_X2(), c.x2_nm ?? 0) && Near(t.GetState_Y2(), c.y2_nm ?? 0))
                        || (Near(t.GetState_X2(), c.x_nm) && Near(t.GetState_Y2(), c.y_nm) && Near(t.GetState_X1(), c.x2_nm ?? 0) && Near(t.GetState_Y1(), c.y2_nm ?? 0)))
            };
            if (hit)
                return v;
        }
        return null;
    }

    /// <summary>The via's solder mask as the receipt carries it (NetEditRulesCore.ViaMask; expansion only for manual).</summary>
    private static NetEditRulesCore.ViaMask ReadViaMask(PCB.IPCB_Via via)
    {
        var primitive2 = (PCB.IPCB_Primitive2)via;
        var mode = PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2);
        var name = mode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual") ? "manual"
            : mode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask") ? "none"
            : mode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule") ? "rule"
            : throw new ApiException(409, "CONVERT_VIA_MASK_UNSUPPORTED", $"via solder mask mode {mode} has no receipt form.", new { mode = mode.ToString() });
        return new(name, name == "manual" ? Nm(primitive2.GetState_SolderMaskExpansion()) : 0, via.GetState_IsTenting_Top(), via.GetState_IsTenting_Bottom(), via.GetState_SolderMaskExpansionFromHoleEdge());
    }

    /// <summary>Restores a recorded via mask on a new via (same calls as the library via seed).</summary>
    private static void SetViaMask(PCB.IPCB_Via via, NetEditRulesCore.ViaMask mask)
    {
        var primitive2 = (PCB.IPCB_Primitive2)via;
        if (mask.Mode == "manual")
        {
            var cache = PCB.IPCB_ViaHelper.GetState_Cache(via);
            cache.SolderMaskExpansion = NativeUnits.NanometersToCoord(mask.ExpansionNm);
            cache.SolderMaskExpansionValid = AltiumEnum.Value<PCB.TCacheState>("eCacheManual");
            PCB.IPCB_ViaHelper.SetState_Cache(via, cache);
        }
        var mode = mask.Mode switch
        {
            "manual" => AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual"),
            "none" => AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask"),
            _ => AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Rule")
        };
        primitive2.SetState_SolderMaskExpansionMode((int)mode);
        via.SetState_SolderMaskExpansionFromHoleEdge(mask.FromHoleEdge);
        via.SetState_IsTenting_Top(mask.TentingTop);
        via.SetState_IsTenting_Bottom(mask.TentingBottom);
    }

    private static object MaskJson(NetEditRulesCore.ViaMask mask) => new { mode = mask.Mode, expansion_nm = mask.ExpansionNm, tenting_top = mask.TentingTop, tenting_bottom = mask.TentingBottom, from_hole_edge = mask.FromHoleEdge };

    /// <summary>A via_mask object (pad-to-via param or plan effect), validated by NetEditRulesCore.ParseViaMask.</summary>
    private static NetEditRulesCore.ViaMask ParseViaMask(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "CONVERT_VIA_MASK_INVALID", "via_mask must be the via-to-pad receipt's via_mask object.");
        JsonFields.Only(value, "via_mask", "mode", "expansion_nm", "tenting_top", "tenting_bottom", "from_hole_edge");
        bool? Flag(string name) => value.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
        try
        {
            return NetEditRulesCore.ParseViaMask(value.TryGetProperty("mode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null,
                value.TryGetProperty("expansion_nm", out var e) && e.TryGetInt64(out var n) ? n : null, Flag("tenting_top"), Flag("tenting_bottom"), Flag("from_hole_edge"));
        }
        catch (NetEditRulesCore.RuleException error) { throw new ApiException(400, error.Code, error.Message); }
    }

    private static bool IsRound(PCB.IPCB_Pad pad)
        => pad.Internal_GetState_TopShape() == (int)AltiumEnum.Value<PCB.TShape>("eRounded") && pad.GetState_TopXSize() == pad.GetState_TopYSize();
    private static long Nm(double coord) => NativeUnits.CoordToNanometers((int)Math.Round(coord));
    private static string NewId(string source, string salt)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("etch-convert:" + source + ":" + salt)))[..8];
}
