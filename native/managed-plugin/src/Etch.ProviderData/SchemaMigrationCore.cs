using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

#if WORKER_EMBED_SCHEMA_MIGRATION
using Etch.ProviderData;
namespace Etch.WorkerData;
#else
namespace Etch.ProviderData;
#endif

public sealed class SchemaMigrationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Explicit, lossless, schema-bound IR migration shared by the plugin and offline CLI.</summary>
public static class SchemaMigrationCore
{
    public const string Version = "2.0.0";
    public const string PlanSchema = "org.etch.schema-migration-plan";
    public const string CompatibilitySchema = "org.etch.schema-migration-compatibility";
    public const string ReceiptSchema = "org.etch.schema-migration-receipt";
    public const string RollbackReceiptSchema = "org.etch.schema-migration-rollback-receipt";

    private sealed record Step(string Id, string SourceSchema, string SourceVersion, string TargetSchema, string TargetVersion,
        IReadOnlyDictionary<string, string> Renames, string Transform = "root-renames");

    private static readonly Step[] CurrentSteps =
    [
        StepFor("component-0.0.1-to-0.1.0", "org.etch.component", "0.0.1", "0.1.0", new()
        { ["component_id"]="id", ["component_name"]="name", ["manufacturer_part_number"]="mpn", ["default_designator"]="designator_prefix", ["models"]="footprints", ["supplier_links"]="sourcing" }),
        StepFor("symbol-0.0.1-to-0.1.0", "org.etch.symbol", "0.0.1", "0.1.0", new()
        { ["component_name"]="name", ["symbol_parts"]="parts", ["terminals"]="pins", ["drawing"]="graphics" }),
        StepFor("library-release-0.0.1-to-0.1.0", "org.etch.library-release", "0.0.1", "0.1.0", new()
        { ["items"]="components", ["artifacts"]="outputs" }),
        StepFor("library-bundle-0.9.0-to-1.0.0", "org.etch.library-bundle", "0.9.0", "1.0.0", new()
        { ["kind"]="library_kind", ["name"]="library_name", ["items"]="resources", ["asset_manifest"]="assets", ["loss"]="loss_report" }),
        StepFor("library-state-0.9.0-to-1.0.0", "org.etch.library-state", "0.9.0", "1.0.0", new()
        { ["lineage_uuid"]="lineage", ["state_serial"]="serial", ["observed_hash"]="source_observation_hash", ["items"]="resources" }),
        new("desired-state-0.9.0-to-1.0.0", "org.etch.altium.desired-state", "0.9.0", "org.etch.altium.desired-state", "1.0.0",
            new Dictionary<string,string>(StringComparer.Ordinal) { ["kind"]="document_kind" }, "desired-resource-keys")
    ];

    // Declared after CurrentSteps: static fields initialise in textual order.
    private static readonly Step[] Registry = [.. CurrentSteps, .. LegacySteps()];

