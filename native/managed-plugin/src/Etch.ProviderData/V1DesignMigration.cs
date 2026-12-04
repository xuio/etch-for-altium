using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Pure, lossless M9 compatibility wrapping for v1 library and SchDoc state.
/// The v1 payload is retained as one canonical content leaf; no source field is
/// projected, renamed, or interpreted by the migration.
/// </summary>
public static class V1DesignMigration
{
    public const string WrapperSchema = "org.etch.wrapped-v1-resource";
    public const string ReceiptSchema = "org.etch.design-migration-receipt";
    public const string Version = DesignMerkle.Version;

    public sealed record Step(string Id, string SourceSchema, string SourceVersion, string DocumentKind);

    private static readonly Step[] Registry =
    [
        new("wrap-library-bundle-1.0.0-as-ir-v2-leaf", "org.etch.library-bundle", "1.0.0", "library"),
        new("wrap-schematic-bundle-1.0.0-as-ir-v2-leaf", "org.etch.schematic-bundle", "1.0.0", "schdoc")
    ];

    public static string RegistryFingerprint => DesignMerkle.QualifiedHash(new JsonObject
    {
        ["schema"] = "org.etch.design-migration-registry",
        ["version"] = Version,
        ["steps"] = new JsonArray(Registry.OrderBy(step => step.Id, StringComparer.Ordinal).Select(step => (JsonNode?)new JsonObject
        {
            ["id"] = step.Id,
            ["source_schema"] = step.SourceSchema,
            ["source_version"] = step.SourceVersion,
            ["target_schema"] = WrapperSchema,
            ["target_version"] = Version,
            ["mode"] = "lossless-compatibility-leaf"
        }).ToArray())
    });

    public static JsonObject Wrap(JsonObject source, string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            throw new InvalidDataException("A v1 compatibility leaf requires a stable address.");
        var step = Resolve(source);
        var wrapper = new JsonObject
        {
            ["schema"] = WrapperSchema,
            ["version"] = Version,
            ["address"] = address.Normalize(NormalizationForm.FormC),
            ["resource_type"] = "v1-compatibility-leaf",
            ["ownership"] = "observe",
            ["source"] = new JsonObject
            {
                ["schema"] = step.SourceSchema,
                ["version"] = step.SourceVersion,
                ["semantic_hash"] = DesignMerkle.QualifiedHash(source),
                ["legacy_content_hash"] = source["content_hash"]?.DeepClone()
            },
            ["migration"] = new JsonObject
            {
                ["step_id"] = step.Id,
                ["registry_fingerprint"] = RegistryFingerprint,
                ["mode"] = "lossless-compatibility-leaf"
            },
            ["payload"] = source.DeepClone()
        };
        wrapper["content_hash"] = DesignMerkle.QualifiedHash(wrapper);
        return wrapper;
    }

    public static JsonObject Unwrap(JsonObject wrapped)
    {
        ValidateWrapper(wrapped);
        return wrapped["payload"]!.DeepClone().AsObject();
    }

    public static JsonObject Verify(JsonObject source, JsonObject wrapped)
    {
        var expected = Wrap(source, RequiredString(wrapped, "address"));
        ValidateWrapper(wrapped);
        var unwrapped = Unwrap(wrapped);
        var sourceBytes = DesignMerkle.CanonicalBytes(source);
        var unwrappedBytes = DesignMerkle.CanonicalBytes(unwrapped);
        var deterministic = DesignMerkle.CanonicalBytes(expected).AsSpan().SequenceEqual(DesignMerkle.CanonicalBytes(wrapped));
        var equal = sourceBytes.AsSpan().SequenceEqual(unwrappedBytes);
        if (!equal)
            throw new InvalidDataException("Lossless v1 wrapping proof failed: unwrapped canonical bytes differ from source.");
        if (!deterministic)
            throw new InvalidDataException("V1 wrapper is not the deterministic registered migration result.");
        return new JsonObject
        {
            ["status"] = "verified",
            ["source_schema"] = source["schema"]?.DeepClone(),
            ["source_version"] = source["version"]?.DeepClone(),
            ["source_semantic_hash"] = DesignMerkle.QualifiedHash(source),
            ["wrapped_content_hash"] = wrapped["content_hash"]?.DeepClone(),
            ["unwrapped_semantic_hash"] = DesignMerkle.QualifiedHash(unwrapped),
            ["semantic_diff_empty"] = true,
            ["canonical_bytes_equal"] = true,
            ["deterministic"] = true,
            ["registry_fingerprint"] = RegistryFingerprint,
            ["native_mutation_performed"] = false
        };
    }

