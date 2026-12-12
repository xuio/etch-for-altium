using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Pure-.NET IR-v2 board plan, summary, and approval-tuple engine.</summary>
public static class DesignPlanCore
{
    public const string PlanSchema = "org.etch.design-plan";
    public const string ApprovalRequestSchema = "org.etch.design-approval-request";
    public const string ApprovalLedgerSchema = "org.etch.design-approval-ledger";
    private static readonly HashSet<string> Promoted = ["route", "layer-stack", "rule", "class", "component", "via-profile", "impedance-profile", "differential-pair", "from-to", "xsignal", "room", "polygon", "polygon-manager", "keepout", "dimension", "document", "grid", "guide", "layer-set", "text", "fill", "region"];
    private static readonly HashSet<string> PromotedRuleKinds =
    [
        "eRule_Clearance", "eRule_ParallelSegment", "eRule_MaxMinWidth", "eRule_DifferentialPairsRouting",
        "eRule_MaxMinLength", "eRule_MatchedLengths", "eRule_DaisyChainStubLength", "eRule_PolygonConnectStyle",
        "eRule_ShortCircuit", "eRule_ViasUnderSMD", "eRule_ComponentClearance", "eRule_MaxMinImpedance",
        "eRule_MaxMinHoleSize", "eRule_TestPointStyle", "eRule_AssyTestPointStyle", "eRule_TestPointUsage",
        "eRule_AssyTestPointUsage", "eRule_SMDToCorner", "eRule_SMDToPlane", "eRule_MaxMinHeight"
    ];

