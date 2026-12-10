using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Altium-free electrical-risk planner and approval engine for project variants.</summary>
public static class VariantPlanCore
{
    public const string PlanSchema = "org.etch.variant-plan";
    public const string ApprovalRequestSchema = "org.etch.variant-approval-request";
    public const string ApprovalLedgerSchema = "org.etch.variant-approval-ledger";

    public static JsonObject Build(string desiredManifestPath, string desiredRoot, string observedManifestPath, string observedRoot, JsonArray? grantedApprovals = null)
    {
        var desiredManifest = ReadManifest(desiredManifestPath, desiredRoot);
        var observedManifest = ReadManifest(observedManifestPath, observedRoot);
        if (desiredManifest["document_kind"]?.GetValue<string>() != "project-variants" || observedManifest["document_kind"]?.GetValue<string>() != "project-variants")
            throw new InvalidDataException("Variant planning requires two project-variants manifests.");
        if (Required(desiredManifest["native"] as JsonObject, "provider_fingerprint") != Required(observedManifest["native"] as JsonObject, "provider_fingerprint"))
            throw new InvalidDataException("Desired and observed variant provider fingerprints differ.");
        if (Required(desiredManifest, "policy_hash") != Required(observedManifest, "policy_hash"))
            throw new InvalidDataException("Desired and observed variant policy hashes differ.");
        RequireLossComplete(desiredManifestPath, desiredRoot, "desired");
        RequireLossComplete(observedManifestPath, observedRoot, "observed");
        var desired = Index(DesignMerkle.ReadCollections(desiredManifestPath, desiredRoot));
        var observed = Index(DesignMerkle.ReadCollections(observedManifestPath, observedRoot));
        var granted = ApprovalKeys(grantedApprovals ?? []);
        var operations = new JsonArray();
        var blockers = new JsonArray();
        var approvals = new JsonArray();
        foreach (var (address, after) in desired.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (after["ownership"]?.GetValue<string>() != "managed")
                continue;
            observed.TryGetValue(address, out var before);
            var changes = Changes(before, after);
            if (changes.Count == 0)
                continue;
            var resourceType = after["resource_type"]?.GetValue<string>() ?? "";
            var action = before is null ? "create" : "update";
            if (resourceType == "component-variation")
                for (var index = changes.Count - 1; index >= 0; index--)
                    if (IsAltiumDerived(changes[index]?["path"]?.GetValue<string>()))
                        changes.RemoveAt(index);
            if (changes.Count == 0)
            {
                if (resourceType == "component-variation" && AlternateMismatch(after, before) is { } mismatch)
                    blockers.Add(new JsonObject { ["address"] = address, ["action"] = "blocked", ["reason"] = mismatch });
                continue;
            }
            var beforeHash = before is null ? null : DesignMerkle.QualifiedHash(before);
            var afterHash = DesignMerkle.QualifiedHash(after);
            var tuple = Approval(address, beforeHash, afterHash);
            var approved = granted.Contains(ApprovalKey(tuple));
            var operation = new JsonObject
            {
                ["address"] = address,
                ["action"] = action,
                ["before_hash"] = beforeHash,
                ["after_hash"] = afterHash,
                ["risk"] = "electrical-risk",
                ["required_approvals"] = new JsonArray(tuple.DeepClone()),
                ["changes"] = changes
            };
            operations.Add(operation);
            if (approved)
                approvals.Add(tuple.DeepClone());
            var reason = UnsupportedReason(resourceType, action, changes);
            if (reason is not null || !approved)
            {
                var blocker = operation.DeepClone().AsObject();
                blocker["action"] = "blocked";
                blocker["reason"] = reason ?? "exact approval tuple is absent";
                blockers.Add(blocker);
            }
        }
        var affected = operations.OfType<JsonObject>().Select(value => Required(value, "address")).Order(StringComparer.Ordinal).ToArray();
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = DesignMerkle.Version,
            ["document_kind"] = "project-variants",
            ["desired_root"] = desiredManifest["content_hash"]?.DeepClone(),
            ["observed_root"] = observedManifest["content_hash"]?.DeepClone(),
            ["native_sha256"] = observedManifest["native"]?["sha256"]?.DeepClone(),
            ["policy_hash"] = desiredManifest["policy_hash"]?.DeepClone(),
            ["provider_fingerprint"] = observedManifest["native"]?["provider_fingerprint"]?.DeepClone(),
            ["operations"] = operations,
            ["blockers"] = blockers,
            ["approvals"] = approvals,
            ["summary"] = new JsonObject
            {
                ["operation_count"] = operations.Count,
                ["change_count"] = operations.OfType<JsonObject>().Sum(value => value["changes"]?.AsArray().Count ?? 0),
                ["blocker_count"] = blockers.Count,
                ["approval_count"] = approvals.Count,
                ["affected_addresses"] = new JsonArray(affected.Select(value => (JsonNode?)value).ToArray())
            }
        };
        plan["content_hash"] = DesignMerkle.QualifiedHash(plan);
        return plan;
    }

    public static JsonObject ApprovalRequest(JsonObject plan)
    {
        RequirePlan(plan);
        var rows = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var operation in plan["operations"]?.AsArray().OfType<JsonObject>() ?? [])
            foreach (var tuple in operation["required_approvals"]?.AsArray().OfType<JsonObject>() ?? [])
                rows.TryAdd(ApprovalKey(tuple), tuple.DeepClone().AsObject());
        var request = new JsonObject
        {
            ["schema"] = ApprovalRequestSchema,
            ["version"] = DesignMerkle.Version,
            ["request_plan_hash"] = plan["content_hash"]?.DeepClone(),
            ["approval_count"] = rows.Count,
            ["approvals"] = new JsonArray(rows.Values.Select(value => (JsonNode?)value).ToArray())
        };
        request["content_hash"] = DesignMerkle.QualifiedHash(request);
        return request;
    }

    public static JsonObject ApprovalLedger(JsonObject request, string approvedBy)
    {
        RequireStamped(request, ApprovalRequestSchema, "approval request");
        if (string.IsNullOrWhiteSpace(approvedBy))
            throw new InvalidDataException("approved_by must not be empty.");
        var ledger = new JsonObject
        {
            ["schema"] = ApprovalLedgerSchema,
            ["version"] = DesignMerkle.Version,
            ["request_hash"] = request["content_hash"]?.DeepClone(),
            ["request_plan_hash"] = request["request_plan_hash"]?.DeepClone(),
            ["approved_by"] = approvedBy.Normalize(),
            ["approvals"] = request["approvals"]?.DeepClone() ?? new JsonArray()
        };
        ledger["content_hash"] = DesignMerkle.QualifiedHash(ledger);
        return ledger;
    }

    public static JsonArray RequireApprovalLedger(JsonObject ledger, JsonObject request)
    {
        RequireStamped(ledger, ApprovalLedgerSchema, "approval ledger");
        RequireStamped(request, ApprovalRequestSchema, "approval request");
        if (Text(ledger["request_hash"]) != Text(request["content_hash"]) || Text(ledger["request_plan_hash"]) != Text(request["request_plan_hash"]))
            throw new InvalidDataException("Variant approval ledger is not bound to this exact request and unapproved plan.");
        if (string.IsNullOrWhiteSpace(Text(ledger["approved_by"])))
            throw new InvalidDataException("Variant approval ledger has no approved_by identity.");
        return ledger["approvals"] is JsonArray approvals ? approvals.DeepClone().AsArray() : throw new InvalidDataException("Variant approval ledger has no approvals.");
    }

    public static void RequirePlan(JsonObject plan) => RequireStamped(plan, PlanSchema, "variant plan");

    public const string ApprovalSubjectSchema = "org.etch.variant-approval-subject";

    /// <summary>
    /// N3: what `etch release approve` (plan.review + plan.approve) seals for a variant change. Variant plans carry the
    /// design-bundle hash; the shared approval contract reads documents stamped with the provider-document hash.
    /// The subject is a deterministic projection of the exact approved variant plan (its hash, policy,
    /// provider, operations, blockers), stamped with the provider-document hash. design.variant.apply/delete
    /// rebuild it from the re-verified plan, so the sealed decision binds exactly that plan.
    /// </summary>
    public static JsonObject ApprovalSubject(JsonObject plan)
    {
        RequirePlan(plan);
        var subject = new JsonObject
        {
            ["schema"] = ApprovalSubjectSchema,
            ["version"] = DesignMerkle.Version,
            ["variant_plan_hash"] = plan["content_hash"]?.DeepClone(),
            ["document_kind"] = Text(plan["document_kind"]) ?? "project-variant",
            ["policy_hash"] = plan["policy_hash"]?.DeepClone(),
            ["provider_fingerprint"] = plan["provider_fingerprint"]?.DeepClone(),
            ["operations"] = plan["operations"]?.DeepClone() ?? new JsonArray(),
            ["blockers"] = plan["blockers"]?.DeepClone() ?? new JsonArray(),
            ["summary"] = plan["summary"]?.DeepClone() ?? new JsonObject()
        };
        subject["content_hash"] = ProviderDocuments.QualifiedHash(subject);
        return subject;
    }
    public static bool IsDeletePlan(JsonObject plan) => Text(plan["document_kind"]) == DeleteDocumentKind;

    public const string DeleteDocumentKind = "project-variant-delete";
    public static readonly string DeletePolicyHash = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["policy"] = "org.etch.project-variant-delete-v1",
        ["risk"] = "electrical-risk",
        ["target"] = "explicit native unique id; unique non-empty description",
        ["guards"] = new JsonArray("target-unique-uid", "description-unique-non-empty", "not-current-variant", "no-outjob-reference"),
        ["route"] = "Variant Management UI (design rule)"
    });

    /// <summary>
    /// Delete plan for exactly one project variant, stamped and approved exactly like a variant
    /// plan: one electrical-risk operation whose approval tuple binds the target's census row
    /// (before hash, no after hash). The plan binds the project bytes, the target UID and
    /// description, the full native census and the passed guard results; any change re-plans to a
    /// different hash. <paramref name="observation"/> is the native read made by the plugin.
    /// </summary>
    public static JsonObject BuildDelete(JsonObject observation, JsonArray? grantedApprovals = null)
    {
        var target = observation["target"] as JsonObject ?? throw new InvalidDataException("target is required.");
        var census = observation["census"] as JsonArray ?? throw new InvalidDataException("census is required.");
        var guards = observation["guards"] as JsonObject ?? throw new InvalidDataException("guards is required.");
        var uid = Required(target, "unique_id");
        var description = Required(target, "description");
        var rows = census.OfType<JsonObject>().Where(row => string.Equals(row["unique_id"]?.GetValue<string>(), uid, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (rows.Length != 1)
            throw new InvalidDataException("The census must contain the target exactly once.");
        foreach (var guard in new[] { "target_unique_uid", "description_unique_non_empty", "not_current_variant", "no_outjob_reference" })
            if (guards[guard]?.GetValue<bool>() != true)
                throw new InvalidDataException("Delete guard did not pass: " + guard);
        var address = VariantMirrorCodec.VariantAddress(uid, description);
        var beforeHash = DesignMerkle.QualifiedHash(rows[0]);
        var tuple = Approval(address, beforeHash, null);
        var approved = ApprovalKeys(grantedApprovals ?? []).Contains(ApprovalKey(tuple));
        var operation = new JsonObject
        {
            ["address"] = address,
            ["action"] = "delete",
            ["before_hash"] = beforeHash,
            ["after_hash"] = null,
            ["risk"] = "electrical-risk",
            ["required_approvals"] = new JsonArray(tuple.DeepClone()),
            ["changes"] = new JsonArray(new JsonObject { ["path"] = "/", ["before"] = rows[0].DeepClone(), ["after"] = null })
        };
        var blockers = new JsonArray();
        if (!approved)
        {
            var blocker = operation.DeepClone().AsObject();
            blocker["action"] = "blocked";
            blocker["reason"] = "exact approval tuple is absent";
            blockers.Add(blocker);
        }
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = DesignMerkle.Version,
            ["document_kind"] = DeleteDocumentKind,
            ["native_sha256"] = observation["native_sha256"]?.DeepClone() ?? throw new InvalidDataException("native_sha256 is required."),
            ["policy_hash"] = DeletePolicyHash,
            ["provider_fingerprint"] = observation["provider_fingerprint"]?.DeepClone(),
            ["target"] = new JsonObject { ["unique_id"] = uid, ["description"] = description, ["index"] = target["index"]?.DeepClone() },
            ["census_hash"] = DesignMerkle.QualifiedHash(new JsonObject { ["census"] = census.DeepClone() }),
            ["census"] = census.DeepClone(),
            ["guards"] = guards.DeepClone(),
            ["operations"] = new JsonArray(operation),
            ["blockers"] = blockers,
            ["approvals"] = approved ? new JsonArray(tuple.DeepClone()) : new JsonArray(),
            ["summary"] = new JsonObject
            {
                ["operation_count"] = 1,
                ["blocker_count"] = blockers.Count,
                ["approval_count"] = approved ? 1 : 0,
                ["variant_count_before"] = census.Count,
                ["affected_addresses"] = new JsonArray(address)
            }
        };
        plan["content_hash"] = DesignMerkle.QualifiedHash(plan);
        return plan;
    }

    /// <summary>Variation fields Altium derives on readback (the owning component's identity, the calculated
    /// alternate): read-only, so they neither block a plan nor count against convergence.</summary>
    private static bool IsAltiumDerived(string? path) => path is "/altium/properties/component" or "/altium/properties/calculated_alternate_part"
        or "/altium/properties/alternate_link/display" or "/altium/properties/alternate_link/valid" or "/altium/properties/alternate_link/linked_to_vault"
        || (path?.StartsWith("/altium/properties/component/", StringComparison.Ordinal) ?? false);

    /// <summary>A converged variation that requests an alternate part must read back with a valid alternate
    /// library link whose library reference is that part; otherwise the alternate link did not take. (The
    /// component's own library reference stays the base part while another variant is current.) The part is the
    /// desired link's symbol reference: Altium names an alternate by the linked part's Comment, so the name
    /// (alternate_part) is not the library reference (VARIANT-ALT-NAME-LOST); a row without a link falls back to it.</summary>
    private static string? AlternateMismatch(JsonObject desired, JsonObject? observed)
    {
        if (Text(desired["spec"]?["alternate_part"]) is not { Length: > 0 } name || observed is null)
            return null;
        var requested = Text(desired["altium"]?["properties"]?["alternate_link"]?["symbol_reference"]) is { Length: > 0 } symbol ? symbol : name;
        var link = observed["altium"]?["properties"]?["alternate_link"] as JsonObject;
        var actual = Text(link?["symbol_reference"]);
        var valid = link?["valid"] is JsonValue flag && flag.TryGetValue<bool>(out var isValid) && isValid;
        return actual == requested && valid ? null : $"alternate part not linked: alternate link library_reference is '{actual}' (valid: {valid}), requested '{requested}'";
    }

    private static string? UnsupportedReason(string type, string action, JsonArray changes)
    {
        if (type is not ("variant" or "component-variation"))
            return "writer not promoted for resource_type=" + type;
        if (action == "create")
            return null;
        var allowed = type == "variant"
            ? new[] { "/spec/name", "/altium/properties/allow_variation_past_mask", "/altium/properties/allow_fabrication_outputs", "/altium/properties/overwrite_schematic_symbol", "/altium/properties/overwrite_pcb_footprint" }
            : new[] { "/spec/fitted", "/spec/alternate_part", "/altium/properties/kind", "/altium/properties/alternate_link", "/altium/properties/reference_group_option" };
        var unsupported = changes.OfType<JsonObject>().Select(value => value["path"]?.GetValue<string>() ?? "").Where(path => !allowed.Contains(path, StringComparer.Ordinal)
            && !(type == "variant" && path.StartsWith("/spec/parameters/", StringComparison.Ordinal))
            && !(type == "component-variation" && path.StartsWith("/spec/parameters/", StringComparison.Ordinal))).ToArray();
        return unsupported.Length == 0 ? null : "unpromoted variant fields: " + string.Join(", ", unsupported);
    }

    private static JsonObject ReadManifest(string path, string root)
    {
        _ = DesignMerkle.VerifyBundle(path, root);
        return JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    }
    private static void RequireLossComplete(string manifestPath, string root, string label)
    {
        var loss = DesignMerkle.ReadRootDocument(manifestPath, root, "loss");
        if (loss["complete"]?.GetValue<bool>() != true || (loss["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new InvalidDataException($"The {label} variant bundle is observe-only.");
    }
    private static Dictionary<string, JsonObject> Index(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).ToDictionary(value => Required(value, "address"), value => value, StringComparer.Ordinal);
    private static JsonArray Changes(JsonObject? before, JsonObject after)
    {
        var result = new JsonArray();
        Walk("/spec", before?["spec"], after["spec"], result);
        Walk("/altium", before?["altium"], after["altium"], result);
        return result;
    }
    private static void Walk(string path, JsonNode? before, JsonNode? after, JsonArray output)
    {
        if (JsonNode.DeepEquals(before, after))
            return;
        if (before is JsonObject left && after is JsonObject right)
        {
            foreach (var key in left.Select(value => value.Key).Union(right.Select(value => value.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Walk(path + "/" + key.Replace("~", "~0").Replace("/", "~1"), left[key], right[key], output);
            return;
        }
        output.Add(new JsonObject { ["path"] = path, ["before"] = before?.DeepClone(), ["after"] = after?.DeepClone() });
    }
    private static JsonObject Approval(string address, string? beforeHash, string? afterHash)
    {
        var tuple = new JsonObject { ["address"] = address, ["risk"] = "electrical-risk", ["before_hash"] = beforeHash, ["after_hash"] = afterHash };
        tuple["tuple_hash"] = DesignMerkle.QualifiedHash(tuple);
        return tuple;
    }
    private static HashSet<string> ApprovalKeys(JsonArray approvals)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tuple in approvals.OfType<JsonObject>())
        {
            var expected = Text(tuple["tuple_hash"]);
            var copy = tuple.DeepClone().AsObject();
            copy.Remove("tuple_hash");
            if (expected != DesignMerkle.QualifiedHash(copy))
                throw new InvalidDataException("Variant approval tuple hash mismatch.");
            result.Add(ApprovalKey(tuple));
        }
        return result;
    }
    private static string ApprovalKey(JsonObject tuple) => string.Join("\n", Required(tuple, "address"), Required(tuple, "risk"), Optional(tuple, "before_hash"), Optional(tuple, "after_hash"), Required(tuple, "tuple_hash"));
    private static void RequireStamped(JsonObject value, string schema, string context)
    {
        if (Text(value["schema"]) != schema || Text(value["version"]) != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported " + context + ".");
        if (Text(value["content_hash"]) != DesignMerkle.QualifiedHash(value))
            throw new InvalidDataException(context + " content_hash mismatch.");
    }
    private static string Required(JsonObject? value, string name) => Text(value?[name]) is { Length: > 0 } result ? result : throw new InvalidDataException(name + " is required.");
    private static string Optional(JsonObject value, string name) => value[name] is null ? "" : Text(value[name]) ?? throw new InvalidDataException(name + " must be a string or null.");
    /// <summary>String value of a caller-supplied JSON field; a wrong-typed field reads as absent, so it
    /// refuses through the contract's own InvalidDataException rather than a JSON type error.</summary>
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
