using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Materialize managed symbol instances. XY/orientation are derived and never applied to an existing UniqueID.</summary>
internal static class SymbolPlacementActions
{
    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "symbol.placement.plan params", "desired", "desired_path", "observed", "catalog", "library_path");
        return new
        {
            schema = "org.etch.symbol-placement-plan",
            version = "1.0.0",
            authority = "host-side symbol intent plan; native apply creates missing instances only; no object-model access",
            status = "host-authoritative"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "symbol.placement.apply params", "project_path", "desired", "desired_path", "expected_desired_hash", "placement", "placement_path", "library_path", "expected_library_hash");
        var desired = Desired(parameters);
        var expected = JsonFields.String(parameters, "expected_desired_hash");
        if (string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "SYMBOL_PLAN_HASH_REQUIRED", "Apply requires the host plan desired_hash.");
        var placement = Placement(parameters);
        var projectPath = ServerConfig.Load().RequireAllowedPath(Required(parameters, "project_path"));
        var libraryPath = ServerConfig.Load().RequireAllowedPath(Required(parameters, "library_path"));
        var expectedLibrary = NormalizeHash(Required(parameters, "expected_library_hash"));
        if (!File.Exists(projectPath))
            throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", projectPath);
        if (!File.Exists(libraryPath))
            throw new ApiException(404, "SCHLIB_NOT_FOUND", libraryPath);
        if (desired.TryGetProperty("schema", out var schema) && schema.GetString() != "org.etch.symbol-placement")
            throw new ApiException(400, "SYMBOL_SCHEMA_REQUIRED", "desired must be org.etch.symbol-placement.");
        var actualLibrary = HashFile(libraryPath);
        if (!string.Equals(actualLibrary, expectedLibrary, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "LIBRARY_HASH_STALE", "SchLib content hash changed; refusing to instantiate from a stale library.", new
            {
                expected = expectedLibrary,
                actual = actualLibrary,
                library_path = libraryPath
            });
        var projectRoot = Path.GetDirectoryName(projectPath)!;
        var materialized = new List<object>();
        try
        {
            var groups = placement.GetProperty("objects").EnumerateArray().GroupBy(value => Required(value, "sheet"), StringComparer.OrdinalIgnoreCase)
                .Select(group => (Path: Path.Combine(projectRoot, group.Key + ".SchDoc"), Objects: group.ToList())).ToArray();
            foreach (var (path, _) in groups)
                if (!File.Exists(path))
                    throw new ApiException(404, "SHEET_NOT_FOUND", path);
            // The target sheets come from the placement recipe (sheet name + project folder), not from a
            // *_path parameter, so the lifecycle cannot see them: lease them before the first open, and the
            // project's own documents before the compile below, or reconciliation reports them as
            // UNEXPECTED_DOCUMENT_OPENED after a successful apply.
            AutomationModule.LeaseDocumentPaths(groups.Select(group => group.Path).ToArray());
            foreach (var (path, objects) in groups)
                materialized.Add(ApplySheet(client, path, libraryPath, objects));
            var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
            {
                project_path = projectPath
            }, JsonOptions.Default));
            AutomationModule.LeaseDocumentPaths(Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
                .Where(value => !string.IsNullOrWhiteSpace(value) && File.Exists(value!)).Select(value => value!).ToArray());
            project.DM_ClearViolations();
            if (!project.DM_Compile())
                throw new ApiException(422, "SYMBOL_COMPILE_FAILED", projectPath, new
                {
                    violation_count = project.DM_ViolationCount()
                });
            return new
            {
                status = "applied",
                project_path = projectPath,
                desired_hash = expected,
                library_hash = "sha256:" + actualLibrary,
                compile_success = true,
                sheets = materialized,
                authority = "create-only component instantiate from a published SchLib; existing UniqueIDs are never moved"
            };
        }
        catch (Exception applyError)
        {
            throw new ApiException(422, "SYMBOL_APPLY_FAILED", "Symbol placement apply failed.", new
            {
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    private static object ApplySheet(IClient client, string path, string libraryPath, List<JsonElement> objects)
    {
        var existing = ExistingUniqueIds(client, path);
        var operations = new List<object>();
        foreach (var item in objects.Where(value => Required(value, "kind") == "component"))
        {
            var stableId = Required(item, "stable_id");
            if (existing.Contains(stableId))
                continue;
            var at = ToInternal(item.GetProperty("at_nm"));
            operations.Add(new
            {
                action = "create",
                stable_id = stableId,
                kind = "component",
                properties = new
                {
                    library_path = libraryPath,
                    lib_reference = Required(item, "lib_reference"),
                    designator = Required(item, "designator"),
                    part_id = item.TryGetProperty("part_id", out var part) && part.ValueKind == JsonValueKind.Number ? part.GetInt32() : 1,
                    at_internal = at
                }
            });
        }
        if (operations.Count > 0)
            SchematicActions.Apply(client, JsonSerializer.SerializeToElement(new
            {
                path,
                expected_sha256 = HashFile(path),
                operations
            }, JsonOptions.Default));
        return new
        {
            path,
            sha256 = HashFile(path),
            created = operations.Count,
            skipped_existing = objects.Count(value => Required(value, "kind") == "component") - operations.Count
        };
    }

    private static HashSet<string> ExistingUniqueIds(IClient client, string path)
    {
        var inspect = SchematicActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path,
            include_primitives = true,
            page_offset = 0,
            page_limit = 5000
        }, JsonOptions.Default));
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(inspect, JsonOptions.Default));
        var root = document.RootElement;
        var primitives = root.TryGetProperty("primitives", out var list) ? list : root.GetProperty("result").GetProperty("primitives");
        return primitives.EnumerateArray().Select(UniqueId).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static string? UniqueId(JsonElement value)
    {
        if (!value.TryGetProperty("unique_id", out var id) || id.ValueKind != JsonValueKind.String)
            return null;
        return id.GetString();
    }

    private static int[] ToInternal(JsonElement point) =>
        [NativeUnits.NanometersToCoord(point[0].GetInt64()), NativeUnits.NanometersToCoord(point[1].GetInt64())];

    private static JsonElement Desired(JsonElement parameters)
    {
        if (parameters.TryGetProperty("desired", out var desired) && desired.ValueKind == JsonValueKind.Object)
            return desired;
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "desired_path"));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.Clone();
    }

    private static JsonElement Placement(JsonElement parameters)
    {
        if (parameters.TryGetProperty("placement", out var placement) && placement.ValueKind == JsonValueKind.Object)
            return placement;
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "placement_path"));
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement.Clone();
        if (root.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "PLACEMENT_REQUIRED", "Apply requires the host placement recipe.");
        return root;
    }

    private static string Required(JsonElement parameters, string name)
    {
        var value = JsonFields.String(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
            throw new ApiException(400, "FIELD_REQUIRED", name);
        return value;
    }

    private static string NormalizeHash(string value) => value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value;

    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
}
