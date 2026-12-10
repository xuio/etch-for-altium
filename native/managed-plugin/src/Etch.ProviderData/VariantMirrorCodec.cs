using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

public sealed record VariantProjection(JsonObject BundleInput, string[] DirtyAddresses, string[] ReusedAddresses, string[] RemovedAddresses);

/// <summary>Altium-free projection and query surface for native project variants.</summary>
public static class VariantMirrorCodec
{
    public const string SnapshotSchema = "org.etch.project-variants-native-snapshot";
    public static readonly string ProviderFingerprint = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["codec"] = "org.etch.project-variant-mirror",
        ["version"] = DesignMerkle.Version,
        ["coverage"] = "project-source-dependencies,component-correlations,variant-description-as-semantic-name,internal-name,variant-parameters,flags,component-identity,fitted,dnp,alternate-link,parameter-overrides,group-graph-loss-guard-v1,full-component-alternate-calculation-v1"
    });
    public static readonly string DefaultPolicyHash = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["policy"] = "org.etch.project-variant-observe-v1",
        ["unknown_fields"] = "block",
        ["ambiguous_components"] = "block",
        ["invalid_alternates"] = "block"
    });

    public static VariantProjection Project(JsonObject snapshot, JsonObject? priorCollections = null, string? policyHash = null)
    {
        RequireOnly(snapshot, "project-variant snapshot", "schema", "version", "document_id", "project_path", "native_sha256", "compiled", "violation_count", "source_dependencies", "components", "variants", "blockers");
        if (Required(snapshot, "schema") != SnapshotSchema || Required(snapshot, "version") != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported project-variant native snapshot.");
        if (snapshot["compiled"]?.GetValue<bool>() != true)
            throw new InvalidDataException("Project-variant snapshot must be compiled.");
        var blockers = snapshot["blockers"]?.DeepClone().AsArray() ?? throw new InvalidDataException("Project-variant snapshot requires blockers.");
        var componentsByDesignator = new Dictionary<string, List<Component>>(StringComparer.OrdinalIgnoreCase);
        var componentAddresses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in snapshot["components"]?.AsArray() ?? throw new InvalidDataException("Project-variant snapshot requires components."))
        {
            var value = node as JsonObject ?? throw new InvalidDataException("Compiled component must be an object.");
            RequireOnly(value, "compiled component", "physical_designator", "logical_designator", "unique_id", "unique_id_path", "source_path", "source_relative_path", "source_sha256", "source_unique_id", "source_designator", "library_reference", "source_library", "footprint");
            var designator = Required(value, "physical_designator");
            var sourceRelative = Required(value, "source_relative_path");
            var sourceUniqueId = value["source_unique_id"]?.GetValue<string>() ?? "";
            var uniqueId = value["unique_id"]?.GetValue<string>() ?? "";
            var stableKey = sourceUniqueId.Length != 0 ? "source:" + sourceUniqueId : uniqueId.Length != 0 ? "compiled:" + uniqueId : "unresolved:" + designator;
            if (uniqueId.Length == 0 && sourceUniqueId.Length == 0)
                blockers.Add(Blocker("VARIANT_COMPONENT_STABLE_ID_MISSING", designator));
            var address = "component/" + StableId(string.Join("\n", sourceRelative.ToLowerInvariant(), stableKey.ToLowerInvariant()));
            if (!componentAddresses.Add(address))
                blockers.Add(Blocker("VARIANT_COMPONENT_IDENTITY_AMBIGUOUS", address));
            var component = new Component(address, designator, value);
            if (!componentsByDesignator.TryGetValue(designator, out var matches))
                componentsByDesignator[designator] = matches = [];
            matches.Add(component);
        }
        foreach (var pair in componentsByDesignator.Where(pair => pair.Value.Count != 1))
            blockers.Add(Blocker("VARIANT_PHYSICAL_DESIGNATOR_AMBIGUOUS", pair.Key));

        var resources = new List<JsonObject>();
        var dependencies = new JsonArray();
        var dependencyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in snapshot["source_dependencies"]?.AsArray() ?? throw new InvalidDataException("Project-variant snapshot requires source_dependencies."))
        {
            var source = node as JsonObject ?? throw new InvalidDataException("Project source dependency must be an object.");
            RequireOnly(source, "project source dependency", "relative_path", "sha256");
            var relative = Required(source, "relative_path").Replace('\\', '/');
            if (!dependencyPaths.Add(relative))
                blockers.Add(Blocker("VARIANT_SOURCE_DEPENDENCY_AMBIGUOUS", relative));
            dependencies.Add(new JsonObject { ["relative_path"] = relative, ["sha256"] = Required(source, "sha256") });
        }
        var orderedDependencies = new JsonArray(dependencies.OfType<JsonObject>().OrderBy(value => Required(value, "relative_path"), StringComparer.OrdinalIgnoreCase).Select(value => value.DeepClone()).ToArray());
        resources.Add(Resource("dependencies/project-sources", "dependency-set", new JsonObject { ["sources"] = orderedDependencies }, "IProject", new JsonObject
        {
            ["compiled_component_count"] = componentsByDesignator.Values.Sum(values => values.Count)
        }));
        foreach (var component in componentsByDesignator.Values.SelectMany(values => values).OrderBy(value => value.Address, StringComparer.Ordinal))
        {
            var native = component.Native;
            resources.Add(Resource(component.Address, "component-correlation", new JsonObject
            {
                ["physical_designator"] = component.Designator,
                ["logical_designator"] = native["logical_designator"]?.DeepClone(),
                ["source_relative_path"] = native["source_relative_path"]?.DeepClone(),
                ["library_reference"] = native["library_reference"]?.DeepClone(),
                ["source_library"] = native["source_library"]?.DeepClone(),
                ["footprint"] = native["footprint"]?.DeepClone()
            }, "IPart", new JsonObject
            {
                ["unique_id"] = native["unique_id"]?.DeepClone(),
                ["unique_id_path"] = native["unique_id_path"]?.DeepClone(),
                ["source_unique_id"] = native["source_unique_id"]?.DeepClone(),
                ["source_designator"] = native["source_designator"]?.DeepClone(),
                ["source_path"] = native["source_path"]?.DeepClone(),
                ["source_sha256"] = native["source_sha256"]?.DeepClone()
            }));
        }
        var variantNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var variantAddresses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in snapshot["variants"]?.AsArray() ?? throw new InvalidDataException("Project-variant snapshot requires variants."))
        {
            var value = node as JsonObject ?? throw new InvalidDataException("Native variant must be an object.");
            RequireOnly(value, "native variant", "name", "description", "internal_name", "unique_id", "parameters", "allow_variation_past_mask", "allow_fabrication_outputs", "overwrite_schematic_symbol", "overwrite_pcb_footprint", "variations");
            var name = Required(value, "name");
            var uniqueId = value["unique_id"]?.GetValue<string>() ?? "";
            if (!variantNames.Add(name))
                blockers.Add(Blocker("VARIANT_NAME_AMBIGUOUS", name));
            if (uniqueId.Length == 0)
                blockers.Add(Blocker("VARIANT_UNIQUE_ID_MISSING", name));
            var variantAddress = VariantAddress(uniqueId, name);
            if (!variantAddresses.Add(variantAddress))
                blockers.Add(Blocker("VARIANT_UNIQUE_ID_AMBIGUOUS", uniqueId));
            var parameters = Object(value, "parameters", "variant parameters");
            resources.Add(Resource(variantAddress, "variant", new JsonObject
            {
                ["name"] = name,
                ["description"] = value["description"]?.DeepClone(),
                ["parameters"] = parameters.DeepClone()
            }, "IProjectVariant", new JsonObject
            {
                ["unique_id"] = uniqueId,
                ["internal_name"] = Required(value, "internal_name"),
                ["allow_variation_past_mask"] = value["allow_variation_past_mask"]?.DeepClone(),
                ["allow_fabrication_outputs"] = value["allow_fabrication_outputs"]?.DeepClone(),
                ["overwrite_schematic_symbol"] = value["overwrite_schematic_symbol"]?.DeepClone(),
                ["overwrite_pcb_footprint"] = value["overwrite_pcb_footprint"]?.DeepClone()
            }));
            var variationDesignators = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var variationNode in value["variations"]?.AsArray() ?? throw new InvalidDataException("Native variant requires variations."))
            {
                var variation = variationNode as JsonObject ?? throw new InvalidDataException("Component variation must be an object.");
                RequireOnly(variation, "component variation", "physical_designator", "unique_id", "kind", "alternate_part", "calculated_alternate_part", "reference_group_option", "parameters", "alternate_link");
                var designator = Required(variation, "physical_designator");
                if (!variationDesignators.Add(designator))
                    blockers.Add(Blocker("COMPONENT_VARIATION_IDENTITY_AMBIGUOUS", name + ":" + designator));
                Component? component = null;
                if (!componentsByDesignator.TryGetValue(designator, out var matches) || matches.Count != 1)
                    blockers.Add(Blocker("COMPONENT_VARIATION_TARGET_UNRESOLVED", name + ":" + designator));
                else
                    component = matches[0];
                var componentAddress = component?.Address ?? "unresolved/" + StableId(designator);
                var kind = Required(variation, "kind");
                if (kind is not ("fitted" or "not-fitted" or "alternate"))
                    blockers.Add(Blocker("COMPONENT_VARIATION_KIND_UNKNOWN", name + ":" + kind));
                var alternatePart = variation["alternate_part"]?.GetValue<string>();
                var alternateLink = variation["alternate_link"] as JsonObject;
                if (alternateLink is not null)
                    RequireOnly(alternateLink, "alternate library link", "identifier_kind", "library_identifier", "symbol_reference", "design_item_id", "source_library", "database_table", "vault_guid", "item_guid", "revision_guid", "footprint", "same_footprint", "display", "valid", "linked_to_vault");
                if (kind == "alternate" && (string.IsNullOrWhiteSpace(alternatePart) || alternateLink?["valid"]?.GetValue<bool>() != true))
                    // The detail names the failed condition(s): the loss report is all a rolled-back apply keeps.
                    blockers.Add(Blocker("COMPONENT_VARIATION_ALTERNATE_INVALID", name + ":" + designator
                        + " alternate_part=" + (string.IsNullOrWhiteSpace(alternatePart) ? "empty" : "set")
                        + " link=" + (alternateLink is null ? "missing" : alternateLink["valid"]?.GetValue<bool>() == true ? "valid" : "invalid")));
                var alternateLinkMeaningful = AlternateLinkMeaningful(alternateLink);
                var variationParameters = Object(variation, "parameters", "component-variation parameters");
                // Altium reports the varied Comment as AlternatePart on a non-alternate variation (the writer sets it
                // empty); that echo is not an alternate part, anything else still is an inconsistency.
                if (kind != "alternate" && ((!string.IsNullOrEmpty(alternatePart) && !CommentEcho(variationParameters, alternatePart)) || alternateLinkMeaningful))
                    blockers.Add(Blocker("COMPONENT_VARIATION_ALTERNATE_INCONSISTENT", name + ":" + designator));
                var canonicalAlternateLink = kind == "alternate" || alternateLinkMeaningful ? alternateLink : null;
                resources.Add(Resource(variantAddress + "/" + componentAddress, "component-variation", new JsonObject
                {
                    ["variant_address"] = variantAddress,
                    ["component_address"] = componentAddress,
                    ["fitted"] = kind != "not-fitted",
                    ["alternate_part"] = kind == "alternate" ? alternatePart : null,
                    ["parameters"] = variationParameters.DeepClone()
                }, "IComponentVariation", new JsonObject
                {
                    ["physical_designator"] = designator,
                    ["unique_id"] = variation["unique_id"]?.DeepClone(),
                    ["kind"] = kind,
                    ["calculated_alternate_part"] = variation["calculated_alternate_part"]?.DeepClone(),
                    ["reference_group_option"] = variation["reference_group_option"]?.DeepClone(),
                    ["alternate_link"] = canonicalAlternateLink?.DeepClone(),
                    ["component"] = component?.Native.DeepClone()
                }));
            }
        }
        var prior = Index(priorCollections?["resources"] as JsonArray);
        var projected = resources.OrderBy(value => Required(value, "address"), StringComparer.Ordinal).ToArray();
        var dirty = projected.Where(value => !prior.TryGetValue(Required(value, "address"), out var old) || DesignMerkle.QualifiedHash(old) != DesignMerkle.QualifiedHash(value)).Select(value => Required(value, "address")).ToArray();
        var reused = projected.Where(value => prior.TryGetValue(Required(value, "address"), out var old) && DesignMerkle.QualifiedHash(old) == DesignMerkle.QualifiedHash(value)).Select(value => Required(value, "address")).ToArray();
        var current = projected.Select(value => Required(value, "address")).ToHashSet(StringComparer.Ordinal);
        var removed = prior.Keys.Where(address => !current.Contains(address)).Order(StringComparer.Ordinal).ToArray();
        var bundle = new JsonObject
        {
            ["document_kind"] = "project-variants",
            ["document_id"] = Required(snapshot, "document_id"),
            ["native"] = new JsonObject { ["path"] = Required(snapshot, "project_path"), ["sha256"] = Required(snapshot, "native_sha256"), ["provider_fingerprint"] = ProviderFingerprint },
            ["policy_hash"] = policyHash ?? DefaultPolicyHash,
            ["collections"] = new JsonObject { ["resources"] = new JsonArray(projected.Select(value => (JsonNode?)value).ToArray()) },
            ["loss_report"] = new JsonObject { ["schema"] = "org.etch.design-loss-report", ["version"] = DesignMerkle.Version, ["complete"] = blockers.Count == 0, ["blockers"] = blockers },
            ["assets"] = new JsonObject { ["schema"] = "org.etch.asset-index", ["version"] = DesignMerkle.Version, ["assets"] = new JsonArray() }
        };
        return new VariantProjection(bundle, dirty, reused, removed);
    }

    public static JsonObject BuildQuery(string manifestPath, string objectRoot, IEnumerable<string>? selectedVariants = null)
    {
        var manifest = ProviderDocuments.Read(manifestPath);
        if (manifest["document_kind"]?.GetValue<string>() != "project-variants")
            throw new InvalidDataException("Variant query requires a project-variants bundle.");
        _ = DesignMerkle.VerifyBundle(manifestPath, objectRoot);
        var collections = DesignMerkle.ReadCollections(manifestPath, objectRoot);
        var resources = collections["resources"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        var variants = resources.Where(value => value["resource_type"]?.GetValue<string>() == "variant").ToDictionary(value => Required(value, "address"), StringComparer.Ordinal);
        var requested = (selectedVariants ?? []).ToArray();
        var availableNames = variants.Values.Select(value => Required(value["spec"]!.AsObject(), "name")).ToArray();
        if (requested.Length != 0)
        {
            var unknown = requested.Where(name => !availableNames.Contains(name, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (unknown.Length != 0)
                throw new InvalidDataException("Unknown project variant(s): " + string.Join(", ", unknown));
        }
        var summaries = new JsonArray();
        foreach (var pair in variants.OrderBy(pair => Required(pair.Value["spec"]!.AsObject(), "name"), StringComparer.OrdinalIgnoreCase))
        {
            var spec = pair.Value["spec"]!.AsObject();
            var name = Required(spec, "name");
            if (requested.Length != 0 && !requested.Contains(name, StringComparer.OrdinalIgnoreCase))
                continue;
            var changes = resources.Where(value => value["resource_type"]?.GetValue<string>() == "component-variation" && value["spec"]?["variant_address"]?.GetValue<string>() == pair.Key).OrderBy(value => value["altium"]?["properties"]?["physical_designator"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase).ToArray();
            JsonObject Change(JsonObject value) => new()
            {
                ["component_address"] = value["spec"]?["component_address"]?.DeepClone(),
                ["designator"] = value["altium"]?["properties"]?["physical_designator"]?.DeepClone(),
                ["parameters"] = value["spec"]?["parameters"]?.DeepClone(),
                ["alternate_part"] = value["spec"]?["alternate_part"]?.DeepClone()
            };
            var dnp = new JsonArray(changes.Where(value => value["spec"]?["fitted"]?.GetValue<bool>() == false).Select(value => (JsonNode?)Change(value)).ToArray());
            var alternates = new JsonArray(changes.Where(value => value["spec"]?["alternate_part"] is JsonValue).Select(value => (JsonNode?)Change(value)).ToArray());
            var parameters = new JsonArray(changes.Where(value => value["spec"]?["parameters"]?.AsObject().Count > 0).Select(value => (JsonNode?)Change(value)).ToArray());
            var explicitFitted = new JsonArray(changes.Where(value => value["spec"]?["fitted"]?.GetValue<bool>() == true).Select(value => (JsonNode?)Change(value)).ToArray());
            summaries.Add(new JsonObject
            {
                ["address"] = pair.Key,
                ["name"] = name,
                ["description"] = spec["description"]?.DeepClone(),
                ["change_count"] = changes.Length,
                ["not_fitted"] = dnp,
                ["alternate_parts"] = alternates,
                ["parameter_overrides"] = parameters,
                ["explicit_fitted"] = explicitFitted
            });
        }
        var loss = DesignMerkle.ReadRootDocument(manifestPath, objectRoot, "loss");
        var query = new JsonObject
        {
            ["schema"] = "org.etch.variant-query",
            ["version"] = DesignMerkle.Version,
            ["variant_manifest_hash"] = manifest["content_hash"]?.DeepClone(),
            ["native_sha256"] = manifest["native"]?["sha256"]?.DeepClone(),
            ["manageable"] = loss["complete"]?.GetValue<bool>() == true,
            ["finding_count"] = loss["blockers"]?.AsArray().Count ?? 0,
            ["findings"] = loss["blockers"]?.DeepClone(),
            ["variant_count"] = summaries.Count,
            ["variants"] = summaries,
            ["altium_object_model_touched"] = false
        };
        query["content_hash"] = DesignMerkle.QualifiedHash(query);
        return query;
    }

    private static JsonObject Resource(string address, string type, JsonObject spec, string nativeKind, JsonObject nativeProperties)
    {
        var value = new JsonObject
        {
            ["schema"] = "org.etch.project-variant-resource",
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
    private static bool CommentEcho(JsonObject parameters, string alternatePart) =>
        parameters.Any(pair => string.Equals(pair.Key, "Comment", StringComparison.OrdinalIgnoreCase) &&
            pair.Value is JsonValue item && item.TryGetValue<string>(out var text) && string.Equals(text, alternatePart, StringComparison.Ordinal));

    private static bool AlternateLinkMeaningful(JsonObject? value)
    {
        if (value is null)
            return false;
        if (value["valid"]?.GetValue<bool>() == true || value["linked_to_vault"]?.GetValue<bool>() == true)
            return true;
        return new[] { "library_identifier", "symbol_reference", "design_item_id", "source_library", "database_table", "vault_guid", "item_guid", "revision_guid", "footprint", "display" }
            .Any(field => value[field] is JsonValue item && item.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text));
    }
    private static JsonObject Object(JsonObject value, string name, string context) => value[name] as JsonObject ?? throw new InvalidDataException(context + " must be an object.");
    private static JsonObject Blocker(string code, string detail) => new() { ["code"] = code, ["detail"] = detail };
    /// <summary>Base identity of a compiled component uid. Altium lists a component under a named variant (e.g. an
    /// alternate) as <c>&lt;uid&gt;@&lt;variant&gt;</c>; that is the same component as <c>&lt;uid&gt;</c> (main ruling
    /// 22:18, E1-VARIANTS14). The suffix folds only when it names a project variant.</summary>
    public static string CompiledBaseUniqueId(string uniqueId, IEnumerable<string> variantNames)
    {
        var at = uniqueId.LastIndexOf('@');
        if (at <= 0 || at == uniqueId.Length - 1)
            return uniqueId;
        var suffix = uniqueId[(at + 1)..];
        return variantNames.Any(name => string.Equals(name, suffix, StringComparison.OrdinalIgnoreCase)) ? uniqueId[..at] : uniqueId;
    }
    /// <summary>H4 multipart census: distinct (sheet, source uid, base uid) identities of one designator's compiled rows.
    /// More than one identity is a conflict; different base uids or sheets still count separately.</summary>
    public static string[] CompiledIdentities(IEnumerable<JsonObject> rows, IEnumerable<string> variantNames)
    {
        var names = variantNames.ToArray();
        static string Text(JsonObject row, string field) => row[field]?.GetValue<string>() ?? "";
        return rows.Select(row => string.Join("\n", Text(row, "source_relative_path"), CompiledBaseUniqueId(Text(row, "source_unique_id"), names),
                CompiledBaseUniqueId(Text(row, "unique_id"), names)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    /// <summary>Stable mirror address of one project variant (native UID, else description).</summary>
    public static string VariantAddress(string uniqueId, string name) => "variant/" + StableId(uniqueId.Length == 0 ? "name:" + name : "uid:" + uniqueId);
    private static string StableId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Normalize(NormalizationForm.FormC)))).ToLowerInvariant()[..20];
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException(name + " is required.");
    private static void RequireOnly(JsonObject value, string context, params string[] fields)
    {
        var allowed = fields.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length != 0)
            throw new InvalidDataException(context + " has unknown fields: " + string.Join(", ", unknown));
    }
    private sealed record Component(string Address, string Designator, JsonObject Native);
}