    public static JsonObject BuildPcbPlan(
        string desiredManifestPath,
        string desiredRoot,
        string observedManifestPath,
        string observedRoot,
        string migrationRegistryFingerprint,
        JsonArray? grantedApprovals = null,
        JsonObject? state = null,
        bool importState = false)
    {
        var desiredManifest = ReadManifest(desiredManifestPath, desiredRoot, "desired");
        var observedManifest = ReadManifest(observedManifestPath, observedRoot, "observed");
        if (desiredManifest["document_kind"]?.GetValue<string>() != "pcbdoc" || observedManifest["document_kind"]?.GetValue<string>() != "pcbdoc")
            throw new InvalidDataException("Design PCB planning requires two pcbdoc manifests.");
        var desiredProvider = Required(desiredManifest["native"] as JsonObject, "provider_fingerprint");
        var observedProvider = Required(observedManifest["native"] as JsonObject, "provider_fingerprint");
        if (desiredProvider != observedProvider)
            throw new InvalidDataException("Desired and observed provider fingerprints differ.");
        var desiredPolicy = Required(desiredManifest, "policy_hash");
        var observedPolicy = Required(observedManifest, "policy_hash");
        if (desiredPolicy != observedPolicy)
            throw new InvalidDataException("Desired and observed policy hashes differ.");
        RequireHash(migrationRegistryFingerprint, "migration registry fingerprint");
        RequireLossComplete(desiredManifestPath, desiredRoot, "desired");
        RequireLossComplete(observedManifestPath, observedRoot, "observed");

        var desired = Index(DesignMerkle.ReadCollections(desiredManifestPath, desiredRoot));
        var observed = Index(DesignMerkle.ReadCollections(observedManifestPath, observedRoot));
        // OWN-1: ownership of state-backed kinds comes from the state rows; an adopt of such a kind is a state-only write.
        var imported = new List<string>();
        if (state is not null)
            (observed, imported) = ProjectStateCore.Overlay(observed, ProjectStateCore.Validate(state));
        bool Declared(string type) => DeclaredOwnership(type) && !(state is not null && ProjectStateCore.IsStateBacked(type));
        bool CanAdopt(string type) => Adoptable(type) || (state is not null && ProjectStateCore.IsStateBacked(type));
        // B17FIX2: rule scopes compare in normalized form with the observed board unit (suffixed desired vs bare stored).
        var boardUnit = observed.TryGetValue("pcb/document/main", out var document) ? document["spec"]?["units"]?.GetValue<string>() : null;
        var granted = ApprovalKeys(grantedApprovals ?? []);
        var operations = new JsonArray();
        var blockers = new JsonArray();
        var warnings = new JsonArray();
        var approvals = new JsonArray();
        var desiredNets = desired.Keys.Where(key => key.StartsWith("pcb/net/", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        foreach (var (address, after) in desired.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (after["ownership"]?.GetValue<string>() != "managed")
                continue;
            observed.TryGetValue(address, out var before);
            if (after["resource_type"]?.GetValue<string>() == "polygon-manager" && before is null
                && (after["spec"]?["order"] as JsonArray)?.Count == 0)
                continue;
            var changes = Changes(before, after, boardUnit);
            // observe -> managed with nothing else changed is an adopt (ADOPT-NOOP): a metadata-only op that stores
            // ownership, never a silent 0-op. A family whose ownership the writer cannot store is refused below.
            // A declared-ownership family (component, polygon, polygon-manager, layer-stack) is never an adopt: its "managed" only authorizes this plan's writes.
            var adopt = changes.Count == 0 && before is not null && before["ownership"]?.GetValue<string>() != "managed"
                && !Declared(RouteWriterCore.TypeOf(after));
            if (changes.Count == 0 && !adopt)
                continue;
            if (adopt)
                changes.Add(new JsonObject { ["path"] = "/ownership", ["before"] = before!["ownership"]?.DeepClone(), ["after"] = "managed" });
            var beforeHash = before is null ? null : DesignMerkle.QualifiedHash(before);
            var afterHash = DesignMerkle.QualifiedHash(after);
            var risk = Risk(RouteWriterCore.TypeOf(after));
            var tuple = Approval(address, risk, beforeHash, afterHash);
            var approved = granted.Contains(ApprovalKey(tuple));
            var resourceType = RouteWriterCore.TypeOf(after);
            var promoted = IsPromoted(after, resourceType) && !(resourceType == "component" && before is null);
            var operation = new JsonObject
            {
                ["address"] = address,
                ["action"] = adopt ? "adopt" : before is null ? "create" : "update",
                ["before_hash"] = beforeHash,
                ["after_hash"] = afterHash,
                ["risk"] = risk,
                ["required_approvals"] = new JsonArray(tuple.DeepClone()),
                ["changes"] = changes
            };
            // H256: the writer's member delta (the Python twin design_plan agrees).
            if (resourceType == RouteWriterCore.ResourceType)
                operation["route_delta"] = RouteWriterCore.Delta(before, after);
            operations.Add(operation);
            if (approved)
                approvals.Add(tuple.DeepClone());
            LayerRemovals(address, before, after, operation, warnings);
            var unwritable = UnwritableChange(resourceType, changes);
            if (adopt && !CanAdopt(resourceType))
                unwritable = $"ADOPT_NOT_STORABLE: ownership of resource_type={resourceType} cannot be stored by the writer: the family has no native per-object field for the etch ownership key (only text, fill, region, keepout and dimension do); change the resource or leave it observe";
            string? code = null;
            if (unwritable is null && SetsUnreadableActiveLayer(after))
                (code, unwritable) = ("PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE", ActiveLayerUnreadable);
            if (unwritable is null && RemovedLayerInUse(before, after) is string inUse)
                (code, unwritable) = ("LAYER_IN_USE", inUse);
            if (unwritable is null && RemovedPlane(before, after) is string plane)
                (code, unwritable) = ("LAYER_REMOVE_PLANE_UNSUPPORTED", plane);
            if (unwritable is null && resourceType == RouteWriterCore.ResourceType && RouteWriterCore.Unwritable(address, before, after, desiredNets) is { } refused)
                (code, unwritable) = refused;
            if (!promoted || !approved || unwritable is not null)
            {
                var blocker = operation.DeepClone().AsObject();
                blocker["action"] = "blocked";
                blocker["reason"] = unwritable ?? (!promoted ? $"writer not promoted for resource_type={resourceType}" : "exact approval tuple is absent");
                if (code is not null)
                    blocker["code"] = code;
                blockers.Add(blocker);
            }
        }
        var replaceCollections = desired.Values.Where(resource => resource["ownership"]?.GetValue<string>() == "managed")
            .Select(resource => resource["resource_type"]?.GetValue<string>() ?? "")
            .Where(type => type is "grid" or "guide" or "layer-set" or "keepout" or "dimension").ToHashSet(StringComparer.Ordinal);
        if (desired.Values.Any(resource => resource["ownership"]?.GetValue<string>() == "managed"
            && resource["resource_type"]?.GetValue<string>() == "polygon-manager"))
            replaceCollections.Add("polygon");
        foreach (var (address, before) in observed.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var resourceType = before["resource_type"]?.GetValue<string>() ?? "";
            var managedOwned = before["ownership"]?.GetValue<string>() == "managed"
                && resourceType is "polygon" or "room" or "class" or "keepout" or "dimension" or "text" or "fill" or "region";
            if ((!replaceCollections.Contains(resourceType) && !managedOwned) || desired.ContainsKey(address))
                continue;
            // A footprint's own keepout belongs to its component; the keepout writer never removes it.
            if (resourceType is "keepout" or "dimension" && before["altium"]?["component_key"] is not null)
                continue;
            var beforeHash = DesignMerkle.QualifiedHash(before);
            var risk = Risk(resourceType);
            var tuple = Approval(address, risk, beforeHash, null);
            var approved = granted.Contains(ApprovalKey(tuple));
            var operation = new JsonObject
            {
                ["address"] = address,
                ["action"] = "delete",
                ["before_hash"] = beforeHash,
                ["after_hash"] = null,
                ["risk"] = risk,
                ["required_approvals"] = new JsonArray(tuple.DeepClone()),
                ["changes"] = new JsonArray(new JsonObject { ["path"] = "/spec", ["before"] = before["spec"]?.DeepClone(), ["after"] = null })
            };
            operations.Add(operation);
            if (approved)
                approvals.Add(tuple.DeepClone());
            if (!approved)
            {
                var blocker = operation.DeepClone().AsObject();
                blocker["action"] = "blocked";
                blocker["reason"] = "exact approval tuple is absent";
                blockers.Add(blocker);
            }
        }
        var affected = operations.OfType<JsonObject>().Select(row => row["address"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
        var changeCount = operations.OfType<JsonObject>().Sum(row => row["changes"]?.AsArray().Count ?? 0);
        var summary = new JsonObject
        {
            ["operation_count"] = operations.Count,
            ["change_count"] = changeCount,
            ["blocker_count"] = blockers.Count,
            ["approval_count"] = approvals.Count,
            ["affected_addresses"] = new JsonArray(affected.Select(value => (JsonNode?)value).ToArray())
        };
        // Stable codes of coded blockers (twin of design_plan.py); absent when none, so existing plans keep their hash.
        var blockerCodes = blockers.OfType<JsonObject>().Select(row => row["code"]?.GetValue<string>()).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray();
        if (blockerCodes.Length > 0)
            summary["blocker_codes"] = new JsonArray(blockerCodes);
        // STACK-APPLY8: warning codes (LAYER_REMOVE_DROPS_PLANE_CONNECTIONS); absent without warnings, so plans keep their hashes.
        if (warnings.Count > 0)
            summary["warning_codes"] = new JsonArray(warnings.Select(row => row?["code"]?.GetValue<string>() ?? "")
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = DesignMerkle.Version,
            ["document_kind"] = "pcbdoc",
            ["desired_root"] = Required(desiredManifest, "content_hash"),
            ["observed_root"] = Required(observedManifest, "content_hash"),
            ["native_sha256"] = Required(observedManifest["native"] as JsonObject, "sha256"),
            ["policy_hash"] = desiredPolicy,
            ["provider_fingerprint"] = observedProvider,
            ["migration_registry_fingerprint"] = migrationRegistryFingerprint,
            ["operations"] = operations,
            ["blockers"] = blockers,
            ["approvals"] = approvals,
            ["summary"] = summary
        };
        if (warnings.Count > 0)
            plan["warnings"] = warnings;
        if (state is not null)
            plan["state"] = ProjectStateCore.PlanSection(state, imported, importState);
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
        var result = new JsonObject
        {
            ["schema"] = ApprovalRequestSchema,
            ["version"] = DesignMerkle.Version,
            ["request_plan_hash"] = plan["content_hash"]?.DeepClone(),
            ["approval_count"] = rows.Count,
            ["approvals"] = new JsonArray(rows.Values.Select(row => (JsonNode?)row).ToArray())
        };
        result["content_hash"] = DesignMerkle.QualifiedHash(result);
        return result;
    }

    public static JsonObject ApprovalLedger(JsonObject request, string approvedBy)
    {
        if (request["schema"]?.GetValue<string>() != ApprovalRequestSchema || request["version"]?.GetValue<string>() != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported design approval request.");
        if (request["content_hash"]?.GetValue<string>() != DesignMerkle.QualifiedHash(request))
            throw new InvalidDataException("Design approval request content_hash mismatch.");
        if (string.IsNullOrWhiteSpace(approvedBy))
            throw new InvalidDataException("approved_by must not be empty.");
        var result = new JsonObject
        {
            ["schema"] = ApprovalLedgerSchema,
            ["version"] = DesignMerkle.Version,
            ["request_hash"] = request["content_hash"]?.DeepClone(),
            ["request_plan_hash"] = request["request_plan_hash"]?.DeepClone(),
            ["approved_by"] = approvedBy.Normalize(),
            ["approvals"] = request["approvals"]?.DeepClone() ?? new JsonArray()
        };
        result["content_hash"] = DesignMerkle.QualifiedHash(result);
        return result;
    }

    /// <summary>
    /// The design.pcb ledger file: a missing, unreadable or corrupt ledger and every ledger contract
    /// failure refuse as 409 <c>APPROVAL_INPUT_INVALID</c> (file errors with details <c>{path}</c>); a
    /// parseable non-object document keeps its existing 422 <c>JSON_DOCUMENT_INVALID</c>.
    /// </summary>
    public static JsonArray RequireApprovalLedgerFile(string path, JsonObject request)
    {
        var ledger = ApprovalInputs.Parse(path) as JsonObject ?? throw new ApprovalInputException(422, "JSON_DOCUMENT_INVALID", path);
        return ApprovalInputs.Core(() => RequireApprovalLedger(ledger, request));
    }

    public static JsonArray RequireApprovalLedger(JsonObject ledger, JsonObject request)
    {
        if (ApprovalInputs.Text(ledger["schema"]) != ApprovalLedgerSchema || ApprovalInputs.Text(ledger["version"]) != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported design approval ledger.");
        if (ApprovalInputs.Text(ledger["content_hash"]) != DesignMerkle.QualifiedHash(ledger))
            throw new InvalidDataException("Design approval ledger content_hash mismatch.");
        if (ApprovalInputs.Text(request["content_hash"]) != ApprovalInputs.Text(ledger["request_hash"])
            || ApprovalInputs.Text(request["request_plan_hash"]) != ApprovalInputs.Text(ledger["request_plan_hash"]))
            throw new InvalidDataException("Design approval ledger is not bound to this exact approval request and unapproved plan.");
        if (string.IsNullOrWhiteSpace(ApprovalInputs.Text(ledger["approved_by"])))
            throw new InvalidDataException("Design approval ledger has no approved_by identity.");
        return ledger["approvals"] is JsonArray approvals ? approvals.DeepClone().AsArray() : throw new InvalidDataException("Design approval ledger has no approvals.");
    }

    /// <summary>
    /// Whether an apply's second plan (after save/reopen/re-export) proves convergence. Empty converges. Otherwise only
    /// when every operation is the ADOPT_NOT_STORABLE adopt (single change /ownership observe->managed) of a resource the
    /// first plan created or updated (CONVOWN1): that family has no native field for the ownership key, so its re-export
    /// is always observe.
    /// H256: a route update (with route_delta) of an address the first plan updated also converges when its members are
    /// the same copper within DesignChurnCore.DragToleranceNm (RouteDeltaDeviation). The second plan is built without
    /// the approval ledger (it binds the pre-mutation root), so such a route update may carry exactly its own
    /// "exact approval tuple is absent" blocker (the operation's clone, ROUTEW2); no other blocker for it.
    /// Any other change, operation, blocker or address fails. Twin of design_plan.converged_after_create.
    /// </summary>
    public static bool ConvergedAfterCreate(JsonObject firstPlan, JsonObject secondPlan)
    {
        var operations = secondPlan["operations"] as JsonArray ?? new JsonArray();
        var blockers = secondPlan["blockers"] as JsonArray ?? new JsonArray();
        if (operations.Count == 0)
            return blockers.Count == 0;
        var created = (firstPlan["operations"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            // CONVOWN1: an update writes ownership managed like a create, so its non-storable re-export is observe too.
            .Where(op => StringOf(op["action"]) is "create" or "update").Select(op => StringOf(op["address"]))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var routed = (firstPlan["operations"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(op => StringOf(op["action"]) == "update" && op["route_delta"] is JsonObject).Select(op => StringOf(op["address"]))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var pending = new HashSet<string>(StringComparer.Ordinal);
        var driftedRoutes = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in operations)
        {
            // H256 readback: a route this apply wrote may come back re-cut or snapped by Altium; its update converges
            // when the members are the same copper within DesignChurnCore.DragToleranceNm (no blocker for it).
            if (node is JsonObject route && StringOf(route["action"]) == "update" && StringOf(route["address"]) is { } routeAddress
                && routed.Contains(routeAddress) && route["route_delta"] is JsonObject delta
                && delta["remove_members"] is JsonArray removeMembers && delta["add_members"] is JsonArray addMembers)
            {
                if (driftedRoutes.ContainsKey(routeAddress) || DesignChurnCore.RouteDeltaDeviation(removeMembers, addMembers) is null)
                    return false;
                driftedRoutes[routeAddress] = route;
                continue;
            }
            if (node is not JsonObject op || StringOf(op["action"]) != "adopt")
                return false;
            var address = StringOf(op["address"]);
            if (address is null || !created.Contains(address) || !pending.Add(address))
                return false;
            if (op["changes"] is not JsonArray { Count: 1 } changes || changes[0] is not JsonObject change || change.Count != 3
                || StringOf(change["path"]) != "/ownership" || StringOf(change["before"]) != "observe" || StringOf(change["after"]) != "managed")
                return false;
        }
        // Every blocker is consumed once: a converged route drift's own approval blocker or a pending adopt's
        // ADOPT_NOT_STORABLE blocker; every pending adopt needs its blocker.
        foreach (var node in blockers)
        {
            if (node is not JsonObject blocker || blocker.ContainsKey("code"))
                return false;
            var address = StringOf(blocker["address"]);
            if (address is not null && driftedRoutes.Remove(address, out var driftedRoute))
            {
                if (!IsOwnApprovalAbsentBlocker(blocker, driftedRoute))
                    return false;
                continue;
            }
            if (address is null || !pending.Remove(address)
                || StringOf(blocker["reason"])?.StartsWith("ADOPT_NOT_STORABLE:", StringComparison.Ordinal) != true)
                return false;
        }
        return pending.Count == 0;
    }

    /// <summary>ROUTEW2: the blocker is the unapproved clone of exactly this operation (action "blocked" plus the
    /// "exact approval tuple is absent" reason, nothing else differs).</summary>
    private static bool IsOwnApprovalAbsentBlocker(JsonObject blocker, JsonObject operation)
    {
        if (StringOf(blocker["action"]) != "blocked" || StringOf(blocker["reason"]) != "exact approval tuple is absent")
            return false;
        var clone = blocker.DeepClone().AsObject();
        clone.Remove("reason");
        clone["action"] = operation["action"]?.DeepClone();
        return JsonNode.DeepEquals(clone, operation);
    }

    private static string? StringOf(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static void RequirePlan(JsonObject plan)
    {
        if (ApprovalInputs.Text(plan["schema"]) != PlanSchema || ApprovalInputs.Text(plan["version"]) != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported design plan.");
        if (ApprovalInputs.Text(plan["content_hash"]) != DesignMerkle.QualifiedHash(plan))
            throw new InvalidDataException("Design plan content_hash mismatch.");
    }

    private static JsonObject ReadManifest(string path, string root, string label)
    {
        _ = DesignMerkle.VerifyBundle(path, root);
        var manifest = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject ?? throw new InvalidDataException($"Invalid {label} manifest.");
        return manifest;
    }

    private static void RequireLossComplete(string manifestPath, string root, string label)
    {
        var loss = DesignMerkle.ReadRootDocument(manifestPath, root, "loss");
        if (loss["complete"]?.GetValue<bool>() != true || (loss["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new InvalidDataException($"The {label} PcbDoc bundle has a nonempty loss report and is observe-only.");
    }

    /// <summary>Address index of a verified bundle (the read-back resources that ProjectStateCore.AfterApply takes).</summary>
    public static Dictionary<string, JsonObject> ReadIndex(string manifestPath, string root)
    {
        _ = ReadManifest(manifestPath, root, "observed");
        return Index(DesignMerkle.ReadCollections(manifestPath, root));
    }

    private static Dictionary<string, JsonObject> Index(JsonObject collections)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var resource in collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []))
        {
            var address = Required(resource, "address");
            if (!result.TryAdd(address, resource))
                throw new InvalidDataException("Duplicate design resource address: " + address);
        }
        return result;
    }

    // Altium stores lengths in 1e-7 inch units (2.54 nm). A millimetre value off that grid reads back as the nearest
    // unit, e.g. 37.5 mm as 37500001 nm. Two nanometre lengths within half a unit (1.27 nm, so 1 nm for integers) are
    // the same native length and are no change (the Python twin design_plan._same_native_length agrees).
    internal const long HalfNativeUnitNm = 1;

    // B17FIX2/B17FIX3: a rule scope is stored as bare mil (Altium query unit, B21), desired state carries unit-suffixed
    // lengths (H169/H170); both sides normalized to canonical mil coordinates (bare = already mil) and equal are no change.
    public static bool SameRuleScope(string path, JsonNode? before, JsonNode? after, string? boardUnit) =>
        boardUnit is not null && path is "/spec/scope1" or "/spec/scope2"
        && before is JsonValue left && after is JsonValue right
        && left.TryGetValue<string>(out var stored) && right.TryGetValue<string>(out var desired)
        && PcbRuleScopeCore.Normalize(stored, boardUnit, bareIsMil: true).Stored is { } a
        && PcbRuleScopeCore.Normalize(desired, boardUnit, bareIsMil: true).Stored is { } b
        && string.Equals(a, b, StringComparison.Ordinal);

    internal static bool SameNativeLength(string path, JsonNode? before, JsonNode? after)
    {
        if (!path.Split('/').Any(segment => segment.EndsWith("_nm", StringComparison.Ordinal)))
            return false;
        if (before is not JsonValue left || after is not JsonValue right
            || left.GetValueKind() != System.Text.Json.JsonValueKind.Number || right.GetValueKind() != System.Text.Json.JsonValueKind.Number
            || !left.TryGetValue<long>(out var a) || !right.TryGetValue<long>(out var b))
            return false;
        return Math.Abs(a - b) <= HalfNativeUnitNm;
    }

    // A layer is named in desired state (keepout and polygon layer_name). Altium spells it its own way on readback
    // ("Keep-Out Layer", "Multi-Layer"); a desired "Keep Out Layer" or "Multi Layer" names the same layer, so two spellings
    // the shared rule (PcbLayerNames) calls one layer are no change (the Python twin design_plan._same_layer_name agrees).
    internal static bool SameLayerName(string path, JsonNode? before, JsonNode? after) =>
        path.EndsWith("/layer_name", StringComparison.Ordinal)
        && before is JsonValue left && after is JsonValue right
        && left.GetValueKind() == System.Text.Json.JsonValueKind.String && right.GetValueKind() == System.Text.Json.JsonValueKind.String
        && PcbLayerNames.Same(left.GetValue<string>(), right.GetValue<string>());

    internal const string ActiveLayerUnreadable = "Altium reads no per-set active layer back, so it cannot be a desired value; drop active_layer_id from the layer-set spec";

    /// <summary>A layer-set spec that sets active_layer_id (twin of design_plan._sets_unreadable_active_layer):
    /// IPCB_BoardLayerSet exposes no per-set active layer read, so the value could never converge on re-plan; blocked at
    /// plan time instead of the host's apply-time refusal.</summary>
    internal static bool SetsUnreadableActiveLayer(JsonNode after) =>
        after["resource_type"]?.GetValue<string>() == "layer-set"
        && after["spec"] is JsonObject spec && spec.ContainsKey("active_layer_id");

    /// <summary>A layer-stack plan that removes a layer the pull saw native objects on (altium.properties.layer_users,
    /// H215) is blocked at plan time (twin of design_plan._removed_layer_in_use); apply re-checks the live board and
    /// refuses with the same message (StackupTopologyPlan.InUseMessage).</summary>
    internal static string? RemovedLayerInUse(JsonObject? before, JsonObject after)
    {
        if (before is null || after["resource_type"]?.GetValue<string>() != "layer-stack")
            return null;
        var kept = (after["spec"]?["layers"] as JsonArray ?? []).Select(row => row?["layer_id"]?.GetValue<int>()).ToHashSet();
        foreach (var row in before["spec"]?["layers"] as JsonArray ?? [])
        {
            var id = row?["layer_id"]?.GetValue<int>() ?? 0;
            var found = (before["altium"]?["properties"]?["layer_users"]?[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonArray ?? [])
                .Select(value => value?.GetValue<string>() ?? "").Order(StringComparer.Ordinal).ToArray();
            if (!kept.Contains(id) && found.Length > 0)
                return InUseMessage(row?["name"]?.GetValue<string>() ?? "", id, found);
        }
        return null;
    }

    /// <summary>STACK-REFUSE1 (ruling main 14:46, twin of design_plan._removed_plane): a layer-stack plan that removes an
    /// internal-plane layer is blocked; the removal did not survive save + reopen live, so apply refuses the same way
    /// (StackupTopologyPlan.Plan, same message).</summary>
    internal static string? RemovedPlane(JsonObject? before, JsonObject after)
    {
        if (before is null || after["resource_type"]?.GetValue<string>() != "layer-stack")
            return null;
        var kept = (after["spec"]?["layers"] as JsonArray ?? []).Select(row => row?["layer_id"]?.GetValue<int>()).ToHashSet();
        foreach (var row in before["spec"]?["layers"] as JsonArray ?? [])
        {
            var id = row?["layer_id"]?.GetValue<int>() ?? 0;
            if (!kept.Contains(id) && row?["role"] is JsonValue role && role.GetValueKind() == System.Text.Json.JsonValueKind.String
                && role.GetValue<string>() == "internal-plane")
                return PlaneUnsupportedMessage(row?["name"]?.GetValue<string>() ?? "", id);
        }
        return null;
    }

    /// <summary>The LAYER_REMOVE_PLANE_UNSUPPORTED message; StackupTopologyPlan and design_plan.py word it the same.</summary>
    private static string PlaneUnsupportedMessage(string name, int id)
        => $"Removing internal plane layer {name} (layer_id {id}) is not supported through the API: Altium restores the plane on save + reopen; remove the layer in Altium's Layer Stack Manager.";

    /// <summary>STACK-APPLY8 (ruling main 14:01, twin of design_plan._layer_removals): a layer-stack operation that
    /// removes a plane the pull saw split planes on (altium.properties.layer_removal) lists them on the operation
    /// (layer_removals: count + nets; apply deletes them with the layer), and nets whose vias/pads lose their plane
    /// connection become a LAYER_REMOVE_DROPS_PLANE_CONNECTIONS warning (not a blocker: the caller decides).</summary>
    internal static void LayerRemovals(string address, JsonObject? before, JsonObject after, JsonObject operation, JsonArray warnings)
    {
        if (before is null || after["resource_type"]?.GetValue<string>() != "layer-stack"
            || before["altium"]?["properties"]?["layer_removal"] is not JsonObject evidence)
            return;
        var kept = (after["spec"]?["layers"] as JsonArray ?? []).Select(row => row?["layer_id"]?.GetValue<int>()).ToHashSet();
        var removals = new JsonArray();
        foreach (var row in before["spec"]?["layers"] as JsonArray ?? [])
        {
            var id = row?["layer_id"]?.GetValue<int>() ?? 0;
            if (kept.Contains(id) || evidence[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonObject removal)
                continue;
            var name = row?["name"]?.GetValue<string>() ?? "";
            var nets = (removal["split_planes"] as JsonArray ?? []).Select(plane => plane?["net"]?.GetValue<string>() ?? "").Order(StringComparer.Ordinal).ToArray();
            removals.Add(new JsonObject
            {
                ["layer_id"] = id,
                ["name"] = name,
                ["split_plane_count"] = nets.Length,
                ["split_plane_nets"] = new JsonArray(nets.Select(net => (JsonNode?)net).ToArray())
            });
            var connections = (removal["plane_connections"] as JsonArray ?? [])
                .Select(value => (Net: value?["net"]?.GetValue<string>() ?? "", Vias: value?["vias"]?.GetValue<int>() ?? 0, Pads: value?["pads"]?.GetValue<int>() ?? 0))
                .Where(value => value.Vias + value.Pads > 0).OrderBy(value => value.Net, StringComparer.Ordinal).ToArray();
            if (connections.Length > 0)
                warnings.Add(new JsonObject
                {
                    ["code"] = "LAYER_REMOVE_DROPS_PLANE_CONNECTIONS",
                    ["address"] = address,
                    ["layer_id"] = id,
                    ["name"] = name,
                    ["nets"] = new JsonArray(connections.Select(value => (JsonNode?)new JsonObject { ["net"] = value.Net, ["vias"] = value.Vias, ["pads"] = value.Pads }).ToArray()),
                    ["message"] = DropsConnectionsMessage(name, id, connections)
                });
        }
        if (removals.Count > 0)
            operation["layer_removals"] = removals;
    }

    private static string DropsConnectionsMessage(string name, int id, IEnumerable<(string Net, int Vias, int Pads)> nets)
    {
        var rows = nets.ToArray();
        return $"Removing layer {name} (layer_id {id}) drops the plane connection of {rows.Length} net(s): {string.Join(", ", rows.Select(row => $"{row.Net} ({row.Vias} via(s), {row.Pads} pad(s))"))}.";
    }

    private static string InUseMessage(string name, int id, string[] users)
        => $"Layer {name} (layer_id {id}) is used by {users.Length} native object(s): {string.Join(", ", users)}; delete or move them first.";

    /// <summary>A change no native setter can make, refused at plan time. Altium 26.12 keeps a dielectric's loss tangent
    /// at its old value after IPCB_DielectricLayer.SetState_DielectricLossTangent (read back in memory before the save),
    /// so a desired loss_tangent_ppb that differs from the observed one can never converge.</summary>
    internal static string? UnwritableChange(string resourceType, JsonArray changes)
    {
        if (resourceType != "layer-stack")
            return null;
        var paths = changes.Select(change => change?["path"]?.GetValue<string>() ?? "").ToArray();
        return paths.Any(path => path.EndsWith("/loss_tangent_ppb", StringComparison.Ordinal)) || LossTangentInside(changes)
            ? "loss_tangent_ppb is not writable through Altium's API (the dielectric keeps its old loss tangent); keep the observed value and set it in Altium's Layer Stack Manager"
            : null;
    }

    // A coarse change (a layer added or removed replaces the whole layer list): every desired layer row must keep the
    // loss tangent its layer has now (0 for a new layer, which is what Altium gives it).
    private static bool LossTangentInside(JsonArray changes) => changes.Any(change =>
        change?["path"]?.GetValue<string>() is { } path && !path.EndsWith("/loss_tangent_ppb", StringComparison.Ordinal)
        && LayerLossTangents(change["before"]) is var before
        && LayerLossTangents(change["after"]).Any(pair => pair.Value != before.GetValueOrDefault(pair.Key, 0)));

    private static Dictionary<long, long> LayerLossTangents(JsonNode? node)
    {
        var values = new Dictionary<long, long>();
        void Visit(JsonNode? value)
        {
            if (value is JsonObject row)
            {
                if (row["layer_id"] is JsonValue id && id.TryGetValue<long>(out var layerId)
                    && row["dielectric"]?["loss_tangent_ppb"] is JsonValue loss && loss.TryGetValue<long>(out var ppb))
                    values[layerId] = ppb;
                foreach (var (_, child) in row)
                    Visit(child);
            }
            else if (value is JsonArray array)
                foreach (var child in array)
                    Visit(child);
        }
        Visit(node);
        return values;
    }

    private static JsonArray Changes(JsonObject? before, JsonObject after, string? boardUnit = null)
    {
        if (RouteWriterCore.IsRoute(after))
            return RouteWriterCore.Changes(before, after);
        var scopeUnit = after["resource_type"]?.GetValue<string>() == "rule" ? boardUnit : null;
        var ignored = after["ignore_changes"]?.AsArray().Select(value => value!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
        // A keepout's native identity (UnionIndex/UniqueID provenance) is provider-owned: the writer derives it from the
        // address and never reads it, so a difference there is no change (the Python twin design_plan agrees).
        // The keepout layer is named by /spec/layer_name (compared, so a real layer move is still a change); layer_id and
        // its derived layer_kind are readback only (layer_id is optional, deprecated and never used by the writer), so a
        // desired keepout that omits them or carries a stale number converges.
        if (after["resource_type"]?.GetValue<string>() == "keepout")
        {
            ignored.Add("/altium/properties");
            ignored.Add("/spec/layer_id");
            ignored.Add("/spec/layer_kind");
        }
        // A dimension's native identity (UnionIndex/UniqueID provenance) is provider-owned like a keepout's.
        // Free text/fill/region (C04) too; their net is readback only (altium.properties.net_name, never written).
        if (after["resource_type"]?.GetValue<string>() is "dimension" or "text" or "fill" or "region")
            ignored.Add("/altium/properties");
        // A layer stack's layer_users (H215) is the pull's census of objects on each layer: readback, never written.
        if (after["resource_type"]?.GetValue<string>() == "layer-stack")
        {
            ignored.Add("/altium/properties/layer_users");
            ignored.Add("/altium/properties/layer_removal");
        }
        // A component IR written before primitive_lock existed omits it: the writer keeps the board's primitive lock, so the
        // omitted field is no change (the Python twin design_plan agrees). /spec/locked is the position lock.
        if (after["resource_type"]?.GetValue<string>() == "component" && after["spec"]?["primitive_lock"] is null)
            ignored.Add("/spec/primitive_lock");
        var changes = new JsonArray();
        Walk("/spec", before?["spec"], after["spec"], ignored, changes, scopeUnit);
        Walk("/altium", before?["altium"], after["altium"], ignored, changes);
        return changes;
    }

    private static void Walk(string path, JsonNode? before, JsonNode? after, HashSet<string> ignored, JsonArray changes, string? scopeUnit = null)
    {
        if (ignored.Any(value => path == value || path.StartsWith(value + "/", StringComparison.Ordinal)))
            return;
        if (JsonNode.DeepEquals(before, after) || SameNativeLength(path, before, after) || SameLayerName(path, before, after)
            || SameRuleScope(path, before, after, scopeUnit))
            return;
        if (before is JsonObject left && after is JsonObject right)
        {
            foreach (var key in left.Select(pair => pair.Key).Union(right.Select(pair => pair.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Walk(path + "/" + Escape(key), left[key], right[key], ignored, changes, scopeUnit);
            return;
        }
        if (before is JsonArray leftArray && after is JsonArray rightArray && leftArray.Count == rightArray.Count)
        {
            for (var index = 0; index < leftArray.Count; index++)
                Walk(path + "/" + index, leftArray[index], rightArray[index], ignored, changes);
            return;
        }
        changes.Add(new JsonObject { ["path"] = path, ["before"] = before?.DeepClone(), ["after"] = after?.DeepClone() });
    }

    private static JsonObject Approval(string address, string risk, string? beforeHash, string? afterHash)
    {
        var tuple = new JsonObject { ["address"] = address, ["risk"] = risk, ["before_hash"] = beforeHash, ["after_hash"] = afterHash };
        tuple["tuple_hash"] = DesignMerkle.QualifiedHash(tuple);
        return tuple;
    }

    private static bool IsPromoted(JsonObject resource, string resourceType)
    {
        if (!Promoted.Contains(resourceType))
            return false;
        var spec = resource["spec"] as JsonObject;
        if (resourceType == "rule")
            return spec is not null && PromotedRuleKinds.Contains(spec["rule_kind"]?.GetValue<string>() ?? "");
        if (resourceType == "class")
            return spec is not null && spec["generated"]?.GetValue<bool>() != true
                && (spec["class_kind"]?.GetValue<string>() is "net" or "component" or "differential-pair" or "from-to" or "xsignal");
        return true;
    }

    private static HashSet<string> ApprovalKeys(JsonArray approvals)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tuple in approvals.OfType<JsonObject>())
        {
            var expected = ApprovalInputs.Text(tuple["tuple_hash"]);
            var copy = tuple.DeepClone().AsObject();
            copy.Remove("tuple_hash");
            if (expected != DesignMerkle.QualifiedHash(copy))
                throw new InvalidDataException("Approval tuple hash mismatch.");
            result.Add(ApprovalKey(tuple));
        }
        return result;
    }

    private static string ApprovalKey(JsonObject tuple) => string.Join("\n", Required(tuple, "address"), Required(tuple, "risk"), Optional(tuple, "before_hash"), Optional(tuple, "after_hash"), Required(tuple, "tuple_hash"));
    private static string Optional(JsonObject value, string key) => value[key] is null ? "" : ApprovalInputs.Text(value[key]) ?? throw new InvalidDataException(key + " must be a string or null.");
    /// <summary>Families whose ownership lives on the native object (the etch UnionIndex), so an adopt can be stored.</summary>
    private static bool Adoptable(string resourceType) => resourceType is "text" or "fill" or "region" or "keepout" or "dimension";
    // The pull reads every component, polygon, the polygon manager and the layer stack as observe (no native field stores
    // the ownership key), so "managed" on one is a declaration for this plan; with nothing else changed it is converged
    // (twin of design_plan.DECLARED_OWNERSHIP). Its values still compare after save (STACKUP-FIX1, B10).
    private static bool DeclaredOwnership(string resourceType) => resourceType is "component" or "polygon" or "polygon-manager" or "layer-stack" or "route";
    private static string Risk(string resourceType) => resourceType switch
    {
        "layer-stack" or "via-profile" or "impedance-profile" => "top",
        "route" or "rule" or "class" or "differential-pair" or "from-to" or "xsignal" or "polygon" or "polygon-manager" or "keepout" or "fill" or "region" => "electrical-risk",
        "room" or "component" => "layout-risk",
        "document" or "grid" or "guide" or "layer-set" or "dimension" or "text" => "low-risk",
        _ => "observe"
    };
    private static string Escape(string value) => value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    private static string Required(JsonObject? value, string key) => ApprovalInputs.Text(value?[key]) is string text && text.Length > 0 ? text : throw new InvalidDataException("Missing " + key + ".");
    private static void RequireHash(string value, string label)
    {
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid " + label + ".");
    }
}
