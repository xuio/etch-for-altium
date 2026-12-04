using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

public sealed record OutJobProjection(JsonObject BundleInput, string[] DirtyAddresses, string[] ReusedAddresses, string[] RemovedAddresses);

/// <summary>Altium-free projection of one serial native OutJob snapshot.</summary>
public static class OutJobMirrorCodec
{
    public const string SnapshotSchema = "org.etch.outjob-native-snapshot";
    public static readonly string ProviderFingerprint = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["codec"] = "org.etch.outjob-mirror",
        ["version"] = DesignMerkle.Version,
        ["coverage"] = "media,medium-kind-ordinal-identity,mutable-medium-name,medium-settings,outputers,parameters,membership,print-order,variant,job-settings"
    });
    public static readonly string DefaultPolicyHash = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["policy"] = "org.etch.outjob-observe-v1",
        ["unknown_fields"] = "block",
        ["unknown_native_properties"] = "altium-envelope"
    });

    public static OutJobProjection Project(JsonObject snapshot, JsonObject? priorCollections = null, string? policyHash = null)
    {
        RequireOnly(snapshot, "OutJob snapshot", "schema", "version", "document_id", "path", "native_sha256", "modified", "job", "media", "outputers", "blockers");
        if (Required(snapshot, "schema") != SnapshotSchema || Required(snapshot, "version") != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported OutJob native snapshot.");
        var resources = new List<JsonObject>();
        var blockers = (snapshot["blockers"] as JsonArray)?.DeepClone().AsArray() ?? throw new InvalidDataException("OutJob snapshot requires blockers.");
        var prior = Index(priorCollections?["resources"] as JsonArray);
        var priorMediaIdentity = prior.Values.Where(value => value["resource_type"]?.GetValue<string>() == "media")
            .GroupBy(MediaIdentity, StringComparer.Ordinal).Where(group => group.Key.Length > 0 && group.Count() == 1)
            .ToDictionary(group => group.Key, group => Required(group.Single(), "address"), StringComparer.Ordinal);
        var mediaAddresses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in snapshot["media"]?.AsArray() ?? throw new InvalidDataException("OutJob snapshot requires media."))
        {
            var value = node as JsonObject ?? throw new InvalidDataException("OutJob medium must be an object.");
            RequireOnly(value, "OutJob medium", "name", "type", "output_path", "settings", "parameters", "targeted", "ordinal");
            var name = Required(value, "name");
            var identity = (value["type"]?.GetValue<string>() ?? "") + "\n" + (value["ordinal"]?.GetValue<int>() ?? -1);
            var retainedAddress = priorMediaIdentity.GetValueOrDefault(identity) ?? "outjob/media/" + StableId(name);
            if (!mediaAddresses.TryAdd(name, retainedAddress))
            {
                blockers.Add(Blocker("OUTJOB_MEDIUM_IDENTITY_AMBIGUOUS", name));
                continue;
            }
            var address = mediaAddresses[name];
            resources.Add(Resource("org.etch.output-job-resource", address, "media", new JsonObject
            {
                ["name"] = name,
                ["medium_kind"] = Required(value, "type"),
                ["output_path"] = value["output_path"]?.DeepClone(),
                ["variant_name"] = snapshot["job"]?["variant_name"]?.DeepClone(),
                ["enabled"] = value["targeted"]?.DeepClone(),
                ["print_order"] = value["ordinal"]?.DeepClone()
            }, "IWSM_OutputMedium", new JsonObject
            {
                ["settings"] = value["settings"]?.DeepClone(),
                ["parameters"] = value["parameters"]?.DeepClone(),
                ["identity"] = "medium-kind plus native ordinal; name is mutable"
            }));
        }
        var generatorKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in snapshot["outputers"]?.AsArray() ?? throw new InvalidDataException("OutJob snapshot requires outputers."))
        {
            var value = node as JsonObject ?? throw new InvalidDataException("OutJob outputer must be an object.");
            RequireOnly(value, "OutJob outputer", "view_name", "generator_name", "document_path", "document_kind", "description", "supports_variants", "variant_name", "shared_configuration", "explicit_target_file", "category", "parameters", "media");
            var viewName = Required(value, "view_name");
            var generatorName = Required(value, "generator_name");
            var key = string.Join("\n", viewName, generatorName, value["document_path"]?.GetValue<string>() ?? "");
            if (!generatorKeys.Add(key))
            {
                blockers.Add(Blocker("OUTJOB_GENERATOR_IDENTITY_AMBIGUOUS", key));
                continue;
            }
            foreach (var membershipNode in value["media"]?.AsArray() ?? throw new InvalidDataException("OutJob outputer requires media memberships."))
            {
                var membership = membershipNode as JsonObject ?? throw new InvalidDataException("Outputer membership must be an object.");
                RequireOnly(membership, "outputer membership", "name", "enabled", "print_order", "output_path");
                var mediumName = Required(membership, "name");
                if (!mediaAddresses.TryGetValue(mediumName, out var mediumAddress))
                {
                    blockers.Add(Blocker("OUTJOB_MEDIUM_REFERENCE_UNRESOLVED", mediumName));
                    continue;
                }
                var address = "outjob/generator/" + StableId(key) + "/" + StableId(mediumName);
                resources.Add(Resource("org.etch.output-job-resource", address, "generator", new JsonObject
                {
                    ["name"] = viewName,
                    ["native_generator"] = generatorName,
                    ["media_address"] = mediumAddress,
                    ["enabled"] = membership["enabled"]?.DeepClone(),
                    ["output_path"] = membership["output_path"]?.DeepClone(),
                    ["variant_name"] = value["variant_name"]?.DeepClone(),
                    ["settings"] = new JsonObject
                    {
                        ["document_path"] = value["document_path"]?.DeepClone(),
                        ["document_kind"] = value["document_kind"]?.DeepClone(),
                        ["description"] = value["description"]?.DeepClone(),
                        ["supports_variants"] = value["supports_variants"]?.DeepClone(),
                        ["shared_configuration"] = value["shared_configuration"]?.DeepClone(),
                        ["explicit_target_file"] = value["explicit_target_file"]?.DeepClone(),
                        ["category"] = value["category"]?.DeepClone(),
                        ["parameters"] = value["parameters"]?.DeepClone()
                    },
                    ["expected_products"] = new JsonArray((JsonNode?)generatorName)
                }, "IWSM_Outputer", new JsonObject { ["print_order"] = membership["print_order"]?.DeepClone() }));
            }
        }
        var job = snapshot["job"] as JsonObject ?? throw new InvalidDataException("OutJob snapshot requires job.");
        RequireOnly(job, "OutJob job", "variant_scope", "variant_name", "target_medium", "silent_file_generation");
        resources.Add(Resource("org.etch.output-job-resource", "outjob/release-setting/job", "release-setting", new JsonObject
        {
            ["name"] = "job",
            ["value"] = job.DeepClone()
        }, "IWSM_OutputJobDocument", new JsonObject()));
        var projected = resources.OrderBy(value => value["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var dirty = projected.Where(value => !prior.TryGetValue(value["address"]!.GetValue<string>(), out var old) || DesignMerkle.QualifiedHash(old) != DesignMerkle.QualifiedHash(value)).Select(value => value["address"]!.GetValue<string>()).ToArray();
        var reused = projected.Where(value => prior.TryGetValue(value["address"]!.GetValue<string>(), out var old) && DesignMerkle.QualifiedHash(old) == DesignMerkle.QualifiedHash(value)).Select(value => value["address"]!.GetValue<string>()).ToArray();
        var current = projected.Select(value => value["address"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var removed = prior.Keys.Where(address => !current.Contains(address)).Order(StringComparer.Ordinal).ToArray();
        var loss = new JsonObject { ["schema"] = "org.etch.design-loss-report", ["version"] = DesignMerkle.Version, ["complete"] = blockers.Count == 0, ["blockers"] = blockers };
        var bundle = new JsonObject
        {
            ["document_kind"] = "outjob",
            ["document_id"] = Required(snapshot, "document_id"),
            ["native"] = new JsonObject { ["path"] = Required(snapshot, "path"), ["sha256"] = Required(snapshot, "native_sha256"), ["provider_fingerprint"] = ProviderFingerprint },
            ["policy_hash"] = policyHash ?? DefaultPolicyHash,
            ["collections"] = new JsonObject { ["resources"] = new JsonArray(projected.Select(value => (JsonNode?)value).ToArray()) },
            ["loss_report"] = loss,
            ["assets"] = new JsonObject { ["schema"] = "org.etch.asset-index", ["version"] = DesignMerkle.Version, ["assets"] = new JsonArray() }
        };
        return new OutJobProjection(bundle, dirty, reused, removed);
    }

    public static JsonObject BuildDigest(string manifestPath, string objectRoot, IEnumerable<string> ledgerPaths, string? selectedMedium = null)
    {
        var manifest = ProviderDocuments.Read(manifestPath);
        if (manifest["document_kind"]?.GetValue<string>() != "outjob")
            throw new InvalidDataException("Outputs digest requires an OutJob bundle.");
        _ = DesignMerkle.VerifyBundle(manifestPath, objectRoot);
        var collections = DesignMerkle.ReadCollections(manifestPath, objectRoot);
        var resources = collections["resources"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        var ledgers = ledgerPaths.Select(ProviderDocuments.Read).ToArray();
        foreach (var ledger in ledgers)
            _ = Domain4State.VerifyArtifactLedger(ledger, false);
        var nativeHash = manifest["native"]?["sha256"]?.GetValue<string>() ?? throw new InvalidDataException("OutJob manifest has no native hash.");
        var media = resources.Where(value => value["resource_type"]?.GetValue<string>() == "media").ToDictionary(value => value["address"]!.GetValue<string>(), StringComparer.Ordinal);
        if (selectedMedium is not null && !media.Values.Any(value => value["spec"]?["name"]?.GetValue<string>() == selectedMedium))
            throw new InvalidDataException("Selected output medium is not declared by the OutJob: " + selectedMedium);
        var generators = new JsonArray();
        foreach (var resource in resources.Where(value => value["resource_type"]?.GetValue<string>() == "generator").OrderBy(value => value["address"]?.GetValue<string>(), StringComparer.Ordinal))
        {
            var spec = resource["spec"]!.AsObject();
            var mediumAddress = spec["media_address"]!.GetValue<string>();
            var mediumSpec = media[mediumAddress]["spec"]!.AsObject();
            var mediumName = mediumSpec["name"]!.GetValue<string>();
            var inScope = selectedMedium is null || mediumName == selectedMedium;
            var matching = ledgers.Where(value => value["generator"]?["outjob_hash"]?.GetValue<string>() == nativeHash &&
                (value["generator"]?["identity"]?.GetValue<string>() == resource["address"]?.GetValue<string>() ||
                 value["generator"]?["identity"]?.GetValue<string>()?.StartsWith(mediumName + ":", StringComparison.Ordinal) == true))
                .OrderByDescending(value => value["finished_utc"]?.GetValue<string>(), StringComparer.Ordinal).FirstOrDefault();
            var enabled = spec["enabled"]?.GetValue<bool>() == true;
            var status = !enabled ? "disabled" : !inScope ? "out-of-scope" : matching is null ? "missing" : "current";
            generators.Add(new JsonObject
            {
                ["address"] = resource["address"]?.DeepClone(),
                ["name"] = spec["name"]?.DeepClone(),
                ["native_generator"] = spec["native_generator"]?.DeepClone(),
                ["media_address"] = spec["media_address"]?.DeepClone(),
                ["medium_name"] = mediumName,
                ["enabled"] = enabled,
                ["in_scope"] = inScope,
                ["variant"] = spec["variant_name"]?.DeepClone(),
                ["expected_products"] = spec["expected_products"]?.DeepClone(),
                ["status"] = status,
                ["latest_ledger_hash"] = matching?["content_hash"]?.DeepClone(),
                ["artifact_hashes"] = matching is null ? new JsonArray() : new JsonArray(matching["artifacts"]!.AsArray().Select(item => item?["sha256"]?.DeepClone()).ToArray())
            });
        }
        var digest = new JsonObject
        {
            ["schema"] = "org.etch.outputs-digest",
            ["version"] = DesignMerkle.Version,
            ["outjob_manifest_hash"] = manifest["content_hash"]?.DeepClone(),
            ["native_sha256"] = nativeHash,
            ["selected_medium"] = selectedMedium,
            ["generator_count"] = generators.Count,
            ["enabled_count"] = generators.OfType<JsonObject>().Count(value => value["enabled"]?.GetValue<bool>() == true && value["in_scope"]?.GetValue<bool>() == true),
            ["out_of_scope_count"] = generators.OfType<JsonObject>().Count(value => value["status"]?.GetValue<string>() == "out-of-scope"),
            ["missing_count"] = generators.OfType<JsonObject>().Count(value => value["status"]?.GetValue<string>() == "missing"),
            ["generators"] = generators,
            ["altium_object_model_touched"] = false
        };
        digest["content_hash"] = DesignMerkle.QualifiedHash(digest);
        return digest;
    }

    private static JsonObject Resource(string schema, string address, string type, JsonObject spec, string nativeKind, JsonObject nativeProperties)
    {
        var value = new JsonObject
        {
            ["schema"] = schema,
            ["version"] = DesignMerkle.Version,
            ["address"] = address,
            ["resource_type"] = type,
            ["ownership"] = "observe",
            ["spec"] = spec,
            ["altium"] = new JsonObject { ["object_kind"] = nativeKind, ["round_trip_required"] = true, ["properties"] = nativeProperties }
        };
        _ = Domain4State.ValidateResource(value);
        return value;
    }
    private static Dictionary<string, JsonObject> Index(JsonArray? values) => (values?.OfType<JsonObject>() ?? []).ToDictionary(value => Required(value, "address"), value => value, StringComparer.Ordinal);
    private static string MediaIdentity(JsonObject resource)
    {
        var spec = resource["spec"] as JsonObject;
        if (spec is null)
            return "";
        return (spec["medium_kind"]?.GetValue<string>() ?? "") + "\n" + (spec["print_order"]?.GetValue<int>() ?? -1);
    }
    private static JsonObject Blocker(string code, string detail) => new() { ["code"] = code, ["detail"] = detail };
    private static string StableId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Normalize(NormalizationForm.FormC)))).ToLowerInvariant()[..20];
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException(name + " is required.");
    private static void RequireOnly(JsonObject value, string context, params string[] fields)
    {
        var allowed = fields.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length != 0)
            throw new InvalidDataException(context + " has unknown fields: " + string.Join(", ", unknown));
    }
}