    public static JsonObject CreateReceipt(JsonObject source, JsonObject wrapped)
    {
        var verification = Verify(source, wrapped);
        var migration = wrapped["migration"]!.AsObject();
        var receipt = new JsonObject
        {
            ["schema"] = ReceiptSchema,
            ["version"] = Version,
            ["status"] = "passed",
            ["dry_run"] = true,
            ["native_mutation_performed"] = false,
            ["address"] = wrapped["address"]?.DeepClone(),
            ["source_schema"] = verification["source_schema"]?.DeepClone(),
            ["source_version"] = verification["source_version"]?.DeepClone(),
            ["source_semantic_hash"] = verification["source_semantic_hash"]?.DeepClone(),
            ["wrapped_content_hash"] = verification["wrapped_content_hash"]?.DeepClone(),
            ["unwrapped_semantic_hash"] = verification["unwrapped_semantic_hash"]?.DeepClone(),
            ["old_root"] = verification["source_semantic_hash"]?.DeepClone(),
            ["new_root"] = verification["wrapped_content_hash"]?.DeepClone(),
            ["step_id"] = migration["step_id"]?.DeepClone(),
            ["registry_fingerprint"] = RegistryFingerprint,
            ["semantic_diff_empty"] = true,
            ["canonical_bytes_equal"] = true,
            ["dropped_paths"] = new JsonArray(),
            ["authority"] = "M9 registry; exact canonical source/payload reverse proof"
        };
        receipt["content_hash"] = DesignMerkle.QualifiedHash(receipt);
        return receipt;
    }

    private static Step Resolve(JsonObject source)
    {
        var schema = RequiredString(source, "schema");
        var version = RequiredString(source, "version");
        var matches = Registry.Where(step => step.SourceSchema == schema && step.SourceVersion == version).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new InvalidDataException($"No registered lossless v1 wrapper for {schema} {version}."),
            _ => throw new InvalidDataException($"Ambiguous lossless v1 wrapper for {schema} {version}.")
        };
    }

    private static void ValidateWrapper(JsonObject wrapped)
    {
        var allowed = new HashSet<string>(["schema", "version", "address", "resource_type", "ownership", "source", "migration", "payload", "content_hash"], StringComparer.Ordinal);
        var unknown = wrapped.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).OrderBy(key => key, StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException("Wrapped v1 resource has unknown fields: " + string.Join(", ", unknown));
        if (RequiredString(wrapped, "schema") != WrapperSchema || RequiredString(wrapped, "version") != Version)
            throw new InvalidDataException("Unsupported wrapped v1 resource schema/version.");
        if (RequiredString(wrapped, "resource_type") != "v1-compatibility-leaf" || RequiredString(wrapped, "ownership") != "observe")
            throw new InvalidDataException("V1 compatibility leaves are observe-only.");
        _ = RequiredString(wrapped, "address");
        var payload = wrapped["payload"] as JsonObject ?? throw new InvalidDataException("Wrapped v1 resource has no object payload.");
        var step = Resolve(payload);
        var source = wrapped["source"] as JsonObject ?? throw new InvalidDataException("Wrapped v1 resource has no source descriptor.");
        if (RequiredString(source, "schema") != step.SourceSchema || RequiredString(source, "version") != step.SourceVersion)
            throw new InvalidDataException("Wrapped v1 source descriptor does not match the payload.");
        if (RequiredString(source, "semantic_hash") != DesignMerkle.QualifiedHash(payload))
            throw new InvalidDataException("Wrapped v1 source semantic hash mismatch.");
        if (!JsonNode.DeepEquals(source["legacy_content_hash"], payload["content_hash"]))
            throw new InvalidDataException("Wrapped v1 legacy content hash was not retained exactly.");
        var migration = wrapped["migration"] as JsonObject ?? throw new InvalidDataException("Wrapped v1 resource has no migration descriptor.");
        if (RequiredString(migration, "step_id") != step.Id || RequiredString(migration, "registry_fingerprint") != RegistryFingerprint || RequiredString(migration, "mode") != "lossless-compatibility-leaf")
            throw new InvalidDataException("Wrapped v1 migration descriptor is stale or unsupported.");
        if (RequiredString(wrapped, "content_hash") != DesignMerkle.QualifiedHash(wrapped))
            throw new InvalidDataException("Wrapped v1 resource content_hash mismatch.");
    }

    private static string RequiredString(JsonObject value, string key) =>
        value[key]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException("Missing string: " + key);
}
