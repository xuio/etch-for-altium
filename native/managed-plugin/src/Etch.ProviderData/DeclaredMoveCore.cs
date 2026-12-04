using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Canonical, provider-independent identity-move planner.  A move is a change
/// of address and/or native name while the provider-owned stable identity and
/// semantic payload remain unchanged.  It is deliberately separate from the
/// native writers: the plan selects one reviewed writer route, and readback
/// verification is required before continuity state may be advanced.
/// </summary>
public static class DeclaredMoveCore
{
    public const string Version = "2.0.0";
    public const string CatalogSchema = "org.etch.resource-catalog";
    public const string DeclarationSchema = "org.etch.declared-move-set";
    public const string PlanSchema = "org.etch.declared-move-plan";
    public const string VerificationSchema = "org.etch.declared-move-verification";
    public const string ContinuitySchema = "org.etch.resource-continuity-state";
    private static readonly string[] RequiredContinuitySurfaces = ["history", "blessing-ledger", "receipt", "cache"];

    private sealed record Capability(string Kind, bool Supported, bool AddressRekey, string Route, string IdentityAuthority, string? WallCode = null);

    private static readonly Capability[] CapabilityRows =
    [
        new("library-symbol", true, true, "library.state.apply", "native library component identity plus explicit moved declaration"),
        new("library-footprint", true, true, "library.state.apply", "native library component identity plus explicit moved declaration"),
        new("sheet", false, false, "none", "native document path is the document identity", "NATIVE_PATH_IDENTITY_IMMOVABLE"),
        new("component", true, false, "design.annotation_swap.apply", "schematic source UniqueID/correlation key; physical designator is mutable"),
        new("net", true, false, "pcb.eco_from_schematic", "compiled endpoint membership; schematic net label is mutable"),
        new("class", true, false, "design.pcb.apply", "Etch-owned IPCB_ObjectClass UniqueID"),
        new("room", true, false, "design.pcb.apply", "Etch-owned IPCB_ConfinementConstraint UniqueID"),
        new("variant", true, false, "design.variant.apply", "IProjectVariant unique_id; description is semantic name"),
        new("output-medium", true, false, "design.outjob.apply", "native medium-kind plus ordinal identity; IWSM_OutputMedium name is mutable"),
        new("output-generator", false, false, "none", "native generator tuple and medium membership form identity; no exact rename setter", "NATIVE_GENERATOR_IDENTITY_IMMOVABLE")
    ];

    public static JsonObject Capabilities()
    {
        var rows = new JsonArray(CapabilityRows.OrderBy(value => value.Kind, StringComparer.Ordinal).Select(value => (JsonNode?)new JsonObject
        {
            ["resource_kind"] = value.Kind,
            ["supported"] = value.Supported,
            ["address_rekey_supported"] = value.AddressRekey,
            ["native_route"] = value.Route,
            ["identity_authority"] = value.IdentityAuthority,
            ["wall_code"] = value.WallCode
        }).ToArray());
        var result = new JsonObject
        {
            ["schema"] = "org.etch.declared-move-capabilities",
            ["version"] = Version,
            ["resources"] = rows,
            ["rule"] = "identity-preserving native rename only; unsupported kinds fail closed"
        };
        Stamp(result);
        return result;
    }

