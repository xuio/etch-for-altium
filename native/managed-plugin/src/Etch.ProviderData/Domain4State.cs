using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Strict, Altium-free contracts for etch Domain 4 state and generated evidence.
/// Native readers/writers project through these contracts; the contracts never
/// infer or silently retain unknown fields.
/// </summary>
public static class Domain4State
{
    public const string LedgerSchema = "org.etch.release-artifact-ledger";
    private static readonly string[] CommonFields = ["schema", "version", "address", "resource_type", "ownership", "spec", "altium"];
    private static readonly Dictionary<string, IReadOnlyDictionary<string, string[]>> Contracts = new(StringComparer.Ordinal)
    {
        ["org.etch.output-job-resource"] = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["media"] = ["name", "medium_kind", "output_path", "variant_name", "enabled", "print_order"],
            ["generator"] = ["name", "native_generator", "media_address", "enabled", "output_path", "variant_name", "settings", "expected_products"],
            ["release-setting"] = ["name", "value"]
        },
        ["org.etch.project-variant-resource"] = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["dependency-set"] = ["sources"],
            ["component-correlation"] = ["physical_designator", "logical_designator", "source_relative_path", "library_reference", "source_library", "footprint"],
            ["variant"] = ["name", "description", "parameters"],
            ["component-variation"] = ["variant_address", "component_address", "fitted", "alternate_part", "parameters"]
        },
        ["org.etch.draftsman-resource"] = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["document"] = ["name", "source_pcb_path", "template_path", "units"],
            ["page"] = ["name", "index", "width_nm", "height_nm", "template_path"],
            ["item"] = ["item_kind", "page_address", "unique_id", "at_nm", "bounds_nm", "rotation_udeg", "source_address", "settings", "text", "asset_hash", "drill_intent"],
            ["drill-evidence"] = ["source_topology", "item_summaries"]
        },
        ["org.etch.workspace-resource"] = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["workspace"] = ["name", "settings"],
            ["member"] = ["project_path", "order", "enabled"]
        }
    };

    public static JsonObject ValidateResource(JsonObject resource)
    {
        RequireOnly(resource, "Domain 4 resource", CommonFields);
        var schema = RequiredString(resource, "schema");
        if (!Contracts.TryGetValue(schema, out var types))
            throw new InvalidDataException("Unsupported Domain 4 resource schema: " + schema);
        if (RequiredString(resource, "version") != DesignMerkle.Version)
            throw new InvalidDataException("Domain 4 resource is not IR v2.");
        _ = RequiredString(resource, "address");
        var resourceType = RequiredString(resource, "resource_type");
        if (!types.TryGetValue(resourceType, out var specFields))
            throw new InvalidDataException($"Unsupported {schema} resource_type: {resourceType}");
        var ownership = RequiredString(resource, "ownership");
        if (ownership is not ("managed" or "imported" or "observe"))
            throw new InvalidDataException("Invalid Domain 4 ownership: " + ownership);
        var spec = resource["spec"] as JsonObject ?? throw new InvalidDataException("Domain 4 resource requires spec.");
        RequireOnly(spec, resourceType + " spec", specFields);
        ValidateRequiredSpec(resourceType, spec, ownership);
        if (resource["altium"] is JsonObject altium)
        {
            RequireOnly(altium, "altium envelope", "object_kind", "round_trip_required", "properties");
            _ = RequiredString(altium, "object_kind");
            if (altium["round_trip_required"]?.GetValue<bool>() != true)
                throw new InvalidDataException("altium.round_trip_required must be true.");
            if (altium["properties"] is not JsonObject)
                throw new InvalidDataException("altium.properties must be an object.");
        }
        var result = resource.DeepClone().AsObject();
        result["content_hash"] = DesignMerkle.QualifiedHash(result);
        return result;
    }

    public static JsonObject BuildArtifactLedger(JsonObject request)
    {
        RequireOnly(request, "artifact-ledger request", "schema", "version", "run_id", "source", "generator", "variant", "artifact_root", "started_utc", "finished_utc", "expected_paths");
        if (RequiredString(request, "schema") != "org.etch.release-artifact-request" || RequiredString(request, "version") != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported artifact-ledger request.");
        var runId = RequiredString(request, "run_id");
        var source = request["source"] as JsonObject ?? throw new InvalidDataException("Artifact request requires source.");
        RequireOnly(source, "artifact source", "document_hashes", "library_hashes", "plan_hash", "provider_fingerprint");
        ValidateHashObject(source["document_hashes"], "document_hashes");
        ValidateHashObject(source["library_hashes"], "library_hashes");
        RequireHash(source, "plan_hash");
        RequireHash(source, "provider_fingerprint");
        var generator = request["generator"] as JsonObject ?? throw new InvalidDataException("Artifact request requires generator.");
        RequireOnly(generator, "artifact generator", "identity", "settings_hash", "outjob_hash");
        _ = RequiredString(generator, "identity");
        RequireHash(generator, "settings_hash");
        RequireHash(generator, "outjob_hash");
        if (request["variant"] is not null && request["variant"] is not JsonValue)
            throw new InvalidDataException("variant must be a string or null.");
        _ = RequiredString(request, "started_utc");
        _ = RequiredString(request, "finished_utc");
        var root = Path.GetFullPath(RequiredString(request, "artifact_root"));
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException(root);
        var allowEmpty = new HashSet<string>(StringComparer.Ordinal);
        var expected = request["expected_paths"]?.AsArray().Select(item => ExpectedPathEntry(item, allowEmpty))
            .ToArray() ?? throw new InvalidDataException("Artifact request requires expected_paths.");
        if (expected.Length == 0 || expected.Distinct(StringComparer.Ordinal).Count() != expected.Length)
            throw new InvalidDataException("Expected artifact paths must be nonempty and unique.");
        var actual = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        if (!actual.SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("Artifact directory does not exactly match expected_paths.");
        var artifacts = new JsonArray();
        foreach (var relative in expected.Order(StringComparer.Ordinal))
        {
            var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Artifact symlinks/reparse points are forbidden: " + relative);
            var info = new FileInfo(path);
            if (info.Length == 0 && !allowEmpty.Contains(relative))
                throw new InvalidDataException("Zero-byte artifact: " + relative);
            var artifact = new JsonObject
            {
                ["relative_path"] = relative,
                ["media_type"] = MediaType(path),
                ["bytes"] = info.Length,
                ["sha256"] = HashFile(path)
            };
            if (info.Length == 0)
                artifact["declared_empty"] = true;
            artifacts.Add(artifact);
        }
        var ledger = new JsonObject
        {
            ["schema"] = LedgerSchema,
            ["version"] = DesignMerkle.Version,
            ["run_id"] = runId,
            ["source"] = source.DeepClone(),
            ["generator"] = generator.DeepClone(),
            ["variant"] = request["variant"]?.DeepClone(),
            ["artifact_root"] = root.Replace('\\', '/'),
            ["started_utc"] = request["started_utc"]!.DeepClone(),
            ["finished_utc"] = request["finished_utc"]!.DeepClone(),
            ["artifacts"] = artifacts
        };
        ledger["content_hash"] = ArtifactLedgerHash(ledger);
        return ledger;
    }

    /// <summary>One expected_paths entry: a relative path, or {"path": ..., "allow_empty": true|false}. allow_empty
    /// (P06 ruling) admits a zero-byte artifact, which the ledger then records as declared_empty.</summary>
    public static string ExpectedPathEntry(JsonNode? item, ISet<string> allowEmpty)
    {
        if (item is JsonObject entry)
        {
            RequireOnly(entry, "expected path entry", "path", "allow_empty");
            var path = NormalizeRelativePath(RequiredString(entry, "path"));
            var flag = entry["allow_empty"] is null ? false
                : entry["allow_empty"] is JsonValue value && value.TryGetValue<bool>(out var allowed) ? allowed
                : throw new InvalidDataException("allow_empty must be a boolean.");
            if (flag)
                allowEmpty.Add(path);
            return path;
        }
        return NormalizeRelativePath(item is JsonValue text && text.TryGetValue<string>(out var raw) ? raw
            : throw new InvalidDataException("Expected path must be a string or an object."));
    }

    public static JsonObject VerifyArtifactLedger(JsonObject ledger, bool rehashFiles)
    {
        RequireOnly(ledger, "artifact ledger", "schema", "version", "run_id", "source", "generator", "variant", "artifact_root", "started_utc", "finished_utc", "artifacts", "content_hash");
        if (RequiredString(ledger, "schema") != LedgerSchema || RequiredString(ledger, "version") != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported artifact ledger.");
        var expectedHash = RequiredString(ledger, "content_hash");
        if (!FileSha256.Matches(expectedHash, ArtifactLedgerHash(ledger)))
            throw new InvalidDataException("Artifact ledger content_hash mismatch.");
        var root = Path.GetFullPath(RequiredString(ledger, "artifact_root"));
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        long bytes = 0;
        foreach (var item in ledger["artifacts"]?.AsArray() ?? throw new InvalidDataException("Artifact ledger requires artifacts."))
        {
            var artifact = item as JsonObject ?? throw new InvalidDataException("Artifact entry must be an object.");
            RequireOnly(artifact, "artifact entry", "relative_path", "media_type", "bytes", "sha256", "declared_empty");
            var relative = NormalizeRelativePath(RequiredString(artifact, "relative_path"));
            if (!paths.Add(relative))
                throw new InvalidDataException("Duplicate artifact path: " + relative);
            var declaredBytes = artifact["bytes"]?.GetValue<long>() ?? throw new InvalidDataException("Artifact entry requires bytes.");
            var declaredEmpty = artifact["declared_empty"] is JsonValue empty && empty.TryGetValue<bool>(out var isEmpty) && isEmpty;
            if (artifact["declared_empty"] is not null && !(declaredEmpty && declaredBytes == 0))
                throw new InvalidDataException("declared_empty is only valid as true on a zero-byte artifact.");
            if (declaredBytes <= 0 && !declaredEmpty)
                throw new InvalidDataException("Artifact bytes must be positive.");
            RequireHash(artifact, "sha256");
            if (rehashFiles)
            {
                var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!File.Exists(path) || new FileInfo(path).Length != declaredBytes || HashFile(path) != RequiredString(artifact, "sha256"))
                    throw new InvalidDataException("Artifact file no longer matches ledger: " + relative);
            }
            bytes += declaredBytes;
            count++;
        }
        return new JsonObject { ["status"] = "verified", ["ledger_hash"] = expectedHash, ["artifact_count"] = count, ["artifact_bytes"] = bytes, ["files_rehashed"] = rehashFiles };
    }

    public static JsonObject ArtifactLedgerHashPayload(JsonObject ledger)
    {
        var payload = ledger.DeepClone().AsObject();
        payload.Remove("content_hash");
        payload.Remove("artifact_root");
        return payload;
    }

    public static string ArtifactLedgerHash(JsonObject ledger) => DesignMerkle.QualifiedHash(ArtifactLedgerHashPayload(ledger));

    private static void ValidateRequiredSpec(string type, JsonObject spec, string ownership)
    {
        switch (type)
        {
            case "dependency-set":
                var sources = spec["sources"]?.AsArray() ?? throw new InvalidDataException("dependency-set requires sources.");
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var node in sources)
                {
                    var source = node as JsonObject ?? throw new InvalidDataException("dependency-set source must be an object.");
                    RequireOnly(source, "dependency-set source", "relative_path", "sha256");
                    var path = RequiredString(source, "relative_path");
                    if (!paths.Add(path))
                        throw new InvalidDataException("dependency-set source paths must be unique.");
                    RequireQualifiedHash(RequiredString(source, "sha256"), "dependency-set source sha256");
                }
                break;
            case "component-correlation":
                _ = RequiredString(spec, "physical_designator");
                _ = RequiredString(spec, "source_relative_path");
                break;
            case "media":
                _ = RequiredString(spec, "name");
                _ = RequiredString(spec, "medium_kind");
                break;
            case "generator":
                _ = RequiredString(spec, "name");
                _ = RequiredString(spec, "native_generator");
                _ = RequiredString(spec, "media_address");
                break;
            case "release-setting":
                _ = RequiredString(spec, "name");
                if (!spec.ContainsKey("value"))
                    throw new InvalidDataException("release-setting requires value.");
                break;
            case "variant":
                _ = RequiredString(spec, "name");
                break;
            case "component-variation":
                _ = RequiredString(spec, "variant_address");
                _ = RequiredString(spec, "component_address");
                if (spec["fitted"] is null)
                    throw new InvalidDataException("component-variation requires fitted.");
                break;
            case "document":
                _ = RequiredString(spec, "name");
                _ = RequiredString(spec, "source_pcb_path");
                break;
            case "page":
                _ = RequiredString(spec, "name");
                if (spec["index"] is null)
                    throw new InvalidDataException("page requires index.");
                break;
            case "item":
                var itemKind = RequiredString(spec, "item_kind");
                _ = RequiredString(spec, "page_address");
                ValidateDrillIntent(itemKind, spec["drill_intent"], ownership == "managed");
                break;
            case "drill-evidence":
                ValidateDrillEvidence(spec);
                break;
            case "workspace":
                _ = RequiredString(spec, "name");
                break;
            case "member":
                _ = RequiredString(spec, "project_path");
                RequireInteger(spec, "order", 0);
                RequireBoolean(spec, "enabled");
                break;
        }
    }

    private static void ValidateDrillIntent(string itemKind, JsonNode? node, bool managed)
    {
        if (itemKind is not ("DrillTable" or "BoardDrillView" or "LayerStackLegend"))
        {
            if (node is not null)
                throw new InvalidDataException("drill_intent is only valid for native drill documentation items.");
            return;
        }
        if (node is null)
        {
            if (managed)
                throw new InvalidDataException("Managed drill documentation requires drill_intent.");
            return;
        }
        var intent = node as JsonObject ?? throw new InvalidDataException("drill_intent must be an object.");
        if (itemKind == "DrillTable")
        {
            RequireOnly(intent, "drill-table intent", "kind", "scope", "columns", "layer_pair");
            if (RequiredString(intent, "kind") != "drill-table")
                throw new InvalidDataException("DrillTable intent kind mismatch.");
            var scope = intent["scope"] as JsonObject ?? throw new InvalidDataException("drill-table scope must be an object.");
            RequireOnly(scope, "drill-table scope", "pads_vias", "plating");
            if (managed || scope["pads_vias"] is not null)
                RequireEnum(scope, "pads_vias", "Pads", "Vias", "All");
            if (managed || scope["plating"] is not null)
                RequireEnum(scope, "plating", "Plated", "NonPlated", "All");
            var columns = intent["columns"]?.AsArray() ?? throw new InvalidDataException("drill-table columns must be an array.");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in columns)
            {
                var column = entry as JsonObject ?? throw new InvalidDataException("drill-table column must be an object.");
                RequireOnly(column, "drill-table column", "key", "visible", "position", "sort_ascending", "width_nm", "horizontal_alignment", "vertical_alignment");
                if (!keys.Add(RequiredString(column, "key")))
                    throw new InvalidDataException("drill-table column keys must be unique.");
                if (managed || column["visible"] is not null)
                    RequireBoolean(column, "visible");
                if (managed || column["position"] is not null)
                    RequireInteger(column, "position", 0);
                RequireNullableBoolean(column, "sort_ascending");
                if (managed || column["width_nm"] is not null)
                    RequireInteger(column, "width_nm", 0);
                if (managed || column["horizontal_alignment"] is not null)
                    _ = RequiredString(column, "horizontal_alignment");
                if (managed || column["vertical_alignment"] is not null)
                    _ = RequiredString(column, "vertical_alignment");
            }
            ValidateLayerPair(intent["layer_pair"], managed);
            return;
        }
        if (itemKind == "BoardDrillView")
        {
            RequireOnly(intent, "drill-drawing intent", "kind", "view_side", "layer_pair");
            if (RequiredString(intent, "kind") != "drill-drawing")
                throw new InvalidDataException("BoardDrillView intent kind mismatch.");
            if (managed || intent["view_side"] is not null)
                RequireEnum(intent, "view_side", "Top", "Bottom");
            ValidateLayerPair(intent["layer_pair"], managed);
            return;
        }
        RequireOnly(intent, "layer-stack-legend intent", "kind", "source_stack_id", "show_drill_pairs");
        if (RequiredString(intent, "kind") != "layer-stack-legend")
            throw new InvalidDataException("LayerStackLegend intent kind mismatch.");
        if (intent["source_stack_id"] is not null)
            _ = RequiredString(intent, "source_stack_id");
        else if (managed)
            throw new InvalidDataException("Managed layer-stack legend requires source_stack_id.");
        if (managed || intent["show_drill_pairs"] is not null)
            RequireBoolean(intent, "show_drill_pairs");
    }

    private static void ValidateLayerPair(JsonNode? node, bool required)
    {
        if (node is null)
        {
            if (required)
                throw new InvalidDataException("Managed drill documentation requires a resolved layer_pair.");
            return;
        }
        var pair = node as JsonObject ?? throw new InvalidDataException("layer_pair must be an object.");
        RequireOnly(pair, "Draftsman layer_pair", "kind", "start_layer_address", "stop_layer_address", "inverted", "substack_ids");
        RequireEnum(pair, "kind", "regular", "microvia", "backdrill", "counterhole");
        _ = RequiredString(pair, "start_layer_address");
        _ = RequiredString(pair, "stop_layer_address");
        RequireBoolean(pair, "inverted");
        var substacks = pair["substack_ids"]?.AsArray() ?? throw new InvalidDataException("layer_pair.substack_ids must be an array.");
        var ids = substacks.Select(value => value?.GetValue<string>() is { Length: > 0 } id ? id : throw new InvalidDataException("layer_pair substack id must be a string.")).ToArray();
        if (ids.Length == 0 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || !ids.SequenceEqual(ids.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("layer_pair substack ids must be nonempty, unique and sorted.");
    }

    private static void ValidateDrillEvidence(JsonObject spec)
    {
        if (spec["source_topology"] is not null && spec["source_topology"] is not JsonObject)
            throw new InvalidDataException("drill evidence source_topology must be an object or null.");
        if (spec["item_summaries"] is not JsonArray)
            throw new InvalidDataException("drill evidence item_summaries must be an array.");
    }

    private static void RequireEnum(JsonObject value, string field, params string[] allowed)
    {
        var actual = RequiredString(value, field);
        if (!allowed.Contains(actual, StringComparer.Ordinal))
            throw new InvalidDataException($"{field} has unsupported value: {actual}");
    }
    private static void RequireBoolean(JsonObject value, string field)
    {
        if (value[field] is not JsonValue scalar || !scalar.TryGetValue<bool>(out _))
            throw new InvalidDataException(field + " must be boolean.");
    }
    private static void RequireNullableBoolean(JsonObject value, string field)
    {
        if (value[field] is not null)
            RequireBoolean(value, field);
    }
    private static void RequireInteger(JsonObject value, string field, int minimum)
    {
        if (value[field] is not JsonValue scalar)
            throw new InvalidDataException($"{field} must be an integer >= {minimum}.");
        var valid = scalar.TryGetValue<long>(out var number) || scalar.TryGetValue<int>(out var integer) && (number = integer) == integer;
        if (!valid || number < minimum)
            throw new InvalidDataException($"{field} must be an integer >= {minimum}.");
    }

    private static string NormalizeRelativePath(string value)
    {
        var normalized = value.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(normalized) || Path.IsPathRooted(normalized) || normalized.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Artifact path must be normalized and relative: " + value);
        return normalized;
    }

    private static string HashFile(string path) => FileSha256.Prefixed(path);

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        ".csv" => "text/csv",
        ".xml" => "application/xml",
        ".json" => "application/json",
        ".gbr" or ".ger" or ".pho" => "application/vnd.gerber",
        ".drl" or ".txt" => "text/plain",
        _ => "application/octet-stream"
    };

    private static void ValidateHashObject(JsonNode? node, string name)
    {
        var value = node as JsonObject ?? throw new InvalidDataException(name + " must be an object.");
        foreach (var (key, hash) in value)
        {
            if (string.IsNullOrWhiteSpace(key) || hash is null)
                throw new InvalidDataException(name + " contains an invalid entry.");
            RequireQualifiedHash(hash.GetValue<string>(), name);
        }
    }

    private static void RequireHash(JsonObject value, string field) => RequireQualifiedHash(RequiredString(value, field), field);
    private static void RequireQualifiedHash(string value, string context)
    {
        if (!value.StartsWith("sha256:", StringComparison.Ordinal) || value.Length != 71 || !value[7..].All(char.IsAsciiHexDigit) || value[7..] != value[7..].ToLowerInvariant())
            throw new InvalidDataException(context + " must be a lowercase qualified SHA-256.");
    }
    private static string RequiredString(JsonObject value, string field) => value[field]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException(field + " is required.");
    private static void RequireOnly(JsonObject value, string context, params string[] allowed)
    {
        var set = allowed.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !set.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length != 0)
            throw new InvalidDataException(context + " has unknown fields: " + string.Join(", ", unknown));
    }
}
