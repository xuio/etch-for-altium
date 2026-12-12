using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Hash-bound native SchDoc source-library and footprint-link relocation.</summary>
internal static class SchematicComponentLinkActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.component_links.inspect params", "path", "artifact_path");
        var path = RequireSchDoc(parameters);
        var document = Open(client, path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic.component_links.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        {
            return InspectionArtifacts.Complete(parameters, guard.Seal(new
            {
                path,
                sha256 = Hash(path),
                component_count = Components(path).Length,
                components = Components(path).Select(Detail).OrderBy(value => value.designator, StringComparer.OrdinalIgnoreCase).ToArray(),
                authority = "AD26 typed ISch_Component and ISch_Implementation datafile links"
            }));
        }
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.component_links.plan params", "path", "expected_sha256", "operations");
        var path = RequireSchDoc(parameters);
        var expected = RequiredString(parameters, "expected_sha256");
        RequireHash(path, expected);
        var operations = Operations(parameters);
        var document = Open(client, path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic.component_links.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var components = Components(path).ToDictionary(value => value.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase);
        // OWN-2 (H165): an operation selects its component by stable_id or by a unique designator; the plan keeps uids only.
        var candidates = components.Values.Select(value => new ComponentSelectorCore.Candidate(value.GetState_UniqueId(), Designator(value))).ToArray();
        var unchanged = new List<string>();
        var changed = new List<JsonElement>();
        var resolved = new List<JsonObject>();
        foreach (var requested in operations)
        {
            if (requested.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "COMPONENT_SELECTOR_INVALID", "Each operation must be an object.");
            var resolution = ComponentSelectorCore.Resolve(JsonNode.Parse(requested.GetRawText())!.AsObject(), candidates);
            switch (resolution.ErrorCode)
            {
                case "COMPONENT_SELECTOR_INVALID": throw new ApiException(400, "COMPONENT_SELECTOR_INVALID", resolution.Message);
                case "SCHEMATIC_DESIGNATOR_AMBIGUOUS": throw new ApiException(409, "SCHEMATIC_DESIGNATOR_AMBIGUOUS", resolution.Message, new { candidates = resolution.Candidates });
                case not null: throw new ApiException(404, "SCHEMATIC_COMPONENT_NOT_FOUND", resolution.Message);
            }
            var operation = resolution.Selector == "stable_id" ? requested : JsonSerializer.SerializeToElement(resolution.Operation, JsonOptions.Default);
            var stableId = RequiredString(operation, "stable_id");
            var component = components[stableId];
            resolved.Add(ComponentSelectorCore.Resolved(resolution));
            ValidateOperation(operation, path);
            if (Matches(operation, Detail(component), path))
                unchanged.Add(stableId);
            else
                changed.Add(operation);
        }
        operations = [.. changed];
        var plan = new
        {
            schema = "org.etch.schematic-component-links-plan",
            version = "1.0.0",
            path,
            input_sha256 = expected,
            operations
        };
        return guard.Seal(new
        {
            plan,
            plan_hash = HashJson(JsonSerializer.SerializeToElement(plan, JsonOptions.Default)),
            operation_count = operations.Length,
            unchanged = unchanged.ToArray(),
            resolved = resolved.ToArray(),
            authority = "hash-bound AD26 schematic component-link plan"
        });
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.component_links.apply params", "path", "expected_sha256", "expected_plan_hash", "operations");
        var path = RequireSchDoc(parameters);
        var expected = RequiredString(parameters, "expected_sha256");
        RequireHash(path, expected);
        var operations = Operations(parameters);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        // LOADMOD1: captured before the internal plan below opens a closed sheet itself (job-opened, not operator-open)
        using var planDocument = JsonDocument.Parse(JsonSerializer.Serialize(Plan(client, JsonSerializer.SerializeToElement(new
        {
            path,
            expected_sha256 = expected,
            operations
        }, JsonOptions.Default)), JsonOptions.Default));
        var actualPlanHash = planDocument.RootElement.GetProperty("plan_hash").GetString()!;
        operations = planDocument.RootElement.GetProperty("plan").GetProperty("operations").EnumerateArray().Select(item => item.Clone()).ToArray();
        var expectedPlanHash = RequiredString(parameters, "expected_plan_hash");
        if (!FixedHash(expectedPlanHash, actualPlanHash))
            throw new ApiException(409, "SCHEMATIC_COMPONENT_LINK_PLAN_STALE", "Component-link plan no longer matches native state.", new
            {
                expected = expectedPlanHash,
                actual = actualPlanHash
            });
        if (operations.Length == 0)
            return new
            {
                status = "unchanged",
                path,
                input_sha256 = expected,
                output_sha256 = expected,
                output_content_sha256 = SchDocContentHash.TrySha256(path),
                plan_hash = actualPlanHash,
                applied_count = 0,
                applied = Array.Empty<object>(),
                authority = "AD26 typed schematic link plan: nothing to change, document not saved"
            };
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to rebase an already-modified SchDoc.", new
            {
                path
            });
        var backup = Backup(path);
        var phase = "open";
        try
        {
            var document = Open(client, path);
            var components = Components(path).ToDictionary(value => value.GetState_UniqueId(), StringComparer.OrdinalIgnoreCase);
            var applied = new List<object>();
            foreach (var operation in operations)
            {
                phase = "update-component-link";
                var component = components[RequiredString(operation, "stable_id")];
                if (operation.TryGetProperty("library_path", out _))
                    component.SetState_LibraryPath(LibraryPath(operation, "library_path"));
                if (operation.TryGetProperty("source_library_name", out _))
                    component.SetState_SourceLibraryName(RequiredString(operation, "source_library_name"));
                if (operation.TryGetProperty("footprint_library_path", out _))
                {
                    var footprintPath = LibraryPath(operation, "footprint_library_path");
                    var implementation = FootprintImplementation(component) ?? throw new ApiException(422, "SCHEMATIC_FOOTPRINT_IMPLEMENTATION_MISSING", component.GetState_UniqueId());
                    var count = implementation.GetState_DatafileLinkCount();
                    if (count == 0)
                        throw new ApiException(422, "SCHEMATIC_FOOTPRINT_DATAFILE_LINK_MISSING", component.GetState_UniqueId());
                    for (var index = 0; index < count; index++)
                        implementation.GetState_SchDatafileLink(index).SetState_Location(footprintPath);
                    component.ValidateImplementationsCurrentState();
                }
                if (operation.TryGetProperty("si_model", out var siModel))
                {
                    phase = "update-si-model";
                    SetSiModel(component, siModel, path);
                }
                applied.Add(new
                {
                    stable_id = component.GetState_UniqueId(),
                    designator = Designator(component)
                });
            }
            phase = "save";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            phase = "close";
            Close(client, path);
            phase = "reopen";
            _ = Open(client, path);
            phase = "readback";
            var readback = Components(path).Select(Detail).ToDictionary(value => value.stable_id, StringComparer.OrdinalIgnoreCase);
            foreach (var operation in operations)
            {
                var actual = readback[RequiredString(operation, "stable_id")];
                if (operation.TryGetProperty("library_path", out _) && !ComponentLinkPathCore.Same(actual.library_path, LibraryPath(operation, "library_path")))
                    Mismatch(operation, actual);
                if (operation.TryGetProperty("source_library_name", out var sourceLibrary) && actual.source_library_name != sourceLibrary.GetString())
                    Mismatch(operation, actual);
                if (operation.TryGetProperty("footprint_library_path", out _) && actual.footprint_datafiles.Any(value => !ComponentLinkPathCore.Same(value.location, LibraryPath(operation, "footprint_library_path"))))
                    Mismatch(operation, actual);
                if (operation.TryGetProperty("si_model", out _) && !SiModelMatches(operation, actual, path))
                    Mismatch(operation, actual);
            }
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = expected,
                output_sha256 = Hash(path),
                output_content_sha256 = SchDocContentHash.TrySha256(path),
                plan_hash = actualPlanHash,
                applied_count = applied.Count,
                applied,
                authority = "AD26 typed schematic link mutation, safe-save, close/reopen readback and rollback"
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // LINKSBAK2: rollback_verified in the reply (CLOSEAUDIT5 pattern)
            var rollbackVerified = true;
            try
            {
                // Clear the flag first: closing a modified document raises Altium's save prompt.
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
                Close(client, path);
                File.Copy(backup, path, true);
                if (!FileSha256.Matches(expected, Hash(path)))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Schematic component-link apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // LINKSBAK2 (CLOSEAUDIT6D pattern)
            throw new ApiException(422, "SCHEMATIC_COMPONENT_LINK_APPLY_ROLLED_BACK", "Component-link apply failed; the original SchDoc was restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                phase,
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                backup
            });
        }
    }

    private static SCHInterfaces.IImplementation? FootprintImplementation(SCH.ISch_Component component)
    {
        var typed = (SCHInterfaces.ISchComponent)component;
        return typed.GetState_ImplementationCurrentByModelType("PCBLIB") ?? typed.GetState_ImplementationCurrentByModelType("Footprint");
    }
    private static LinkDetail Detail(SCH.ISch_Component component)
    {
        var implementation = FootprintImplementation(component);
        var links = new List<DatafileDetail>();
        if (implementation is not null)
            for (var index = 0; index < implementation.GetState_DatafileLinkCount(); index++)
            {
                var link = implementation.GetState_SchDatafileLink(index);
                links.Add(new(link.GetState_EntityName(), link.GetState_Location(), link.GetState_FileKind()));
            }
        var siModels = SiImplementations(component).Select(value =>
        {
            var files = new List<DatafileDetail>();
            for (var index = 0; index < value.GetState_DatafileLinkCount(); index++)
            {
                var link = value.GetState_SchDatafileLink(index);
                files.Add(new(link.GetState_EntityName(), link.GetState_Location(), link.GetState_FileKind()));
            }
            return new SiModelDetail(value.GetState_ModelName(), value.GetState_Description(), value.GetState_IsCurrent(), [.. files]);
        }).ToArray();
        return new(component.GetState_UniqueId(), Designator(component), component.GetState_LibReference(), component.GetState_LibraryPath(), component.GetState_SourceLibraryName(), implementation?.GetState_ModelName(), [.. links], siModels);
    }
    private static string Designator(SCH.ISch_Component component) => SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "";
    private static SCH.ISch_Component[] Components(string path)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
        var values = new List<SCH.ISch_Component>();
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (item.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    values.Add((SCH.ISch_Component)item);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return [.. values];
    }
    private static JsonElement[] Operations(JsonElement parameters) => parameters.TryGetProperty("operations", out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(item => item.Clone()).ToArray() : throw new ApiException(400, "OPERATIONS_REQUIRED", "operations must be an array.");
    private static void ValidateOperation(JsonElement value, string schDoc)
    {
        JsonFields.Only(value, "schematic component link operation", "stable_id", "library_path", "source_library_name", "footprint_library_path", "si_model");
        if (value.EnumerateObject().Count() == 1)
            throw new ApiException(400, "LINK_FIELDS_REQUIRED", "At least one link field is required.");
        foreach (var name in new[] { "library_path", "footprint_library_path" })
            if (value.TryGetProperty(name, out _))
                _ = LibraryPath(value, name);
        if (value.TryGetProperty("si_model", out var si) && si.ValueKind != JsonValueKind.Null)
        {
            if (si.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "SI_MODEL_INVALID", "si_model must be an object, or null to remove the component's SI models.");
            JsonFields.Only(si, "si_model", "model_name", "description", "ibis_file", "ibis_component", "file_kind");
            _ = RequiredString(si, "model_name");
            _ = RequiredString(si, "ibis_component");
            _ = IbisLocation(si, schDoc);
        }
    }

    /// <summary>The IBIS file as the SchDoc stores it: relative to the SchDoc's folder, so the project moves intact.</summary>
    private static string IbisLocation(JsonElement si, string schDoc)
    {
        var full = RequiredPath(si, "ibis_file");
        var relative = Path.GetRelativePath(Path.GetDirectoryName(schDoc)!, full);
        if (Path.IsPathRooted(relative))
            throw new ApiException(400, "SI_MODEL_IBIS_NOT_RELATIVE", "The IBIS file must be on the SchDoc's drive so the link can be project-relative.", new { ibis_file = full });
        return relative;
    }

    private static bool Matches(JsonElement operation, LinkDetail actual, string schDoc)
    {
        if (operation.TryGetProperty("library_path", out _) && !ComponentLinkPathCore.Same(actual.library_path, LibraryPath(operation, "library_path")))
            return false;
        if (operation.TryGetProperty("source_library_name", out var sourceLibrary) && actual.source_library_name != sourceLibrary.GetString())
            return false;
        if (operation.TryGetProperty("footprint_library_path", out _) && (actual.footprint_datafiles.Length == 0 || actual.footprint_datafiles.Any(value => !ComponentLinkPathCore.Same(value.location, LibraryPath(operation, "footprint_library_path")))))
            return false;
        return !operation.TryGetProperty("si_model", out _) || SiModelMatches(operation, actual, schDoc);
    }

    private static bool SiModelMatches(JsonElement operation, LinkDetail actual, string schDoc)
    {
        var si = operation.GetProperty("si_model");
        if (si.ValueKind == JsonValueKind.Null)
            return actual.si_models.Length == 0;
        if (actual.si_models.Length != 1)
            return false;
        var model = actual.si_models[0];
        return model.model_name == RequiredString(si, "model_name")
            && model.description == (JsonFields.String(si, "description", "") ?? "")
            && model.is_current
            && model.datafiles.Length == 1
            && model.datafiles[0].entity_name == RequiredString(si, "ibis_component")
            && string.Equals(model.datafiles[0].location, IbisLocation(si, schDoc), StringComparison.OrdinalIgnoreCase)
            && model.datafiles[0].file_kind == (JsonFields.String(si, "file_kind", "IBIS") ?? "IBIS");
    }

    /// <summary>Replace the component's SI implementations by one current SI implementation whose single datafile link
    /// names the IBIS [Component] and the project-relative IBIS file; null removes them.</summary>
    private static void SetSiModel(SCH.ISch_Component native, JsonElement si, string schDoc)
    {
        var component = (SCHInterfaces.ISchComponent)native;
        foreach (var existing in SiImplementations(native))
            component.RemoveImplementation(existing);
        if (si.ValueKind != JsonValueKind.Null)
        {
            var implementation = component.AddImplementation(RequiredString(si, "model_name"), "SI", JsonFields.String(si, "description", "") ?? "");
            implementation.SetState_IsCurrent(true);
            implementation.AddDataFileLink(RequiredString(si, "ibis_component"), IbisLocation(si, schDoc), JsonFields.String(si, "file_kind", "IBIS") ?? "IBIS");
        }
        component.ValidateImplementationsCurrentState();
    }

    /// <summary>Every SI implementation child (the component iterator also sees non-current ones).</summary>
    private static SCHInterfaces.IImplementation[] SiImplementations(SCH.ISch_Component component)
    {
        var result = new List<SCHInterfaces.IImplementation>();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
        if (iterator is null)
            return [];
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eImplementation"))
                    continue;
                var implementation = (SCHInterfaces.IImplementation)(object)value;
                if (string.Equals(implementation.GetState_ModelType(), "SI", StringComparison.OrdinalIgnoreCase))
                    result.Add(implementation);
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        return [.. result];
    }
    private static IServerDocument Open(IClient client, string path) => OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
    private static void Close(IClient client, string path)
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
    private static string RequireSchDoc(JsonElement value)
    {
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(value, "path"));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        return path;
    }
    private static string RequiredPath(JsonElement value, string name)
    {
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(value, name));
        if (!File.Exists(path))
            throw new ApiException(404, "LINK_FILE_NOT_FOUND", path);
        return path;
    }
    /// <summary>The one normalised library path plan, apply and readback share (LINKSPATH1): allowed-root full path,
    /// a library kind Altium accepts for the field, and an existing file.</summary>
    private static string LibraryPath(JsonElement value, string name)
    {
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(value, name));
        if (ComponentLinkPathCore.KindError(name, path) is { } message)
            throw new ApiException(400, ComponentLinkPathCore.KindInvalid, message, new { field = name, path, accepted = ComponentLinkPathCore.Kinds[name] });
        if (!File.Exists(path))
            throw new ApiException(404, "LINK_FILE_NOT_FOUND", path);
        return path;
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string HashJson(JsonElement value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions.Default)))).ToLowerInvariant();
    private static bool FixedHash(string expected, string actual) => FileSha256.Matches(expected, actual);
    private static void RequireHash(string path, string expected)
    {
        var actual = Hash(path);
        if (!FixedHash(expected, actual))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
    }
    private static void Mismatch(JsonElement operation, LinkDetail actual) => throw new ApiException(422, "SCHEMATIC_COMPONENT_LINK_READBACK_MISMATCH", actual.stable_id, new { operation, actual });
    private sealed record DatafileDetail(string entity_name, string location, string file_kind);
    private sealed record SiModelDetail(string model_name, string description, bool is_current, DatafileDetail[] datafiles);
    private sealed record LinkDetail(string stable_id, string designator, string lib_reference, string library_path, string source_library_name, string? footprint_model, DatafileDetail[] footprint_datafiles, SiModelDetail[] si_models);
}
