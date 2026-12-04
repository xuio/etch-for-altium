using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Headless, document-agnostic review and decision transport. Approval data is
/// created by the shared Altium-free core; channel hosts authenticate the
/// principal assertion before calling this action.
/// </summary>
internal static class PlanLifecycleActions
{
    internal static object Review(JsonElement parameters)
    {
        JsonFields.Only(parameters, "plan.review params", "plan_path", "review_path", "artifact_path");
        JsonFields.Require(parameters, "plan_path", "review_path");
        var config = ServerConfig.Load();
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var reviewPath = config.RequireAllowedPath(Required(parameters, "review_path"));
        var plan = ReadPlan(planPath);
        var operations = plan["operations"]!.AsArray();
        var blockers = plan["blockers"]!.AsArray();
        var risks = new JsonArray(operations.OfType<JsonObject>()
            .Select(value => ApprovalInputs.Text(value["risk"]) ?? "unspecified")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(value => (JsonNode?)value).ToArray());
        var review = new JsonObject
        {
            ["schema"] = "org.etch.plan-review",
            ["version"] = DesignMerkle.Version,
            ["status"] = blockers.Count == 0 ? "reviewable" : "blocked",
            ["plan_path"] = planPath,
            ["plan_hash"] = plan["content_hash"]?.DeepClone(),
            ["operation_count"] = operations.Count,
            ["blocker_count"] = blockers.Count,
            ["risks"] = risks,
            ["summary"] = plan["summary"]?.DeepClone(),
            ["operations"] = operations.DeepClone(),
            ["blockers"] = blockers.DeepClone(),
            ["reviewed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["authority"] = "shared .NET exact-plan review; no Altium object-model or UI dependency"
        };
        Stamp(reviewPath, review);
        return new
        {
            status = review["status"]!.GetValue<string>(),
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            review_path = reviewPath,
            review_hash = review["content_hash"]?.GetValue<string>(),
            operation_count = operations.Count,
            blocker_count = blockers.Count,
            altium_object_model_touched = false
        };
    }

    internal static object Approve(JsonElement parameters)
    {
        JsonFields.Only(parameters, "plan.approve params", "plan_path", "review_path", "approval_path", "tier", "assertion_path", "directive_ref", "artifact_path", "test_operator");
        // The test-only path runs its gate first (TestHostApproval.Approve) and checks its own required fields after it.
        if (TestHostApproval.Requested(parameters))
            return TestHostApproval.Approve(parameters);
        JsonFields.Require(parameters, "plan_path", "review_path", "approval_path", "tier");
        var config = ServerConfig.Load();
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var reviewPath = config.RequireAllowedPath(Required(parameters, "review_path"));
        var approvalPath = config.RequireAllowedPath(Required(parameters, "approval_path"));
        var plan = ReadPlan(planPath);
        var review = ApprovalInputGuard.Run(() => ApprovalInputs.ReadReview(reviewPath, plan));
        if ((plan["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(409, "PLAN_BLOCKED", "Blocked plan cannot be approved.");
        // Decision A: only the plugin mints, verifies the pinned assertion, embeds it and seals the decision.
        var assertionPath = config.RequireAllowedPath(Required(parameters, "assertion_path"));
        var tier = Required(parameters, "tier");
        var approval = ApprovalInputGuard.Run(() => ApprovalAuthority.Mint(plan, planPath, review, reviewPath,
            ApprovalInputGuard.Read(assertionPath), config.ApprovalAssertionAllowlist(), tier,
            JsonFields.String(parameters, "directive_ref"), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ApprovalHostKey.Load()));
        var decision = approval["decision"]!.AsObject();
        Stamp(approvalPath, approval);
        return new
        {
            status = "approved",
            tier = decision["tier"]?.GetValue<string>(),
            principal = decision["principal"]?["identity"]?.GetValue<string>(),
            principal_kind = decision["principal"]?["kind"]?.GetValue<string>(),
            channel = decision["channel"]?.GetValue<string>(),
            mode = decision["mode"]?.GetValue<string>(),
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            policy_hash = decision["policy_hash"]?.GetValue<string>(),
            provider_hash = decision["provider_hash"]?.GetValue<string>(),
            review_hash = review["content_hash"]?.GetValue<string>(),
            decision_hash = decision["content_hash"]?.GetValue<string>(),
            approval_path = approvalPath,
            approval_hash = approval["content_hash"]?.GetValue<string>(),
            altium_object_model_touched = false
        };
    }

    internal static object Reject(JsonElement parameters)
    {
        JsonFields.Only(parameters, "plan.reject params", "plan_path", "review_path", "rejection_path", "principal", "channel", "reason", "directive_ref", "artifact_path");
        JsonFields.Require(parameters, "plan_path", "review_path", "rejection_path");
        var config = ServerConfig.Load();
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var reviewPath = config.RequireAllowedPath(Required(parameters, "review_path"));
        var rejectionPath = config.RequireAllowedPath(Required(parameters, "rejection_path"));
        var plan = ReadPlan(planPath);
        var review = ApprovalInputGuard.Run(() => ApprovalInputs.ReadReview(reviewPath, plan));
        var rejection = new JsonObject
        {
            ["schema"] = "org.etch.plan-rejection",
            ["version"] = DesignMerkle.Version,
            ["status"] = "rejected",
            ["plan_path"] = planPath,
            ["plan_hash"] = plan["content_hash"]?.DeepClone(),
            ["review_path"] = reviewPath,
            ["review_hash"] = review["content_hash"]?.DeepClone(),
            ["principal"] = Required(parameters, "principal"),
            ["channel"] = Required(parameters, "channel"),
            ["reason"] = Required(parameters, "reason"),
            ["directive_ref"] = JsonFields.String(parameters, "directive_ref"),
            ["rejected_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["authority"] = "shared .NET exact-plan rejection; principal authentication is promoted in Operations Part B"
        };
        Stamp(rejectionPath, rejection);
        return new
        {
            status = "rejected",
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            review_hash = review["content_hash"]?.GetValue<string>(),
            rejection_path = rejectionPath,
            rejection_hash = rejection["content_hash"]?.GetValue<string>(),
            altium_object_model_touched = false
        };
    }

    /// <summary>Plan file through the shared approval-input read (missing/corrupt = APPROVAL_INPUT_INVALID).</summary>
    private static JsonObject ReadPlan(string path) => ApprovalInputGuard.Run(() => ApprovalInputs.ReadPlan(path));

    private static void Stamp(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }

    private static string Required(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString())
            ? field.GetString()!
            : throw new ApiException(400, "FIELD_REQUIRED", name);
}
