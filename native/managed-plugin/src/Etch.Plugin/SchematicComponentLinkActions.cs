using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;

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
        foreach (var operation in operations)
        {
            var stableId = RequiredString(operation, "stable_id");
            if (!components.ContainsKey(stableId))
                throw new ApiException(404, "SCHEMATIC_COMPONENT_NOT_FOUND", stableId);
            ValidateOperation(operation);
        }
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
        using var planDocument = JsonDocument.Parse(JsonSerializer.Serialize(Plan(client, JsonSerializer.SerializeToElement(new
        {
            path,
            expected_sha256 = expected,
            operations
        }, JsonOptions.Default)), JsonOptions.Default));
        var actualPlanHash = planDocument.RootElement.GetProperty("plan_hash").GetString()!;
        var expectedPlanHash = RequiredString(parameters, "expected_plan_hash");
        if (!FixedHash(expectedPlanHash, actualPlanHash))
            throw new ApiException(409, "SCHEMATIC_COMPONENT_LINK_PLAN_STALE", "Component-link plan no longer matches native state.", new
            {
                expected = expectedPlanHash,
                actual = actualPlanHash
            });
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified())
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
                    component.SetState_LibraryPath(RequiredPath(operation, "library_path"));
                if (operation.TryGetProperty("source_library_name", out _))
                    component.SetState_SourceLibraryName(RequiredString(operation, "source_library_name"));
                if (operation.TryGetProperty("footprint_library_path", out _))
                {
                    var footprintPath = RequiredPath(operation, "footprint_library_path");
                    var implementation = FootprintImplementation(component) ?? throw new ApiException(422, "SCHEMATIC_FOOTPRINT_IMPLEMENTATION_MISSING", component.GetState_UniqueId());
                    var count = implementation.GetState_DatafileLinkCount();
                    if (count == 0)
                        throw new ApiException(422, "SCHEMATIC_FOOTPRINT_DATAFILE_LINK_MISSING", component.GetState_UniqueId());
                    for (var index = 0; index < count; index++)
                        implementation.GetState_SchDatafileLink(index).SetState_Location(footprintPath);
                    component.ValidateImplementationsCurrentState();
                }
                applied.Add(new
                {
                    stable_id = component.GetState_UniqueId(),
                    designator = Designator(component)
                });
            }
            phase = "save";
            document.SetModified(true);
            document.DoSafeFileSave("");
            phase = "close";
            Close(client, path);
            phase = "reopen";
            _ = Open(client, path);
            phase = "readback";
            var readback = Components(path).Select(Detail).ToDictionary(value => value.stable_id, StringComparer.OrdinalIgnoreCase);
            foreach (var operation in operations)
            {
                var actual = readback[RequiredString(operation, "stable_id")];
                if (operation.TryGetProperty("library_path", out var libraryPath) && !string.Equals(actual.library_path, libraryPath.GetString(), StringComparison.OrdinalIgnoreCase))
                    Mismatch(operation, actual);
                if (operation.TryGetProperty("source_library_name", out var sourceLibrary) && actual.source_library_name != sourceLibrary.GetString())
                    Mismatch(operation, actual);
                if (operation.TryGetProperty("footprint_library_path", out var footprintPath) && actual.footprint_datafiles.Any(value => !string.Equals(value.location, footprintPath.GetString(), StringComparison.OrdinalIgnoreCase)))
                    Mismatch(operation, actual);
            }
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = expected,
                output_sha256 = Hash(path),
                plan_hash = actualPlanHash,
                applied_count = applied.Count,
                applied,
                authority = "AD26 typed schematic link mutation, safe-save, close/reopen readback and rollback"
            };
        }
        catch (Exception error)
        {
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (!Hash(path).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Schematic component-link apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            throw new ApiException(422, "SCHEMATIC_COMPONENT_LINK_APPLY_ROLLED_BACK", "Component-link apply failed; the original SchDoc was restored.", new
            {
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
        return new(component.GetState_UniqueId(), Designator(component), component.GetState_LibReference(), component.GetState_LibraryPath(), component.GetState_SourceLibraryName(), implementation?.GetState_ModelName(), [.. links]);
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
    private static void ValidateOperation(JsonElement value)
    {
        JsonFields.Only(value, "schematic component link operation", "stable_id", "library_path", "source_library_name", "footprint_library_path");
        if (value.EnumerateObject().Count() == 1)
            throw new ApiException(400, "LINK_FIELDS_REQUIRED", "At least one link field is required.");
        foreach (var name in new[] { "library_path", "footprint_library_path" })
            if (value.TryGetProperty(name, out _))
                _ = RequiredPath(value, name);
    }
    private static IServerDocument Open(IClient client, string path) => IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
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
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        File.Copy(path, backup, false);
        return backup;
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string HashJson(JsonElement value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions.Default)))).ToLowerInvariant();
    private static bool FixedHash(string expected, string actual) => expected.Length == 64 && actual.Length == 64 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected.ToLowerInvariant()), Encoding.ASCII.GetBytes(actual.ToLowerInvariant()));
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
    private sealed record LinkDetail(string stable_id, string designator, string lib_reference, string library_path, string source_library_name, string? footprint_model, DatafileDetail[] footprint_datafiles);
}
