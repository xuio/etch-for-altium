using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Text.Json.Nodes;
using System.Reflection;
using Etch.ProviderData;
using EDP;
using DXP;

namespace Etch.Plugin;

internal static partial class LibraryModelActions
{
    private static JsonObject SolverTransform(PCB.IPCB_Model model, PCB.IPCB_ComponentBody body, PCB.IPCB_LibComponent component)
    {
        var value = JsonNode.Parse(JsonSerializer.Serialize(Transform(model, body), JsonOptions.Default))!.AsObject();
        var group = (PCB.IPCB_Group)component;
        var dx = group.GetState_XLocation();
        var dy = group.GetState_YLocation();
        var origin = value["origin_internal"]!.AsArray();
        var x = origin[0]!.GetValue<int>() - dx;
        var y = origin[1]!.GetValue<int>() - dy;
        value["origin_internal"] = new JsonArray(x, y);
        value["origin_mm"] = new JsonArray(NativeUnits.CoordToMillimeters(x), NativeUnits.CoordToMillimeters(y));
        return value;
    }

    private static readonly InspectedRowCache InspectedRows = new();

    private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.model_transform.inspect params", "path", "components", "output_directory", "export_models", "disable_raw_step_cache", "include_pads", "artifact_path");
        var path = PathValue(parameters);
        var output = JsonFields.String(parameters, "output_directory");
        var export = JsonFields.Bool(parameters, "export_models", output is not null);
        var disableRawStep = JsonFields.Bool(parameters, "disable_raw_step_cache", false);
        var includePads = JsonFields.Bool(parameters, "include_pads", true);
        // Compound-storage STEP short-circuit is dormant. Altium extract remains
        // the only production model authority. disable_raw_step_cache is kept
        // for API stability and is a no-op for OLE.
        _ = disableRawStep;
        var extractCount = 0;
        var cacheHits = 0;
        var bytesHashed = 0L;
        if (export && output is null)
            throw new ApiException(400, "MODEL_OUTPUT_DIRECTORY_REQUIRED", "export_models requires output_directory.");
        if (output is not null)
        {
            output = ServerConfig.Load().RequireAllowedPath(output);
            Directory.CreateDirectory(output);
        }
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        // Rows read from a library loaded off-screen (not open in the editor, which reports absolute coordinates)
        // without model export are cached by file hash, for the model preview of a byte-identical copy.
        var loadedSha = !export && includePads && PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path) is null ? Hash(path) : null;
        var library = LibraryActions.FindOrLoadPcbLibraryForRead(server, path) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
        var requested = JsonFields.Strings(parameters, "components");
        var cacheRows = new List<(string Name, object Row)>();
        var names = requested.Length > 0 ? requested : Enumerable.Range(0, library.ComponentCount()).Select(index => PCB.IPCB_LibraryHelper.GetComponent(library, index)?.GetState_Pattern() ?? "").Where(value => value.Length > 0 && !string.Equals(value, "FileVersionInfo", StringComparison.Ordinal)).ToArray();
        var rows = new List<object>();
        foreach (var name in names)
        {
            var component = PCB.IPCB_LibraryHelper.GetComponentByName(library, name);
            if (component is null)
            {
                if (requested.Length > 0)
                    throw new ApiException(404, "FOOTPRINT_NOT_FOUND", name);
                continue;
            }
            var pads = new List<object>();
            double[]? assembly = null, courtyard = null;
            if (includePads)
            {
                var page = LibraryActions.InspectPcbPrimitives(component, 0, 5000);
                if (page.Items.Length != page.Total)
                    throw new ApiException(422, "MODEL_INSPECTION_TRUNCATED", name);
                var geometry = JsonSerializer.SerializeToElement(page.Items, JsonOptions.Default);
                foreach (var primitive in geometry.EnumerateArray())
                {
                    var common = primitive.GetProperty("common");
                    var specific = primitive.GetProperty("specific");
                    var kind = specific.GetProperty("kind").GetString();
                    var layer = common.GetProperty("layer_name").GetString() ?? "";
                    if (kind == "pad")
                        pads.Add(new
                        {
                            designator = specific.GetProperty("name").GetString(),
                            center_mm = new[] { specific.GetProperty("x_mm").GetDouble(), specific.GetProperty("y_mm").GetDouble() },
                            size_mm = new[] { specific.GetProperty("top_x_mm").GetDouble(), specific.GetProperty("top_y_mm").GetDouble() },
                            rotation_deg = specific.GetProperty("rotation_deg").GetDouble(),
                            hole_size_mm = specific.GetProperty("hole_size_mm").GetDouble(),
                            plated = specific.GetProperty("plated").GetBoolean()
                        });
                    if (!common.TryGetProperty("paint_bounds_mm", out var bounds))
                        continue;
                    var box = new[] { bounds.GetProperty("x1").GetDouble(), bounds.GetProperty("y1").GetDouble(), bounds.GetProperty("x2").GetDouble(), bounds.GetProperty("y2").GetDouble() };
                    if (IsMechanical(layer, 15))
                        courtyard = Union(courtyard, box);
                    else if (IsMechanical(layer, 2) || IsMechanical(layer, 9) || IsMechanical(layer, 13))
                        assembly = Union(assembly, box);
                }
            }
            var bodies = new List<object>();
            var group = (PCB.IPCB_Group)component;
            var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCBLIB_PRIMITIVE_ITERATOR_UNAVAILABLE", name);
            var bodyIndex = 0;
            var modelOccurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                iterator.SetState_FilterAll();
                for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                {
                    if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                        continue;
                    var body = (PCB.IPCB_ComponentBody)primitive;
                    var model = PCB.IPCB_ComponentBodyHelper.GetModel(body);
                    if (model is null)
                        throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", name);
                    model.GetState(out var rx, out var ry, out var rz, out var dz);
                    var origin = PCB.IPCB_ModelHelper.GetOrigin(model);
                    var ids = BodyIds(primitive, body, model, modelOccurrences, bodyIndex);
                    var bodyId = ids.Stable;
                    bodyIndex++;
                    var exportedPath = (string?)null;
                    var exportedHash = (string?)null;
                    var semanticHash = (string?)null;
                    if (export)
                    {
                        var checksum = Convert.ToString(model.GetChecksum()) ?? "";
                        var fileName = model.GetFileName() ?? "";
                        if (ModelChecksumCache.TryGet(output!, checksum, fileName, out var cachedSemantic, out var cachedRaw))
                        {
                            var cachedStable = Path.Combine(output!, cachedSemantic + ".step");
                            if (File.Exists(cachedStable) && new FileInfo(cachedStable).Length >= 64)
                            {
                                exportedPath = cachedStable;
                                exportedHash = cachedRaw;
                                semanticHash = cachedSemantic;
                                cacheHits++;
                            }
                        }
                        if (exportedPath is null)
                        {
                            exportedPath = Path.Combine(output!, Slug(name) + "--" + Slug(bodyId) + ".step");
                            if (File.Exists(exportedPath))
                                File.Delete(exportedPath);
                            if (!body.SaveModelToFile(exportedPath) || !File.Exists(exportedPath) || new FileInfo(exportedPath).Length < 64)
                                throw new ApiException(422, "MODEL_EXPORT_FAILED", name, new
                                {
                                    body_unique_id = primitive.GetState_UniqueId(),
                                    exportedPath
                                });
                            exportedHash = Hash(exportedPath);
                            extractCount++;
                            semanticHash = StepSemanticIdentity.HashFileCached(exportedPath, Path.Combine(output!, ".provider-cache"), exportedHash);
                            var stable = Path.Combine(output!, semanticHash + ".step");
                            if (!string.Equals(exportedPath, stable, StringComparison.OrdinalIgnoreCase))
                                File.Copy(exportedPath, stable, true);
                            ModelChecksumCache.Put(output!, checksum, fileName, semanticHash, exportedHash);
                        }
                    }
                    var paint = PCB.IPCB_PrimitiveHelper.BoundingRectangleForPainting(primitive);
                    bodies.Add(new
                    {
                        body_unique_id = bodyId,
                        legacy_body_id = ids.Legacy,
                        body_identity_authority = ids.Authority,
                        body_unique_name = body.UniqueName(),
                        model_file_name = model.GetFileName(),
                        model_checksum = model.GetChecksum(),
                        embedded = model.GetEmbed(),
                        model_type = PCB.IPCB_ModelHelper.GetState_ModelType(model).ToString(),
                        exported_path = exportedPath,
                        exported_sha256 = exportedHash,
                        exported_semantic_sha256 = semanticHash,
                        transform = Transform(model, body),
                        body_bounds_mm = new[] { NativeUnits.CoordToMillimeters(paint.X1), NativeUnits.CoordToMillimeters(paint.Y1), NativeUnits.CoordToMillimeters(paint.X2), NativeUnits.CoordToMillimeters(paint.Y2) },
                        overall_height_mm = NativeUnits.CoordToMillimeters(body.GetOverallHeight())
                    });
                }
            }
            finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
            var row = new
            {
                footprint = name,
                pads,
                assembly_bounds_mm = assembly,
                courtyard_bounds_mm = courtyard,
                model_count = bodies.Count,
                models = bodies
            };
            rows.Add(row);
            if (loadedSha is not null)
                cacheRows.Add((name, row));
        }
        var sourceSha = Hash(path);
        if (loadedSha is not null && loadedSha == sourceSha)
            foreach (var (name, row) in cacheRows)
                InspectedRows.Put(sourceSha, name, JsonSerializer.SerializeToNode(row, JsonOptions.Default)!.ToJsonString());
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.altium-native-model-transform-inspection",
            version = "1.0.0",
            path,
            source_sha256 = sourceSha,
            component_count = rows.Count,
            components = rows,
            models_extracted = extractCount,
            models_skipped = cacheHits,
            bytes_hashed = bytesHashed,
            step_extract_count = extractCount,
            step_cache_hits = cacheHits,
            authority = "typed IPCB_Library/IPCB_Model origin, planar rotation, XYZ rotation, Z offset and embedded STEP export"
        });
    }

    private static object ApplyRaw(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.model_transform.apply params", "path", "expected_sha256", "plan_hash", "reviewed", "changes", "origin_frame");
        // "board": origins are relative to the library board origin (inspect's off-screen frame and
        // Altium's UI coordinates); the editor instance written here holds them absolute.
        var boardFrame = JsonFields.String(parameters, "origin_frame") == "board";
        var path = PathValue(parameters);
        var expected = Required(parameters, "expected_sha256").ToLowerInvariant();
        var planHash = Required(parameters, "plan_hash").ToLowerInvariant();
        if (planHash.Length != 64 || planHash.Any(value => !Uri.IsHexDigit(value)))
            throw new ApiException(400, "PLAN_HASH_INVALID", "plan_hash must be SHA-256.");
        if (!parameters.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() == 0)
            throw new ApiException(400, "MODEL_CHANGES_REQUIRED", "changes must be a non-empty array.");
        var actual = Hash(path);
        if (!FileSha256.Matches(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbLib changed after model alignment planning.", new
            {
                expected,
                actual
            });
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".model-align.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        PCB.IPCB_ServerInterface? server = null;
        var preprocessed = false;
        var applied = new List<object>();
        var written = 0;
        try
        {
            var document = preexisting ?? IClientHelper.OpenDocument(client, "PCBLIB", path) ?? throw new ApiException(422, "PCBLIB_OPEN_FAILED", path);
            server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
            var library = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
            var board = boardFrame ? PCB.IPCB_LibraryHelper.GetState_Board(library) : null;
            var dx = board?.GetState_XOrigin() ?? 0;
            var dy = board?.GetState_YOrigin() ?? 0;
            server.PreProcess();
            preprocessed = true;
            foreach (var change in changes.EnumerateArray())
            {
                JsonFields.Only(change, "model transform change", "component", "body_unique_id", "expected_current_transform", "desired_transform");
                var componentName = Required(change, "component");
                var bodyId = Required(change, "body_unique_id");
                var component = PCB.IPCB_LibraryHelper.GetComponentByName(library, componentName) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", componentName);
                if (boardFrame)
                    library.SetBoardToComponentByName(componentName);   // footprint on the editor board: absolute coordinates
                var body = FindBody(component, bodyId);
                var model = PCB.IPCB_ComponentBodyHelper.GetModel(body) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", componentName);
                RequireStepModel(model, componentName, bodyId);
                var before = ShiftOrigin(Transform(model, body), -dx, -dy);
                var beforeJson = JsonSerializer.SerializeToElement(before, JsonOptions.Default);
                var expectedTransform = change.GetProperty("expected_current_transform");
                if (!TransformMatches(beforeJson, expectedTransform))
                    throw new ApiException(409, "MODEL_TRANSFORM_STALE", componentName, new
                    {
                        body_unique_id = bodyId,
                        expected = expectedTransform,
                        actual = before
                    });
                var desired = change.GetProperty("desired_transform");
                ValidateTransform(desired);
                if (TransformMatches(beforeJson, desired))
                {
                    applied.Add(new { component = componentName, body_unique_id = bodyId, before, after = before, unchanged = true });
                    continue;   // already as desired: no write
                }
                SetTransform(model, body, JsonSerializer.SerializeToElement(ShiftOrigin(desired, dx, dy), JsonOptions.Default));
                written++;
                var immediate = ShiftOrigin(Transform(model, body), -dx, -dy);
                if (!TransformMatches(JsonSerializer.SerializeToElement(immediate, JsonOptions.Default), desired))
                    throw new ApiException(422, "MODEL_TRANSFORM_WRITE_MISMATCH", componentName, new
                    {
                        desired,
                        actual = immediate
                    });
                component.GraphicallyInvalidate();
                applied.Add(new
                {
                    component = componentName,
                    body_unique_id = bodyId,
                    before,
                    after = immediate
                });
            }
            server.PostProcess();
            preprocessed = false;
            if (written == 0)
            {
                // Repeat run: every body already holds its desired transform. Nothing is saved; the file keeps its bytes.
                document.SetModified(false);
                if (preexisting is null)
                    Close(client, path);
                if (Hash(path) != actual)
                    throw new ApiException(500, "MODEL_TRANSFORM_NOOP_CHANGED_FILE", path);
                File.Delete(backup);
                return new
                {
                    status = "unchanged",
                    path,
                    backup = (string?)null,
                    input_sha256 = actual,
                    output_sha256 = actual,
                    plan_hash = planHash,
                    reviewed = JsonFields.Bool(parameters, "reviewed", false),
                    change_count = 0,
                    applied,
                    authority = "typed IPCB_Model transform readback equals the desired transform; nothing written"
                };
            }
            using (EtchSelfWriteGuard.BeginSelfSave())
            {
                document.SetModified(true);
                PcbPreSave.Clear(document);
                { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            EtchSelfWriteGuard.Note(path);
            Close(client, path);
            var reopened = IClientHelper.OpenDocument(client, "PCBLIB", path) ?? throw new ApiException(500, "PCBLIB_REOPEN_FAILED", path);
            var reopenedLibrary = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
            var index = 0;
            foreach (var change in changes.EnumerateArray())
            {
                var componentName = Required(change, "component");
                var component = PCB.IPCB_LibraryHelper.GetComponentByName(reopenedLibrary, componentName) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", componentName);
                if (boardFrame)
                    reopenedLibrary.SetBoardToComponentByName(componentName);
                var body = FindBody(component, Required(change, "body_unique_id"));
                var model = PCB.IPCB_ComponentBodyHelper.GetModel(body) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", componentName);
                var reopenedBoard = boardFrame ? PCB.IPCB_LibraryHelper.GetState_Board(reopenedLibrary) : null;
                var readback = ShiftOrigin(Transform(model, body), -(reopenedBoard?.GetState_XOrigin() ?? 0), -(reopenedBoard?.GetState_YOrigin() ?? 0));
                if (!TransformMatches(JsonSerializer.SerializeToElement(readback, JsonOptions.Default), change.GetProperty("desired_transform")))
                    throw new ApiException(422, "MODEL_TRANSFORM_READBACK_MISMATCH", componentName, new
                    {
                        desired = change.GetProperty("desired_transform"),
                        readback
                    });
                index++;
            }
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = actual,
                output_sha256 = Hash(path),
                plan_hash = planHash,
                reviewed = JsonFields.Bool(parameters, "reviewed", false),
                change_count = written,
                applied,
                authority = "backup-first typed IPCB_Model transform write plus safe-save/close/reopen exact readback"
            };
        }
        catch (Exception applyError)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            if (preprocessed && server is not null)
                try
                {
                    server.PostProcess();
                }
                catch { }
            Exception? rollback = null;
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (Hash(path) != Hash(backup))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception error) { rollback = error; }
            if (rollback is not null)
                throw new ApiException(500, "ROLLBACK_FAILED", "Model alignment failed and rollback failed.", new
                {
                    backup,
                    apply_error = applyError.Message,
                    rollback_error = rollback.Message
                });
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // ROLLBACKSITES2
            throw new ApiException(422, "MODEL_ALIGNMENT_ROLLED_BACK", "Model alignment failed; original PcbLib restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                backup,
                error = applyError.Message,
                code = (applyError as ApiException)?.Code,
                details = (applyError as ApiException)?.Details
            });
        }
    }

    private static JsonObject ShiftOrigin(object transform, int dx, int dy)
    {
        var result = (transform is JsonElement element ? JsonNode.Parse(element.GetRawText()) : JsonSerializer.SerializeToNode(transform, JsonOptions.Default))!.AsObject();
        if (dx == 0 && dy == 0)
            return result;
        var x = result["origin_internal"]![0]!.GetValue<int>() + dx;
        var y = result["origin_internal"]![1]!.GetValue<int>() + dy;
        result["origin_internal"] = new JsonArray(x, y);
        result["origin_mm"] = new JsonArray(NativeUnits.CoordToMillimeters(x), NativeUnits.CoordToMillimeters(y));
        return result;
    }

    internal static object ExportProbe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.model_transform.export_probe params", "path", "expected_sha256", "component", "body_unique_id", "expected_current_transform", "output_path", "mode", "artifact_path");
        JsonFields.Require(parameters, "expected_sha256", "output_path", "component", "body_unique_id");
        var path = PathValue(parameters);
        var expected = Required(parameters, "expected_sha256").ToLowerInvariant();
        var before = Hash(path);
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbLib changed before transformed STEP export.", new
            {
                expected,
                actual = before
            });
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var output = ServerConfig.Load().RequireAllowedPath(Required(parameters, "output_path"));
        OutputFolderCore.RefuseDesignFile(output, "output_path");   // never a design file (native backstop)
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        if (File.Exists(output))
            File.Delete(output);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var library = LibraryActions.FindOrLoadPcbLibrary(server, path) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
        var componentName = Required(parameters, "component");
        var component = PCB.IPCB_LibraryHelper.GetComponentByName(library, componentName) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", componentName);
        var bodyId = Required(parameters, "body_unique_id");
        var body = FindBody(component, bodyId);
        var model = PCB.IPCB_ComponentBodyHelper.GetModel(body) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", componentName);
        var transform = Transform(model, body);
        if (!TransformMatches(JsonSerializer.SerializeToElement(transform, JsonOptions.Default), parameters.GetProperty("expected_current_transform")))
            throw new ApiException(409, "MODEL_TRANSFORM_STALE", componentName, new
            {
                body_unique_id = bodyId,
                expected = parameters.GetProperty("expected_current_transform"),
                actual = transform
            });
        var mode = (JsonFields.String(parameters, "mode") ?? "direct").Trim().ToLowerInvariant();
        object nativeExport;
        if (mode == "direct")
        {
            model.ExportToStep(output);
            nativeExport = new
            {
                mode,
                route = "IPCB_Model.ExportToStep"
            };
        }
        else if (mode == "add-to")
        {
            var wrapper = PCB.IPCB_ServerInterfaceHelper.GetOccWrapper(server) ?? throw new ApiException(503, "OCC_WRAPPER_UNAVAILABLE", "");
            object? rawTransformation;
            var createStatus = wrapper.CreateTransformation(out rawTransformation);
            var transformation = rawTransformation as PCB.IPCB3D_Transformation ?? throw new ApiException(422, "OCC_TRANSFORMATION_CAST_FAILED", "");
            var identityStatus = transformation.SetIdentity();
            var documentStatus = wrapper.NewDocument(true);
            try
            {
                model.AddTo(wrapper, transformation, $"{componentName}:{bodyId}");
                wrapper.ExportToStep(output);
            }
            finally { wrapper.CloseDocument(); }
            nativeExport = new
            {
                mode,
                route = "IPCB_Model.AddTo(identity) + IOccWrapper.ExportToStep",
                create_status = createStatus,
                identity_status = identityStatus,
                new_document_status = documentStatus
            };
        }
        else
            throw new ApiException(400, "MODEL_TRANSFORM_EXPORT_MODE_UNKNOWN", mode, new
            {
                supported = new[] { "direct", "add-to" }
            });
        if (!File.Exists(output) || new FileInfo(output).Length < 64)
            throw new ApiException(422, "MODEL_TRANSFORM_EXPORT_FAILED", componentName, new
            {
                body_unique_id = bodyId,
                output,
                mode
            });
        var after = Hash(path);
        if (after != before)
            throw new ApiException(422, "MODEL_TRANSFORM_EXPORT_MUTATED_SOURCE", path, new
            {
                before,
                after
            });
        var outputHash = Hash(output);
        var semantic = StepSemanticIdentity.HashFileCached(output, Path.Combine(Path.GetDirectoryName(output)!, ".provider-cache"), outputHash);
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.model-transform-native-export-probe",
            version = "0.1.0",
            path,
            source_sha256 = after,
            component = componentName,
            body_unique_id = bodyId,
            stored_transform = transform,
            native_export = nativeExport,
            pose_authority = false,
            placement_semantics_claimed = false,
            output_path = output,
            output_bytes = new FileInfo(output).Length,
            output_sha256 = outputHash,
            output_semantic_sha256 = semantic,
            model_checksum = model.GetChecksum(),
            model_file_name = model.GetFileName(),
            authority = "build-scoped typed native export probe only; independent measurement must determine whether placement was folded; source PcbLib hash preserved"
        });
    }

    internal static object BoardExportProbe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.model_transform.board_export_probe params", "project_path", "path", "expected_sha256", "component", "body_unique_id", "expected_current_transform", "desired_transform", "component_placement", "board_path", "board_expected_sha256", "clear_existing_board", "outjob_path", "outjob_expected_sha256", "output_path", "ipc2581_output_directory", "artifact_path");
        JsonFields.Require(parameters, "expected_sha256", "board_path", "output_path", "outjob_path", "board_expected_sha256", "outjob_expected_sha256");
        var project = WorkspaceActions.ResolveProject(parameters);
        if (project.DM_NeedsCompile() && !WorkspaceActions.CompileLeased(project, client))
            throw new ApiException(422, "MA2_PROJECT_COMPILE_FAILED", project.DM_ProjectFullPath());
        var path = PathValue(parameters);
        var expected = Required(parameters, "expected_sha256").ToLowerInvariant();
        var libraryBefore = Hash(path);
        if (!FileSha256.Matches(expected, libraryBefore))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbLib changed before board-level STEP probe.", new
            {
                expected,
                actual = libraryBefore
            });
        var boardPath = ServerConfig.Load().RequireAllowedPath(Required(parameters, "board_path"));
        if (!File.Exists(boardPath) || !boardPath.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", boardPath);
        var output = ServerConfig.Load().RequireAllowedPath(Required(parameters, "output_path"));
        OutputFolderCore.RefuseDesignFile(output, "output_path");   // never a design file (native backstop)
        var outjobPath = ServerConfig.Load().RequireAllowedPath(Required(parameters, "outjob_path"));
        if (!File.Exists(outjobPath) || !outjobPath.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", outjobPath);
        RequireCalibrationCandidatePath(boardPath);
        RequireCalibrationCandidatePath(outjobPath);
        RequireCalibrationCandidatePath(output);
        var ipcDirectory = JsonFields.String(parameters, "ipc2581_output_directory");
        if (ipcDirectory is not null)
        {
            ipcDirectory = ServerConfig.Load().RequireAllowedPath(ipcDirectory);
            RequireCalibrationCandidatePath(ipcDirectory);
            if (Directory.Exists(ipcDirectory) && Directory.EnumerateFileSystemEntries(ipcDirectory).Any())
                throw new ApiException(409, "MA2_IPC2581_OUTPUT_NOT_EMPTY", ipcDirectory);
        }
        var boardExpected = Required(parameters, "board_expected_sha256").ToLowerInvariant();
        var boardBefore = Hash(boardPath);
        if (boardBefore != boardExpected)
            throw new ApiException(409, "NATIVE_STATE_STALE", "Scratch PcbDoc changed before board-level STEP probe.", new
            {
                expected = boardExpected,
                actual = boardBefore
            });
        var outjobExpected = Required(parameters, "outjob_expected_sha256").ToLowerInvariant();
        var outjobBefore = Hash(outjobPath);
        if (outjobBefore != outjobExpected)
            throw new ApiException(409, "NATIVE_STATE_STALE", "Scratch OutJob changed before board-level STEP probe.", new
            {
                expected = outjobExpected,
                actual = outjobBefore
            });
        var outjobBytesBefore = File.ReadAllBytes(outjobPath);
        var preexisting = IClientHelper.GetDocumentByPath(client, boardPath);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(boardPath))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", boardPath);
        var backupRoot = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(boardPath)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = System.IO.Path.Combine(backupRoot, System.IO.Path.GetFileName(boardPath) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".ma1.bak");
        { File.Copy(boardPath, backup, false); Etch.ProviderData.RestartRollbackCore.Track(boardPath, backup); }
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var preprocessed = false;
        var phase = "preflight";
        var clearedPrimitiveCount = 0;
        try
        {
            var library = LibraryActions.FindOrLoadPcbLibrary(server, path) ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", path);
            var componentName = Required(parameters, "component");
            var registeredSource = PCB.IPCB_LibraryHelper.GetComponentByName(library, componentName) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", componentName);
            var acquired = AcquireLibraryComponent(server, registeredSource, componentName, path);
            var source = acquired.Source;
            var sourceBody = FindBody(source, Required(parameters, "body_unique_id"));
            var sourceModel = PCB.IPCB_ComponentBodyHelper.GetModel(sourceBody) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", componentName);
            var transform = SolverTransform(sourceModel, sourceBody, source);
            if (!TransformMatches(JsonSerializer.SerializeToElement(transform, JsonOptions.Default), parameters.GetProperty("expected_current_transform")))
                throw new ApiException(409, "MODEL_TRANSFORM_STALE", componentName, new
                {
                    expected = parameters.GetProperty("expected_current_transform"),
                    actual = transform,
                    coordinate_frame = "footprint-local"
                });
            var desired = parameters.TryGetProperty("desired_transform", out var requestedTransform) ? requestedTransform : JsonSerializer.SerializeToElement(transform, JsonOptions.Default);
            ValidateTransform(desired);
            var componentRotation = 0.0;
            var componentBottom = false;
            if (parameters.TryGetProperty("component_placement", out var placement))
            {
                JsonFields.Only(placement, "component placement", "rotation_deg", "bottom_side");
                componentRotation = JsonFields.Double(placement, "rotation_deg", 0);
                componentBottom = JsonFields.Bool(placement, "bottom_side", false);
                if (!double.IsFinite(componentRotation))
                    throw new ApiException(400, "COMPONENT_ROTATION_INVALID", componentRotation.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            var document = preexisting ?? IClientHelper.OpenDocument(client, "PCB", boardPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", boardPath);
            ForegroundLease.ShowDocument(client, document);
            System.Windows.Forms.Application.DoEvents();
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, boardPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", boardPath);
            if (JsonFields.Bool(parameters, "clear_existing_board", false))
                clearedPrimitiveCount = ClearBoardDesignContent(server, board);
            if (BoardComponents(board).Length != 0)
                throw new ApiException(409, "MA1_BOARD_NOT_EMPTY", "The board export probe requires a scratch PcbDoc with no components after any declared candidate-template clear.", new
                {
                    boardPath,
                    clear_existing_board = JsonFields.Bool(parameters, "clear_existing_board", false)
                });
            var target = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eComponentObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_Component ?? throw new ApiException(422, "PCB_COMPONENT_CREATE_FAILED", componentName);
            PCB.IPCB_PrimitiveHelper.SetState_Layer((PCB.IPCB_Primitive)target, AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"));
            target.SetState_UniqueID("ETCHMA1");
            target.SetState_Pattern(componentName);
            target.SetState_SourceDesignator("U1");
            target.SetState_SourceUniqueId("ETCH-MA1-U1");
            target.SetState_SourceFootprintLibrary(path);
            target.SetState_SourceLibReference(componentName);
            target.SetState_Rotation(0);
            target.SetState_FlippedOnLayer(false);
            var targetGroup = (PCB.IPCB_Group)target;
            targetGroup.SetState_XLocation(0);
            targetGroup.SetState_YLocation(0);
            var name = PCB.IPCB_ComponentHelper.GetState_Name(target);
            if (name is not null)
                name.SetState_UnderlyingString("U1");
            server.PreProcess();
            preprocessed = true;
            PCB.IPCB_PrimitiveHelper.SetState_Board(target, board);
            board.AddPCBObject(target);
            var replicatedPrimitiveCount = ReplicateSourcePrimitives(source, target, board);
            var replicationAssertion = AssertReplicatedComponent(source, target, path, componentName);
            var extractedModel = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(boardPath)!, "calibration-embedded-source.step");
            if (File.Exists(extractedModel))
                File.Delete(extractedModel);
            if (!sourceBody.SaveModelToFile(extractedModel) || !File.Exists(extractedModel) || new FileInfo(extractedModel).Length < 64)
                throw new ApiException(422, "MA1_EMBEDDED_MODEL_EXPORT_FAILED", componentName);
            var targetBody = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_ComponentBody ?? throw new ApiException(422, "MA1_COMPONENT_BODY_CREATE_FAILED", componentName);
            targetBody.SetState_UniqueID("ETCHMA1BODY");
            var importedModel = PCB.IPCB_ComponentBodyHelper.ModelFactory_FromFilename(targetBody, extractedModel, false) ?? throw new ApiException(422, "MA1_MODEL_ATTACH_FAILED", componentName);
            PCB.IPCB_ComponentBodyHelper.SetModel(targetBody, importedModel);
            var targetModel = PCB.IPCB_ComponentBodyHelper.GetModel(targetBody) ?? throw new ApiException(422, "MA1_MODEL_ATTACH_FAILED", componentName);
            SetTransform(targetModel, targetBody, desired);
            PCB.IPCB_PrimitiveHelper.SetState_Board(targetBody, board);
            PCB.IPCB_PrimitiveHelper.SetState_Component(targetBody, target);
            PCB.IPCB_GroupHelper.AddPCBObject(targetGroup, targetBody);
            PCB.IPCB_BoardHelper.DispatchMessage(board, targetBody, null, 2, targetBody);
            targetGroup.SetState_XLocation(0);
            targetGroup.SetState_YLocation(0);
            target.Rebuild();
            var targetPrimitive = (PCB.IPCB_Primitive)target;
            var expectedLayer = componentBottom ? AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer") : AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer");
            PCB.IPCB_PrimitiveHelper.SetState_Layer(targetPrimitive, expectedLayer);
            target.SetState_FlippedOnLayer(componentBottom);
            target.SetState_Rotation(componentRotation);
            var immediateBodies = GroupBodies(targetGroup);
            var immediateModels = immediateBodies.Count(value => PCB.IPCB_ComponentBodyHelper.GetModel(value) is not null);
            if (immediateBodies.Length != 1 || immediateModels != 1)
                throw new ApiException(422, "MA1_MODEL_ATTACH_IMMEDIATE_MISMATCH", componentName, new
                {
                    body_count = immediateBodies.Length,
                    model_count = immediateModels
                });
            var rebuiltModel = PCB.IPCB_ComponentBodyHelper.GetModel(immediateBodies[0])!;
            SetTransform(rebuiltModel, immediateBodies[0], desired);
            var immediateTransform = Transform(rebuiltModel, immediateBodies[0]);
            var immediateJson = JsonSerializer.SerializeToElement(immediateTransform, JsonOptions.Default);
            var planarFieldFold = !TransformMatches(immediateJson, desired) && PlanarFieldFoldMatches(immediateJson, desired);
            if (!TransformMatches(immediateJson, desired) && !planarFieldFold)
                throw new ApiException(422, "MA1_MODEL_TRANSFORM_IMMEDIATE_MISMATCH", componentName, new
                {
                    expected = desired,
                    actual = immediateTransform
                });
            var immediatePlacement = new
            {
                rotation_deg = target.GetState_Rotation(),
                bottom_side = target.GetState_FlippedOnLayer(),
                layer = PCB.IPCB_PrimitiveHelper.GetState_Layer(targetPrimitive)
            };
            if (Math.Abs(immediatePlacement.rotation_deg - componentRotation) > 0.000001 || immediatePlacement.layer != expectedLayer || (!componentBottom && immediatePlacement.bottom_side))
                throw new ApiException(422, "MA2_COMPONENT_PLACEMENT_IMMEDIATE_MISMATCH", componentName, new
                {
                    expected = new
                    {
                        rotation_deg = componentRotation,
                        bottom_side = componentBottom,
                        layer = expectedLayer
                    },
                    actual = immediatePlacement
                });
            var bottomFlagNormalization = componentBottom && !immediatePlacement.bottom_side;
            var cloneCount = GroupPrimitiveCount(targetGroup);
            server.PostProcess();
            preprocessed = false;
            using (EtchSelfWriteGuard.BeginSelfSave())
            {
                document.SetModified(true);
                PcbPreSave.Clear(document);
                if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                    throw new ApiException(422, "MA2_SCRATCH_BOARD_SAVE_REJECTED", boardPath);
            }
            EtchSelfWriteGuard.Note(boardPath);
            phase = "project-recompile-after-scratch-stage";
            if (!WorkspaceActions.CompileLeased(project, client))
                throw new ApiException(422, "MA2_PROJECT_RECOMPILE_FAILED", project.DM_ProjectFullPath());
            if (File.Exists(output))
                File.Delete(output);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(output)!);
            var outjobDocument = IClientHelper.GetDocumentByPath(client, outjobPath) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", outjobPath) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", outjobPath);
            if (outjobDocument.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", outjobPath);
            if (new FileInfo(outjobPath).Length == 0)
            {
                phase = "outjob-native-initialize";
                outjobDocument.SetModified(true);
                PcbPreSave.Clear(outjobDocument);
                if (!Etch.ProviderData.RestartRollbackCore.Sealed(outjobDocument.DoSafeFileSave("")))
                    throw new ApiException(422, "OUTJOB_SCRATCH_INITIALIZE_FAILED", outjobPath);
                CloseDocument(client, outjobPath, "OUTJOB_CLOSE_FAILED");
                outjobDocument = IClientHelper.OpenDocument(client, "OUTPUTJOB", outjobPath) ?? throw new ApiException(422, "OUTJOB_REOPEN_FAILED", outjobPath);
            }
            var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
            var outputJob = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, outjobPath) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", outjobPath);
            var rawOutputer = IWSM_OutputJobDocumentHelper.CreateOutputer(outputJob, "Export", "ExportSTEP", "M-A1 Board STEP Probe") ?? throw new ApiException(422, "MA1_STEP_OUTPUTER_CREATE_FAILED", "ExportSTEP");
            var outputer = (WS_Interfaces.IWSM_Outputer)(object)rawOutputer;
            outputer.DM_SetDocumentPath(boardPath);
            outputer.SetGenExplicitTargetFileName(System.IO.Path.GetFileName(output));
            var generatedPaths = new StringBuilder();
            var accepted = OutputerGeneration.DM_Generate_OutputFilesTo(outputer, System.IO.Path.GetDirectoryName(output)!, generatedPaths);
            if (!accepted || !File.Exists(output) || new FileInfo(output).Length < 64)
                throw new ApiException(422, "MA1_STEP_OUTPUTER_REJECTED", "The installed ExportSTEP outputer did not create the exact requested board artifact.", new
                {
                    accepted,
                    output,
                    generated_paths = generatedPaths.ToString(),
                    generator = outputer.DM_GeneratorName(),
                    view = outputer.DM_ViewName(),
                    document_path = outputer.DM_GetDocumentPath()
                });
            var export = new
            {
                route = "IWSM_OutputJobDocumentHelper.CreateOutputer + IWSM_Outputer.DM_Generate_OutputFilesTo",
                registration_category = "Export",
                native_generator = "ExportSTEP",
                native_member = OutputerGeneration.Route,
                generator = outputer.DM_GeneratorName(),
                view = outputer.DM_ViewName(),
                document_path = outputer.DM_GetDocumentPath(),
                explicit_target_file = System.IO.Path.GetFileName(output),
                generated_paths = generatedPaths.ToString(),
                accepted
            };
            object? ipc2581 = null;
            if (ipcDirectory is not null)
            {
                phase = "ipc2581-folder-container";
                ipc2581 = GenerateIpc2581ThroughFolderContainer(client, project, outputJob, outjobDocument, document, boardPath, outjobPath, ipcDirectory);
            }
            phase = "outjob-close";
            CloseDocument(client, outjobPath, "OUTJOB_CLOSE_FAILED");
            File.WriteAllBytes(outjobPath, outjobBytesBefore);
            if (Hash(outjobPath) != outjobBefore)
                throw new ApiException(422, "MA1_PROBE_MUTATED_OUTJOB", outjobPath, new
                {
                    before = outjobBefore,
                    after = Hash(outjobPath)
                });
            using (EtchSelfWriteGuard.BeginSelfSave())
            {
                document.SetModified(true);
                PcbPreSave.Clear(document);
                { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            EtchSelfWriteGuard.Note(boardPath);
            CloseDocument(client, boardPath, "PCBDOC_CLOSE_FAILED");
            File.Copy(backup, boardPath, true);
            var restored = IClientHelper.OpenDocument(client, "PCB", boardPath) ?? throw new ApiException(422, "PCBDOC_REOPEN_FAILED", boardPath);
            ForegroundLease.ShowDocument(client, restored);
            restored.Focus();
            var restoredHash = Hash(boardPath);
            if (restoredHash != boardBefore)
                throw new ApiException(500, "MA1_SCRATCH_RESTORE_MISMATCH", boardPath, new
                {
                    expected = boardBefore,
                    actual = restoredHash
                });
            var libraryAfter = Hash(path);
            if (libraryAfter != libraryBefore)
                throw new ApiException(422, "MA1_PROBE_MUTATED_LIBRARY", path, new
                {
                    before = libraryBefore,
                    after = libraryAfter
                });
            return InspectionArtifacts.Complete(parameters, new
            {
                schema = "org.etch.model-transform-board-export-probe",
                version = "0.5.0",
                status = "exported",
                candidate_only = true,
                source_library_path = path,
                source_library_sha256 = libraryAfter,
                source_component = componentName,
                library_component_acquisition = acquired.Evidence,
                replication_assertion = replicationAssertion,
                body_unique_id = Required(parameters, "body_unique_id"),
                source_stored_transform = transform,
                requested_transform = desired,
                stored_transform = immediateTransform,
                staged_transform = immediateTransform,
                transform_normalization = planarFieldFold ? new
                {
                    code = "PLANAR_ROTATION_FOLDED_TO_MODEL_RZ",
                    requested = desired,
                    native_readback = immediateTransform
                } : null,
                component_side_normalization = bottomFlagNormalization ? new
                {
                    code = "BOTTOM_LAYER_WITH_FALSE_FLIPPED_FLAG",
                    native_layer = immediatePlacement.layer,
                    flipped_flag = immediatePlacement.bottom_side
                } : null,
                embedded_model_source = new
                {
                    route = "IPCB_ComponentBody.SaveModelToFile + ModelFactory_FromFilename",
                    path = extractedModel,
                    sha256 = Hash(extractedModel)
                },
                scratch_board_path = boardPath,
                scratch_board_input_sha256 = boardBefore,
                scratch_board_output_sha256 = restoredHash,
                scratch_board_restored = true,
                scratch_template_design_content_cleared = clearedPrimitiveCount > 0,
                cleared_template_primitive_count = clearedPrimitiveCount,
                scratch_outjob_path = outjobPath,
                scratch_outjob_sha256 = outjobBefore,
                scratch_outjob_preserved = true,
                component_placement = new
                {
                    x_internal = 0,
                    y_internal = 0,
                    rotation_deg = componentRotation,
                    bottom_side = componentBottom
                },
                replicated_source_primitive_count = replicatedPrimitiveCount,
                cloned_primitive_count = cloneCount,
                live_native_readback = new
                {
                    component_count = 1,
                    model_count = immediateBodies.Length,
                    model_transform = immediateTransform,
                    component_placement = immediatePlacement
                },
                native_export = export,
                ipc2581_export = ipc2581,
                output_path = output,
                output_sha256 = Hash(output),
                placement_semantics_claimed = false,
                pose_authority = false,
                authority = "candidate-only live IPCB_Board; documented LoadCompFromLibrary is retried per provider build and becomes source immediately when exact pad/pattern verification passes, otherwise Internal_Replicate is guarded by exact library-link and pad-set assertions; installed native exporters run before byte-exact scratch restore"
            });
        }
        catch (Exception error)
        {
            if (preprocessed)
                try
                {
                    server.PostProcess();
                }
                catch { }
            var rollbackVerified = true;   // ROLLBACKSITES2: verdict = scratch board + OutJob hashes back to their pre-probe values
            var reloaded = false;
            try
            {
                CloseDocument(client, outjobPath, "OUTJOB_CLOSE_FAILED");
                File.WriteAllBytes(outjobPath, outjobBytesBefore);
                CloseDocument(client, boardPath, "PCBDOC_CLOSE_FAILED");
                File.Copy(backup, boardPath, true);
                rollbackVerified &= Hash(boardPath) == boardBefore && Hash(outjobPath) == outjobBefore;
                var restored = IClientHelper.OpenDocument(client, "PCB", boardPath);
                if (restored is not null)
                {
                    reloaded = true;
                    ForegroundLease.ShowDocument(client, restored);
                    restored.Focus();
                }
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Board export probe and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);
            throw new ApiException(422, "MA1_BOARD_EXPORT_PROBE_ROLLED_BACK", "Board export probe failed; scratch PcbDoc restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                error = error.Message,
                error_type = error.GetType().FullName,
                phase,
                stack_trace = error.StackTrace,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                backup
            });
        }
    }

    private static int ClearBoardDesignContent(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board)
    {
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board) ?? throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", "");
        var outlineUniqueId = ((PCB.IPCB_Primitive)outline).GetState_UniqueId();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "");
        var values = new List<PCB.IPCB_Primitive>();
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var id = primitive.Internal_GetState_ObjectID();
                if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && string.IsNullOrEmpty(primitive.GetState_UniqueId()))
                    continue;
                if (id == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject") && !string.IsNullOrEmpty(outlineUniqueId) && primitive.GetState_UniqueId().Equals(outlineUniqueId, StringComparison.Ordinal))
                    continue;
                if (id != (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eFromToObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eBoardObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eBoardOutlineObject"))
                    values.Add(primitive);
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        server.PreProcess();
        try
        {
            foreach (var primitive in values)
                board.RemovePCBObject(primitive);
        }
        finally { server.PostProcess(); }
        return values.Count;
    }

    private static object GenerateIpc2581ThroughFolderContainer(IClient client, IProject project, IWSM_OutputJobDocument outputJob, IServerDocument outjobDocument, IServerDocument boardDocument, string boardPath, string outjobPath, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var beforeFiles = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var media = Enumerable.Range(0, outputJob.GetState_OutputMediumCount()).Select(index => IWSM_OutputJobDocumentHelper.GetState_OutputMedium(outputJob, index)).Where(value => value is not null).Cast<EDP.IOutputMedium>().ToArray();
        var rawMedium = media.FirstOrDefault(value => (value.GetState_TypeString() ?? "").Replace(" ", "", StringComparison.Ordinal).Contains("GeneratedFiles", StringComparison.OrdinalIgnoreCase)) ?? media.FirstOrDefault(value => string.Equals(value.GetState_Name(), "Fabrication", StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(422, "MA2_FOLDER_MEDIUM_MISSING", "The native scratch OutJob has no Folder Structure medium.", new
        {
            available = media.Select(value => new { name = value.GetState_Name(), type = value.GetState_TypeString() }).ToArray()
        });
        var medium = (WS_Interfaces.IWSM_OutputMedium)(object)rawMedium;
        var group = medium.OutputGroup() ?? throw new ApiException(422, "MA2_OUTPUT_GROUP_MISSING", rawMedium.GetState_Name() ?? "");
        var mediumName = rawMedium.GetState_Name() ?? throw new ApiException(422, "MA2_FOLDER_MEDIUM_NAME_MISSING", "");
        var boundProject = group.ProjectPath();
        if (string.IsNullOrWhiteSpace(boundProject) || !Path.GetFullPath(boundProject).Equals(Path.GetFullPath(project.DM_ProjectFullPath()), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "MA2_OUTJOB_PROJECT_BINDING_MISMATCH", outjobPath, new
            {
                expected = project.DM_ProjectFullPath(),
                actual = boundProject
            });
        var rawIpc = Enumerable.Range(0, outputJob.GetState_OutputerCount()).Select(index => IWSM_OutputJobDocumentHelper.GetState_Outputer(outputJob, index)).FirstOrDefault(value => value is not null && string.Equals(((WS_Interfaces.IWSM_Outputer)(object)value).DM_GeneratorName(), "IPC2581", StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(422, "MA2_IPC2581_OUTPUTER_MISSING", "The candidate OutJob must contain Altium's native IPC2581 outputer.");
        const string pcbDocumentToken = "[PCB Document]";
        var ipcOutputer = (WS_Interfaces.IWSM_Outputer)(object)rawIpc;
        if (!string.Equals(ipcOutputer.DM_GetDocumentPath(), pcbDocumentToken, StringComparison.OrdinalIgnoreCase) || ipcOutputer.IsMissingFiles())
            throw new ApiException(422, "MA2_IPC2581_SOURCE_UNRESOLVED", pcbDocumentToken, new
            {
                project = project.DM_ProjectFullPath(),
                expected = boardPath,
                actual = ipcOutputer.DM_GetDocumentPath(),
                missing = ipcOutputer.IsMissingFiles()
            });
        if (!ipcOutputer.CanEnableForOutputMedium(medium))
            throw new ApiException(422, "MA2_IPC2581_FOLDER_INCOMPATIBLE", mediumName);
        var generatedPaths = new StringBuilder();
        bool accepted;
        using (var dialogExpectation = CandidateIpc2581DialogExpectation.Arm("library.model_transform.board_export_probe", outjobPath))
            accepted = OutputerGeneration.DM_Generate_OutputFilesTo(ipcOutputer, outputDirectory, generatedPaths);
        var files = new List<object>();
        foreach (var value in Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories).OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
        {
            if (beforeFiles.Contains(value))
                continue;
            var info = new FileInfo(value);
            if (info.Length <= 0)
                continue;
            files.Add(new
            {
                path = value,
                bytes = info.Length,
                sha256 = Hash(value)
            });
        }
        if (!accepted || files.Count == 0)
            throw new ApiException(422, "MA2_IPC2581_FOLDER_GENERATION_REJECTED", "The installed native Folder Structure medium did not create a fresh IPC-2581 carrier.", new
            {
                accepted,
                medium = mediumName,
                type = rawMedium.GetState_TypeString(),
                generated_paths = generatedPaths.ToString(),
                files
            });
        return new
        {
            route = "live registered IWSM_Outputer.DM_Generate_OutputFilesTo",
            registration_category = "Fabrication",
            native_generator = "IPC2581",
            outputer_source = "native-template",
            source_document = boardPath,
            source_token = pcbDocumentToken,
            output_medium_context = mediumName,
            output_medium_type = rawMedium.GetState_TypeString(),
            accepted,
            generated_paths = generatedPaths.ToString(),
            isolated_output_count = 1,
            isolation_authority = "single registered native outputer invocation without mutating or serializing transient output-group state; fresh nonzero carrier gate",
            project_binding = boundProject,
            files = files.ToArray()
        };
    }

    private sealed class CandidateIpc2581DialogExpectation : IDisposable
    {
        private static string MarkerPath => Path.Combine(ServerConfig.Root, "ipc2581-output-dialog.active"); private bool disposed;
        private CandidateIpc2581DialogExpectation()
        {
        }
        internal static CandidateIpc2581DialogExpectation Arm(string action, string path)
        {
            var full = Path.GetFullPath(path);
            var candidateRoot = Path.GetFullPath(EtchPaths.RootFor(full)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(candidateRoot, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(403, "IPC2581_DIALOG_CANDIDATE_CONTEXT_REQUIRED", "IPC-2581 dialog handling is restricted to candidate copies under C:\\Etch.");
            Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
            var marker = new JsonObject { { "schema", "org.etch.candidate-library-dialog-token" }, { "version", "1.0.0" }, { "action", action }, { "path", full }, { "native_sha256", Hash(full) }, { "process_id", Environment.ProcessId }, { "candidate_only", true }, { "armed_utc", DateTimeOffset.UtcNow }, { "expires_utc", DateTimeOffset.UtcNow.AddMinutes(2) } };
            var temporary = MarkerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, marker.ToJsonString(JsonOptions.Indented));
            File.Move(temporary, MarkerPath, true);
            return new CandidateIpc2581DialogExpectation();
        }
        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            try
            {
                if (File.Exists(MarkerPath))
                    File.Delete(MarkerPath);
            }
            catch (Exception error) { AutomationModule.WriteDiagnostic("ipc2581-dialog-marker-cleanup", error.ToString()); }
        }
    }

    internal static PCB.IPCB_Component[] BoardComponents(PCB.IPCB_Board board)
    {
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "");
        var values = new List<PCB.IPCB_Component>();
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                    values.Add((PCB.IPCB_Component)primitive);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return values.ToArray();
    }
    private static PCB.IPCB_ComponentBody[] GroupBodies(PCB.IPCB_Group group)
    {
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_GROUP_ITERATOR_UNAVAILABLE", "");
        var values = new List<PCB.IPCB_ComponentBody>();
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                    values.Add((PCB.IPCB_ComponentBody)primitive);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return values.ToArray();
    }
    private static int ReplicateSourcePrimitives(PCB.IPCB_LibComponent source, PCB.IPCB_Component target, PCB.IPCB_Board board)
    {
        var sourceGroup = (PCB.IPCB_Group)source;
        var targetGroup = (PCB.IPCB_Group)target;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(sourceGroup) ?? throw new ApiException(422, "PCB_GROUP_ITERATOR_UNAVAILABLE", source.GetState_Pattern());
        var count = 0;
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                    continue;
                var clone = (PCB.IPCB_Primitive)primitive.Internal_Replicate();
                PCB.IPCB_PrimitiveHelper.SetState_Board(clone, board);
                PCB.IPCB_PrimitiveHelper.SetState_Component(clone, target);
                PCB.IPCB_GroupHelper.AddPCBObject(targetGroup, clone);
                PCB.IPCB_BoardHelper.DispatchMessage(board, clone, null, 2, clone);
                count++;
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(sourceGroup, ref owned); }
        return count;
    }
    private sealed record ComponentAcquisition(PCB.IPCB_LibComponent Source, object Evidence);
    private sealed record PadSignature(string Name, int X, int Y, double Rotation, int Mode, bool Plated, int HoleSize, int HoleWidth, double HoleRotation, int DrillType, int HoleType, int TopX, int TopY, int MidX, int MidY, int BottomX, int BottomY, int TopShape, int MidShape, int BottomShape, int CornerRadius);
    private static ComponentAcquisition AcquireLibraryComponent(PCB.IPCB_ServerInterface server, PCB.IPCB_LibComponent registeredSource, string componentName, string libraryPath)
    {
        object? loaded = null;
        Exception? failure = null;
        try
        {
            loaded = server.GetType().InvokeMember("LoadCompFromLibrary", BindingFlags.Public | BindingFlags.Instance | BindingFlags.InvokeMethod, null, server, new object?[] { componentName, libraryPath });
            if (loaded is not PCB.IPCB_LibComponent loadedComponent)
                throw new InvalidCastException($"LoadCompFromLibrary returned {loaded?.GetType().FullName ?? "null"}, not IPCB_LibComponent.");
            AssertSourceIdentity(registeredSource, loadedComponent, libraryPath, componentName, "documented LoadCompFromLibrary");
            return new ComponentAcquisition(loadedComponent, new
            {
                route = "IPCB_ServerInterface.LoadCompFromLibrary",
                status = "accepted",
                component = componentName,
                library_path = libraryPath,
                pad_set_sha256 = PadSetHash(loadedComponent),
                provider_fingerprint = UpgradeGateState.Fingerprint()["content_hash"]?.GetValue<string>()
            });
        }
        catch (Exception error)
        {
            failure = error is TargetInvocationException invocation && invocation.InnerException is not null ? invocation.InnerException : error;
        }
        AssertSourceIdentity(registeredSource, registeredSource, libraryPath, componentName, "registered-library fallback");
        return new ComponentAcquisition(registeredSource, new
        {
            route = "registered IPCB_Library component + guarded Internal_Replicate fallback",
            status = "fallback",
            component = componentName,
            library_path = libraryPath,
            pad_set_sha256 = PadSetHash(registeredSource),
            documented_loader_failure = new
            {
                type = failure!.GetType().FullName,
                message = failure.Message
            },
            provider_fingerprint = UpgradeGateState.Fingerprint()["content_hash"]?.GetValue<string>(),
            retry_policy = "once per invocation/provider build; documented loader becomes authoritative immediately after exact identity and pad-set verification"
        });
    }
    private static void AssertSourceIdentity(PCB.IPCB_LibComponent expected, PCB.IPCB_LibComponent actual, string libraryPath, string componentName, string route)
    {
        var expectedPattern = expected.GetState_Pattern() ?? "";
        var actualPattern = actual.GetState_Pattern() ?? "";
        if (!actualPattern.Equals(componentName, StringComparison.Ordinal) || !actualPattern.Equals(expectedPattern, StringComparison.Ordinal) || PadSetHash(actual) != PadSetHash(expected))
            throw new ApiException(422, "LIBRARY_COMPONENT_ACQUISITION_MISMATCH", "The native library-component acquisition route did not preserve exact source identity and pad state.", new
            {
                route,
                library_path = libraryPath,
                component = componentName,
                expected_pattern = expectedPattern,
                actual_pattern = actualPattern,
                expected_pad_set_sha256 = PadSetHash(expected),
                actual_pad_set_sha256 = PadSetHash(actual)
            });
    }
    private static object AssertReplicatedComponent(PCB.IPCB_LibComponent source, PCB.IPCB_Component target, string libraryPath, string componentName)
    {
        var sourceHash = PadSetHash(source);
        var targetHash = PadSetHash((PCB.IPCB_Group)target);
        var pattern = target.GetState_Pattern() ?? "";
        var sourceLibrary = target.GetState_SourceFootprintLibrary() ?? "";
        var sourceReference = target.GetState_SourceLibReference() ?? "";
        var libraryMatches = Path.GetFullPath(sourceLibrary).Equals(Path.GetFullPath(libraryPath), StringComparison.OrdinalIgnoreCase);
        if (!pattern.Equals(componentName, StringComparison.Ordinal) || !sourceReference.Equals(componentName, StringComparison.Ordinal) || !libraryMatches || sourceHash != targetHash)
            throw new ApiException(422, "INTERNAL_REPLICATE_READBACK_MISMATCH", "Internal_Replicate failed the exact post-registration component identity/pad-set assertion.", new
            {
                component = componentName,
                expected_library_path = libraryPath,
                actual_library_path = sourceLibrary,
                expected_source_reference = componentName,
                actual_source_reference = sourceReference,
                expected_pattern = componentName,
                actual_pattern = pattern,
                source_pad_set_sha256 = sourceHash,
                target_pad_set_sha256 = targetHash
            });
        return new
        {
            status = "passed",
            component_pattern = pattern,
            source_footprint_library = sourceLibrary,
            source_lib_reference = sourceReference,
            pad_count = PadSignatures(source).Length,
            pad_set_sha256 = sourceHash,
            assertion = "exact component pattern + canonical library path + source library reference + sorted native pad signature",
            provider_fingerprint = UpgradeGateState.Fingerprint()["content_hash"]?.GetValue<string>()
        };
    }
    private static string PadSetHash(PCB.IPCB_Group group) => ProviderDocuments.Hash(JsonSerializer.SerializeToNode(PadSignatures(group), JsonOptions.Default)!);
    private static PadSignature[] PadSignatures(PCB.IPCB_Group group)
    {
        var pads = new List<PadSignature>();
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_GROUP_ITERATOR_UNAVAILABLE", "pad-set assertion");
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    continue;
                var pad = (PCB.IPCB_Pad)primitive;
                pads.Add(new PadSignature(pad.GetState_Name() ?? "", pad.GetState_XLocation(), pad.GetState_YLocation(), pad.GetState_Rotation(), (int)pad.Internal_GetState_Mode(), pad.GetState_Plated(), pad.GetState_HoleSize(), pad.GetState_HoleWidth(), pad.GetState_HoleRotation(), (int)pad.Internal_GetState_DrillType(), (int)pad.Internal_GetState_HoleType(), pad.GetState_TopXSize(), pad.GetState_TopYSize(), pad.GetState_MidXSize(), pad.GetState_MidYSize(), pad.GetState_BotXSize(), pad.GetState_BotYSize(), (int)pad.Internal_GetState_TopShape(), (int)pad.Internal_GetState_MidShape(), (int)pad.Internal_GetState_BotShape(), ((PCB.IPCB_Pad2)pad).GetState_CornerRadiusOnLayer(pad.Internal_GetState_V7Layer())));
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return pads.OrderBy(value => value.Name, StringComparer.Ordinal).ThenBy(value => value.X).ThenBy(value => value.Y).ToArray();
    }
    private static int GroupPrimitiveCount(PCB.IPCB_Group group)
    {
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_GROUP_ITERATOR_UNAVAILABLE", "");
        var count = 0;
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                count++;
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return count;
    }
    private static void RequireCalibrationCandidatePath(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        // Anchored at a work root (<work root>\\canaries\\etch-operations-*\\), like every other candidate check: a folder
        // of that name anywhere else (e.g. in a release root) is not a calibration candidate.
        var allowed = new[] { "etch-operations-ma1", "etch-operations-ma2", "etch-operations-m18" };
        // A non-default instance keeps its canaries under <work root>\\canaries\\instances\\<id>\\ (its allowed root).
        if (!allowed.Any(name => EtchPaths.HasRootSegment(full, "canaries\\" + name) || InstanceCanarySegment(full, name)))
            throw new ApiException(403, "MODEL_CALIBRATION_CANDIDATE_SCOPE_REQUIRED", "Board-carrier calibration artifacts must live under an explicit calibration candidate directory (<work root>\\canaries\\etch-operations-*).", full);
    }
    private static bool InstanceCanarySegment(string full, string name) =>
        EtchPaths.WorkRoots.Any(root =>
        {
            var prefix = root + "\\canaries\\instances\\";
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
            var rest = full[prefix.Length..];
            var cut = rest.IndexOf('\\');
            return cut > 0 && rest[(cut + 1)..].StartsWith(name + "\\", StringComparison.OrdinalIgnoreCase);
        });
    private static void CloseDocument(IClient client, string path, string code)
    {
        using var profSpan = Prof.Span("document.close");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            ForegroundLease.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, code, path);
    }

    private static object Transform(PCB.IPCB_Model model, PCB.IPCB_ComponentBody body)
    {
        model.GetState(out var rx, out var ry, out var rz, out var dz);
        var origin = PCB.IPCB_ModelHelper.GetOrigin(model);
        return new
        {
            origin_internal = new[] { origin.X, origin.Y },
            origin_mm = new[] { NativeUnits.CoordToMillimeters(origin.X), NativeUnits.CoordToMillimeters(origin.Y) },
            rotation_deg = model.GetRotation(),
            model_rotation_deg = new[] { rx, ry, rz },
            model_dz_internal = dz,
            model_dz_mm = NativeUnits.CoordToMillimeters(dz),
            standoff_height_internal = body.GetStandoffHeight(),
            standoff_height_mm = NativeUnits.CoordToMillimeters(body.GetStandoffHeight())
        };
    }
    // AD's Euler decomposition introduces about 9.4e-6 degrees of quantization
    // residue for an exact -90 degree model rotation.  Coordinates remain exact;
    // only native angle readback uses this bounded tolerance.
    private const double NativeAngleToleranceDegrees = 0.00002;
    private static bool NativeAngleNear(double actual, double expected) => Math.Abs(actual - expected) <= NativeAngleToleranceDegrees;
    private static bool PlanarFieldFoldMatches(JsonElement actual, JsonElement desired)
    {
        var wantedRotations = desired.GetProperty("model_rotation_deg");
        var actualRotations = actual.GetProperty("model_rotation_deg");
        var planar = desired.GetProperty("rotation_deg").GetDouble();
        return Math.Abs(planar) > NativeAngleToleranceDegrees && NativeAngleNear(wantedRotations[0].GetDouble(), 0) && NativeAngleNear(wantedRotations[1].GetDouble(), 0) && NativeAngleNear(wantedRotations[2].GetDouble(), 0)
            && NativeAngleNear(actual.GetProperty("rotation_deg").GetDouble(), 0) && NativeAngleNear(actualRotations[0].GetDouble(), 0) && NativeAngleNear(actualRotations[1].GetDouble(), 0) && NativeAngleNear(actualRotations[2].GetDouble(), planar)
            && actual.GetProperty("origin_internal")[0].GetInt32() == desired.GetProperty("origin_internal")[0].GetInt32() && actual.GetProperty("origin_internal")[1].GetInt32() == desired.GetProperty("origin_internal")[1].GetInt32()
            && actual.GetProperty("model_dz_internal").GetInt32() == desired.GetProperty("model_dz_internal").GetInt32() && actual.GetProperty("standoff_height_internal").GetInt32() == desired.GetProperty("standoff_height_internal").GetInt32();
    }
    private static void SetTransform(PCB.IPCB_Model model, PCB.IPCB_ComponentBody body, JsonElement value)
    {
        var origin = value.GetProperty("origin_internal");
        PCB.IPCB_ModelHelper.SetOrigin(model, new PCB.CoordPoint { X = origin[0].GetInt32(), Y = origin[1].GetInt32() });
        model.SetRotation(value.GetProperty("rotation_deg").GetDouble());
        var rotations = value.GetProperty("model_rotation_deg");
        model.SetState(rotations[0].GetDouble(), rotations[1].GetDouble(), rotations[2].GetDouble(), value.GetProperty("model_dz_internal").GetInt32());
        body.SetState_FromModel();
        body.SetStandoffHeight(value.GetProperty("standoff_height_internal").GetInt32());
    }
    private static void ValidateTransform(JsonElement value)
    {
        JsonFields.Only(value, "model transform", "origin_internal", "origin_mm", "rotation_deg", "model_rotation_deg", "model_dz_internal", "model_dz_mm", "standoff_height_internal", "standoff_height_mm");
        if (!value.TryGetProperty("origin_internal", out var origin) || origin.ValueKind != JsonValueKind.Array || origin.GetArrayLength() != 2)
            throw new ApiException(400, "MODEL_ORIGIN_INVALID", "origin_internal must be an array of two integers [x, y] in Altium internal units.");
        if (!value.TryGetProperty("model_rotation_deg", out var rotations) || rotations.ValueKind != JsonValueKind.Array || rotations.GetArrayLength() != 3)
            throw new ApiException(400, "MODEL_ROTATION_INVALID", "model_rotation_deg must be an array of three finite angles [x, y, z] in degrees.");
        foreach (var item in origin.EnumerateArray())
            item.GetInt32();
        foreach (var item in rotations.EnumerateArray())
            if (!double.IsFinite(item.GetDouble()))
                throw new ApiException(400, "MODEL_ROTATION_INVALID", "model_rotation_deg must hold three finite angles in degrees.");
        if (!double.IsFinite(value.GetProperty("rotation_deg").GetDouble()))
            throw new ApiException(400, "MODEL_ROTATION_INVALID", "rotation_deg must be a finite angle in degrees.");
        value.GetProperty("model_dz_internal").GetInt32();
        value.GetProperty("standoff_height_internal").GetInt32();
    }
    // Transforms move a STEP (generic) model. An extruded, cylinder or sphere body has no model rotation in Altium: the
    // write reads back unrotated, so it is refused before anything is written.
    private static void RequireStepModel(PCB.IPCB_Model model, string componentName, string bodyId)
    {
        var type = PCB.IPCB_ModelHelper.GetState_ModelType(model).ToString();
        if (type != "e3DModelType_Generic")
            throw new ApiException(422, "MODEL_TRANSFORM_NOT_STEP_BODY", $"{componentName} {bodyId} is a {type} body; model transforms apply to STEP bodies only.", new { component = componentName, body_unique_id = bodyId, model_type = type });
    }
    private static bool TransformMatches(JsonElement actual, JsonElement expected)
    {
        var ao = actual.GetProperty("origin_internal");
        var eo = expected.GetProperty("origin_internal");
        var ar = actual.GetProperty("model_rotation_deg");
        var er = expected.GetProperty("model_rotation_deg");
        return ao[0].GetInt32() == eo[0].GetInt32() && ao[1].GetInt32() == eo[1].GetInt32() && NativeAngleNear(actual.GetProperty("rotation_deg").GetDouble(), expected.GetProperty("rotation_deg").GetDouble()) && Enumerable.Range(0, 3).All(index => NativeAngleNear(ar[index].GetDouble(), er[index].GetDouble())) && actual.GetProperty("model_dz_internal").GetInt32() == expected.GetProperty("model_dz_internal").GetInt32() && actual.GetProperty("standoff_height_internal").GetInt32() == expected.GetProperty("standoff_height_internal").GetInt32();
    }
    private static PCB.IPCB_ComponentBody FindBody(PCB.IPCB_LibComponent component, string id)
    {
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCBLIB_PRIMITIVE_ITERATOR_UNAVAILABLE", component.GetState_Pattern());
        var matches = new List<PCB.IPCB_ComponentBody>();
        var bodyIndex = 0;
        var modelOccurrences = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                    continue;
                var body = (PCB.IPCB_ComponentBody)primitive;
                var model = PCB.IPCB_ComponentBodyHelper.GetModel(body) ?? throw new ApiException(422, "COMPONENT_BODY_MODEL_UNAVAILABLE", component.GetState_Pattern());
                var ids = BodyIds(primitive, body, model, modelOccurrences, bodyIndex);
                bodyIndex++;
                if (ids.Stable == id || ids.Legacy == id)
                    matches.Add(body);
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return matches.Count == 1 ? matches[0] : throw new ApiException(matches.Count == 0 ? 404 : 422, matches.Count == 0 ? "COMPONENT_BODY_NOT_FOUND" : "COMPONENT_BODY_ID_AMBIGUOUS", component.GetState_Pattern(), new
        {
            body_unique_id = id,
            count = matches.Count
        });
    }
    private static BodyIdentity BodyIds(PCB.IPCB_Primitive primitive, PCB.IPCB_ComponentBody body, PCB.IPCB_Model model, Dictionary<string, int> occurrences, int bodyIndex)
    {
        var native = primitive.GetState_UniqueId();
        var legacy = string.IsNullOrWhiteSpace(native) ? "name:" + body.UniqueName() : native;
        if (legacy == "name:")
            legacy = $"index:{bodyIndex:D4}";
        if (!string.IsNullOrWhiteSpace(native))
            return new(native, legacy, "native primitive unique id");
        var file = model.GetFileName() ?? "";
        if (string.IsNullOrWhiteSpace(file))
            return new($"index:{bodyIndex:D4}", legacy, "component-body ordinal; native and model identities absent");
        var key = file.Trim();
        var occurrence = occurrences.TryGetValue(key, out var count) ? count : 0;
        occurrences[key] = occurrence + 1;
        return new($"model:{Slug(Path.GetFileName(key))}:{occurrence:D4}", legacy, "model filename plus deterministic same-file occurrence; native primitive unique id absent");
    }
    private sealed record BodyIdentity(string Stable, string Legacy, string Authority);
    private static bool IsMechanical(string value, int number) => value.Equals($"eV6_Mechanical{number}", StringComparison.OrdinalIgnoreCase) || value.Equals($"Mechanical {number}", StringComparison.OrdinalIgnoreCase) || value.Equals($"Mechanical{number}", StringComparison.OrdinalIgnoreCase);
    private static double[] Union(double[]? current, double[] value) => current is null ? value : [Math.Min(current[0], value[0]), Math.Min(current[1], value[1]), Math.Max(current[2], value[2]), Math.Max(current[3], value[3])];
    private static string PathValue(JsonElement p)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(p, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBLIB_NOT_FOUND", path);
        return path;
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static string Slug(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-').ToArray();
        return new string(chars).Trim('-');
    }
    private static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            ForegroundLease.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "PCBLIB_CLOSE_FAILED", path);
    }
}
