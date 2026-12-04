using System.Globalization;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Builds the release-facing, one-row-per-plan approval artifact from the
/// exact Part-B decision consumed by apply. The native decision remains the
/// enforcement input; this document is the independent-gate audit surface.
/// </summary>
public static class ReleaseApprovalArtifact
{
    public const string Schema = "org.etch.library-plan-approvals";
    public const string Version = "1.1.0";

    public static JsonObject Create(JsonObject plan, JsonObject decision)
    {
        var planHash = RequiredQualifiedHash(plan, "content_hash");
        // Native library plans are stamped by ProviderDocuments so transport
        // metadata cannot perturb the plan identity.
        if (ProviderDocuments.QualifiedHash(plan) != planHash)
            throw new ApprovalContractException("PLAN_HASH_STALE", planHash);
        var verified = VerifyDecisionInput(decision, planHash);
        if (verified["plan_hash"]?.GetValue<string>() != planHash)
            throw new ApprovalContractException("APPROVAL_PLAN_MISMATCH", planHash);

        var beforeHash = RequiredQualifiedHash(plan, "observed_hash");
        var afterHash = RequiredQualifiedHash(plan, "desired_hash");
        var principal = verified["principal"]?.AsObject()
            ?? throw new ApprovalContractException("PRINCIPAL_INVALID", "principal must be an object.");
        var directive = verified["directive_ref"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(directive))
            throw new ApprovalContractException("DIRECTIVE_REF_REQUIRED", "release approval requires a directive reference.");
        var approvedUtc = DateTimeOffset
            .FromUnixTimeMilliseconds(verified["decision_unix_ms"]!.GetValue<long>())
            .UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        var approval = new JsonObject
        {
            ["address"] = $"library:{plan["library_kind"]?.GetValue<string>()?.ToLowerInvariant() ?? "unknown"}",
            ["risk"] = "plan-apply",
            ["before_hash"] = beforeHash,
            ["after_hash"] = afterHash,
            ["approver"] = principal["identity"]?.DeepClone(),
            ["approved_utc"] = approvedUtc,
            ["justification"] = $"Part-B exact-plan approval consumed for {directive}",
            ["register_item"] = directive,
            ["tier"] = verified["tier"]?.DeepClone(),
            ["assertion_hash"] = verified["assertion_hash"]?.DeepClone(),
            ["approval_decision_hash"] = verified["content_hash"]?.DeepClone()
        };
        var result = new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["plan_hash"] = planHash,
            ["approval_count"] = 1,
            ["approvals"] = new JsonArray(approval)
        };
        result["content_hash"] = DesignMerkle.QualifiedHash(result);
        return result;
    }

    public static JsonObject Verify(JsonObject value)
    {
        if (value["schema"]?.GetValue<string>() != Schema || value["version"]?.GetValue<string>() != Version)
            throw new ApprovalContractException("RELEASE_APPROVAL_SCHEMA_INVALID", "unsupported schema/version");
        var supplied = RequiredQualifiedHash(value, "content_hash");
        if (DesignMerkle.QualifiedHash(value) != supplied)
            throw new ApprovalContractException("RELEASE_APPROVAL_HASH_STALE", supplied);
        var planHash = RequiredQualifiedHash(value, "plan_hash");
        var approvals = value["approvals"]?.AsArray()
            ?? throw new ApprovalContractException("RELEASE_APPROVAL_SHAPE_INVALID", "approvals must be an array");
        if (approvals.Count != 1 || value["approval_count"]?.GetValue<int>() != 1)
            throw new ApprovalContractException("RELEASE_APPROVAL_CARDINALITY_INVALID", "exactly one approval per plan is required");
        var row = approvals[0]?.AsObject()
            ?? throw new ApprovalContractException("RELEASE_APPROVAL_SHAPE_INVALID", "approval must be an object");
        foreach (var field in new[] { "before_hash", "after_hash", "assertion_hash", "approval_decision_hash" })
            _ = RequiredQualifiedHash(row, field);
        foreach (var field in new[] { "address", "risk", "approver", "approved_utc", "justification", "register_item", "tier" })
            if (string.IsNullOrWhiteSpace(row[field]?.GetValue<string>()))
                throw new ApprovalContractException("RELEASE_APPROVAL_ACCOUNTABILITY_MISSING", field);
        return new JsonObject { ["status"] = "verified", ["plan_hash"] = planHash, ["content_hash"] = supplied };
    }

    private static JsonObject VerifyDecisionInput(JsonObject value, string planHash)
    {
        if (value["schema"]?.GetValue<string>() != "org.etch.plan-approval")
            return ApprovalDecisionCore.Verify(value);

        var envelopeHash = RequiredQualifiedHash(value, "content_hash");
        // plan.approve envelopes are stamped by the document canonicalizer,
        // which deliberately excludes transport-only path fields.
        if (ProviderDocuments.QualifiedHash(value) != envelopeHash)
            throw new ApprovalContractException("APPROVAL_ENVELOPE_HASH_STALE", envelopeHash);
        if (value["status"]?.GetValue<string>() != "approved")
            throw new ApprovalContractException("APPROVAL_ENVELOPE_INVALID", "status");
        if (value["plan_hash"]?.GetValue<string>() != planHash)
            throw new ApprovalContractException("APPROVAL_PLAN_MISMATCH", planHash);
        var inner = value["decision"]?.AsObject()
            ?? throw new ApprovalContractException("APPROVAL_ENVELOPE_INVALID", "decision");
        var verified = ApprovalDecisionCore.Verify(inner);
        if (value["decision_hash"]?.GetValue<string>() != verified["content_hash"]?.GetValue<string>())
            throw new ApprovalContractException("APPROVAL_ENVELOPE_INVALID", "decision_hash");
        if (value["principal_assertion_hash"]?.GetValue<string>() != verified["assertion_hash"]?.GetValue<string>())
            throw new ApprovalContractException("APPROVAL_ENVELOPE_INVALID", "principal_assertion_hash");
        return verified;
    }

    private static string RequiredQualifiedHash(JsonObject value, string field)
    {
        var result = value[field]?.GetValue<string>();
        if (result is null || result.Length != 71 || !result.StartsWith("sha256:", StringComparison.Ordinal)
            || result[7..].Any(character => !Uri.IsHexDigit(character) || char.IsUpper(character)))
            throw new ApprovalContractException("PLAN_BINDING_HASH_REQUIRED", field);
        return result;
    }
}