    private static readonly IReadOnlyDictionary<string, string> CurrentVersions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["org.etch.component"] = "0.1.0",
        ["org.etch.symbol"] = "0.1.0",
        ["org.etch.library-release"] = "0.1.0",
        ["org.etch.library-bundle"] = "1.0.0",
        ["org.etch.library-state"] = "1.0.0",
        ["org.etch.altium.desired-state"] = "1.0.0"
    }.Concat(LegacyNames.DesiredStateSchema is { } legacy ? [new KeyValuePair<string, string>(legacy, "1.0.0")] : [])
     .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    // Documents written before the etch rename (LegacyNames, monorepo builds only): same lossless step, schema id kept as written.
    private static IEnumerable<Step> LegacySteps()
    {
        if (LegacyNames.DesiredStateSchema is { } legacy)
            yield return new("legacy-desired-state-0.9.0-to-1.0.0", legacy, "0.9.0", legacy, "1.0.0",
                new Dictionary<string,string>(StringComparer.Ordinal) { ["kind"]="document_kind" }, "desired-resource-keys");
    }

    public static string RegistryFingerprint => DesignMerkle.QualifiedHash(new JsonObject
    {
        ["schema"] = "org.etch.schema-migration-registry",
        ["version"] = Version,
        ["steps"] = new JsonArray(Registry.OrderBy(value => value.Id, StringComparer.Ordinal).Select(value => (JsonNode?)StepNode(value)).ToArray())
    });

    public static JsonObject Inspect(JsonObject document)
    {
        var schema = Required(document, "schema");
        var version = Required(document, "version");
        var current = Current(schema);
        var semantic = DesignMerkle.QualifiedHash(document);
        if (version != current)
        {
            var path = Resolve(schema, version, current);
            throw new SchemaMigrationException("OUTDATED_SCHEMA_VERSION",
                $"{schema} {version} is outdated; current is {current}. Refusing implicit upgrade. Run schema-migration-preview then schema-migration-apply ({string.Join(",", path.Select(value => value.Id))}).");
        }
        return Stamp(new JsonObject
        {
            ["schema"] = "org.etch.schema-load-result",
            ["version"] = Version,
            ["status"] = "accepted",
            ["document_schema"] = schema,
            ["document_version"] = version,
            ["document_semantic_hash"] = semantic,
            ["registry_fingerprint"] = RegistryFingerprint,
            ["implicit_migration_performed"] = false
        });
    }

    public static JsonObject Preview(JsonObject source, string? sourceNativeSha256 = null, string? targetVersion = null)
    {
        var sourceSchema = Required(source, "schema");
        var sourceVersion = Required(source, "version");
        var target = targetVersion ?? Current(sourceSchema);
        if (target != Current(sourceSchema))
            throw new SchemaMigrationException("UNSUPPORTED_TARGET_VERSION", $"Unsupported target {sourceSchema} {target}.");
        var chain = Resolve(sourceSchema, sourceVersion, target);
        var migrated = source.DeepClone().AsObject();
        migrated.Remove("content_hash");
        foreach (var step in chain)
            Apply(migrated, step, false);
        var proof = CompatibilityProof(source, migrated, chain);
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = Version,
            ["status"] = "planned",
            ["dry_run"] = true,
            ["source_schema"] = sourceSchema,
            ["source_version"] = sourceVersion,
            ["target_schema"] = Required(migrated, "schema"),
            ["target_version"] = Required(migrated, "version"),
            ["source_semantic_hash"] = DesignMerkle.QualifiedHash(source),
            ["source_native_sha256"] = sourceNativeSha256,
            ["migrated_semantic_hash"] = DesignMerkle.QualifiedHash(migrated),
            ["registry_fingerprint"] = RegistryFingerprint,
            ["migration_ids"] = new JsonArray(chain.Select(value => (JsonNode?)value.Id).ToArray()),
            ["steps"] = new JsonArray(chain.Select(value => (JsonNode?)StepNode(value)).ToArray()),
            ["compatibility"] = proof,
            ["migrated_document"] = migrated,
            ["implicit_migration_performed"] = false
        };
        plan["content_hash"] = DesignMerkle.QualifiedHash(plan);
        return plan;
    }

    public static JsonObject VerifyCompatibility(JsonObject source, JsonObject plan)
    {
        RequirePlan(plan);
        var expected = Preview(source, plan["source_native_sha256"]?.GetValue<string>(), Required(plan, "target_version"));
        if (Required(plan, "content_hash") != Required(expected, "content_hash"))
            throw new SchemaMigrationException("MIGRATION_PLAN_STALE", "Migration plan no longer matches the source or registry.");
        var proof = plan["compatibility"]!.DeepClone().AsObject();
        if (proof["complete"]?.GetValue<bool>() != true)
            throw new SchemaMigrationException("LOSSY_MIGRATION_REJECTED", "Migration reverse projection is not exact.");
        var result = new JsonObject
        {
            ["schema"] = CompatibilitySchema,
            ["version"] = Version,
            ["status"] = "compatible",
            ["plan_hash"] = plan["content_hash"]!.DeepClone(),
            ["source_semantic_hash"] = plan["source_semantic_hash"]!.DeepClone(),
            ["migrated_semantic_hash"] = plan["migrated_semantic_hash"]!.DeepClone(),
            ["migration_ids"] = plan["migration_ids"]!.DeepClone(),
            ["proof"] = proof,
            ["write_performed"] = false
        };
        result["content_hash"] = DesignMerkle.QualifiedHash(result);
        return result;
    }

    public static void RequirePlan(JsonObject plan)
    {
        if (Required(plan, "schema") != PlanSchema || Required(plan, "version") != Version)
            throw new SchemaMigrationException("UNSUPPORTED_MIGRATION_PLAN", "Unsupported migration plan schema/version.");
        if (Required(plan, "registry_fingerprint") != RegistryFingerprint)
            throw new SchemaMigrationException("MIGRATION_REGISTRY_STALE", "Migration registry changed after preview.");
        if (Required(plan, "content_hash") != DesignMerkle.QualifiedHash(plan))
            throw new SchemaMigrationException("MIGRATION_PLAN_HASH_MISMATCH", "Migration plan content hash mismatch.");
    }

    public static JsonObject Receipt(JsonObject plan, string sourcePath, string destinationPath, string sourceNativeSha, string destinationNativeSha, bool destinationExisted, string? backupPath, string? backupSha)
    {
        RequirePlan(plan);
        var receipt = new JsonObject
        {
            ["schema"] = ReceiptSchema,
            ["version"] = Version,
            ["status"] = "applied",
            ["source_path"] = sourcePath,
            ["destination_path"] = destinationPath,
            ["source_native_sha256"] = sourceNativeSha,
            ["destination_native_sha256"] = destinationNativeSha,
            ["source_semantic_hash"] = plan["source_semantic_hash"]!.DeepClone(),
            ["migrated_semantic_hash"] = plan["migrated_semantic_hash"]!.DeepClone(),
            ["source_schema"] = plan["source_schema"]!.DeepClone(),
            ["source_version"] = plan["source_version"]!.DeepClone(),
            ["target_schema"] = plan["target_schema"]!.DeepClone(),
            ["target_version"] = plan["target_version"]!.DeepClone(),
            ["migration_ids"] = plan["migration_ids"]!.DeepClone(),
            ["plan_hash"] = plan["content_hash"]!.DeepClone(),
            ["registry_fingerprint"] = RegistryFingerprint,
            ["destination_existed"] = destinationExisted,
            ["backup_path"] = backupPath,
            ["backup_sha256"] = backupSha,
            ["rollback_available"] = true,
            ["implicit_migration_performed"] = false,
            ["applied_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        receipt["content_hash"] = DesignMerkle.QualifiedHash(receipt);
        return receipt;
    }

    public static JsonObject RollbackReceipt(JsonObject applyReceipt, string outputBeforeSha, string? restoredSha)
    {
        if (Required(applyReceipt, "schema") != ReceiptSchema || Required(applyReceipt, "version") != Version || Required(applyReceipt, "content_hash") != DesignMerkle.QualifiedHash(applyReceipt))
            throw new SchemaMigrationException("INVALID_MIGRATION_RECEIPT", "Apply receipt is invalid or stale.");
        var result = new JsonObject
        {
            ["schema"] = RollbackReceiptSchema,
            ["version"] = Version,
            ["status"] = "rolled-back",
            ["apply_receipt_hash"] = applyReceipt["content_hash"]!.DeepClone(),
            ["plan_hash"] = applyReceipt["plan_hash"]!.DeepClone(),
            ["destination_path"] = applyReceipt["destination_path"]!.DeepClone(),
            ["removed_migrated_sha256"] = outputBeforeSha,
            ["restored_sha256"] = restoredSha,
            ["restored_previous_destination"] = applyReceipt["destination_existed"]!.DeepClone(),
            ["rolled_back_utc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        result["content_hash"] = DesignMerkle.QualifiedHash(result);
        return result;
    }

    private static JsonObject CompatibilityProof(JsonObject source, JsonObject migrated, IReadOnlyList<Step> chain)
    {
        var reversed = migrated.DeepClone().AsObject();
        reversed.Remove("content_hash");
        foreach (var step in chain.Reverse())
            Apply(reversed, step, true);
        var original = source.DeepClone().AsObject();
        original.Remove("content_hash");
        var sourceProjection = DesignMerkle.QualifiedHash(original);
        var reverseProjection = DesignMerkle.QualifiedHash(reversed);
        var complete = sourceProjection == reverseProjection;
        if (!complete)
            throw new SchemaMigrationException("LOSSY_MIGRATION_REJECTED", "Migration reverse projection differs from the source.");
        return new JsonObject
        {
            ["complete"] = true,
            ["source_projection_hash"] = sourceProjection,
            ["reverse_projection_hash"] = reverseProjection,
            ["dropped_paths"] = new JsonArray(),
            ["unknown_fields_preserved"] = true,
            ["schema_version_hash_bound"] = true
        };
    }

    private static IReadOnlyList<Step> Resolve(string schema, string version, string target)
    {
        _ = Current(schema);
        var result = new List<Step>();
        var currentSchema = schema;
        var currentVersion = version;
        for (var guard = 0; currentVersion != target; guard++)
        {
            if (guard > 16)
                throw new SchemaMigrationException("MIGRATION_REGISTRY_CYCLE", "Migration registry cycle.");
            var candidates = Registry.Where(value => value.SourceSchema == currentSchema && value.SourceVersion == currentVersion).ToArray();
            if (candidates.Length == 0)
                throw new SchemaMigrationException("NO_LOSSLESS_MIGRATION_PATH", $"No registered lossless migration for {currentSchema} {currentVersion} -> {target}.");
            if (candidates.Length != 1)
                throw new SchemaMigrationException("AMBIGUOUS_MIGRATION_PATH", $"Ambiguous migration from {currentSchema} {currentVersion}.");
            result.Add(candidates[0]);
            currentSchema = candidates[0].TargetSchema;
            currentVersion = candidates[0].TargetVersion;
        }
        return result;
    }

    private static void Apply(JsonObject document, Step step, bool reverse)
    {
        var renames = reverse ? step.Renames.ToDictionary(value => value.Value, value => value.Key, StringComparer.Ordinal) : step.Renames;
        Rename(document, renames);
        if (step.Transform == "desired-resource-keys" && document[reverse ? "resources" : "resources"] is JsonArray resources)
            foreach (var item in resources.OfType<JsonObject>())
                Rename(item, reverse
                ? new Dictionary<string, string>(StringComparer.Ordinal) { { "address", "id" }, { "type", "kind" }, { "properties", "attributes" } }
                : new Dictionary<string, string>(StringComparer.Ordinal) { { "id", "address" }, { "kind", "type" }, { "attributes", "properties" } });
        document["schema"] = reverse ? step.SourceSchema : step.TargetSchema;
        document["version"] = reverse ? step.SourceVersion : step.TargetVersion;
    }

    private static void Rename(JsonObject value, IReadOnlyDictionary<string, string> renames)
    {
        foreach (var pair in renames)
        {
            if (!value.TryGetPropertyValue(pair.Key, out var node))
                continue;
            if (value.ContainsKey(pair.Value))
                throw new SchemaMigrationException("AMBIGUOUS_LEGACY_FIELD", $"Both {pair.Key} and {pair.Value} are present.");
            value.Remove(pair.Key);
            value[pair.Value] = node?.DeepClone();
        }
    }

    private static Step StepFor(string id, string schema, string from, string to, Dictionary<string, string> renames) => new(id, schema, from, schema, to, renames);
    private static JsonObject StepNode(Step value) => new()
    {
        ["id"] = value.Id,
        ["source_schema"] = value.SourceSchema,
        ["source_version"] = value.SourceVersion,
        ["target_schema"] = value.TargetSchema,
        ["target_version"] = value.TargetVersion,
        ["transform"] = value.Transform,
        ["renames"] = new JsonObject(value.Renames.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, pair.Value)).ToArray())
    };
    private static string Current(string schema) => CurrentVersions.TryGetValue(schema, out var value) ? value : throw new SchemaMigrationException("UNSUPPORTED_SCHEMA", $"Unsupported schema {schema}.");
    private static string Required(JsonObject value, string key) => value[key]?.GetValue<string>() is { Length: > 0 } result ? result : throw new SchemaMigrationException("INVALID_SCHEMA_DOCUMENT", $"Missing string {key}.");
    private static JsonObject Stamp(JsonObject value)
    {
        value["content_hash"] = DesignMerkle.QualifiedHash(value);
        return value;
    }
}
