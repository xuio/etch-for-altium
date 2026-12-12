using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class SchematicActions
{
    // Let AD derive harness-entry locations from owner geometry and side;
    // readback plus cold compile still decide whether each side persists.
    internal static object ProbePinFrame(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pin-frame probe", "path", "expected_sha256", "library_path", "library_sha256", "lib_reference", "at_internal");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(RequiredString(parameters, "path"));
        var normalized = Path.GetFullPath(path).Replace('/', '\\');
        if (!EtchPaths.HasRootSegment(normalized, "canaries") || config.IsProtectedPath(normalized))
            throw new ApiException(403, "PIN_FRAME_CANDIDATE_REQUIRED", "The transient pin-frame probe is candidate-only.", new
            {
                path = normalized
            });
        var expected = RequiredString(parameters, "expected_sha256");
        var before = HashFile(path);
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Pin-frame probe source hash changed.", new
            {
                expected,
                actual = before
            });
        var libraryPath = config.RequireAllowedPath(RequiredString(parameters, "library_path"));
        var libraryExpected = RequiredString(parameters, "library_sha256");
        var libraryActual = HashFile(libraryPath);
        if (libraryActual != libraryExpected)
            throw new ApiException(409, "LIBRARY_HASH_STALE", "Pin-frame probe library hash changed.", new
            {
                expected = libraryExpected,
                actual = libraryActual
            });
        var point = Point(parameters, "at_internal");
        var libraryReference = NativeStorageKeyPolicy.RequireSafe(RequiredString(parameters, "lib_reference"), "lib_reference");
        var document = OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var modified = document.GetModified();
        if (modified)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Pin-frame probe requires an unmodified candidate SchDoc.", new
            {
                path
            });
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var stableId = "ETCH-PIN-FRAME-PROBE-" + Guid.NewGuid().ToString("N");
        SCH.ISch_BasicContainer? created = null;
        try
        {
            var properties = JsonSerializer.SerializeToElement(new
            {
                library_path = libraryPath,
                library_sha256 = libraryActual,
                lib_reference = libraryReference,
                designator = "U?",
                at_internal = new[] { point.X, point.Y }
            }, JsonOptions.Default);
            ValidateProperties("component", properties, false);
            var index = Objects(schematic).Where(value => !string.IsNullOrWhiteSpace(value.GetState_UniqueId())).ToDictionary(value => value.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase);
            _ = ApplyOperation(client, server, schematic, new Operation("create", stableId, "component", properties), index, out _);
            created = index[stableId];
            var component = (SCH.ISch_Component)created;
            AssertPinsInsideOwnerBounds(component);
            var bounds = SCH.ISch_GraphicalObjectHelper.BoundingRectangle((SCH.ISch_GraphicalObject)component);
            var pins = ComponentChildren(component).Count(value => value.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"));
            return new
            {
                status = "passed",
                path,
                native_sha256 = before,
                library_path = libraryPath,
                library_sha256 = libraryActual,
                lib_reference = libraryReference,
                at_internal = new[] { point.X, point.Y },
                pin_count = pins,
                owner_bounds = new
                {
                    bounds.X1,
                    bounds.Y1,
                    bounds.X2,
                    bounds.Y2
                },
                assertion = "post-registration MoveToXY pins lie inside native owner bounds"
            };
        }
        finally
        {
            created ??= Objects(schematic).FirstOrDefault(value => string.Equals(value.GetState_UniqueId(), stableId, StringComparison.OrdinalIgnoreCase));
            if (created is not null)
                schematic.UnRegisterSchObjectFromContainer(created);
            schematic.GraphicallyInvalidate();
            document.SetModified(modified);
            var after = HashFile(path);
            if (after != before)
                throw new ApiException(500, "PIN_FRAME_PROBE_MUTATED_NATIVE_FILE", "Transient pin-frame probe changed the candidate SchDoc bytes.", new
                {
                    before,
                    after
                });
        }
    }

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.inspect params", "path", "include_primitives", "include_native_parameters", "page_offset", "page_limit", "artifact_path", "max_primitives");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", "schematic.inspect requires string params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString() ?? "");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "UNSUPPORTED_SCHEMATIC_KIND", path);
        var include = JsonFields.Bool(parameters, "include_primitives", false);
        var includeNative = JsonFields.Bool(parameters, "include_native_parameters", false);
        if (includeNative && !EtchPaths.HasRootSegment(Path.GetFullPath(path), "canaries"))
            throw new ApiException(403, "NATIVE_PARAMETERS_CANDIDATE_REQUIRED", "Native parameter export is restricted to candidate canaries.");
        if (parameters.TryGetProperty("max_primitives", out _))
            throw new ApiException(400, "INSPECTION_PARAMETER_RENAMED", "Use page_limit instead of max_primitives.");
        var page = InspectionArtifacts.Page(parameters, 1000, 5000);
        var document = OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        // INSPECT-DIRTY: name the first primitive and getter step after which Altium's modified flag became set, so
        // a mutation error points at the native read that dirtied the sheet (evidence only; never clears the flag).
        var probe = guard.InitiallyModified ? null : new ModifiedFlagProbe(document.GetModified, guard.Note);
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
            var counts = new Dictionary<int, int>();
            var primitives = new List<object>();
            var total = 0;
            try
            {
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var id = value.Internal_GetState_ObjectId();
                    counts[id] = counts.GetValueOrDefault(id) + 1;
                    total++;
                    var index = total - 1;
                    probe?.Check(index, id, "iterate");
                    if (include && total > page.Offset && primitives.Count < page.Limit)
                        primitives.Add(PrimitiveDetail(value, includeNative, probe is null ? null : step => probe.Check(index, id, step)));
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
            var result = new
            {
                path,
                sha256 = HashFile(path),
                document_modified_before_inspection = guard.InitiallyModified,
                primitive_count = total,
                primitive_counts = counts.OrderBy(pair => pair.Key).Select(pair => new { object_id = pair.Key, count = pair.Value }).ToArray(),
                primitive_details_included = include,
                primitive_page = include ? new
                {
                    offset = page.Offset,
                    limit = page.Limit,
                    returned = primitives.Count,
                    total,
                    next_offset = page.Offset + primitives.Count < total ? page.Offset + primitives.Count : (int?)null
                } : null,
                primitives,
                authority = "ISch_Document typed container iteration"
            };
            return InspectionArtifacts.Complete(parameters, guard.Seal(result));
        }
    }

    // Every primitive of one sheet, page by page (see PrimitiveCensus); a sheet with more rows than
    // one inspection page is no longer an incomplete census.
    internal static PrimitiveCensus.Outcome InspectAllPrimitives(IClient client, string path) =>
        PrimitiveCensus.Collect((offset, limit) => JsonSerializer.SerializeToNode(Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path,
            include_primitives = true,
            page_offset = offset,
            page_limit = limit
        }, JsonOptions.Default)), JsonOptions.Default)?.AsObject());

    internal static object Plan(IClient client, JsonElement parameters)
    {
        var request = Parse(parameters);
        PreflightComponentLibraries(request);
        var actual = HashFile(request.Path);
        if (!FileSha256.Matches(request.ExpectedSha256, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Schematic changed after inspection.", new
            {
                expected = request.ExpectedSha256,
                actual
            });
        var states = request.Compare ? CompareOperations(client, request) : null;
        var operations = request.Operations.Select((operation, index) => new
        {
            index,
            operation.Action,
            operation.StableId,
            operation.Kind,
            destructive = operation.Action == "delete",
            state = states?[index]
        }).ToArray();
        return new
        {
            status = "planned",
            path = request.Path,
            native_sha256 = actual,
            operation_count = operations.Length,
            operations,
            compared = request.Compare,
            pending_operation_count = states?.Count(state => state != "noop"),
            converged = states is null ? (bool?)null : SchematicDirectivePlan.Converged(states),
            preserves_unmanaged_resources = true,
            requires_expected_sha256 = true,
            authority = "hash-bound managed SchDoc stable-ID plan"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        var request = Parse(parameters);
        if (request.Compare)
            throw new ApiException(400, "COMPARE_IS_PLAN_ONLY", "compare is a schematic.plan option; apply always writes the planned operations.");
        PreflightComponentLibraries(request);
        var actual = HashFile(request.Path);
        if (!FileSha256.Matches(request.ExpectedSha256, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Schematic changed after inspection.", new
            {
                expected = request.ExpectedSha256,
                actual
            });
        if (request.Operations.Any(operation => operation.Action == "delete") && !request.AllowDelete)
            throw new ApiException(409, "DELETE_NOT_CONFIRMED", "Delete operations require allow_delete=true.");
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, request.Path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexistingDocument = IClientHelper.GetDocumentByPath(client, request.Path);
        if (preexistingDocument is not null && preexistingDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified SchDoc.", new
            {
                path = request.Path
            });
        var backupRoot = Path.Combine(Path.GetDirectoryName(request.Path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(request.Path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(request.Path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(request.Path, backup); }
        var applied = new List<object>();
        var phase = "open";
        try
        {
            var openDocument = IClientHelper.GetDocumentByPath(client, request.Path);
            var document = openDocument ?? IClientHelper.OpenDocument(client, "SCH", request.Path)
                ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", request.Path);
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, request.Path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", request.Path);
            phase = "index-existing";
            var byStableId = Objects(schematic).Where(value => !string.IsNullOrWhiteSpace(value.GetState_UniqueId())).ToDictionary(value => value.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase);
            phase = "apply-operations";
            var effectiveOperations = new List<Operation>();
            foreach (var operation in request.Operations)
            {
                applied.Add(ApplyOperation(client, server, schematic, operation, byStableId, out var effective));
                effectiveOperations.Add(effective);
            }
            // The readback checks what was written: a component update carries its kept (merged) fields.
            request = request with { Operations = [.. effectiveOperations] };
            phase = "set-modified";
            document.SetModified(true);
            phase = "save";
            SchDocSave.Commit(document, request.Path);
            phase = "close";
            ClosePath(client, request.Path);
            phase = "reopen";
            var reopened = IClientHelper.OpenDocument(client, "SCH", request.Path) ?? throw new ApiException(500, "SCHDOC_REOPEN_FAILED", request.Path);
            phase = "inspect-readback";
            var readbackCensus = InspectAllPrimitives(client, request.Path);
            if (!readbackCensus.Complete)
                throw new ApiException(500, "SCHDOC_READBACK_INCOMPLETE", "The saved sheet could not be read back as one complete primitive census.", new
                {
                    path = request.Path,
                    total = readbackCensus.Total,
                    captured = readbackCensus.Captured,
                    reason = readbackCensus.Reason
                });
            using var readbackJson = JsonDocument.Parse(readbackCensus.Primitives!.ToJsonString());
            var readbackPrimitives = readbackJson.RootElement.EnumerateArray().Select(value => value.Clone()).ToArray();
            var byId = readbackPrimitives.Where(value => !string.IsNullOrWhiteSpace(value.GetProperty("unique_id").GetString())).ToDictionary(value => value.GetProperty("unique_id").GetString()!, StringComparer.OrdinalIgnoreCase);
            var matchedReadback = new List<JsonElement>();
            // B8: collect every mismatch, then fail once naming each id and what the reopened sheet holds there.
            var mismatches = new List<SchematicReadbackReportCore.Mismatch>();
            (Operation Operation, object? Actual)? firstMismatch = null;
            phase = "validate-readback";
            foreach (var operation in request.Operations)
            {
                var foundById = byId.TryGetValue(operation.StableId, out var primitive);
                // AD26 persists eNoERC geometry but clears its caller-supplied
                // UniqueId on save. Resolve this native exception by its only
                // durable semantic identity: primitive kind + exact location.
                if (primitive.ValueKind == JsonValueKind.Undefined && operation.Action != "delete" && operation.Kind is "no-connect" or "no_erc")
                    primitive = FindNoErcAt(readbackPrimitives, operation.Properties);
                object? actualPrimitive = primitive.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(primitive.GetRawText());
                bool valid;
                try
                {
                    valid = operation.Action == "delete" ? primitive.ValueKind == JsonValueKind.Undefined : primitive.ValueKind != JsonValueKind.Undefined && SchematicPrimitiveMatches(operation, primitive);
                }
                catch (Exception error) { throw new ApiException(422, "SCHEMATIC_READBACK_UNREADABLE", operation.StableId, new { operation, actual = actualPrimitive, error_type = error.GetType().Name, error = error.Message }); }
                if (!valid)
                {
                    firstMismatch ??= (operation, actualPrimitive);
                    mismatches.Add(new SchematicReadbackReportCore.Mismatch(operation.StableId, operation.Kind, operation.Action,
                        operation.Properties.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse(operation.Properties.GetRawText()),
                        foundById ? JsonNode.Parse(primitive.GetRawText()) : null));
                    continue;
                }
                if (operation.Action != "delete")
                    matchedReadback.Add(primitive.Clone());
            }
            if (firstMismatch is { } first)
            {
                var report = SchematicReadbackReportCore.Report(mismatches, readbackPrimitives.Select(value => JsonNode.Parse(value.GetRawText())).ToList());
                throw new ApiException(422, "SCHEMATIC_READBACK_MISMATCH",
                    mismatches.Count == 1 ? first.Operation.StableId : $"{first.Operation.StableId} (+{mismatches.Count - 1} more)", new
                    {
                        operation = first.Operation,
                        actual = first.Actual,
                        mismatch_count = report["mismatch_count"],
                        mismatches = report["mismatches"],
                        mismatches_omitted = report["mismatches_omitted"]
                    });
            }
            var focusedReadback = matchedReadback.ToArray();
            return new
            {
                status = "applied",
                path = request.Path,
                backup,
                input_sha256 = actual,
                output_sha256 = HashFile(request.Path),
                output_content_sha256 = SchDocContentHash.TrySha256(request.Path),
                applied,
                readback = new
                {
                    path = request.Path,
                    primitive_count = readbackPrimitives.Length,
                    matched_count = focusedReadback.Length,
                    primitives = focusedReadback
                },
                preserves_unmanaged_resources = true,
                authority = "AD26 typed SchObjectFactory/register transaction plus safe-save/close/reopen/read-back"
            };
        }
        catch (Exception applyError)
        {
            var reloaded = false;
            var verified = false;
            try
            {
                ClosePath(client, request.Path);
                File.Copy(backup, request.Path, true);
                var restored = HashFile(request.Path);
                if (!restored.Equals(actual, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                reloaded = priorDoc.ReloadRestored(client);   // DIRTYFIX1/DIRTYFIX2: SCH memory = restored file; closed case discards the held copy
                priorDoc.Settle(client);
                verified = priorDoc.RollbackVerified(client, reloaded);   // DIRTYFIX2 (DIRTYFIXLIVE1: reply lacked it)
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Schematic apply failed and rollback could not be verified.",
                    new
                    {
                        backup,
                        apply_error = applyError.Message,
                        rollback_error = rollbackError.Message
                    });
            }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(verified, backup);   // LINKSBAK2 (CLOSEAUDIT6D pattern)
            throw new ApiException(422, "SCHEMATIC_APPLY_ROLLED_BACK", "Schematic apply failed; the original file was restored.",
                new
                { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                    phase,
                    backup,
                    error = applyError.Message,
                    apply_code = (applyError as ApiException)?.Code,
                    apply_details = (applyError as ApiException)?.Details,
                    reloaded,
                    rollback_verified = verified,
                    rollback_diag = priorDoc.RollbackDiag(client)
                });
        }
    }

    // Re-plan against the open sheet: each operation is noop (already in place), pending,
    // conflict (create over a different object) or missing (update of an absent object).
    private static string[] CompareOperations(IClient client, Request request)
    {
        var head = JsonSerializer.SerializeToNode(Inspect(client, JsonSerializer.SerializeToElement(new { path = request.Path }, JsonOptions.Default)), JsonOptions.Default)?.AsObject()
            ?? throw new ApiException(422, "SCHEMATIC_INSPECTION_UNAVAILABLE", request.Path);
        SchematicDirectivePlan.CompareGate(head["document_modified_before_inspection"]?.GetValue<bool>() ?? true, head["sha256"]?.GetValue<string>() ?? "", request.ExpectedSha256);
        var census = InspectAllPrimitives(client, request.Path);
        SchematicDirectivePlan.CompareGate(false, HashFile(request.Path), request.ExpectedSha256);
        if (!census.Complete)
            throw new ApiException(422, "SCHEMATIC_CENSUS_INCOMPLETE", census.Reason ?? request.Path);
        using var json = JsonDocument.Parse(census.Primitives!.ToJsonString());
        var primitives = json.RootElement.EnumerateArray().Select(value => value.Clone()).ToArray();
        var byId = primitives.Where(value => !string.IsNullOrWhiteSpace(value.GetProperty("unique_id").GetString()))
            .GroupBy(value => value.GetProperty("unique_id").GetString()!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        return request.Operations.Select(operation =>
        {
            byId.TryGetValue(operation.StableId, out var primitive);
            if (primitive.ValueKind == JsonValueKind.Undefined && operation.Action != "delete" && operation.Kind is "no-connect" or "no_erc")
                primitive = FindNoErcAt(primitives, operation.Properties);
            var exists = primitive.ValueKind != JsonValueKind.Undefined;
            var matches = exists && operation.Action != "delete" && SchematicPrimitiveMatches(operation, primitive);
            return SchematicDirectivePlan.OperationState(operation.Action, exists, matches);
        }).ToArray();
    }

    private static void PreflightComponentLibraries(Request request)
    {
        var bindings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        // An update that names no library re-copies the placed part itself (SchematicComponentUpdate.FromLibrary).
        foreach (var operation in request.Operations.Where(operation => operation.Kind == "component" && operation.Action != "delete" && operation.Properties.TryGetProperty("library_path", out _)))
        {
            var path = ServerConfig.Load().RequireAllowedPath(RequiredString(operation.Properties, "library_path"));
            var expected = operation.Properties.TryGetProperty("library_sha256", out _) ? RequiredString(operation.Properties, "library_sha256") : null;
            if (bindings.TryGetValue(path, out var existing) && existing is not null && expected is not null && !FileSha256.Matches(expected, existing))
                throw new ApiException(400, "CONFLICTING_LIBRARY_SHA256", "One schematic transaction carries conflicting hashes for the same SchLib.", new
                {
                    path,
                    first = existing,
                    second = expected
                });
            if (!bindings.ContainsKey(path) || bindings[path] is null)
                bindings[path] = expected;
        }
        foreach (var binding in bindings.Where(pair => pair.Value is not null))
        {
            var path = binding.Key;
            var expected = binding.Value!;
            if (expected.Length != 64 || expected.Any(character => !Uri.IsHexDigit(character)) || expected.Any(char.IsUpper))
                throw new ApiException(400, "INVALID_LIBRARY_SHA256", "library_sha256 must be 64 lowercase hexadecimal characters.", new
                {
                    path,
                    expected
                });
            using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(FileSha256.Bare(expected)), Encoding.ASCII.GetBytes(FileSha256.Bare(actual))))
                throw new ApiException(409, "LIBRARY_HASH_STALE", "SchLib bytes changed after the sheet plan was bound.", new
                {
                    path,
                    expected,
                    actual
                });
        }
    }

    private static object ApplyOperation(IClient client, SCH.ISch_ServerInterface server, SCH.ISch_Document schematic, Operation operation, Dictionary<string, SCH.ISch_BasicContainer> byStableId, out Operation effective)
    {
        effective = operation;
        byStableId.TryGetValue(operation.StableId, out var existing);
        SCH.ISch_Component? selfCopy = null;
        SCH.ISch_Component? placedComponent = null;
        HarnessTypeLabelPlan.Kept? keptLabel = null;
        if (operation.Action == "create" && existing is not null)
            throw new ApiException(409, "RESOURCE_EXISTS", operation.StableId);
        if (operation.Action is "update" or "delete")
        {
            if (existing is null)
                throw new ApiException(404, "RESOURCE_NOT_FOUND", operation.StableId);
            if (existing.Internal_GetState_ObjectId() != (int)ObjectId(operation.Kind))
                throw new ApiException(409, "RESOURCE_KIND_MISMATCH", operation.StableId, new
                {
                    requested = operation.Kind,
                    actual_object_id = existing.Internal_GetState_ObjectId()
                });
            if (operation.Action == "update" && operation.Kind == "component")
            {
                // APPLY-KEEPLOC: every field the update does not name keeps its placed value (location, rotation,
                // mirror, designator/comment and their text offsets). Without library_path/lib_reference the placed
                // part is re-copied from itself, so its parameters and model links stay as they are.
                placedComponent = (SCH.ISch_Component)existing;
                operation = operation with { Properties = SchematicComponentUpdate.Merge(operation.Properties, PlacedComponent(placedComponent)) };
                effective = operation;
                if (!SchematicComponentUpdate.FromLibrary(operation.Properties))
                    selfCopy = SCH.ISch_BasicContainerHelper.Replicate(existing) as SCH.ISch_Component ?? throw new ApiException(422, "SCHEMATIC_COMPONENT_CREATE_FAILED", operation.StableId);
            }
            if (operation.Action == "update" && operation.Kind == "harness-connector")
            {
                // HARNESS-TYPE-LOC1: the update replaces the connector (entries are added once, on the new
                // owner); it keeps the placed connector location when it names none and the type label's
                // offset from the connector (HarnessTypeLabelPlan).
                var placedAt = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)existing);
                var placedLabel = ((SCHInterfaces.ISchHarnessConnector)existing).GetState_HarnessConnectorType();
                var placedLabelAt = placedLabel.GetState_Location();
                keptLabel = new HarnessTypeLabelPlan.Kept(placedAt.X, placedAt.Y, placedLabelAt.X, placedLabelAt.Y, placedLabel.GetState_Autoposition());
                operation = operation with { Properties = HarnessTypeLabelPlan.WithLocation(operation.Properties, placedAt.X, placedAt.Y) };
                effective = operation;
            }
            schematic.UnRegisterSchObjectFromContainer(existing);
            byStableId.Remove(operation.StableId);
            if (operation.Action == "delete")
                return new
                {
                    operation.Action,
                    operation.StableId,
                    operation.Kind
                };
        }
        var objectId = ObjectId(operation.Kind);
        SCH.ISch_BasicContainer primitive;
        SCH.ISch_Component? sourceComponent = null;
        if (selfCopy is not null)
        {
            primitive = selfCopy;
            sourceComponent = placedComponent;
        }
        else if (operation.Kind == "component")
        {
            var step = "resolve-library";
            try
            {
                var libraryPath = ServerConfig.Load().RequireAllowedPath(RequiredString(operation.Properties, "library_path"));
                var libraryReference = NativeStorageKeyPolicy.RequireSafe(RequiredString(operation.Properties, "lib_reference"), "lib_reference");
                step = "open-library";
                _ = IClientHelper.GetDocumentByPath(client, libraryPath) ?? IClientHelper.OpenDocument(client, "SCHLIB", libraryPath) ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", libraryPath);
                step = "get-library";
                var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, libraryPath) as SCH.ISch_Lib ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", libraryPath);
                step = "get-source-component";
                var source = SCH.ISch_LibHelper.GetState_SchComponentByLibRef(library, libraryReference) ?? throw new ApiException(404, "SCHLIB_COMPONENT_NOT_FOUND", libraryReference);
                sourceComponent = source;
                step = "replicate-component";
                // A factory copy stamped Location without translating
                // children, so R1's body stayed on the D1 frame. Replicate
                // keeps the library parent/child frame; MoveToXY after
                // register is what actually places the graphics.
                var component = SCH.ISch_BasicContainerHelper.Replicate((SCH.ISch_BasicContainer)source) as SCH.ISch_Component ?? throw new ApiException(422, "SCHEMATIC_COMPONENT_CREATE_FAILED", operation.StableId);
                primitive = component;
            }
            catch (Exception error) { throw new ApiException(422, "SCHEMATIC_COMPONENT_COPY_FAILED", operation.StableId, new { step, error = error.Message, error_type = error.GetType().FullName, hresult = error.HResult }); }
        }
        else
            primitive = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, objectId, AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) ?? throw new ApiException(422, "SCHEMATIC_PRIMITIVE_CREATE_FAILED", operation.Kind);
        var finalizeStep = "set-unique-id";
        SCH.ISch_BasicContainer? created;
        try
        {
            primitive.SetState_UniqueId(operation.StableId);
            finalizeStep = "apply-properties";
            ApplyProperties(primitive, operation.Kind, operation.Properties);
            finalizeStep = "register";
            schematic.RegisterSchObjectInContainer(primitive);
            if (operation.Kind == "component" && sourceComponent is not null)
            {
                // RegisterSchObjectInContainer can retain the replicated owner
                // while dropping its ordinary SchLib children.  Rehydrate the
                // native child set before any transform; the designator and
                // Comment parameter are owner-attached fields that AD creates
                // itself and must not be duplicated.
                finalizeStep = "verify-component-children";
                var expectedPins = ComponentChildCount(sourceComponent, true);
                var actualPins = ComponentChildCount((SCH.ISch_Component)primitive, true);
                if (!ComponentSymbolChildrenPresent(sourceComponent, (SCH.ISch_Component)primitive))
                {
                    finalizeStep = "rehydrate-component-children";
                    ReplicateMissingSymbolChildren(sourceComponent, (SCH.ISch_Component)primitive);
                    actualPins = ComponentChildCount((SCH.ISch_Component)primitive, true);
                }
                if (actualPins != expectedPins)
                    throw new ApiException(422, "SCHEMATIC_COMPONENT_PIN_COPY_MISMATCH", operation.StableId, new
                    {
                        expected = expectedPins,
                        actual = actualPins
                    });
            }
            // AD assigns/rebuilds identity when an eNoERC enters the document
            // container.  Reassert the managed ID after registration so the
            // marker remains addressable after save/reopen, as we already do
            // for ownership-sensitive SchLib primitives.
            if (operation.Kind is "no-connect" or "no_erc")
                primitive.SetState_UniqueId(operation.StableId);
            finalizeStep = "finalize";
            if (operation.Kind == "harness-connector")
            {
                FinalizeHarness((SCH.ISch_HarnessConnector)primitive, operation.Properties);
                PlaceHarnessTypeLabel((SCH.ISch_HarnessConnector)primitive, operation.Properties, keptLabel);
            }
            if (operation.Kind == "port")
                RefreshPortAutoSize((SCH.ISch_Port)primitive, schematic);
            // A create names at_internal (FIELD_REQUIRED); an update carries the kept location (Merge).
            if (operation.Kind == "component" && sourceComponent is not null)
            {
                var at = operation.Properties.GetProperty("at_internal");
                // AD26 rebuilds a replicated component's child transform cache
                // when it is registered. Applying mirror before registration
                // leaves GetState_IsMirrored=true on the owner while its pins
                // retain their unmirrored locations. Apply both transforms only
                // after registration, then MoveToXY translates the transformed
                // parent/child frame as one native object.
                finalizeStep = "transform-component";
                ApplyComponentTransform((SCH.ISch_Component)primitive, operation.Properties);
                finalizeStep = "move-component";
                var point = Point(at, 0);
                ((SCHInterfaces.ISchComponent)primitive).MoveToXY(point.X, point.Y);
                finalizeStep = "assert-component-pin-frame";
                AssertPinsInsideOwnerBounds((SCH.ISch_Component)primitive);
                finalizeStep = "finalize-component-text";
                FinalizeComponent((SCH.ISch_Component)primitive, operation.Properties, point);
                schematic.GraphicallyInvalidate();
            }
            finalizeStep = "register-readback";
            created = primitive;
            if (created is null || created.Internal_GetState_ObjectId() != (int)objectId)
                throw new ApiException(422, "SCHEMATIC_REGISTER_READBACK_MISMATCH", operation.StableId);
            byStableId[operation.StableId] = created;
        }
        catch (Exception error) when (operation.Kind == "component") { throw new ApiException(422, "SCHEMATIC_COMPONENT_FINALIZE_FAILED", operation.StableId, new { step = finalizeStep, error = error.Message, error_type = error.GetType().FullName, hresult = error.HResult }); }
        return new
        {
            operation.Action,
            operation.StableId,
            operation.Kind,
            object_id = (int)objectId
        };
    }

    private static void FinalizeHarness(SCH.ISch_HarnessConnector harness, JsonElement properties)
    {
        var typed = (SCHInterfaces.ISchHarnessConnector)harness;
        typed.SetState_HarnessType(RequiredString(properties, "name"));
        var specs = RequiredArray(properties, "entries").ToDictionary(value => RequiredString(value, "stable_id"), StringComparer.Ordinal);
        var group = (SCH.ISch_RectangularGroup)harness;
        typed.SetState_Side((Rt_Schematic.TLeftRightSide)HarnessExitSide(properties));
        group.SetState_XSize(Int(properties, "width_internal", 1000));
        group.SetState_YSize(Int(properties, "height_internal", 1000));
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(harness) ?? throw new ApiException(422, "HARNESS_ITERATOR_UNAVAILABLE", harness.GetState_UniqueId());
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eHarnessEntry"))
                    continue;
                var entry = (SCH.ISch_HarnessEntry)child;
                if (!specs.TryGetValue(entry.GetState_UniqueId(), out var item))
                    throw new ApiException(422, "HARNESS_ENTRY_OWNERSHIP_MISMATCH", entry.GetState_UniqueId());
                var side = Int(item, "side", 0);
                var distance = Int(item, "distance_from_top_internal", 0);
                entry.SetState_Name(RequiredString(item, "name"));
                entry.SetState_Side(side);
                entry.SetState_DistanceFromTop(distance);
                ((SCHInterfaces.ISchHarnessEntry)entry).SetLocationFromSideAndDistanceFromTop((SCHInterfaces.IRectangularEntryContainer)harness);
                if (item.TryGetProperty("text_color", out _))
                    entry.SetState_TextColor(Int(item, "text_color", 0));
                if (item.TryGetProperty("override_display", out _))
                    entry.SetState_OverrideDisplayString(RequiredString(item, "override_display"));
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(harness, ref owned); }
        // AD26's factory seeds PRIMARYCONNECTIONPOSITION to 1 mm even after
        // resizing the connector to 6 mm. That leaves the signal-harness
        // contact inside the body rather than at its visible tip; compilation
        // then gives entry wires temporary NetR* names. Set the native contact
        // coordinate after registration, when the owner layout is final.
        typed.SetState_PrimaryConnectionPosition(PrimaryConnectionPosition(properties));
    }

    /// <summary>HARNESS-TYPE-LOC1: place the type label through its own native interface after the
    /// connector layout is final (the factory leaves it at the sheet origin).</summary>
    private static void PlaceHarnessTypeLabel(SCH.ISch_HarnessConnector harness, JsonElement properties, HarnessTypeLabelPlan.Kept? kept)
    {
        var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)harness);
        (int X, int Y)? explicitAt = null;
        if (properties.TryGetProperty("type_label_at_internal", out _))
        {
            var point = Point(properties, "type_label_at_internal");
            explicitAt = (point.X, point.Y);
        }
        var placement = HarnessTypeLabelPlan.Resolve(at.X, at.Y, explicitAt, kept);
        var label = ((SCHInterfaces.ISchHarnessConnector)harness).GetState_HarnessConnectorType();
        label.SetState_Autoposition(placement.Autoposition);
        label.SetState_Location(new rt_basic.TLocation { X = placement.X, Y = placement.Y });
        label.GraphicallyInvalidate();
    }

    /// <summary>The connector's own native side: the edge the harness leaves from, opposite its entries
    /// (live AD 26.12: a connector set to side 0 lays its entries out on side 1). 0/1 and 2/3 are opposites.</summary>
    private static int HarnessExitSide(JsonElement properties) => ConnectorSide(properties) ^ 1;

    /// <summary>The one entry side of a connector (TLeftRightSide: 0 left, 1 right, 2 top, 3 bottom).</summary>
    private static int ConnectorSide(JsonElement properties)
    {
        var sides = RequiredArray(properties, "entries").Select(entry => Int(entry, "side", 0)).Distinct().ToArray();
        if (sides.Length > 1)
            throw new ApiException(400, "MIXED_HARNESS_ENTRY_SIDES", "One connector must have one entry side.");
        var side = sides.Length == 0 ? 0 : sides[0];
        if (side is < 0 or > 3)
            throw new ApiException(400, "INVALID_HARNESS_ENTRY_SIDE", "Entry side must be 0 (left), 1 (right), 2 (top) or 3 (bottom).", new { side });
        return side;
    }

    private static int PrimaryConnectionPosition(JsonElement properties)
    {
        // The primary contact sits on the exit edge opposite the entries and AD measures it along that edge:
        // along the height for left/right entries, along the width for top/bottom entries (live AD 26.12,
        // BENCH1 B4: position 3800000 on a left-entry connector put the tip 380 mil below its top edge).
        // By default it sits mid-edge, where a book starts its signal harness.
        var side = ConnectorSide(properties);
        var span = side < 2 ? Int(properties, "height_internal", 0) : Int(properties, "width_internal", 0);
        var derived = span / 2;
        var position = Int(properties, "primary_connection_position_internal", derived);
        if (position < 0 || position > span)
            throw new ApiException(400, "INVALID_HARNESS_PRIMARY_CONNECTION_POSITION", "Primary contact must lie on the connector's edge opposite the entries.", new { side, span });
        return position;
    }

    private static void ApplyPort(SCH.ISch_Port port, JsonElement properties)
    {
        var name = RequiredString(properties, "name");
        var (autoSize, width, height) = PortGeometry(properties);
        // AutoSize only computes after the name is set *with the flag already
        // on*. Stamping Width/Height after that freezes the 1 mm seed and is
        // why STAGING shipped crushed. When auto_size is on, Altium owns size.
        port.SetState_AutoSize(autoSize);
        port.SetState_Name(name);
        if (properties.TryGetProperty("harness_type", out _))
            SetHarnessType(port, RequiredString(properties, "harness_type"));
        if (properties.TryGetProperty("io_type_name", out _))
            SCH.ISch_PortHelper.SetState_IOType(port, (SCH.TPortIO)(RequiredString(properties, "io_type_name") switch
            {
                "output" => 1,
                "input" => 2,
                "bidirectional" => 3,
                _ => 0
            }));
        if (properties.TryGetProperty("side", out _))
            SCH.ISch_PortHelper.SetState_Alignment(port, (SCH.THorizontalAlign)(RequiredString(properties, "side") == "right" ? 2 : 0));
        if (autoSize)
            return;
        port.SetState_Width(width);
        port.SetState_Height(height);
    }

    // Plan, apply and readback resolve port size through one rule (SchematicDirectivePlan.PortGeometry).
    private static (bool autoSize, int width, int height) PortGeometry(JsonElement properties) =>
        SchematicDirectivePlan.PortGeometry(
            properties.TryGetProperty("auto_size", out _) ? JsonFields.Bool(properties, "auto_size", true) : null,
            properties.TryGetProperty("width_internal", out _) ? JsonFields.Int(properties, "width_internal") : null,
            properties.TryGetProperty("height_internal", out _) ? JsonFields.Int(properties, "height_internal") : null);

    private static void SetHarnessType(object primitive, string harnessType)
    {
        // This is an optional authoring field. An AD object that does not
        // implement the typed holder must fail before a guessed serialization
        // path can silently lose the contract.
        if (primitive is not SCH.IHarnessTypeHolder holder)
            throw new ApiException(409, "HARNESS_TYPE_SETTER_UNAVAILABLE", primitive.GetType().FullName ?? "unknown");
        holder.SetState_HarnessType(harnessType);
        holder.SetState_HarnessTypeInferred(false);
    }

    private static string? ReadHarnessType(object primitive) => (primitive as SCH.IHarnessTypeHolder)?.GetState_HarnessType();

    private static void RefreshPortAutoSize(SCH.ISch_Port port, SCH.ISch_Document schematic)
    {
        if (!port.GetState_AutoSize())
            return;
        var name = port.GetState_Name();
        port.SetState_Name(name);
        schematic.GraphicallyInvalidate();
    }

    private static void ApplyProperties(SCH.ISch_BasicContainer primitive, string kind, JsonElement properties)
    {
        if (kind == "signal-harness")
        {
            if (primitive is not SCHInterfaces.IGraphicalObject signalGraphical)
                throw new ApiException(409, "SIGNAL_HARNESS_GRAPHICAL_INTERFACE_UNAVAILABLE", "Native signal harness lacks the typed SCHInterfaces graphical interface.");
            if (properties.TryGetProperty("color", out _))
                signalGraphical.SetState_Color(unchecked((uint)JsonFields.Int(properties, "color")));
            if (properties.TryGetProperty("area_color", out _))
                signalGraphical.SetState_AreaColor(unchecked((uint)JsonFields.Int(properties, "area_color")));
        }
        else
        {
            var graphical = (SCH.ISch_GraphicalObject)primitive;
            // Components use MoveToXY after register. SetState_Location alone
            // updates the owner field and leaves children at the library origin.
            if (kind != "component" && properties.TryGetProperty("at_internal", out var at))
                graphical.SetState_Location(Point(at, 0));
            if (properties.TryGetProperty("color", out _))
                graphical.SetState_Color(JsonFields.Int(properties, "color"));
            if (properties.TryGetProperty("area_color", out _))
                graphical.SetState_AreaColor(JsonFields.Int(properties, "area_color"));
        }
        switch (kind)
        {
            case "wire":
            case "bus":
                var polygon = (SCH.ISch_Polygon)primitive;
                var vertices = RequiredArray(properties, "vertices_internal");
                if (vertices.Length < 2)
                    throw new ApiException(400, "VERTICES_REQUIRED", kind);
                polygon.SetState_VerticesCount(vertices.Length);
                for (var index = 0; index < vertices.Length; index++)
                    polygon.SetState_Vertex(index + 1, Point(vertices[index], 0));
                if (properties.TryGetProperty("line_width", out _))
                    polygon.SetState_LineWidth(Int(properties, "line_width", 0));
                break;
            case "line":
            case "bus-entry":
                var line = (SCH.ISch_Line)primitive;
                line.SetState_Corner(Point(properties, "corner_internal"));
                if (properties.TryGetProperty("line_width", out _))
                    line.SetState_LineWidth(Int(properties, "line_width", 0));
                break;
            case "rectangle":
            case "text":
            case "note":
            case "compile-mask":
            case "image":
                var rectangle = (SCH.ISch_Rectangle)primitive;
                rectangle.SetState_Corner(Point(properties, "corner_internal"));
                if (properties.TryGetProperty("line_width", out _))
                    rectangle.SetState_LineWidth(Int(properties, "line_width", 0));
                if (kind == "compile-mask")
                {
                    ((SCH.ISch_CollapsibleRectangle)primitive).SetState_Collapsed(WrittenBool(properties, kind, "collapsed"));
                    break;
                }
                if (kind != "note")
                {
                    // Altium always draws notes filled; their fill is not an input.
                    rectangle.SetState_IsSolid(WrittenBool(properties, kind, "solid"));
                    rectangle.SetState_Transparent(WrittenBool(properties, kind, "transparent"));
                }
                if (kind is "text" or "note")
                {
                    primitive.SetState_Text(RequiredString(properties, "text"));
                    var frame = (SCH.ISch_TextFrame)primitive;
                    frame.SetState_WordWrap(WrittenBool(properties, kind, "word_wrap"));
                    frame.SetState_ShowBorder(WrittenBool(properties, kind, "show_border"));
                    frame.SetState_ClipToRect(WrittenBool(properties, kind, "clip_to_rect"));
                    if (properties.TryGetProperty("alignment", out _))
                        SCH.ISch_TextFrameHelper.SetState_Alignment(frame, NativeAlignment(RequiredString(properties, "alignment")));
                    if (properties.TryGetProperty("text_margin_internal", out _))
                        frame.SetState_TextMargin(JsonFields.Int(properties, "text_margin_internal"));
                    if (kind == "note")
                    {
                        var note = (SCH.ISch_Note)primitive;
                        note.SetState_Author(JsonFields.String(properties, "author", "") ?? "");
                        note.SetState_Collapsed(WrittenBool(properties, kind, "collapsed"));
                    }
                }
                else if (kind == "image")
                {
                    var image = (SCH.ISch_Image)primitive;
                    var path = ServerConfig.Load().RequireAllowedPath(RequiredString(properties, "file_path"));
                    if (!File.Exists(path))
                        throw new ApiException(404, "IMAGE_NOT_FOUND", path);
                    image.SetState_FileName(path);
                    image.SetState_EmbedImage(WrittenBool(properties, kind, "embedded"));
                    image.SetState_KeepAspect(WrittenBool(properties, kind, "keep_aspect"));
                }
                break;
            case "junction":
                if (properties.TryGetProperty("size", out _))
                    ((SCH.ISch_Junction)primitive).SetState_Size(JsonFields.Int(properties, "size"));
                break;
            case "net-label":
                primitive.SetState_Text(RequiredString(properties, "text"));
                if (properties.TryGetProperty("rotation", out _))
                    SCH.ISch_LabelHelper.SetState_Orientation((SCH.ISch_Label)primitive, (SCH.TRotationBy90)(Int(properties, "rotation", 0) / 90));
                break;
            case "power-port":
                primitive.SetState_Text(RequiredString(properties, "name"));
                var power = (SCH.ISch_PowerObject)primitive;
                if (properties.TryGetProperty("rotation", out _))
                    SCH.ISch_LabelHelper.SetState_Orientation((SCH.ISch_Label)power, (SCH.TRotationBy90)(Int(properties, "rotation", 0) / 90));
                if (properties.TryGetProperty("style_name", out _))
                    power.SetState_Style(PowerStyle(RequiredString(properties, "style_name")));
                if (properties.TryGetProperty("show_net_name", out _))
                    power.SetState_ShowNetName(Bool(properties, "show_net_name", true));
                break;
            case "port":
                ApplyPort((SCH.ISch_Port)primitive, properties);
                break;
            case "signal-harness":
                // AD exposes signal harnesses through SCHInterfaces.ISchSignalHarness,
                // not the generic Rt_Schematic.ISch_Polygon COM interface.
                if (primitive is not SCHInterfaces.ISchSignalHarness signal)
                    throw new ApiException(409, "SIGNAL_HARNESS_INTERFACE_UNAVAILABLE", "Native signal harness does not implement the typed SCHInterfaces interface.");
                var signalVertices = RequiredArray(properties, "vertices_internal");
                signal.SetState_VerticesCount(signalVertices.Length);
                for (var index = 0; index < signalVertices.Length; index++)
                {
                    var vertex = Point(signalVertices[index], 0);
                    signal.SetState_Vertex(index + 1, new rt_basic.TLocation { X = vertex.X, Y = vertex.Y });
                }
                if (properties.TryGetProperty("line_width", out _))
                    signal.SetState_LineWidth((Rt_Schematic.TSize)Int(properties, "line_width", 0));
                // The line inherits its type from the connected harness connector.
                // AD does not expose a durable setter on this primitive.
                break;
            case "harness-connector":
                var harness = (SCH.ISch_HarnessConnector)primitive;
                var group = (SCH.ISch_RectangularGroup)primitive;
                var type = SCH.ISch_HarnessConnectorHelper.GetState_SchHarnessConnectorType(harness);
                type.SetState_Text(RequiredString(properties, "name"));
                ((SCHInterfaces.ISchHarnessConnector)harness).SetState_HarnessType(RequiredString(properties, "name"));
                var ownedEntries = new List<(SCH.ISch_HarnessEntry Entry, JsonElement Spec)>();
                foreach (var item in RequiredArray(properties, "entries"))
                {
                    JsonFields.Only(item, "harness entry", "stable_id", "name", "side", "distance_from_top_internal", "text_color", "override_display");
                    var entry = (SCH.ISch_HarnessEntry)(SCH.GlobalVars.SchServer is null ? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "") : SCH.ISch_ServerInterfaceHelper.SchObjectFactory(SCH.GlobalVars.SchServer, AltiumEnum.Value<SCH.TObjectId>("eHarnessEntry"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) ?? throw new ApiException(422, "HARNESS_ENTRY_CREATE_FAILED", ""));
                    entry.SetState_UniqueId(RequiredString(item, "stable_id"));
                    entry.SetState_Name(RequiredString(item, "name"));
                    ((SCH.ISch_BasicContainer)harness).AddSchObject(entry);
                    ownedEntries.Add((entry, item.Clone()));
                }
                // Adding an entry invokes AD26's connector-layout normalizer,
                // which resets entry sides/display overrides and may resize the
                // owner. Apply layout fields only after ownership is complete.
                // The connector's own side follows its entries (left, right, top or bottom).
                ((SCHInterfaces.ISchHarnessConnector)harness).SetState_Side((Rt_Schematic.TLeftRightSide)HarnessExitSide(properties));
                group.SetState_XSize(Int(properties, "width_internal", 1000));
                group.SetState_YSize(Int(properties, "height_internal", 1000));
                if (properties.TryGetProperty("line_width", out _))
                    harness.SetState_LineWidth(Int(properties, "line_width", 0));
                foreach (var owned in ownedEntries)
                {
                    var item = owned.Spec;
                    var entry = owned.Entry;
                    var side = Int(item, "side", 0);
                    var distance = Int(item, "distance_from_top_internal", 0);
                    entry.SetState_Name(RequiredString(item, "name"));
                    // Ask AD to derive the owned graphical location from
                    // side and distance; save/reopen rejects a lost side.
                    SCH.ISch_HarnessEntryHelper.SetState_Side(entry, (SCH.TLeftRightSide)side);
                    entry.SetState_DistanceFromTop(distance);
                    ((SCHInterfaces.ISchHarnessEntry)entry).SetLocationFromSideAndDistanceFromTop((SCHInterfaces.IRectangularEntryContainer)harness);
                    if (item.TryGetProperty("text_color", out _))
                        SCH.ISch_HarnessEntryHelper.SetState_TextColor(entry, Int(item, "text_color", 0));
                    if (item.TryGetProperty("override_display", out _))
                        entry.SetState_OverrideDisplayString(RequiredString(item, "override_display"));
                }
                ((SCHInterfaces.ISchHarnessConnector)harness).SetState_PrimaryConnectionPosition(PrimaryConnectionPosition(properties));
                break;
            case "blanket":
                var blanket = (SCH.ISch_Polygon)primitive;
                var blanketVertices = RequiredArray(properties, "vertices_internal");
                blanket.SetState_VerticesCount(blanketVertices.Length);
                for (var index = 0; index < blanketVertices.Length; index++)
                    blanket.SetState_Vertex(index + 1, Point(blanketVertices[index], 0));
                if (properties.TryGetProperty("line_width", out _))
                    blanket.SetState_LineWidth(Int(properties, "line_width", 0));
                if (properties.TryGetProperty("line_style", out _))
                    ((SCH.ISch_Blanket)primitive).SetState_LineStyle(JsonFields.Int(properties, "line_style"));
                ((SCH.ISch_CollapsiblePolygon)primitive).SetState_Collapsed(WrittenBool(properties, kind, "collapsed"));
                break;
            case "parameter-set":
            case "directive":
            case "differential-pair":
                var parameterSet = (SCH.ISch_ParameterSet)primitive;
                parameterSet.SetState_Name(JsonFields.String(properties, "name", "") ?? "");
                parameterSet.SetState_Orientation(Int(properties, "orientation", 0));
                parameterSet.SetState_Style(Int(properties, "style", 0));
                foreach (var pair in DirectiveParameters(kind, properties))
                {
                    var parameter = SCH.ISch_ServerInterfaceHelper.SchObjectFactory(SCH.GlobalVars.SchServer!, AltiumEnum.Value<SCH.TObjectId>("eParameter"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")) as SCH.ISch_Parameter
                        ?? throw new ApiException(422, "PARAMETER_CREATE_FAILED", pair.Key);
                    parameter.SetState_UniqueId(primitive.GetState_UniqueId() + ":parameter:" + pair.Key);
                    parameter.SetState_Name(pair.Key);
                    parameter.SetState_Text(pair.Value);
                    parameter.SetState_ShowName(true);
                    parameterSet.AddSchObject(parameter);
                }
                break;
            case "no-connect":
            case "no_erc":
                ApplyNoErc((SCH.ISch_NoERC)primitive, properties);
                break;
            case "component":
                var component = (SCH.ISch_Component)primitive;
                if (SchematicComponentUpdate.FromLibrary(properties))
                {
                    var libraryPath = ServerConfig.Load().RequireAllowedPath(RequiredString(properties, "library_path"));
                    component.SetState_LibraryPath(libraryPath);
                    component.SetState_SourceLibraryName(Path.GetFileName(libraryPath));
                    component.SetState_LibReference(RequiredString(properties, "lib_reference"));
                }
                if (properties.TryGetProperty("designator", out _))
                    SCH.ISch_ComponentHelper.GetState_SchDesignator(component).SetState_Text(RequiredString(properties, "designator"));
                if (properties.TryGetProperty("part_id", out _))
                    component.SetState_CurrentPartID(Int(properties, "part_id", 1));
                // Orientation and mirror are intentionally deferred until the
                // replicated component is registered; see ApplyComponentTransform.
                if (properties.TryGetProperty("comment", out _))
                    SCH.ISch_ComponentHelper.GetState_SchComment(component)?.SetState_Text(RequiredString(properties, "comment"));
                break;
            default:
                throw new ApiException(400, "UNSUPPORTED_SCHEMATIC_PRIMITIVE", kind);
        }
    }

    private static void ApplyComponentTransform(SCH.ISch_Component component, JsonElement properties)
    {
        // Mirror is a geometric operation, not merely an owner-state flag.
        // ISch_GraphicalObject.Mirror updates the owned pins/graphics and the
        // component's mirrored state together. The axis is the component's
        // current reference location, before MoveToXY translates the result.
        var currentRotation = (int)SCH.ISch_ComponentHelper.GetState_Orientation(component) * 90;
        var wantMirror = properties.TryGetProperty("mirrored", out _) ? Bool(properties, "mirrored", false) : component.GetState_IsMirrored();
        var wantRotation = properties.TryGetProperty("rotation", out _) ? Int(properties, "rotation", 0) : currentRotation;
        var steps = SchematicComponentUpdate.TransformPlan(currentRotation, component.GetState_IsMirrored(), wantRotation, wantMirror);
        if (steps.Count == 0)
            return;
        var graphical = (SCH.ISch_GraphicalObject)component;
        var axis = SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical);
        // A part re-copied from its placed self (APPLY-KEEPLOC) may already be rotated or mirrored: the plan returns it
        // to the canonical frame (rotation 0, unmirrored) first, then runs the proven order. Altium's placed geometry is
        // counter-clockwise rotation first, then the X flip (SCH-LINT1B: 80/80 native pin ends); Mirror followed by
        // SetState_Orientation yields exactly that, and the attached-text offsets in ApplyAttachedText follow it.
        foreach (var step in steps)
        {
            if (step.Kind == "orient")
            {
                SCH.ISch_ComponentHelper.SetState_Orientation(component, RotationBy90(step.Rotation));
                continue;
            }
            SCH.ISch_GraphicalObjectHelper.Mirror(graphical, axis);
            if (component.GetState_IsMirrored() != step.MirroredAfter)
                throw new ApiException(422, "SCHEMATIC_COMPONENT_MIRROR_FAILED", component.GetState_UniqueId());
        }
    }

    // Degrees (multiple of 90) to Altium's quarter-turn orientation, the mapping the rotation paths above already use.
    private static SCH.TRotationBy90 RotationBy90(int degrees) => (SCH.TRotationBy90)(degrees / 90);

    private static void AssertPinsInsideOwnerBounds(SCH.ISch_Component component)
    {
        var bounds = SCH.ISch_GraphicalObjectHelper.BoundingRectangle((SCH.ISch_GraphicalObject)component);
        var minX = Math.Min(bounds.X1, bounds.X2);
        var maxX = Math.Max(bounds.X1, bounds.X2);
        var minY = Math.Min(bounds.Y1, bounds.Y2);
        var maxY = Math.Max(bounds.Y1, bounds.Y2);
        var pins = ComponentChildren(component).Where(value => value.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("ePin")).Cast<SCH.ISch_Pin>()
            // Only the pins Altium draws: the current part's (or shared, part 0) in the current display mode.
            // Pins of an alternate display mode (e.g. a resistor's second graphic) lie outside this frame.
            .Where(pin => ((SCH.ISch_GraphicalObject)pin).GetState_OwnerPartDisplayMode() == component.GetState_DisplayMode()
                && ((SCH.ISch_GraphicalObject)pin).GetState_OwnerPartId() is var part && (part == 0 || part == component.GetState_CurrentPartID())).ToArray();
        var outside = pins.Select(pin => new { pin, location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)pin) })
            .Where(value => value.location.X < minX || value.location.X > maxX || value.location.Y < minY || value.location.Y > maxY)
            .Select(value => new { designator = value.pin.GetState_Designator(), name = value.pin.GetState_Name(), value.location }).ToArray();
        if (pins.Length == 0 || outside.Length > 0)
            throw new ApiException(422, "SCHEMATIC_COMPONENT_PIN_FRAME_INVALID",
            "Fresh post-MoveToXY pin locations must lie inside the native owner bounding rectangle.",
            new
            {
                component = component.GetState_UniqueId(),
                pin_count = pins.Length,
                bounds = new
                {
                    bounds.X1,
                    bounds.Y1,
                    bounds.X2,
                    bounds.Y2
                },
                outside
            });
    }

    private static object PrimitiveDetail(SCH.ISch_BasicContainer value, bool includeNative = false, Action<string>? step = null)
    {
        var id = value.Internal_GetState_ObjectId();
        SCH.ISch_GraphicalObject? graphical = null;
        DXP.Point? location = null;
        int? color = null;
        int? areaColor = null;
        // Signal harness getters run one by one through SignalHarnessRead (SCH-HARNESS-READ1): a getter that
        // throws is named in specific.read_errors instead of aborting the sheet census (BENCH1 B2).
        List<string>? readErrors = null;
        if (id == (int)AltiumEnum.Value<SCH.TObjectId>("eSignalHarness"))
        {
            if (value is not SCHInterfaces.IGraphicalObject signalGraphical)
                throw new ApiException(409, "SIGNAL_HARNESS_GRAPHICAL_INTERFACE_UNAVAILABLE", "Native signal harness lacks the typed SCHInterfaces graphical interface.");
            readErrors = [];
            location = SignalHarnessRead(readErrors, "GetState_Location", () => { var point = signalGraphical.GetState_Location(); return (DXP.Point?)new DXP.Point { X = point.X, Y = point.Y }; });
            color = SignalHarnessRead(readErrors, "GetState_Color", () => (int?)unchecked((int)signalGraphical.GetState_Color()));
            areaColor = SignalHarnessRead(readErrors, "GetState_AreaColor", () => (int?)unchecked((int)signalGraphical.GetState_AreaColor()));
        }
        else
            try
            {
                graphical = value as SCH.ISch_GraphicalObject;
                if (graphical is not null)
                {
                    location = SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical);
                    color = (int)SCH.ISch_GraphicalObjectHelper.GetState_Color(graphical);
                    areaColor = (int)SCH.ISch_GraphicalObjectHelper.GetState_AreaColor(graphical);
                }
            }
            catch (Exception) { }
        step?.Invoke("graphical");
        var identifier = readErrors is null ? value.GetState_IdentifierString() : SignalHarnessRead(readErrors, "GetState_IdentifierString", value.GetState_IdentifierString);
        step?.Invoke("identifier");
        var description = readErrors is null ? value.GetState_DescriptionString() : SignalHarnessRead(readErrors, "GetState_DescriptionString", value.GetState_DescriptionString);
        step?.Invoke("description");
        var uniqueId = readErrors is null ? value.GetState_UniqueId() : SignalHarnessRead(readErrors, "GetState_UniqueId", value.GetState_UniqueId);
        step?.Invoke("unique_id");
        object specific = AltiumEnum.NameOf((SCH.TObjectId)id) switch
        {
            "eWire" or "eBus" => Polyline((SCH.ISch_Polygon)value),
            "eBusEntry" => BusEntryDetail((SCH.ISch_Line)value),
            "eLine" => new { kind = "line", corner = SCH.ISch_LineHelper.GetState_Corner((SCH.ISch_Line)value), line_width = (int)SCH.ISch_LineHelper.GetState_LineWidth((SCH.ISch_Line)value) },
            "eRectangle" => RectangleDetail("rectangle", (SCH.ISch_Rectangle)value),
            "eTextFrame" => TextFrameDetail("text", (SCH.ISch_TextFrame)value),
            "eNote" => TextFrameDetail("note", (SCH.ISch_TextFrame)value),
            "eCompileMask" => new { kind = "compile-mask", corner = SCH.ISch_RectangleHelper.GetState_Corner((SCH.ISch_Rectangle)value), line_width = (int)SCH.ISch_RectangleHelper.GetState_LineWidth((SCH.ISch_Rectangle)value), collapsed = ((SCH.ISch_CollapsibleRectangle)value).GetState_Collapsed() },
            "eImage" => new { kind = "image", file_name = ((SCH.ISch_Image)value).GetState_FileName(), embedded = ((SCH.ISch_Image)value).GetState_EmbedImage(), keep_aspect = ((SCH.ISch_Image)value).GetState_KeepAspect(), corner = SCH.ISch_RectangleHelper.GetState_Corner((SCH.ISch_Rectangle)value), line_width = (int)SCH.ISch_RectangleHelper.GetState_LineWidth((SCH.ISch_Rectangle)value), solid = ((SCH.ISch_Rectangle)value).GetState_IsSolid(), transparent = ((SCH.ISch_Rectangle)value).GetState_Transparent() },
            "eJunction" => new { kind = "junction", size = SCH.ISch_JunctionHelper.GetState_Size((SCH.ISch_Junction)value) },
            "eNetLabel" => new { kind = "net-label", text = value.GetState_Text(), orientation = (int)SCH.ISch_LabelHelper.GetState_Orientation((SCH.ISch_Label)value) * 90 },
            "ePowerObject" => new { kind = "power-port", name = value.GetState_Text(), style = (int)SCH.ISch_PowerObjectHelper.GetState_Style((SCH.ISch_PowerObject)value), style_name = PowerStyleName((int)SCH.ISch_PowerObjectHelper.GetState_Style((SCH.ISch_PowerObject)value)), orientation = (int)SCH.ISch_LabelHelper.GetState_Orientation((SCH.ISch_Label)value) * 90 },
            "ePort" => new { kind = "port", name = ((SCH.ISch_Port)value).GetState_Name(), width_internal = ((SCH.ISch_Port)value).GetState_Width(), height_internal = ((SCH.ISch_Port)value).GetState_Height(), auto_size = ((SCH.ISch_Port)value).GetState_AutoSize(), harness_type = ReadHarnessType(value) },
            "eSignalHarness" => SignalHarnessDetail(value, readErrors ?? []),
            "eBlanket" => BlanketDetail((SCH.ISch_Blanket)value),
            "eParameterSet" => ParameterSetDetail((SCH.ISch_ParameterSet)value),
            "eHarnessConnector" => HarnessDetail((SCH.ISch_HarnessConnector)value, includeNative),
            "eNoERC" => NoErcDetail((SCH.ISch_NoERC)value, includeNative),
            "eSchComponent" => ComponentDetail((SCH.ISch_Component)value),
            _ => new { kind = "other" }
        };
        step?.Invoke("specific");
        var nativeParameters = includeNative && AltiumEnum.NameOf((SCH.TObjectId)id) is "eHarnessConnector" or "eWire" or "eSignalHarness"
            ? readErrors is null ? value.ExportToParameters() : SignalHarnessRead(readErrors, "ExportToParameters", value.ExportToParameters) : null;
        var row = new
        {
            object_id = id,
            identifier,
            description,
            unique_id = uniqueId,
            location,
            color,
            area_color = areaColor,
            specific,
            native_parameters = nativeParameters
        };
        // Text-bearing records also carry their raw (unevaluated) text: identifier and description are evaluated
        // (=CurrentTime ...) and read separately, so compile-transient checks compare raw_text (CLOCK-SNAPSHOT-RACE).
        step?.Invoke("native_parameters");
        if (value is not (SCH.ISch_Label or SCH.ISch_TextFrame))
            return row;
        var withRaw = JsonSerializer.SerializeToNode(row, JsonOptions.Default)!.AsObject();
        withRaw["raw_text"] = ((SCH.ISch_GraphicalObject)value).GetState_Text();
        step?.Invoke("raw_text");
        return withRaw;
    }

    private static object Polyline(SCH.ISch_Polygon value, string? forcedKind = null) => new
    {
        kind = forcedKind ?? (value.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eBus") ? "bus" : "wire"),
        vertices = Enumerable.Range(1, value.GetState_VerticesCount()).Select(index => SCH.ISch_PolygonHelper.GetState_Vertex(value, index)).ToArray(),
        line_width = (int)SCH.ISch_PolygonHelper.GetState_LineWidth(value)
    };
    private static object SignalHarnessDetail(SCH.ISch_BasicContainer value, List<string> readErrors)
    {
        if (value is not SCHInterfaces.ISchSignalHarness signal)
            throw new ApiException(409, "SIGNAL_HARNESS_INTERFACE_UNAVAILABLE", "Native signal harness does not implement the typed SCHInterfaces interface.");
        var vertices = SignalHarnessVertices(signal, readErrors).Select(vertex => new { X = vertex.X, Y = vertex.Y }).ToArray();
        var lineWidth = SignalHarnessRead(readErrors, "GetState_LineWidth", () => (int?)signal.GetState_LineWidth());
        var harnessType = SignalHarnessType(value);
        return new
        {
            kind = "signal-harness",
            vertices,
            line_width = lineWidth,
            harness_type = harnessType.Type,
            harness_type_source = harnessType.Source,
            harness_type_absent = harnessType.Absent,
            read_errors = readErrors
        };
    }

    // Harness type of a signal harness, read from what the file STORES (INSPECT-DIRTY2). The getters are not called:
    // ISchSignalHarness.GetState_HarnessType threw E_UNEXPECTED on a freshly applied sheet (SCH-HARNESS-READ1) and,
    // when no type is stored, infers one from the connector and stores it in memory, which set MCU's modified flag
    // in a read-only schematic.inspect (INSPECT-DIRTY, par6 SH239). The IHarnessTypeHolder getter failed live too
    // (COMException 0x00000000). A record without the field reports the type absent ("not stored").
    internal static (string? Type, string? Source, string? Absent) SignalHarnessType(SCH.ISch_BasicContainer value)
    {
        var errors = new List<string>();
        var record = SignalHarnessRead(errors, "ExportToParameters", () => (string?)value.ExportToParameters());
        if (errors.Count > 0)
            return (null, null, "not read: " + string.Join("; ", errors));
        return Etch.ProviderData.SignalHarnessRecord.StoredType(record);
    }

    // Vertices 1..count; a failing count or vertex read is recorded once and ends the list there.
    internal static List<(int X, int Y)> SignalHarnessVertices(SCHInterfaces.ISchSignalHarness signal, List<string> readErrors)
    {
        var vertices = new List<(int X, int Y)>();
        var count = SignalHarnessRead(readErrors, "GetState_VerticesCount", () => (int?)signal.GetState_VerticesCount()) ?? 0;
        for (var index = 1; index <= count; index++)
        {
            var vertex = SignalHarnessRead(readErrors, "GetState_Vertex", () => { var point = signal.GetState_Vertex(index); return ((int X, int Y)?)(point.X, point.Y); });
            if (vertex is null)
                break;
            vertices.Add(vertex.Value);
        }
        return vertices;
    }

    // One native signal-harness getter (SCH-HARNESS-READ1, BENCH1 B2: a reopened sheet threw 0x8000FFFF
    // E_UNEXPECTED out of the census). A COM/cast failure is recorded as "<getter>: <type> 0x<hresult>" and the
    // field stays empty; the caller reports read_errors, so readback names the getter instead of aborting.
    internal static T SignalHarnessRead<T>(List<string> errors, string getter, Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidCastException or NotImplementedException or NotSupportedException)
        {
            errors.Add($"{getter}: {e.GetType().Name} 0x{e.HResult:X8}");
            return default!;
        }
    }
    // Sheet-plan power-port style names -> AD26 TPowerObjectStyle, resolved by enum name (the numeric
    // order is Circle, Arrow, Bar, Wave, GndPower, GndSignal, GndEarth; an earlier hand-written table was
    // off by one, so "bar" drew a circle and "power_gnd" a wave).
    internal static readonly string[] PowerStyleNames = ["circle", "arrow", "bar", "wave", "power_gnd", "signal_gnd", "earth"];

    internal static int PowerStyle(string name) => name switch
    {
        "circle" => (int)AltiumEnum.Value<SCH.TPowerObjectStyle>("ePowerCircle"),
        "arrow" => (int)AltiumEnum.Value<SCH.TPowerObjectStyle>("ePowerArrow"),
        "bar" => (int)AltiumEnum.Value<SCH.TPowerObjectStyle>("ePowerBar"),
        "wave" => (int)AltiumEnum.Value<SCH.TPowerObjectStyle>("ePowerWave"),
        "power_gnd" => (int)AltiumEnum.Value<SCH.TPowerObjectStyle>("ePowerGndPower"),
        "signal_gnd" => (int)AltiumEnum.Value<SCH.TPowerObjectStyle>("ePowerGndSignal"),
        "earth" => (int)AltiumEnum.Value<SCH.TPowerObjectStyle>("ePowerGndEarth"),
        _ => throw new ApiException(400, "POWER_STYLE_INVALID", name)
    };

    private static string? PowerStyleName(int value) => PowerStyleNames.FirstOrDefault(name => PowerStyle(name) == value);

    private static object BusEntryDetail(SCH.ISch_Line value) => new { kind = "bus-entry", corner = SCH.ISch_LineHelper.GetState_Corner(value), line_width = (int)SCH.ISch_LineHelper.GetState_LineWidth(value) };
    private static object HarnessDetail(SCH.ISch_HarnessConnector value, bool includeNative)
    {
        var entries = new List<object>();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(value) ?? throw new ApiException(422, "HARNESS_ITERATOR_UNAVAILABLE", value.GetState_UniqueId());
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eHarnessEntry"))
                {
                    var entry = (SCH.ISch_HarnessEntry)child;
                    var location = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)entry);
                    var owner = entry.Internal_GetState_SchOwnerHarnessConnector() as SCH.ISch_HarnessConnector;
                    var graphical = (SCH.ISch_GraphicalObject)entry;
                    entries.Add(new
                    {
                        stable_id = entry.GetState_UniqueId(),
                        name = entry.GetState_Name(),
                        location,
                        side = (int)SCH.ISch_HarnessEntryHelper.GetState_Side(entry),
                        distance_from_top_internal = entry.GetState_DistanceFromTop(),
                        text_color = SCH.ISch_HarnessEntryHelper.GetState_TextColor(entry),
                        override_display = entry.GetState_OverrideDisplayString(),
                        native_owner_unique_id = owner?.GetState_UniqueId(),
                        disabled = graphical.GetState_Disabled(),
                        compilation_masked = graphical.GetState_CompilationMasked(),
                        native_parameters = includeNative ? entry.ExportToParameters() : null
                    });
                }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(value, ref owned); }
        var group = (SCH.ISch_RectangularGroup)value;
        var typed = (SCHInterfaces.ISchHarnessConnector)value;
        var master = SCH.ISch_HarnessConnectorHelper.GetState_MasterEntryLocation(value);
        var typeLabel = typed.GetState_HarnessConnectorType();
        var typeLabelAt = typeLabel.GetState_Location();
        return new
        {
            kind = "harness-connector",
            name = SCH.ISch_HarnessConnectorHelper.GetState_SchHarnessConnectorType(value).GetState_Text(),
            harness_type = typed.GetState_HarnessType(),
            width_internal = group.GetState_XSize(),
            height_internal = group.GetState_YSize(),
            line_width = (int)SCH.ISch_HarnessConnectorHelper.GetState_LineWidth(value),
            primary_connection_position_internal = typed.GetState_PrimaryConnectionPosition(),
            connector_side = (int)typed.GetState_Side(),
            master_entry_location = new
            {
                master.X,
                master.Y
            },
            type_label = new
            {
                location = new { typeLabelAt.X, typeLabelAt.Y },
                autoposition = typeLabel.GetState_Autoposition()
            },
            entries = entries.OrderBy(entry => JsonSerializer.Serialize(entry, JsonOptions.Default), StringComparer.Ordinal).ToArray()
        };
    }
    private static object TextFrameDetail(string kind, SCH.ISch_TextFrame value)
    {
        var rectangle = (SCH.ISch_Rectangle)value;
        var note = kind == "note" ? (SCH.ISch_Note)value : null;
        return new
        {
            kind,
            text = value.GetState_Text(),
            corner = SCH.ISch_RectangleHelper.GetState_Corner(rectangle),
            line_width = (int)SCH.ISch_RectangleHelper.GetState_LineWidth(rectangle),
            solid = rectangle.GetState_IsSolid(),
            transparent = rectangle.GetState_Transparent(),
            word_wrap = value.GetState_WordWrap(),
            show_border = value.GetState_ShowBorder(),
            clip_to_rect = value.GetState_ClipToRect(),
            alignment = SchematicDirectivePlan.AlignmentName(AltiumEnum.NameOf(SCH.ISch_TextFrameHelper.GetState_Alignment(value)) ?? ""),
            text_margin = value.GetState_TextMargin(),
            author = note?.GetState_Author(),
            collapsed = note?.GetState_Collapsed()
        };
    }

    private static object BlanketDetail(SCH.ISch_Blanket value)
    {
        var polygon = (SCH.ISch_Polygon)value;
        return new
        {
            kind = "blanket",
            vertices = Enumerable.Range(1, polygon.GetState_VerticesCount()).Select(index => SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index)).ToArray(),
            line_width = (int)SCH.ISch_PolygonHelper.GetState_LineWidth(polygon),
            line_style = value.Internal_GetState_LineStyle(),
            collapsed = ((SCH.ISch_CollapsiblePolygon)value).GetState_Collapsed()
        };
    }

    private static object NoErcDetail(SCH.ISch_NoERC value, bool includeNative) => new
    {
        kind = "no_erc",
        active = value.GetIsActive(),
        suppress_all = value.GetSuppressAll(),
        error_kinds = value.GetStrErrorKindSetToSuppress() ?? "",
        connection_pairs = value.GetStrConnectionPairsToSuppress() ?? "",
        symbol = SchematicDirectivePlan.NoErcSymbolName(AltiumEnum.NameOf((SCH.TNoERCSymbol)value.Internal_GetSymbol()) ?? ""),
        rotation = value.Internal_GetOrientation() * 90,
        suppressable_errors = includeNative ? value.GetStrSuppressableErrors() : null
    };

    private static void ValidateNoErcProperties(JsonElement properties)
    {
        foreach (var name in new[] { "active", "suppress_all" })
            JsonFields.Bool(properties, name, true);
        var suppressAll = JsonFields.Bool(properties, "suppress_all", true);
        var errorKinds = JsonFields.String(properties, "error_kinds", "");
        var pairs = JsonFields.String(properties, "connection_pairs", "");
        if (properties.TryGetProperty("suppress_all", out _) || !string.IsNullOrEmpty(errorKinds) || !string.IsNullOrEmpty(pairs))
            SchematicDirectivePlan.ValidateNoErc(suppressAll, errorKinds, pairs);
        if (properties.TryGetProperty("symbol", out _))
            SchematicDirectivePlan.NoErcSymbolEnumName(RequiredString(properties, "symbol"));
        if (properties.TryGetProperty("rotation", out _))
            SchematicDirectivePlan.QuarterTurns(JsonFields.Int(properties, "rotation"));
    }

    // Only the fields the caller names are written, so a bare No ERC keeps Altium's defaults.
    private static void ApplyNoErc(SCH.ISch_NoERC value, JsonElement properties)
    {
        if (properties.TryGetProperty("active", out _))
            value.SetIsActive(JsonFields.Bool(properties, "active", true));
        if (properties.TryGetProperty("suppress_all", out _) || properties.TryGetProperty("error_kinds", out _) || properties.TryGetProperty("connection_pairs", out _))
        {
            var suppressAll = JsonFields.Bool(properties, "suppress_all", true);
            value.SetSuppressAll(suppressAll);
            value.SetStrErrorKindSetToSuppress(suppressAll ? "" : JsonFields.String(properties, "error_kinds", "") ?? "");
            value.SetStrConnectionPairsToSuppress(suppressAll ? "" : JsonFields.String(properties, "connection_pairs", "") ?? "");
        }
        if (properties.TryGetProperty("symbol", out _))
            value.SetSymbol((int)NativeNoErcSymbol(RequiredString(properties, "symbol")));
        if (properties.TryGetProperty("rotation", out _))
            value.SetOrientation(SchematicDirectivePlan.QuarterTurns(JsonFields.Int(properties, "rotation")));
    }

    private static SCH.THorizontalAlign NativeAlignment(string alignment) => SchematicDirectivePlan.AlignmentEnumName(alignment) switch
    {
        "eLeftAlign" => AltiumEnum.Value<SCH.THorizontalAlign>("eLeftAlign"),
        "eRightAlign" => AltiumEnum.Value<SCH.THorizontalAlign>("eRightAlign"),
        _ => AltiumEnum.Value<SCH.THorizontalAlign>("eHorizontalCentreAlign")
    };

    private static SCH.TNoERCSymbol NativeNoErcSymbol(string symbol) => SchematicDirectivePlan.NoErcSymbolEnumName(symbol) switch
    {
        "eNoERCSymbolCrossThin" => AltiumEnum.Value<SCH.TNoERCSymbol>("eNoERCSymbolCrossThin"),
        "eNoERCSymbolCrossSmall" => AltiumEnum.Value<SCH.TNoERCSymbol>("eNoERCSymbolCrossSmall"),
        "eNoERCSymbolCrossThick" => AltiumEnum.Value<SCH.TNoERCSymbol>("eNoERCSymbolCrossThick"),
        "eNoERCSymbolCheckBox" => AltiumEnum.Value<SCH.TNoERCSymbol>("eNoERCSymbolCheckBox"),
        _ => AltiumEnum.Value<SCH.TNoERCSymbol>("eNoERCSymbolTriangle")
    };

    private static bool WrittenBool(JsonElement properties, string kind, string field) =>
        SchematicDirectivePlan.WrittenBool(kind, field, properties.TryGetProperty(field, out _) ? JsonFields.Bool(properties, field, false) : null);

    private static SortedDictionary<string, string> DirectiveParameters(string kind, JsonElement properties)
    {
        var parameters = StringMap(properties, "parameters");
        return kind == "differential-pair" ? SchematicDirectivePlan.DifferentialPairParameters(parameters) : parameters;
    }

    private static object ParameterSetDetail(SCH.ISch_ParameterSet value)
    {
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(value) ?? throw new ApiException(422, "PARAMETER_SET_ITERATOR_UNAVAILABLE", value.GetState_UniqueId());
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eParameter"))
                {
                    var parameter = (SCH.ISch_Parameter)child;
                    parameters[parameter.GetState_Name()] = parameter.GetState_Text();
                }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(value, ref owned); }
        return new
        {
            kind = "parameter-set",
            name = value.GetState_Name(),
            orientation = value.Internal_GetState_Orientation(),
            style = value.Internal_GetState_Style(),
            parameters
        };
    }
    private static object ComponentDetail(SCH.ISch_Component value)
    {
        string? Optional(Func<string?> read)
        {
            try
            {
                return read();
            }
            catch (Exception) { return null; }
        }
        int? OptionalInt(Func<int> read)
        {
            try
            {
                return read();
            }
            catch (Exception) { return null; }
        }
        bool? OptionalBool(Func<bool> read)
        {
            try
            {
                return read();
            }
            catch (Exception) { return null; }
        }
        var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(value);
        var comment = SCH.ISch_ComponentHelper.GetState_SchComment(value);
        return new
        {
            kind = "component",
            designator = Optional(() => designator?.GetState_Text()),
            comment = Optional(() => comment?.GetState_Text()),
            lib_reference = Optional(value.GetState_LibReference),
            library_path = Optional(value.GetState_LibraryPath),
            source_library_name = Optional(value.GetState_SourceLibraryName),
            part_id = OptionalInt(value.GetState_CurrentPartID),
            rotation = OptionalInt(() => (int)SCH.ISch_ComponentHelper.GetState_Orientation(value) * 90),
            mirrored = OptionalBool(value.GetState_IsMirrored),
            child_primitive_count = ComponentChildCount(value, false),
            pin_count = ComponentChildCount(value, true),
            symbol_child_counts = ComponentSymbolChildCounts(value),
            designator_text = AttachedTextDetail(designator),
            comment_text = AttachedTextDetail(comment)
        };
    }
    internal static SCH.ISch_BasicContainer[] ComponentChildren(SCH.ISch_Component value)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(value) ?? throw new ApiException(422, "COMPONENT_ITERATOR_UNAVAILABLE", value.GetState_LibReference());
        var children = new List<SCH.ISch_BasicContainer>();
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(iterator); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                children.Add(child);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(value, ref owned); }
        return [.. children];
    }
    private static int ComponentChildCount(SCH.ISch_Component value, bool pinsOnly) => ComponentChildren(value).Count(child => !pinsOnly || child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"));
    private static SortedDictionary<int, int> ComponentSymbolChildCounts(SCH.ISch_Component value) => new(ComponentChildren(value).Where(IsReplicatedSymbolChild).GroupBy(child => child.Internal_GetState_ObjectId()).ToDictionary(group => group.Key, group => group.Count()));
    internal static bool ComponentSymbolChildrenPresent(SCH.ISch_Component source, SCH.ISch_Component target)
    {
        var expected = ComponentSymbolChildCounts(source);
        var actual = ComponentSymbolChildCounts(target);
        return expected.All(pair => actual.GetValueOrDefault(pair.Key) >= pair.Value);
    }
    internal static void ReplicateMissingSymbolChildren(SCH.ISch_Component source, SCH.ISch_Component target)
    {
        var actual = ComponentSymbolChildCounts(target);
        foreach (var group in ComponentChildren(source).Where(IsReplicatedSymbolChild).GroupBy(child => child.Internal_GetState_ObjectId()))
            foreach (var child in group.Skip(actual.GetValueOrDefault(group.Key)))
            {
                var clone = SCH.ISch_BasicContainerHelper.Replicate(child) ?? throw new ApiException(422, "SCHEMATIC_COMPONENT_CHILD_CLONE_FAILED", child.GetState_UniqueId());
                target.AddSchObject(clone);
            }
    }
    private static bool IsReplicatedSymbolChild(SCH.ISch_BasicContainer child)
    {
        if (child.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eDesignator"))
            return false;
        return child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eParameter") || child is not SCH.ISch_Parameter parameter || !parameter.GetState_Name().Equals("Comment", StringComparison.OrdinalIgnoreCase);
    }
    /// <summary>Object kinds of a part's attached designator/comment text (both are ISch_Parameter/ISch_Label).</summary>
    private static readonly string[] AttachedTextKinds = ["eDesignator", "eParameter"];
    private static object? AttachedTextDetail(SCH.ISch_BasicContainer? value)
    {
        if (value is not SCH.ISch_GraphicalObject graphical)
            return null;
        var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical);
        var hidden = value is SCH.ISch_ComplexText text && text.GetState_IsHidden();
        // Kind-checked (a type test on an Altium object always succeeds): only a real designator/parameter is read.
        var parameter = AltiumCast.Sch<SCH.ISch_Parameter>(value, AttachedTextKinds);
        var rotation = parameter?.Internal_GetState_Orientation() ?? 0;
        // Same names and encodings as the library readback (LibraryActions Label/Parameter): justification is the
        // native TTextJustification index, autoposition the parameter/designator Autoposition flag.
        int? justification = parameter is null ? null : (int)SCH.ISch_LabelHelper.GetState_Justification(parameter);
        bool? autoposition = parameter?.GetState_Autoposition();
        return new
        {
            visible = !hidden,
            at_internal = new[] { location.X, location.Y },
            rotation = rotation * 90,
            justification,
            autoposition
        };
    }
    /// <summary>The placed state a component update keeps for every field it does not name.</summary>
    private static SchematicComponentUpdate.Existing PlacedComponent(SCH.ISch_Component component)
    {
        static SchematicComponentUpdate.Text? PlacedText(SCH.ISch_BasicContainer? value)
        {
            if (value is not SCH.ISch_GraphicalObject graphical)
                return null;
            var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical);
            var hidden = value is SCH.ISch_ComplexText text && text.GetState_IsHidden();
            var parameter = AltiumCast.Sch<SCH.ISch_Parameter>(value, AttachedTextKinds);
            var rotation = parameter?.Internal_GetState_Orientation() ?? 0;
            int? justification = parameter is null ? null : (int)SCH.ISch_LabelHelper.GetState_Justification(parameter);
            return new(location.X, location.Y, (int)rotation * 90, !hidden, parameter?.GetState_Autoposition(), justification);
        }
        var origin = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)component);
        var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component);
        var comment = SCH.ISch_ComponentHelper.GetState_SchComment(component);
        return new(origin.X, origin.Y, (int)SCH.ISch_ComponentHelper.GetState_Orientation(component) * 90, component.GetState_IsMirrored(),
            designator?.GetState_Text(), comment?.GetState_Text(), component.GetState_CurrentPartID(), PlacedText(designator), PlacedText(comment));
    }
    private static void FinalizeComponent(SCH.ISch_Component component, JsonElement properties, DXP.Point origin)
    {
        ApplyAttachedText(SCH.ISch_ComponentHelper.GetState_SchDesignator(component), properties, "designator_text", origin, component);
        ApplyAttachedText(SCH.ISch_ComponentHelper.GetState_SchComment(component), properties, "comment_text", origin, component);
    }
    private static void ApplyAttachedText(SCH.ISch_BasicContainer? value, JsonElement properties, string name, DXP.Point origin, SCH.ISch_Component component)
    {
        if (value is null || !properties.TryGetProperty(name, out var spec) || spec.ValueKind != JsonValueKind.Object)
            return;
        if (value is SCH.ISch_ComplexText text && spec.TryGetProperty("visible", out _))
            text.SetState_IsHidden(!JsonFields.Bool(spec, "visible", true));
        if (AltiumCast.Sch<SCH.ISch_Parameter>(value, AttachedTextKinds) is { } label && spec.TryGetProperty("rotation", out _))
            SCH.ISch_LabelHelper.SetState_Orientation(label, (SCH.TRotationBy90)(Int(spec, "rotation", 0) / 90));
        // KEEPLOC-JUST: a named or kept justification is written after the component transform (FinalizeComponent),
        // so the update's reset/mirror/orient steps cannot change it (SchematicComponentUpdate.Merge).
        if (SchematicComponentUpdate.Justification(spec, name) is int justification && AltiumCast.Sch<SCH.ISch_Parameter>(value, AttachedTextKinds) is { } justified)
            SCH.ISch_LabelHelper.SetState_Justification(justified, (SCH.TTextJustification)justification);
        if (value is not SCH.ISch_GraphicalObject graphical || !spec.TryGetProperty("offset_internal", out var offset))
            return;
        // Symbol-frame offset -> placed frame in Altium's order: counter-clockwise rotation first, then X flip.
        var local = Point(offset, 0);
        var rotation = properties.TryGetProperty("rotation", out _) ? Int(properties, "rotation", 0) : 0;
        var placed = SchematicComponentUpdate.Placed(local.X, local.Y, rotation, component.GetState_IsMirrored());
        // An explicit offset is a manual position: Autoposition off, or a later native rotate/mirror moves the text
        // to Altium's automatic spot (SCHMIRROR-LIVE UN90/UN270). A kept offset keeps the placed text's flag.
        if (AltiumCast.Sch<SCH.ISch_Parameter>(value, AttachedTextKinds) is { } manual)
            manual.SetState_Autoposition(SchematicComponentUpdate.Autoposition(spec));
        graphical.SetState_Location(new DXP.Point { X = origin.X + placed.X, Y = origin.Y + placed.Y });
    }
    private static object RectangleDetail(string kind, SCH.ISch_Rectangle value) => new { kind, corner = SCH.ISch_RectangleHelper.GetState_Corner(value), line_width = (int)SCH.ISch_RectangleHelper.GetState_LineWidth(value), solid = value.GetState_IsSolid(), transparent = value.GetState_Transparent() };
    private static SCH.ISch_BasicContainer[] Objects(SCH.ISch_Document schematic)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", "");
        var values = new List<SCH.ISch_BasicContainer>();
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                values.Add(value);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return [.. values];
    }
    private static void ClosePath(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is null)
                return;
            IClientHelper.CloseDocument(client, open);
            System.Threading.Thread.Sleep(50);
        }
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            throw new ApiException(422, "SCHDOC_CLOSE_FAILED", path);
    }
    private static SCH.TObjectId ObjectId(string kind) => kind switch
    {
        "wire" => AltiumEnum.Value<SCH.TObjectId>("eWire"),
        "bus" => AltiumEnum.Value<SCH.TObjectId>("eBus"),
        "bus-entry" => AltiumEnum.Value<SCH.TObjectId>("eBusEntry"),
        "line" => AltiumEnum.Value<SCH.TObjectId>("eLine"),
        "rectangle" => AltiumEnum.Value<SCH.TObjectId>("eRectangle"),
        "text" => AltiumEnum.Value<SCH.TObjectId>("eTextFrame"),
        "note" => AltiumEnum.Value<SCH.TObjectId>("eNote"),
        "compile-mask" => AltiumEnum.Value<SCH.TObjectId>("eCompileMask"),
        "image" => AltiumEnum.Value<SCH.TObjectId>("eImage"),
        "net-label" => AltiumEnum.Value<SCH.TObjectId>("eNetLabel"),
        "power-port" => AltiumEnum.Value<SCH.TObjectId>("ePowerObject"),
        "port" => AltiumEnum.Value<SCH.TObjectId>("ePort"),
        "no-connect" or "no_erc" => AltiumEnum.Value<SCH.TObjectId>("eNoERC"),
        "signal-harness" => AltiumEnum.Value<SCH.TObjectId>("eSignalHarness"),
        "harness-connector" => AltiumEnum.Value<SCH.TObjectId>("eHarnessConnector"),
        "blanket" => AltiumEnum.Value<SCH.TObjectId>("eBlanket"),
        "parameter-set" or "directive" or "differential-pair" => AltiumEnum.Value<SCH.TObjectId>("eParameterSet"),
        "component" => AltiumEnum.Value<SCH.TObjectId>("eSchComponent"),
        _ => throw new ApiException(400, "UNSUPPORTED_SCHEMATIC_PRIMITIVE", kind)
    };
    private static bool SchematicPrimitiveMatches(Operation operation, JsonElement actual)
    {
        var specific = actual.GetProperty("specific");
        var properties = operation.Properties;
        var actualKind = specific.GetProperty("kind").GetString();
        if (!(operation.Kind is "directive" or "differential-pair" && actualKind == "parameter-set") && !(operation.Kind == "no-connect" && actualKind == "no_erc") && !string.Equals(actualKind, operation.Kind, StringComparison.OrdinalIgnoreCase))
            return false;
        static int Coordinate(JsonElement point, string lower, string upper) => point.TryGetProperty(lower, out var value) ? value.GetInt32() : point.GetProperty(upper).GetInt32();
        static bool PointMatches(JsonElement expected, JsonElement point) => expected.ValueKind == JsonValueKind.Array && expected.GetArrayLength() == 2 &&
            expected[0].GetInt32() == Coordinate(point, "x", "X") && expected[1].GetInt32() == Coordinate(point, "y", "Y");
        bool IntMatches(string expectedName, string actualName) => !properties.TryGetProperty(expectedName, out var expected) || JsonFields.Int(properties, expectedName) == specific.GetProperty(actualName).GetInt32();
        bool BoolMatches(string expectedName, string actualName, bool fallback)
        {
            bool? requested = properties.TryGetProperty(expectedName, out _) ? JsonFields.Bool(properties, expectedName, fallback) : null;
            return requested is null && SchematicDirectivePlan.WrittenBoolDefault(operation.Kind, expectedName) is null
                || SchematicDirectivePlan.BoolFieldMatches(operation.Kind, expectedName, requested, specific.GetProperty(actualName).GetBoolean());
        }
        if (properties.TryGetProperty("at_internal", out var at) && (!actual.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.Object || !PointMatches(at, location)))
            return false;
        if (properties.TryGetProperty("color", out _) && JsonFields.Int(properties, "color") != actual.GetProperty("color").GetInt32())
            return false;
        if (properties.TryGetProperty("area_color", out _) && JsonFields.Int(properties, "area_color") != actual.GetProperty("area_color").GetInt32())
            return false;
        switch (operation.Kind)
        {
            case "wire":
            case "bus":
            case "signal-harness":
            case "blanket":
                var expectedVertices = properties.GetProperty("vertices_internal").EnumerateArray().ToArray();
                var actualVertices = specific.GetProperty("vertices").EnumerateArray().ToArray();
                if (expectedVertices.Length != actualVertices.Length || expectedVertices.Where((vertex, index) => !PointMatches(vertex, actualVertices[index])).Any() || !IntMatches("line_width", "line_width"))
                    return false;
                if (operation.Kind == "blanket" && (!BoolMatches("collapsed", "collapsed", false) || !IntMatches("line_style", "line_style")))
                    return false;
                if (operation.Kind == "signal-harness" && properties.TryGetProperty("harness_type", out _) && !string.Equals(RequiredString(properties, "harness_type"), specific.GetProperty("harness_type").GetString(), StringComparison.Ordinal))
                    return false;
                break;
            case "parameter-set":
            case "directive":
            case "differential-pair":
                if (!string.Equals(JsonFields.String(properties, "name", "") ?? "", specific.GetProperty("name").GetString() ?? "", StringComparison.Ordinal) || !IntMatches("orientation", "orientation") || !IntMatches("style", "style"))
                    return false;
                var actualParameters = specific.GetProperty("parameters").EnumerateObject().ToDictionary(value => value.Name, value => value.Value.GetString() ?? "", StringComparer.Ordinal);
                if (!DirectiveParameters(operation.Kind, properties).OrderBy(v => v.Key).SequenceEqual(actualParameters.OrderBy(v => v.Key)))
                    return false;
                break;
            case "line":
            case "bus-entry":
            case "rectangle":
            case "text":
            case "note":
            case "compile-mask":
            case "image":
                if (!PointMatches(properties.GetProperty("corner_internal"), specific.GetProperty("corner")) || !IntMatches("line_width", "line_width"))
                    return false;
                if (operation.Kind is "compile-mask" or "note" && !BoolMatches("collapsed", "collapsed", false))
                    return false;
                if (operation.Kind is "text" or "note" && (!BoolMatches("clip_to_rect", "clip_to_rect", false) || !IntMatches("text_margin_internal", "text_margin")
                    || properties.TryGetProperty("alignment", out _) && RequiredString(properties, "alignment") != specific.GetProperty("alignment").GetString()
                    || operation.Kind == "note" && (JsonFields.String(properties, "author", "") ?? "") != (specific.GetProperty("author").GetString() ?? "")))
                    return false;
                if (operation.Kind == "note" && (RequiredString(properties, "text") != specific.GetProperty("text").GetString() || !BoolMatches("word_wrap", "word_wrap", true) || !BoolMatches("show_border", "show_border", true)))
                    return false;
                if (operation.Kind is "rectangle" or "text" or "image")
                    if (!BoolMatches("solid", "solid", false) || !BoolMatches("transparent", "transparent", false))
                        return false;
                if (operation.Kind == "text" && (!string.Equals(RequiredString(properties, "text"), specific.GetProperty("text").GetString(), StringComparison.Ordinal) || !BoolMatches("word_wrap", "word_wrap", true) || !BoolMatches("show_border", "show_border", true)))
                    return false;
                if (operation.Kind == "image")
                {
                    var expectedPath = ServerConfig.Load().RequireAllowedPath(RequiredString(properties, "file_path"));
                    if (!string.Equals(expectedPath, specific.GetProperty("file_name").GetString(), StringComparison.OrdinalIgnoreCase) || JsonFields.Bool(properties, "embedded", true) != specific.GetProperty("embedded").GetBoolean() || !BoolMatches("keep_aspect", "keep_aspect", true))
                        return false;
                }
                break;
            case "junction":
                if (properties.TryGetProperty("size", out _) && !IntMatches("size", "size"))
                    return false;
                break;
            case "net-label":
                if (!string.Equals(RequiredString(properties, "text"), specific.GetProperty("text").GetString(), StringComparison.Ordinal))
                    return false;
                break;
            case "power-port":
                if (!string.Equals(RequiredString(properties, "name"), specific.GetProperty("name").GetString(), StringComparison.Ordinal))
                    return false;
                if (properties.TryGetProperty("style_name", out _) && PowerStyle(RequiredString(properties, "style_name")) != specific.GetProperty("style").GetInt32())
                    return false;
                break;
            case "port":
                var port = PortGeometry(properties);
                if (!string.Equals(RequiredString(properties, "name"), specific.GetProperty("name").GetString(), StringComparison.Ordinal) || specific.GetProperty("auto_size").GetBoolean() != port.autoSize)
                    return false;
                if (properties.TryGetProperty("harness_type", out _) && !string.Equals(RequiredString(properties, "harness_type"), specific.GetProperty("harness_type").GetString(), StringComparison.Ordinal))
                    return false;
                if (port.autoSize)
                {
                    // AutoSize owns width. The seed is a floor, not the shipped size;
                    // a crushed 1 mm port is a readback miss.
                    if (specific.GetProperty("width_internal").GetInt32() <= port.width)
                        return false;
                }
                else if (specific.GetProperty("width_internal").GetInt32() != port.width || specific.GetProperty("height_internal").GetInt32() != port.height)
                    return false;
                break;
            case "harness-connector":
                // AD26 normalizes its derived primary connection position on
                // serialization (for example, a 2 mm left-entry connector
                // reopens at 1.8 mm). Only demand an exact value when the IR
                // explicitly owns that optional field; the default is native-
                // derived geometry and is deliberately not an equality check.
                if (!string.Equals(RequiredString(properties, "name"), specific.GetProperty("name").GetString(), StringComparison.Ordinal) || !string.Equals(RequiredString(properties, "name"), specific.GetProperty("harness_type").GetString(), StringComparison.Ordinal) || !IntMatches("width_internal", "width_internal") || !IntMatches("height_internal", "height_internal") || !IntMatches("line_width", "line_width") || properties.TryGetProperty("primary_connection_position_internal", out _) && specific.GetProperty("primary_connection_position_internal").GetInt32() != PrimaryConnectionPosition(properties)
                    || specific.TryGetProperty("connector_side", out var connectorSide) && connectorSide.GetInt32() != HarnessExitSide(properties))
                    return false;
                if (properties.TryGetProperty("type_label_at_internal", out var typeLabelAt) && (!specific.TryGetProperty("type_label", out var typeLabel) || !PointMatches(typeLabelAt, typeLabel.GetProperty("location"))))
                    return false;
                var expectedEntries = properties.GetProperty("entries").EnumerateArray().ToArray();
                var actualEntries = specific.GetProperty("entries").EnumerateArray().ToArray();
                if (expectedEntries.Length != actualEntries.Length)
                    return false;
                var actualById = actualEntries.ToDictionary(value => value.GetProperty("stable_id").GetString()!, StringComparer.Ordinal);
                foreach (var expected in expectedEntries)
                {
                    if (!actualById.TryGetValue(RequiredString(expected, "stable_id"), out var entry) || entry.GetProperty("name").GetString() != RequiredString(expected, "name") || entry.GetProperty("side").GetInt32() != Int(expected, "side", 0) || entry.GetProperty("distance_from_top_internal").GetInt32() != Int(expected, "distance_from_top_internal", 0))
                        return false;
                    if (expected.TryGetProperty("text_color", out _) && entry.GetProperty("text_color").GetInt32() != Int(expected, "text_color", 0))
                        return false;
                    if (expected.TryGetProperty("override_display", out _) && !string.Equals(entry.GetProperty("override_display").GetString(), RequiredString(expected, "override_display"), StringComparison.Ordinal))
                        return false;
                }
                break;
            case "no-connect":
            case "no_erc":
                if (!BoolMatches("active", "active", true) || !IntMatches("rotation", "rotation"))
                    return false;
                if (properties.TryGetProperty("symbol", out _) && RequiredString(properties, "symbol") != specific.GetProperty("symbol").GetString())
                    return false;
                if (properties.TryGetProperty("suppress_all", out _) || properties.TryGetProperty("error_kinds", out _) || properties.TryGetProperty("connection_pairs", out _))
                {
                    var suppressAll = JsonFields.Bool(properties, "suppress_all", true);
                    if (suppressAll != specific.GetProperty("suppress_all").GetBoolean())
                        return false;
                    if (!suppressAll && ((JsonFields.String(properties, "error_kinds", "") ?? "") != specific.GetProperty("error_kinds").GetString() || (JsonFields.String(properties, "connection_pairs", "") ?? "") != specific.GetProperty("connection_pairs").GetString()))
                        return false;
                }
                break;
            case "component":
                // An update may name neither the designator nor the library (APPLY-KEEPLOC): only named fields are compared.
                var fromLibrary = SchematicComponentUpdate.FromLibrary(properties);
                if (properties.TryGetProperty("designator", out _) && specific.GetProperty("designator").GetString() != RequiredString(properties, "designator") || fromLibrary && (specific.GetProperty("lib_reference").GetString() != RequiredString(properties, "lib_reference") || !string.Equals(specific.GetProperty("library_path").GetString(), ServerConfig.Load().RequireAllowedPath(RequiredString(properties, "library_path")), StringComparison.OrdinalIgnoreCase)) || properties.TryGetProperty("part_id", out _) && specific.GetProperty("part_id").GetInt32() != Int(properties, "part_id", 1) || properties.TryGetProperty("comment", out _) && specific.GetProperty("comment").GetString() != RequiredString(properties, "comment") || properties.TryGetProperty("rotation", out _) && specific.GetProperty("rotation").GetInt32() != Int(properties, "rotation", 0) || properties.TryGetProperty("mirrored", out _) && specific.GetProperty("mirrored").GetBoolean() != Bool(properties, "mirrored", false))
                    return false;
                if (!SchematicComponentUpdate.JustificationMatches(properties, specific))
                    return false;
                if (!fromLibrary)
                    break;
                var expectedComponent = LibraryComponent(properties);
                if (specific.GetProperty("pin_count").GetInt32() != ComponentChildCount(expectedComponent, true))
                    return false;
                var actualCounts = specific.GetProperty("symbol_child_counts");
                foreach (var pair in ComponentSymbolChildCounts(expectedComponent))
                    if (!actualCounts.TryGetProperty(pair.Key.ToString(), out var count) || count.GetInt32() < pair.Value)
                        return false;
                break;
        }
        return true;
    }
    private static SCH.ISch_Component LibraryComponent(JsonElement properties)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(properties, "library_path"));
        var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Lib ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", path);
        return SCH.ISch_LibHelper.GetState_SchComponentByLibRef(library, RequiredString(properties, "lib_reference")) ?? throw new ApiException(404, "SCHLIB_COMPONENT_NOT_FOUND", RequiredString(properties, "lib_reference"));
    }

    private static JsonElement FindNoErcAt(JsonElement[] primitives, JsonElement properties)
    {
        if (!properties.TryGetProperty("at_internal", out var expected) || expected.ValueKind != JsonValueKind.Array || expected.GetArrayLength() != 2)
            return default;
        var x = expected[0].GetInt32();
        var y = expected[1].GetInt32();
        var matches = new List<JsonElement>();
        foreach (var primitive in primitives)
        {
            if (!primitive.TryGetProperty("specific", out var specific) || specific.GetProperty("kind").GetString() != "no_erc")
                continue;
            if (!primitive.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.Object)
                continue;
            var actualX = location.TryGetProperty("x", out var lowerX) ? lowerX.GetInt32() : location.GetProperty("X").GetInt32();
            var actualY = location.TryGetProperty("y", out var lowerY) ? lowerY.GetInt32() : location.GetProperty("Y").GetInt32();
            if (actualX == x && actualY == y)
                matches.Add(primitive);
        }
        if (matches.Count > 1)
            throw new ApiException(409, "SCHEMATIC_SYNTHETIC_ID_AMBIGUOUS", $"no_erc@{x},{y}", new
            {
                match_count = matches.Count
            });
        return matches.Count == 1 ? matches[0] : default;
    }
    private static void ValidateProperties(string kind, JsonElement properties, bool update)
    {
        JsonFields.Only(properties, $"{kind} schematic properties", PropertyFields(kind));
        if (properties.TryGetProperty("at_internal", out var at))
            Point(at, 0);
        if (properties.TryGetProperty("color", out _))
            JsonFields.Int(properties, "color");
        if (properties.TryGetProperty("area_color", out _))
            JsonFields.Int(properties, "area_color");
        if (properties.TryGetProperty("line_width", out _) && JsonFields.Int(properties, "line_width") < 0)
            throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "line_width must be non-negative.");
        switch (kind)
        {
            case "wire":
            case "bus":
                if (properties.TryGetProperty("at_internal", out _))
                    throw new ApiException(400, "REDUNDANT_DERIVED_LOCATION", "wire/bus location is derived by Altium from vertices_internal; omit at_internal.");
                var vertices = RequiredArray(properties, "vertices_internal");
                if (vertices.Length < 2)
                    throw new ApiException(400, "VERTICES_REQUIRED", kind);
                DXP.Point? previous = null;
                foreach (var vertex in vertices)
                {
                    var point = Point(vertex, 0);
                    if (previous is not null && previous.X == point.X && previous.Y == point.Y)
                        throw new ApiException(400, "ZERO_LENGTH_PRIMITIVE", $"{kind} contains duplicate consecutive vertices.");
                    previous = point;
                }
                JsonFields.Int(properties, "line_width", 0);
                break;
            case "line":
                Point(properties, "corner_internal");
                JsonFields.Int(properties, "line_width", 0);
                break;
            case "bus-entry":
                Point(properties, "at_internal");
                Point(properties, "corner_internal");
                JsonFields.Int(properties, "line_width", 0);
                break;
            case "rectangle":
                Point(properties, "corner_internal");
                JsonFields.Int(properties, "line_width", 0);
                JsonFields.Bool(properties, "solid", false);
                JsonFields.Bool(properties, "transparent", false);
                break;
            case "text":
            case "note":
                Point(properties, "corner_internal");
                JsonFields.Int(properties, "line_width", 0);
                RequiredString(properties, "text");
                JsonFields.Bool(properties, "solid", false);
                JsonFields.Bool(properties, "transparent", false);
                JsonFields.Bool(properties, "word_wrap", true);
                JsonFields.Bool(properties, "show_border", true);
                JsonFields.Bool(properties, "clip_to_rect", false);
                JsonFields.Bool(properties, "collapsed", false);
                JsonFields.String(properties, "author", "");
                if (properties.TryGetProperty("alignment", out _))
                    SchematicDirectivePlan.AlignmentEnumName(RequiredString(properties, "alignment"));
                if (properties.TryGetProperty("text_margin_internal", out _) && JsonFields.Int(properties, "text_margin_internal") < 0)
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "text_margin_internal must be non-negative.");
                break;
            case "compile-mask":
                Point(properties, "corner_internal");
                JsonFields.Int(properties, "line_width", 0);
                JsonFields.Bool(properties, "collapsed", false);
                break;
            case "image":
                Point(properties, "corner_internal");
                JsonFields.Int(properties, "line_width", 0);
                JsonFields.Bool(properties, "solid", false);
                JsonFields.Bool(properties, "transparent", false);
                JsonFields.Bool(properties, "keep_aspect", true);
                JsonFields.Bool(properties, "embedded", true);
                var image = ServerConfig.Load().RequireAllowedPath(RequiredString(properties, "file_path"));
                if (!File.Exists(image))
                    throw new ApiException(404, "IMAGE_NOT_FOUND", image);
                break;
            case "junction":
                if (properties.TryGetProperty("size", out _))
                {
                    var size = JsonFields.Int(properties, "size");
                    if (size <= 0)
                        throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "junction size must be positive.");
                }
                break;
            case "net-label":
                RequiredString(properties, "text");
                break;
            case "power-port":
                RequiredString(properties, "name");
                break;
            case "port":
                RequiredString(properties, "name");
                PortGeometry(properties);
                if (properties.TryGetProperty("harness_type", out _))
                    RequiredString(properties, "harness_type");
                break;
            case "signal-harness":
                if (properties.TryGetProperty("at_internal", out _))
                    throw new ApiException(400, "REDUNDANT_DERIVED_LOCATION", "signal harness location is derived from vertices_internal.");
                var signalVertices = RequiredArray(properties, "vertices_internal");
                if (signalVertices.Length < 2)
                    throw new ApiException(400, "VERTICES_REQUIRED", kind);
                foreach (var vertex in signalVertices)
                    Point(vertex, 0);
                JsonFields.Int(properties, "line_width", 0);
                if (properties.TryGetProperty("harness_type", out _))
                    throw new ApiException(409, "SIGNAL_HARNESS_TYPE_DERIVED", "The line's harness type is inherited from its connector; set it on the connector and verify after compile.");
                break;
            case "blanket":
                if (properties.TryGetProperty("at_internal", out _))
                    throw new ApiException(400, "REDUNDANT_DERIVED_LOCATION", "blanket location is derived from vertices_internal.");
                var blanketVertices = RequiredArray(properties, "vertices_internal");
                if (blanketVertices.Length < 3)
                    throw new ApiException(400, "VERTICES_REQUIRED", "blanket requires at least three vertices");
                foreach (var vertex in blanketVertices)
                    Point(vertex, 0);
                JsonFields.Int(properties, "line_width", 0);
                JsonFields.Bool(properties, "collapsed", false);
                if (properties.TryGetProperty("line_style", out _) && JsonFields.Int(properties, "line_style") is < 0 or > 3)
                    throw new ApiException(400, "INVALID_LINE_STYLE", "line_style is 0 solid, 1 dashed, 2 dotted or 3 dash-dotted.");
                break;
            case "parameter-set":
            case "directive":
            case "differential-pair":
                JsonFields.String(properties, "name", "");
                JsonFields.Int(properties, "orientation", 0);
                JsonFields.Int(properties, "style", 0);
                var directiveParameters = StringMap(properties, "parameters");
                if (kind == "differential-pair")
                    SchematicDirectivePlan.DifferentialPairParameters(directiveParameters);
                break;
            case "harness-connector":
                RequiredString(properties, "name");
                if (properties.TryGetProperty("type_label_at_internal", out _))
                    Point(properties, "type_label_at_internal");
                if (Int(properties, "width_internal", 0) <= 0 || Int(properties, "height_internal", 0) <= 0)
                    throw new ApiException(400, "INVALID_PRIMITIVE_DIMENSION", "harness connector dimensions must be positive.");
                JsonFields.Int(properties, "line_width", 0);
                var entries = RequiredArray(properties, "entries");
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    JsonFields.Only(entry, "harness entry", "stable_id", "name", "side", "distance_from_top_internal", "text_color", "override_display");
                    var id = RequiredString(entry, "stable_id");
                    if (!ids.Add(id))
                        throw new ApiException(400, "DUPLICATE_RESOURCE", id);
                    RequiredString(entry, "name");
                    var side = Int(entry, "side", 0);
                    if (side is < 0 or > 3)
                        throw new ApiException(400, "INVALID_HARNESS_ENTRY_SIDE", side.ToString());
                    if (entry.TryGetProperty("override_display", out _))
                        throw new ApiException(409, "HARNESS_OVERRIDE_DISPLAY_NOT_DURABLE_AD26", "AD26.8.1 discards harness-entry OverrideDisplayString during SchDoc serialization; use name.");
                    Int(entry, "distance_from_top_internal", 0);
                }
                _ = PrimaryConnectionPosition(properties);
                break;
            case "no-connect":
            case "no_erc":
                ValidateNoErcProperties(properties);
                break;
            case "component":
                // An update of a placed part needs no library: unnamed fields keep their values (APPLY-KEEPLOC).
                // library_path and lib_reference still come as a pair; library_sha256 binds a named library only.
                if (!update || SchematicComponentUpdate.FromLibrary(properties))
                {
                    var libraryPath = ServerConfig.Load().RequireAllowedPath(RequiredString(properties, "library_path"));
                    if (!File.Exists(libraryPath) || !libraryPath.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))
                        throw new ApiException(404, "SCHLIB_NOT_FOUND", libraryPath);
                    RequiredString(properties, "lib_reference");
                }
                else if (properties.TryGetProperty("library_sha256", out _))
                    throw new ApiException(400, "FIELD_REQUIRED", "library_path");
                if (properties.TryGetProperty("library_sha256", out _))
                {
                    var sha = RequiredString(properties, "library_sha256");
                    if (sha.Length != 64 || sha.Any(character => !Uri.IsHexDigit(character)) || sha.Any(char.IsUpper))
                        throw new ApiException(400, "INVALID_LIBRARY_SHA256", sha);
                }
                if (!update || properties.TryGetProperty("designator", out _))
                    RequiredString(properties, "designator");
                if (properties.TryGetProperty("part_id", out _) && Int(properties, "part_id", 1) < 1)
                    throw new ApiException(400, "INVALID_COMPONENT_PART_ID", "part_id must be positive.");
                if (properties.TryGetProperty("rotation", out _) && Int(properties, "rotation", 0) is not (0 or 90 or 180 or 270))
                    throw new ApiException(400, "INVALID_COMPONENT_ROTATION", "rotation must be 0, 90, 180 or 270.");
                if (properties.TryGetProperty("mirrored", out _))
                    JsonFields.Bool(properties, "mirrored", false);
                if (properties.TryGetProperty("comment", out _))
                    RequiredString(properties, "comment");
                ValidateAttachedTextProperties(properties, "designator_text");
                ValidateAttachedTextProperties(properties, "comment_text");
                break;
        }
    }
    private static Request Parse(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "schematic plan/apply requires an object.");
        JsonFields.Only(parameters, "schematic plan/apply params", "path", "expected_sha256", "operations", "allow_delete", "compare", "if_hash");
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "SCHEMATIC_KIND_NOT_PROMOTED", path);
        // HINTS-1: if_hash (the canonical name the other apply actions take) or expected_sha256; both = the same hash.
        var expectedSha = JsonFields.String(parameters, "expected_sha256");
        var ifHash = JsonFields.String(parameters, "if_hash");
        if (string.IsNullOrWhiteSpace(expectedSha) && string.IsNullOrWhiteSpace(ifHash))
            throw new ApiException(400, "FIELD_REQUIRED", "if_hash (or expected_sha256): the SchDoc sha256");
        if (!string.IsNullOrWhiteSpace(expectedSha) && !string.IsNullOrWhiteSpace(ifHash)
            && !FileSha256.Matches(expectedSha.Trim(), ifHash.Trim()))
            throw new ApiException(400, "INVALID_PARAMS", "if_hash and expected_sha256 differ; pass one of them.");
        var expected = (string.IsNullOrWhiteSpace(ifHash) ? expectedSha! : ifHash).Trim();
        var operationsValue = RequiredArray(parameters, "operations");
        if (operationsValue.Length == 0)
            throw new ApiException(400, "OPERATIONS_REQUIRED", "operations must be non-empty.");
        var operations = new List<Operation>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in operationsValue)
        {
            JsonFields.Only(value, "schematic operation", "action", "stable_id", "kind", "properties");
            var action = RequiredString(value, "action").ToLowerInvariant();
            if (action is not ("create" or "update" or "delete"))
                throw new ApiException(400, "INVALID_OPERATION", action);
            var stableId = RequiredString(value, "stable_id");
            if (!ids.Add(stableId))
                throw new ApiException(400, "DUPLICATE_RESOURCE", stableId);
            var kind = RequiredString(value, "kind").ToLowerInvariant();
            ObjectId(kind);
            var properties = value.TryGetProperty("properties", out var props) ? props.ValueKind == JsonValueKind.Object ? props.Clone() : throw new ApiException(400, "INVALID_FIELD_TYPE", "properties must be an object.") : JsonDocument.Parse("{}").RootElement.Clone();
            if (action == "delete" && value.TryGetProperty("properties", out _))
                throw new ApiException(400, "DELETE_PAYLOAD_FORBIDDEN", "Delete operations do not accept properties.");
            if (action != "delete")
                ValidateProperties(kind, properties, action == "update");
            operations.Add(new(action, stableId, kind, properties));
        }
        return new(path, expected, [.. operations], JsonFields.Bool(parameters, "allow_delete", false), JsonFields.Bool(parameters, "compare", false));
    }
    private static readonly string[] TextFrameFields = ["corner_internal", "line_width", "text", "solid", "transparent", "word_wrap", "show_border", "alignment", "text_margin_internal", "clip_to_rect"];
    private static string[] PropertyFields(string kind)
    {
        string[] common = ["at_internal", "color", "area_color"];
        string[] specific = kind switch
        {
            "wire" or "bus" => ["vertices_internal", "line_width"],
            "line" or "bus-entry" => ["corner_internal", "line_width"],
            "rectangle" => ["corner_internal", "line_width", "solid", "transparent"],
            "text" => [.. TextFrameFields],
            "note" => [.. TextFrameFields.Where(field => field is not ("solid" or "transparent")), "author", "collapsed"],
            "compile-mask" => ["corner_internal", "line_width", "collapsed"],
            "image" => ["corner_internal", "line_width", "file_path", "solid", "transparent", "keep_aspect", "embedded"],
            "junction" => ["size"],
            "net-label" => ["text", "rotation"],
            "power-port" => ["name", "style_name", "rotation", "show_net_name"],
            "port" => ["name", "width_internal", "height_internal", "auto_size", "io_type_name", "side", "harness_type"],
            "signal-harness" => ["vertices_internal", "line_width", "harness_type"],
            "blanket" => ["vertices_internal", "line_width", "collapsed", "line_style"],
            "parameter-set" or "directive" or "differential-pair" => ["name", "orientation", "style", "parameters"],
            "harness-connector" => ["name", "width_internal", "height_internal", "line_width", "primary_connection_position_internal", "type_label_at_internal", "entries"],
            "no-connect" or "no_erc" => ["active", "suppress_all", "error_kinds", "connection_pairs", "symbol", "rotation"],
            "component" => ["library_path", "library_sha256", "lib_reference", "designator", "part_id", "comment", "rotation", "mirrored", "designator_text", "comment_text"],
            _ => throw new ApiException(400, "UNSUPPORTED_SCHEMATIC_PRIMITIVE", kind)
        };
        return common.Concat(specific).ToArray();
    }
    private static void ValidateAttachedTextProperties(JsonElement properties, string name)
    {
        if (!properties.TryGetProperty(name, out var value))
            return;
        if (value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_ATTACHED_TEXT", name);
        JsonFields.Only(value, name, "visible", "offset_internal", "rotation", "justification");
        SchematicComponentUpdate.Justification(value, name);
        if (value.TryGetProperty("visible", out _))
            JsonFields.Bool(value, "visible", true);
        if (value.TryGetProperty("offset_internal", out var offset))
            Point(offset, 0);
        if (value.TryGetProperty("rotation", out _) && Int(value, "rotation", 0) is not (0 or 90))
            throw new ApiException(400, "INVALID_ATTACHED_TEXT_ROTATION", name);
    }
    private static DXP.Point Point(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) ? Point(value, 0) : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static DXP.Point Point(JsonElement value, int _)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2)
            throw new ApiException(400, "INVALID_POINT", "Point must have two integer coordinates.");
        if (!value[0].TryGetInt32(out var x) || !value[1].TryGetInt32(out var y))
            throw new ApiException(400, "INVALID_POINT", "Point coordinates must be 32-bit integers.");
        return new DXP.Point { X = x, Y = y };
    }
    private static JsonElement[] RequiredArray(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item))
            throw new ApiException(400, "FIELD_REQUIRED", name);
        if (item.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name} must be an array.");
        return item.EnumerateArray().Select(entry => entry.Clone()).ToArray();
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static int Int(JsonElement value, string name, int fallback) => JsonFields.Int(value, name, fallback);
    private static bool Bool(JsonElement value, string name, bool fallback) => JsonFields.Bool(value, name, fallback);
    private static SortedDictionary<string, string> StringMap(JsonElement value, string name)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (!value.TryGetProperty(name, out var map))
            return result;
        if (map.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_FIELD_TYPE", name + " must be an object.");
        foreach (var pair in map.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(pair.Name) || pair.Value.ValueKind != JsonValueKind.String)
                throw new ApiException(400, "INVALID_STRING_MAP", name);
            result[pair.Name] = pair.Value.GetString() ?? "";
        }
        return result;
    }
    private sealed record Request(string Path, string ExpectedSha256, Operation[] Operations, bool AllowDelete, bool Compare);
    private sealed record Operation(string Action, string StableId, string Kind, JsonElement Properties);
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
}

/// <summary>Altium's DoSafeFileSave can fail without an exception (read-only or locked file, a modal save error the
/// operator dismissed): it returns false and the document stays modified, while a reopen still shows the in-memory
/// edit. Every SchDoc write commits through here so a failed save fails its action (and any book apply rolls back).</summary>
internal static class SchDocSave
{
    internal static void Commit(IServerDocument document, string path)
    {
        PcbPreSave.Clear(document);
        if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")) || document.GetModified())
            throw new ApiException(422, "SCHDOC_SAVE_FAILED", "Altium did not save the sheet (read-only or locked file, or a save error); the in-memory edit is not on disk.", new
            {
                path,
                read_only = File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0
            });
    }
}