    public static JsonObject Build(JsonObject observedCatalog, JsonObject desiredCatalog, JsonObject declarations)
    {
        RequireStamped(observedCatalog, CatalogSchema, "observed catalog");
        RequireStamped(desiredCatalog, CatalogSchema, "desired catalog");
        RequireStamped(declarations, DeclarationSchema, "move declaration");
        var provider = Required(observedCatalog, "provider_fingerprint");
        if (provider != Required(desiredCatalog, "provider_fingerprint") || provider != Required(declarations, "provider_fingerprint"))
            throw new InvalidDataException("Declared move inputs use different provider fingerprints.");
        if (Required(declarations, "observed_root") != Required(observedCatalog, "content_hash")
            || Required(declarations, "desired_root") != Required(desiredCatalog, "content_hash"))
            throw new InvalidDataException("Declared move set is not bound to the exact observed and desired catalogs.");

        var observed = Index(observedCatalog);
        var desired = Index(desiredCatalog);
        var declarationsByFrom = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var declaredTargets = new HashSet<string>(StringComparer.Ordinal);
        var operations = new JsonArray();
        var blockers = new JsonArray();
        foreach (var declaration in declarations["moves"]?.AsArray().OfType<JsonObject>().OrderBy(value => Required(value, "id"), StringComparer.Ordinal)
                 ?? throw new InvalidDataException("Move declaration requires moves."))
        {
            var id = Required(declaration, "id");
            var from = Required(declaration, "from_address");
            var to = Required(declaration, "to_address");
            if (!declarationsByFrom.TryAdd(from, declaration) || !declaredTargets.Add(to))
            {
                blockers.Add(Blocker(id, "MOVE_MAPPING_AMBIGUOUS", from, to));
                continue;
            }
            if (!observed.TryGetValue(from, out var before))
            {
                blockers.Add(Blocker(id, "MOVE_SOURCE_MISSING", from, to));
                continue;
            }
            if (!desired.TryGetValue(to, out var after))
            {
                blockers.Add(Blocker(id, "MOVE_TARGET_MISSING", from, to));
                continue;
            }
            var kind = Required(declaration, "resource_kind");
            if (kind != Required(before, "resource_kind") || kind != Required(after, "resource_kind"))
            {
                blockers.Add(Blocker(id, "MOVE_KIND_MISMATCH", from, to));
                continue;
            }
            var capability = CapabilityRows.SingleOrDefault(value => value.Kind == kind);
            if (capability is null)
            {
                blockers.Add(Blocker(id, "MOVE_KIND_UNKNOWN", from, to));
                continue;
            }
            var stable = Required(declaration, "stable_identity");
            if (stable != Required(before, "stable_identity") || stable != Required(after, "stable_identity"))
            {
                blockers.Add(Blocker(id, "MOVE_STABLE_IDENTITY_MISMATCH", from, to));
                continue;
            }
            var beforeName = Required(before, "native_name");
            var afterName = Required(after, "native_name");
            if (Required(declaration, "from_name") != beforeName || Required(declaration, "to_name") != afterName)
            {
                blockers.Add(Blocker(id, "MOVE_NAME_BINDING_MISMATCH", from, to));
                continue;
            }
            if (Required(before, "semantic_payload_hash") != Required(after, "semantic_payload_hash"))
            {
                blockers.Add(Blocker(id, "MOVE_CONTAINS_SEMANTIC_DRIFT", from, to));
                continue;
            }
            if (!capability.Supported)
            {
                blockers.Add(Blocker(id, capability.WallCode!, from, to, capability.IdentityAuthority));
                continue;
            }
            if (from != to && !capability.AddressRekey)
            {
                blockers.Add(Blocker(id, "NATIVE_ADDRESS_REKEY_UNSUPPORTED", from, to, "Native identity supports name mutation only; retain the canonical address."));
                continue;
            }
            if (from != to && observed.ContainsKey(to))
            {
                blockers.Add(Blocker(id, "MOVE_TARGET_COLLISION", from, to));
                continue;
            }
            if (from != to && desired.ContainsKey(from))
            {
                blockers.Add(Blocker(id, "MOVE_SOURCE_RETAINED", from, to));
                continue;
            }
            var requestedSurfaces = declaration["continuity_surfaces"]?.AsArray().Select(value => value?.GetValue<string>() ?? "")
                .Order(StringComparer.Ordinal).ToArray() ?? RequiredContinuitySurfaces.Order(StringComparer.Ordinal).ToArray();
            if (!requestedSurfaces.SequenceEqual(RequiredContinuitySurfaces.Order(StringComparer.Ordinal), StringComparer.Ordinal))
            {
                blockers.Add(Blocker(id, "CONTINUITY_SURFACE_SET_INCOMPLETE", from, to, "Declared moves must preserve history, blessing-ledger, receipt and cache bindings."));
                continue;
            }
            operations.Add(new JsonObject
            {
                ["id"] = id,
                ["action"] = "move",
                ["resource_kind"] = kind,
                ["from_address"] = from,
                ["to_address"] = to,
                ["from_name"] = beforeName,
                ["to_name"] = afterName,
                ["stable_identity"] = stable,
                ["semantic_payload_hash"] = Required(before, "semantic_payload_hash"),
                ["native_route"] = capability.Route,
                ["identity_authority"] = capability.IdentityAuthority,
                ["continuity_surfaces"] = new JsonArray(RequiredContinuitySurfaces.Select(value => (JsonNode?)value).ToArray())
            });
        }

        DetectUndeclaredIdentityChanges(observed, desired, declarationsByFrom, declaredTargets, blockers);
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = Version,
            ["observed_root"] = observedCatalog["content_hash"]?.DeepClone(),
            ["desired_root"] = desiredCatalog["content_hash"]?.DeepClone(),
            ["declaration_hash"] = declarations["content_hash"]?.DeepClone(),
            ["provider_fingerprint"] = provider,
            ["operations"] = operations,
            ["blockers"] = blockers,
            ["summary"] = new JsonObject
            {
                ["move_count"] = operations.Count,
                ["blocker_count"] = blockers.Count,
                ["supported_kind_count"] = operations.OfType<JsonObject>().Select(value => Required(value, "resource_kind")).Distinct(StringComparer.Ordinal).Count()
            }
        };
        Stamp(plan);
        return plan;
    }

    public static JsonObject Verify(JsonObject plan, JsonObject observedAfter)
    {
        RequireStamped(plan, PlanSchema, "declared move plan");
        RequireStamped(observedAfter, CatalogSchema, "post-apply catalog");
        if ((plan["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new InvalidDataException("A blocked move plan cannot be verified as applied.");
        if (Required(plan, "provider_fingerprint") != Required(observedAfter, "provider_fingerprint"))
            throw new InvalidDataException("Post-apply provider fingerprint changed.");
        var after = Index(observedAfter);
        var checks = new JsonArray();
        var errors = new JsonArray();
        if (Required(plan, "desired_root") != Required(observedAfter, "content_hash"))
            errors.Add(Blocker("catalog", "POST_MOVE_CATALOG_ROOT_MISMATCH", Required(plan, "desired_root"), Required(observedAfter, "content_hash"), "Post-apply catalog must equal desired exactly; unrelated churn is forbidden."));
        foreach (var operation in plan["operations"]!.AsArray().OfType<JsonObject>())
        {
            var from = Required(operation, "from_address");
            var to = Required(operation, "to_address");
            var id = Required(operation, "id");
            if (!after.TryGetValue(to, out var actual))
            {
                errors.Add(Blocker(id, "MOVE_TARGET_NOT_OBSERVED", from, to));
                continue;
            }
            if (from != to && after.ContainsKey(from))
            {
                errors.Add(Blocker(id, "MOVE_SOURCE_STILL_OBSERVED", from, to));
                continue;
            }
            var exact = Required(actual, "resource_kind") == Required(operation, "resource_kind")
                && Required(actual, "native_name") == Required(operation, "to_name")
                && Required(actual, "stable_identity") == Required(operation, "stable_identity")
                && Required(actual, "semantic_payload_hash") == Required(operation, "semantic_payload_hash");
            if (!exact)
            {
                errors.Add(Blocker(id, "MOVE_READBACK_MISMATCH", from, to));
                continue;
            }
            checks.Add(new JsonObject { ["id"] = id, ["status"] = "exact", ["stable_identity"] = actual["stable_identity"]?.DeepClone(), ["to_address"] = to });
        }
        var result = new JsonObject
        {
            ["schema"] = VerificationSchema,
            ["version"] = Version,
            ["status"] = errors.Count == 0 ? "passed" : "failed",
            ["plan_hash"] = plan["content_hash"]?.DeepClone(),
            ["observed_after_root"] = observedAfter["content_hash"]?.DeepClone(),
            ["provider_fingerprint"] = plan["provider_fingerprint"]?.DeepClone(),
            ["checks"] = checks,
            ["errors"] = errors,
            ["empty_second_plan_required"] = true
        };
        Stamp(result);
        return result;
    }

    public static JsonObject CommitContinuity(JsonObject continuity, JsonObject plan, JsonObject verification)
    {
        RequireStamped(continuity, ContinuitySchema, "continuity state");
        RequireStamped(plan, PlanSchema, "declared move plan");
        RequireStamped(verification, VerificationSchema, "move verification");
        if (verification["status"]?.GetValue<string>() != "passed" || Required(verification, "plan_hash") != Required(plan, "content_hash"))
            throw new InvalidDataException("Continuity may advance only after exact readback verification of this plan.");
        var result = continuity.DeepClone().AsObject();
        var bindings = result["bindings"]?.AsArray() ?? throw new InvalidDataException("Continuity state requires bindings.");
        var lineage = result["lineage"]?.AsArray() ?? new JsonArray();
        result["lineage"] = lineage;
        foreach (var operation in plan["operations"]!.AsArray().OfType<JsonObject>())
        {
            var stable = Required(operation, "stable_identity");
            var from = Required(operation, "from_address");
            var to = Required(operation, "to_address");
            var requiredSurfaces = operation["continuity_surfaces"]?.AsArray().Select(value => value?.GetValue<string>() ?? "").ToArray()
                ?? throw new InvalidDataException("Move operation requires continuity_surfaces.");
            foreach (var surface in requiredSurfaces)
            {
                var matches = bindings.OfType<JsonObject>().Where(value => value["stable_identity"]?.GetValue<string>() == stable
                    && value["surface"]?.GetValue<string>() == surface).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException($"Continuity requires exactly one {surface} binding for {stable}.");
                var binding = matches[0];
                if (binding["resource_address"]?.GetValue<string>() != from)
                    throw new InvalidDataException("Continuity binding does not point at declared source: " + stable);
                binding["resource_address"] = to;
                binding["native_name"] = operation["to_name"]?.DeepClone();
            }
            lineage.Add(new JsonObject
            {
                ["move_id"] = operation["id"]?.DeepClone(),
                ["stable_identity"] = stable,
                ["from_address"] = from,
                ["to_address"] = to,
                ["plan_hash"] = plan["content_hash"]?.DeepClone(),
                ["verification_hash"] = verification["content_hash"]?.DeepClone()
            });
        }
        result["previous_state_hash"] = continuity["content_hash"]?.DeepClone();
        result.Remove("content_hash");
        Stamp(result);
        return result;
    }

    private static void DetectUndeclaredIdentityChanges(Dictionary<string, JsonObject> observed, Dictionary<string, JsonObject> desired,
        Dictionary<string, JsonObject> declaredFrom, HashSet<string> declaredTargets, JsonArray blockers)
    {
        var beforeByStable = observed.Values.GroupBy(value => Required(value, "stable_identity"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var afterByStable = desired.Values.GroupBy(value => Required(value, "stable_identity"), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        foreach (var stable in beforeByStable.Keys.Intersect(afterByStable.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (beforeByStable[stable].Length != 1 || afterByStable[stable].Length != 1)
            {
                blockers.Add(Blocker("identity:" + stable, "STABLE_IDENTITY_AMBIGUOUS", "", ""));
                continue;
            }
            var before = beforeByStable[stable][0];
            var after = afterByStable[stable][0];
            var from = Required(before, "address");
            var to = Required(after, "address");
            if (from == to && Required(before, "native_name") == Required(after, "native_name"))
                continue;
            if (!declaredFrom.TryGetValue(from, out var declaration) || Required(declaration, "to_address") != to || !declaredTargets.Contains(to))
                blockers.Add(Blocker("identity:" + stable, "UNDECLARED_IDENTITY_CHANGE", from, to));
        }
    }

    private static Dictionary<string, JsonObject> Index(JsonObject catalog)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in catalog["resources"]?.AsArray().OfType<JsonObject>() ?? throw new InvalidDataException("Resource catalog requires resources."))
        {
            var address = Required(item, "address");
            foreach (var field in new[] { "resource_kind", "native_name", "stable_identity", "semantic_payload_hash" })
                _ = Required(item, field);
            if (!result.TryAdd(address, item))
                throw new InvalidDataException("Duplicate resource address: " + address);
        }
        return result;
    }

    private static JsonObject Blocker(string id, string code, string from, string to, string? detail = null) => new()
    {
        ["id"] = id,
        ["code"] = code,
        ["from_address"] = from,
        ["to_address"] = to,
        ["detail"] = detail
    };
    private static string Required(JsonObject value, string key) => value[key]?.GetValue<string>() is { Length: > 0 } text ? text : throw new InvalidDataException("Missing " + key + ".");
    private static void RequireStamped(JsonObject value, string schema, string label)
    {
        if (value["schema"]?.GetValue<string>() != schema || value["version"]?.GetValue<string>() != Version)
            throw new InvalidDataException("Unsupported " + label + ".");
        if (value["content_hash"]?.GetValue<string>() != DesignMerkle.QualifiedHash(value))
            throw new InvalidDataException(label + " content_hash mismatch.");
    }
    private static void Stamp(JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = DesignMerkle.QualifiedHash(value);
    }
}
