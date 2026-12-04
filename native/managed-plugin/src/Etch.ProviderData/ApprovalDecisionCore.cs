using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Altium-free canonical approval-decision contract shared by the in-process
/// plugin and standalone CLI. Authentication of the supplied principal is a
/// channel-host responsibility; this core validates the immutable assertion
/// shape, tier policy and exact plan/policy/provider bindings.
/// </summary>
public static class ApprovalDecisionCore
{
    public const string Schema = "org.etch.approval-decision";
    public const string Version = "1.1.0";
    public const string AssertionSchema = "org.etch.approval-principal-assertion";
    public const string AssertionVersion = "1.0.0";

    private static readonly Regex QualifiedHash = new("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex Identity = new("^[a-z][a-z0-9._-]{1,31}:[A-Za-z0-9][A-Za-z0-9._@/-]{0,126}$", RegexOptions.CultureInvariant);
    private static readonly Regex Directive = new("^[^\\x00-\\x1f\\x7f]{1,512}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> PrincipalKinds = ["operator", "llm"];
    private static readonly HashSet<string> Channels = ["cli", "mcp", "dashboard", "panel", "agent"];
    private static readonly HashSet<string> Modes = ["operator-directed", "autonomous"];
    private static readonly HashSet<string> Tiers = ["low", "elevated", "top"];

    public static string LibraryPolicyHash => DesignMerkle.QualifiedHash(new JsonObject
    {
        ["schema"] = "org.etch.library-lifecycle-policy",
        ["version"] = "1.0.0",
        ["prevent_destroy_default"] = true,
        ["unknown_state"] = "block",
        ["electrical_risks"] = new JsonArray("drill", "layer-role", "pad-designator", "pin-number", "pin-pad-map", "plating")
    });

    public static string LibraryProviderFingerprint => DesignMerkle.QualifiedHash(new JsonObject
    {
        ["schema"] = "org.etch.library-state-provider-profile",
        ["version"] = "1.0.0",
        ["observation_codec"] = "library-observation-v1-step-semantic-v1-angle-v1-schsave-v1-stable-id-v1",
        ["plan_schema"] = "org.etch.library-plan@1.0.0",
        ["authority"] = "native Altium library object model plus shared managed state engine"
    });

    public static JsonObject Create(
        JsonObject plan,
        string principalIdentity,
        string principalKind,
        string channel,
        string mode,
        string tier,
        string? directiveRef,
        long decisionUnixMs,
        string assertionHash)
    {
        RequirePlan(plan);
        principalIdentity = RequiredNormalized(principalIdentity, "principal_identity");
        principalKind = RequiredLower(principalKind, "principal_kind");
        channel = RequiredLower(channel, "channel");
        mode = RequiredLower(mode, "mode");
        tier = RequiredLower(tier, "tier");
        directiveRef = OptionalNormalized(directiveRef);
        assertionHash = RequiredQualifiedHash(assertionHash, "assertion_hash");
        var requiredTier = RequiredTier(plan);
        if (tier != requiredTier)
            throw new ApprovalContractException("APPROVAL_TIER_MISMATCH", $"required={requiredTier}; supplied={tier}");

        ValidatePolicy(principalIdentity, principalKind, channel, mode, tier, directiveRef, decisionUnixMs);

        var decision = new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["principal"] = new JsonObject
            {
                ["identity"] = principalIdentity,
                ["kind"] = principalKind
            },
            ["channel"] = channel,
            ["mode"] = mode,
            ["decision_unix_ms"] = decisionUnixMs,
            ["plan_hash"] = RequiredPlanHash(plan, "content_hash"),
            ["policy_hash"] = RequiredPlanHash(plan, "policy_hash"),
            ["provider_hash"] = RequiredPlanHash(plan, "provider_fingerprint"),
            ["tier"] = tier,
            ["directive_ref"] = directiveRef
            ,
            ["assertion_hash"] = assertionHash
        };
        decision["content_hash"] = DesignMerkle.QualifiedHash(decision);
        return decision;
    }

    public static JsonObject Verify(JsonObject decision)
    {
        if (TestHostApprovalCore.IsTestMarked(decision))
            throw new ApprovalContractException(TestHostApprovalCore.Code, "reason=test-decision-on-real-path; A test-only decision can never verify as an operator decision.");
        RequireOnly(decision, "approval decision", "schema", "version", "principal", "channel", "mode", "decision_unix_ms", "plan_hash", "policy_hash", "provider_hash", "tier", "directive_ref", "assertion_hash", "content_hash");
        if (ApprovalInputs.Text(decision["schema"]) != Schema || ApprovalInputs.Text(decision["version"]) != Version)
            throw new ApprovalContractException("APPROVAL_DECISION_SCHEMA_INVALID", "Unsupported approval decision schema/version.");
        var principal = decision["principal"] as JsonObject ?? throw new ApprovalContractException("PRINCIPAL_INVALID", "principal must be an object.");
        RequireOnly(principal, "approval principal", "identity", "kind");
        var expected = ApprovalInputs.Text(decision["content_hash"]);
        if (expected != DesignMerkle.QualifiedHash(decision))
            throw new ApprovalContractException("APPROVAL_DECISION_HASH_STALE", $"supplied={expected}; actual={DesignMerkle.QualifiedHash(decision)}");
        _ = RequiredPlanHash(decision, "plan_hash");
        _ = RequiredPlanHash(decision, "policy_hash");
        _ = RequiredPlanHash(decision, "provider_hash");
        _ = RequiredPlanHash(decision, "assertion_hash");
        ValidatePolicy(Required(principal, "identity"), Required(principal, "kind"), Required(decision, "channel"), Required(decision, "mode"), Required(decision, "tier"), DirectiveRef(decision), decision["decision_unix_ms"] is JsonValue time && time.TryGetValue<long>(out var unixMs) ? unixMs : 0);
        return decision.DeepClone().AsObject();
    }

    public static JsonObject VerifyAssertion(JsonObject assertion, IReadOnlySet<string> allowlistedHashes)
    {
        RequireOnly(assertion, "approval principal assertion", "schema", "version", "principal", "channel", "mode", "allowed_tiers", "content_hash");
        if (ApprovalInputs.Text(assertion["schema"]) != AssertionSchema || ApprovalInputs.Text(assertion["version"]) != AssertionVersion)
            throw new ApprovalContractException("PRINCIPAL_ASSERTION_SCHEMA_INVALID", "Unsupported principal assertion schema/version.");
        var supplied = ApprovalInputs.Text(assertion["content_hash"]);
        var actual = DesignMerkle.QualifiedHash(assertion);
        if (supplied != actual)
            throw new ApprovalContractException("PRINCIPAL_ASSERTION_HASH_STALE", $"supplied={supplied}; actual={actual}");
        if (!allowlistedHashes.Contains(actual))
            throw new ApprovalContractException("PRINCIPAL_ASSERTION_NOT_ALLOWLISTED", actual);
        var principal = assertion["principal"] as JsonObject ?? throw new ApprovalContractException("PRINCIPAL_INVALID", "principal must be an object.");
        RequireOnly(principal, "approval principal", "identity", "kind");
        var identity = Required(principal, "identity");
        var kind = Required(principal, "kind");
        var channel = Required(assertion, "channel");
        var mode = Required(assertion, "mode");
        if (assertion["allowed_tiers"] is not JsonArray tiers || tiers.Count == 0)
            throw new ApprovalContractException("PRINCIPAL_ASSERTION_TIERS_INVALID", "allowed_tiers must be a non-empty array.");
        foreach (var node in tiers)
        {
            var tier = ApprovalInputs.Text(node) ?? string.Empty;
            ValidatePolicy(identity, kind, channel, mode, tier, kind == "operator" && tier == "top" ? "assertion-validation" : null, 1);
        }
        return assertion.DeepClone().AsObject();
    }

    public static string RequiredTier(JsonObject plan)
    {
        static int Rank(string? value) => value?.ToLowerInvariant() switch
        {
            "top" or "electrical" or "electrical-risk" or "drill" or "layer-role" or "pad-designator" or "pin-number" or "pin-pad-map" or "plating" => 2,
            "elevated" or "mechanical" or "layout-risk" => 1,
            _ => 0
        };
        var rank = Rank(ApprovalInputs.Text(plan["required_tier"]) ?? ApprovalInputs.Text((plan["summary"] as JsonObject)?["required_tier"]));
        foreach (var operation in (plan["operations"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            rank = Math.Max(rank, Rank(ApprovalInputs.Text(operation["required_tier"]) ?? ApprovalInputs.Text(operation["approval_tier"]) ?? ApprovalInputs.Text(operation["risk"])));
            foreach (var risk in operation["risks"] as JsonArray ?? [])
                rank = Math.Max(rank, Rank(ApprovalInputs.Text(risk)));
        }
        return rank switch
        {
            2 => "top",
            1 => "elevated",
            _ => "low"
        };
    }

    private static void RequirePlan(JsonObject plan)
    {
        var expected = RequiredPlanHash(plan, "content_hash");
        var actual = ProviderDocuments.QualifiedHash(plan);
        if (expected != actual)
            throw new ApprovalContractException("PLAN_HASH_STALE", $"supplied={expected}; actual={actual}");
        _ = RequiredPlanHash(plan, "policy_hash");
        _ = RequiredPlanHash(plan, "provider_fingerprint");
        if (plan["operations"] is not JsonArray || plan["blockers"] is not JsonArray)
            throw new ApprovalContractException("PLAN_SHAPE_INVALID", "Plan requires operations and blockers arrays.");
    }

    private static string RequiredPlanHash(JsonObject value, string field)
    {
        var result = ApprovalInputs.Text(value[field]);
        if (result is null || !QualifiedHash.IsMatch(result))
            throw new ApprovalContractException("PLAN_BINDING_HASH_REQUIRED", field);
        return result;
    }

    private static string RequiredQualifiedHash(string value, string field)
    {
        if (!QualifiedHash.IsMatch(value))
            throw new ApprovalContractException("PLAN_BINDING_HASH_REQUIRED", field);
        return value;
    }

    private static void ValidatePolicy(string principalIdentity, string principalKind, string channel, string mode, string tier, string? directiveRef, long decisionUnixMs)
    {
        if (!Identity.IsMatch(principalIdentity))
            throw new ApprovalContractException("PRINCIPAL_IDENTITY_INVALID", "principal_identity must be a namespaced stable identity.");
        if (!PrincipalKinds.Contains(principalKind))
            throw new ApprovalContractException("PRINCIPAL_KIND_INVALID", principalKind);
        if (!Channels.Contains(channel))
            throw new ApprovalContractException("APPROVAL_CHANNEL_INVALID", channel);
        if (!Modes.Contains(mode))
            throw new ApprovalContractException("APPROVAL_MODE_INVALID", mode);
        if (!Tiers.Contains(tier))
            throw new ApprovalContractException("APPROVAL_TIER_INVALID", tier);
        if (decisionUnixMs <= 0)
            throw new ApprovalContractException("DECISION_TIME_INVALID", decisionUnixMs.ToString());
        if (directiveRef is not null && !Directive.IsMatch(directiveRef))
            throw new ApprovalContractException("DIRECTIVE_REF_INVALID", "directive_ref must be a non-control reference of at most 512 characters.");
        if (principalKind == "operator" && mode != "operator-directed")
            throw new ApprovalContractException("OPERATOR_MODE_INVALID", "Operator principals issue operator-directed decisions only.");
        if (principalKind == "llm" && mode != "autonomous")
            throw new ApprovalContractException("LLM_MODE_INVALID", "LLM principals issue autonomous decisions only; an operator-directed decision uses the operator principal through the agent channel.");
        if (principalKind == "llm" && tier != "low")
            throw new ApprovalContractException("AUTONOMOUS_LLM_TIER_FORBIDDEN", "Autonomous LLM approvals are LOW-only.");
        if (principalKind == "llm" && directiveRef is not null)
            throw new ApprovalContractException("AUTONOMOUS_DIRECTIVE_FORBIDDEN", "Autonomous LLM approval cannot claim an operator directive.");
        if (tier == "top" && directiveRef is null)
            throw new ApprovalContractException("TOP_TIER_DIRECTIVE_REQUIRED", "Top-tier approval requires an authorizing operator directive reference.");
    }

    private static string Required(JsonObject value, string field) =>
        ApprovalInputs.Text(value[field]) is { } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw new ApprovalContractException("FIELD_REQUIRED", field);

    private static string? DirectiveRef(JsonObject value) =>
        value["directive_ref"] is null ? null : ApprovalInputs.Text(value["directive_ref"]) ?? throw new ApprovalContractException("DIRECTIVE_REF_INVALID", "directive_ref must be a string or null.");

    private static string RequiredNormalized(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ApprovalContractException("FIELD_REQUIRED", field);
        return value.Normalize();
    }

    private static string RequiredLower(string value, string field) => RequiredNormalized(value, field).ToLowerInvariant();
    private static string? OptionalNormalized(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Normalize();

    private static void RequireOnly(JsonObject value, string context, params string[] allowed)
    {
        var allow = allowed.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allow.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new ApprovalContractException("UNKNOWN_FIELDS", $"{context}: {string.Join(", ", unknown)}");
    }
}

public sealed class ApprovalContractException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
