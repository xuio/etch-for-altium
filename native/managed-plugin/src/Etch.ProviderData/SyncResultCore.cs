using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>Portable semantic identity and verification for native SCH↔PCB comparison results.</summary>
public static class SyncResultCore
{
    public const string ArtifactSchema = "org.etch.design-sync-result";
    public const string SemanticSchema = "org.etch.design-sync-semantic";
    public const string Version = "1.0.0";
    public static readonly string ProviderFingerprint = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["provider"] = "org.etch.design-sync",
        ["version"] = Version,
        ["revision"] = "project-options-hash-bound",
        ["canonical_fields"] = "difference-id,kind,fields,project-pcb-schematic-document-hashes,project-options-hash,comparison-policy,provider-fingerprint"
    });

    private static readonly Regex Sha256 = new("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex AbsolutePath = new(@"^(?:[A-Za-z]:[\\/]|\\\\|/)", RegexOptions.CultureInvariant);
    private static readonly string[] DeniedKeyFragments = ["address", "path", "host", "mtime", "process", "session", "timestamp"];

    public static JsonObject Build(string projectSha256, string pcbSha256, IEnumerable<string> schematicDocumentSha256, string projectOptionsHash, JsonArray nativeDifferences, JsonObject advisory)
    {
        var semanticDifferences = new List<JsonObject>();
        foreach (var value in nativeDifferences)
        {
            var source = value as JsonObject ?? throw new InvalidDataException("Native sync difference must be an object.");
            var id = RequiredString(source, "difference_id");
            if (!Regex.IsMatch(id, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant))
                throw new InvalidDataException("difference_id must be lowercase SHA-256 hex.");
            var fields = new JsonObject
            {
                ["object_kind"] = RequiredString(source, "object_kind"),
                ["descriptor"] = RequiredString(source, "tree_descriptor"),
                ["values"] = source["semantic_fields"]?.DeepClone() ?? new JsonObject(),
                ["valid_update_source"] = RequiredBool(source, "valid_update_source"),
                ["valid_update_target"] = RequiredBool(source, "valid_update_target")
            };
            semanticDifferences.Add(new JsonObject
            {
                ["difference_id"] = id,
                ["kind"] = RequiredString(source, "kind"),
                ["fields"] = fields
            });
        }
        semanticDifferences.Sort((left, right) =>
        {
            var byId = string.CompareOrdinal(RequiredString(left, "difference_id"), RequiredString(right, "difference_id"));
            return byId != 0 ? byId : string.CompareOrdinal(RequiredString(left, "kind"), RequiredString(right, "kind"));
        });
        var canonical = new JsonObject
        {
            ["schema"] = SemanticSchema,
            ["version"] = Version,
            ["source_hashes"] = new JsonObject
            {
                ["project_sha256"] = Qualified(projectSha256),
                ["pcb_sha256"] = Qualified(pcbSha256),
                ["schematic_documents_sha256"] = new JsonArray(schematicDocumentSha256.Select(Qualified).Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray()),
                ["project_options_hash"] = Qualified(projectOptionsHash)
            },
            ["comparison_policy"] = ComparisonPolicy(),
            ["provider_fingerprint"] = ProviderFingerprint,
            ["differences"] = new JsonArray(semanticDifferences.Select(value => (JsonNode?)value).ToArray())
        };
        AssertPortablePreHash(canonical);
        var artifact = new JsonObject
        {
            ["schema"] = ArtifactSchema,
            ["version"] = Version,
            ["status"] = semanticDifferences.Count == 0 ? "in-sync" : "out-of-sync",
            ["in_sync"] = semanticDifferences.Count == 0,
            ["difference_count"] = semanticDifferences.Count,
            ["canonical"] = canonical,
            ["content_hash"] = DesignMerkle.QualifiedHash(canonical),
            ["advisory"] = advisory.DeepClone()
        };
        return Verify(artifact);
    }

    public static JsonObject Verify(JsonObject artifact)
    {
        RequireOnly(artifact, "sync artifact", "schema", "version", "status", "in_sync", "difference_count", "canonical", "content_hash", "advisory");
        if (RequiredString(artifact, "schema") != ArtifactSchema || RequiredString(artifact, "version") != Version)
            throw new InvalidDataException("Unsupported sync artifact schema/version.");
        var canonical = artifact["canonical"] as JsonObject ?? throw new InvalidDataException("Sync artifact canonical payload is required.");
        RequireOnly(canonical, "sync canonical payload", "schema", "version", "source_hashes", "comparison_policy", "provider_fingerprint", "differences");
        if (RequiredString(canonical, "schema") != SemanticSchema || RequiredString(canonical, "version") != Version)
            throw new InvalidDataException("Unsupported sync semantic schema/version.");
        if (RequiredString(canonical, "provider_fingerprint") != ProviderFingerprint)
            throw new InvalidDataException("Sync provider fingerprint mismatch.");
        var sourceHashes = canonical["source_hashes"] as JsonObject ?? throw new InvalidDataException("Sync source hashes are required.");
        RequireOnly(sourceHashes, "sync source hashes", "project_sha256", "pcb_sha256", "schematic_documents_sha256", "project_options_hash");
        _ = Qualified(RequiredString(sourceHashes, "project_sha256"));
        _ = Qualified(RequiredString(sourceHashes, "pcb_sha256"));
        _ = Qualified(RequiredString(sourceHashes, "project_options_hash"));
        var schematicHashes = sourceHashes["schematic_documents_sha256"] as JsonArray ?? throw new InvalidDataException("Sync schematic-document hashes are required.");
        if (schematicHashes.Count == 0)
            throw new InvalidDataException("At least one schematic-document hash is required.");
        string? priorSchematicHash = null;
        foreach (var value in schematicHashes)
        {
            var hash = Qualified(value?.GetValue<string>() ?? throw new InvalidDataException("Schematic-document hash must be a string."));
            if (priorSchematicHash is not null && string.CompareOrdinal(priorSchematicHash, hash) > 0)
                throw new InvalidDataException("Schematic-document hashes are not deterministically ordered.");
            priorSchematicHash = hash;
        }
        if (!JsonNode.DeepEquals(canonical["comparison_policy"], ComparisonPolicy()))
            throw new InvalidDataException("Sync comparison policy mismatch.");
        var differences = canonical["differences"] as JsonArray ?? throw new InvalidDataException("Sync canonical differences are required.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? prior = null;
        foreach (var value in differences)
        {
            var difference = value as JsonObject ?? throw new InvalidDataException("Sync canonical difference must be an object.");
            RequireOnly(difference, "sync canonical difference", "difference_id", "kind", "fields");
            var id = RequiredString(difference, "difference_id");
            if (!Regex.IsMatch(id, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant) || !ids.Add(id))
                throw new InvalidDataException("Sync difference IDs must be unique lowercase SHA-256 hex.");
            if (prior is not null && string.CompareOrdinal(prior, id) > 0)
                throw new InvalidDataException("Sync canonical differences are not deterministically ordered.");
            prior = id;
            _ = RequiredString(difference, "kind");
            var fields = difference["fields"] as JsonObject ?? throw new InvalidDataException("Sync difference fields are required.");
            RequireOnly(fields, "sync difference fields", "object_kind", "descriptor", "values", "valid_update_source", "valid_update_target");
            _ = RequiredString(fields, "object_kind");
            _ = RequiredString(fields, "descriptor");
            if (fields["values"] is not JsonObject)
                throw new InvalidDataException("Sync semantic field values must be an object.");
            _ = RequiredBool(fields, "valid_update_source");
            _ = RequiredBool(fields, "valid_update_target");
        }
        AssertPortablePreHash(canonical);
        var expected = DesignMerkle.QualifiedHash(canonical);
        var supplied = RequiredString(artifact, "content_hash");
        if (supplied != expected)
            throw new InvalidDataException($"Sync content hash mismatch: supplied={supplied} actual={expected}");
        var count = RequiredInt(artifact, "difference_count");
        var inSync = RequiredBool(artifact, "in_sync");
        if (count != differences.Count || inSync != (count == 0) || RequiredString(artifact, "status") != (inSync ? "in-sync" : "out-of-sync"))
            throw new InvalidDataException("Sync derived status/count mismatch.");
        if (artifact["advisory"] is not JsonObject)
            throw new InvalidDataException("Sync advisory envelope is required.");
        return artifact;
    }

    public static JsonObject Replay(JsonObject artifact)
    {
        var verified = Verify(artifact);
        return new JsonObject
        {
            ["status"] = "replayed",
            ["content_hash"] = verified["content_hash"]!.DeepClone(),
            ["in_sync"] = verified["in_sync"]!.DeepClone(),
            ["difference_count"] = verified["difference_count"]!.DeepClone(),
            ["canonical"] = verified["canonical"]!.DeepClone(),
            ["advisory"] = verified["advisory"]!.DeepClone(),
            ["cache_hit"] = true,
            ["altium_object_model_access"] = false,
            ["authority"] = "verified portable sync artifact replay"
        };
    }

    public static JsonObject HashPayload(JsonObject artifact) => (Verify(artifact)["canonical"] as JsonObject)!.DeepClone().AsObject();

    private static JsonObject ComparisonPolicy() => new()
    {
        ["direction"] = "schematic-to-pcb",
        ["mode"] = "compare-only",
        ["native_compare_mode"] = "eCompareOnly",
        ["target"] = "pcb"
    };

    private static void AssertPortablePreHash(JsonNode node)
    {
        void Walk(JsonNode? value, string? key = null)
        {
            if (key is not null)
            {
                var lowered = key.ToLowerInvariant();
                if (key != "difference_id" && (lowered == "id" || DeniedKeyFragments.Any(fragment => lowered.Contains(fragment, StringComparison.Ordinal))))
                    throw new InvalidDataException("Volatile field is forbidden in sync canonical payload: " + key);
            }
            if (value is JsonObject obj)
                foreach (var pair in obj)
                    Walk(pair.Value, pair.Key);
            else if (value is JsonArray array)
                foreach (var child in array)
                    Walk(child, key);
            else if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && AbsolutePath.IsMatch(text))
                throw new InvalidDataException("Filesystem paths are forbidden in sync canonical payload.");
        }
        Walk(node);
    }

    private static string Qualified(string value)
    {
        var qualified = value.StartsWith("sha256:", StringComparison.Ordinal) ? value : "sha256:" + value;
        if (!Sha256.IsMatch(qualified))
            throw new InvalidDataException("Expected qualified lowercase SHA-256 value.");
        return qualified;
    }
    private static string RequiredString(JsonObject value, string key) => value[key]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException("Required string missing: " + key);
    private static bool RequiredBool(JsonObject value, string key) => value[key]?.GetValue<bool>() ?? throw new InvalidDataException("Required boolean missing: " + key);
    private static int RequiredInt(JsonObject value, string key) => value[key]?.GetValue<int>() ?? throw new InvalidDataException("Required integer missing: " + key);
    private static void RequireOnly(JsonObject value, string context, params string[] names)
    {
        var allowed = names.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException($"Unknown {context} fields: {string.Join(", ", unknown)}");
    }
}
