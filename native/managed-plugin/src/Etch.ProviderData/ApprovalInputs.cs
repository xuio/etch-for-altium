using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// The one shared read/verify layer for caller-supplied approval inputs. A missing, unreadable, corrupt
/// or non-object approval file, and every shared-core contract failure on it, refuses with one typed
/// code: <see cref="Code"/> (<c>APPROVAL_INPUT_INVALID</c>) by default, or a channel's own code such as
/// the variant chain's <c>VARIANT_APPROVAL_INVALID</c>. File errors carry the offending path. The
/// generic <c>approval_path</c> channel and the plan review/approve chain run their plan-independent and
/// plan-bound checks here too, so the Altium-free CLI exercises exactly the code the plugin runs; their
/// pre-existing typed codes (schema, hash, binding, tier, replay) are unchanged. Every caller-supplied
/// field is read type-safely: a wrong-typed field reads as absent and refuses through the contract's own
/// code, never as a JSON type error.
/// </summary>
public static class ApprovalInputs
{
    public const string Code = "APPROVAL_INPUT_INVALID";
    /// <summary>The saved-plan channel's code (<see cref="SavedPlanInputs"/>); same read/map logic.</summary>
    public const string PlanCode = "PLAN_INPUT_INVALID";
    public const string ApprovalSchema = "org.etch.plan-approval";
    public const string AttributionLedgerSchema = "org.etch.approval-consumption-ledger";
    public const string ReviewSchema = "org.etch.plan-review";

    /// <summary>Parse one approval-input file; a missing, unreadable or corrupt file refuses with its path.</summary>
    public static JsonNode? Parse(string path, string code = Code)
    {
        try { return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { throw new ApprovalInputException(code, error.Message, path); }
    }

    /// <summary>Read one approval-input JSON object; a non-object document refuses like a corrupt one.</summary>
    public static JsonObject Read(string path, string code = Code) =>
        Parse(path, code) as JsonObject ?? throw new ApprovalInputException(code, "Expected a JSON object: " + path, path);

    /// <summary>Shared-core contract failures (stamp, hash, ledger binding) refuse as one typed code.</summary>
    public static T Core<T>(Func<T> action, string code = Code)
    {
        try { return action(); }
        catch (InvalidDataException error) { throw new ApprovalInputException(code, error.Message); }
    }

    /// <summary>String value of a caller-supplied JSON field, or null when absent or not a string.</summary>
    public static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Schema (when given) and content-hash stamp check; keeps the existing typed codes.</summary>
    public static void RequireStamped(JsonObject value, string? schema)
    {
        if (schema is not null && !IrNamespace.Matches(Text(value["schema"]), schema))
            throw new ApprovalInputException(422, "DOCUMENT_SCHEMA_INVALID", schema);
        var expected = Text(value["content_hash"]);
        var actual = ProviderDocuments.QualifiedHash(value);
        if (expected != actual)
            throw new ApprovalInputException(409, "DOCUMENT_HASH_STALE", $"supplied={expected}; actual={actual}");
    }

    /// <summary>Generic channel, plan-independent: read, stamp-check and verify the approval envelope.</summary>
    public static (JsonObject Approval, JsonObject Decision) ReadApproval(string path)
    {
        var approval = Read(path);
        // A test-only host approval is never an operator approval (403 TEST_APPROVAL_NOT_PERMITTED).
        TestHostApprovalCore.RefuseOnRealPath(approval, path);
        RequireStamped(approval, ApprovalSchema);
        var decision = approval["decision"] as JsonObject ?? throw new ApprovalInputException(422, "APPROVAL_DECISION_MISSING", path);
        return (approval, ApprovalDecisionCore.Verify(decision));
    }

    /// <summary>Generic channel, plan-independent: the consumption ledger (absent = empty).</summary>
    public static JsonObject ReadAttributionLedger(string path)
    {
        if (!File.Exists(path))
            return new JsonObject { { "schema", AttributionLedgerSchema }, { "version", "1.0.0" }, { "entries", new JsonArray() } };
        var ledger = Read(path);
        RequireStamped(ledger, AttributionLedgerSchema);
        if (ledger["entries"] is not JsonArray)
            throw new ApprovalInputException(422, "APPROVAL_LEDGER_INVALID", path);
        return ledger;
    }

    /// <summary>Generic channel, plan-bound: the envelope and decision bind the exact plan, policy, provider and tier.</summary>
    public static void Bind(JsonObject approval, JsonObject decision, JsonObject plan)
    {
        var planHash = Text(plan["content_hash"]);
        if (planHash is null || ProviderDocuments.QualifiedHash(plan) != planHash)
            throw new ApprovalInputException(409, "PLAN_HASH_STALE", planHash ?? "missing");
        if (Text(approval["status"]) != "approved" || Text(approval["plan_hash"]) != planHash || Text(approval["decision_hash"]) != Text(decision["content_hash"]))
            throw new ApprovalInputException(409, "APPROVAL_SIDECAR_BINDING_STALE", "Approval envelope does not bind the exact plan and decision hashes.");
        if (Text(decision["plan_hash"]) != planHash || Text(decision["policy_hash"]) != Text(plan["policy_hash"]) || Text(decision["provider_hash"]) != Text(plan["provider_fingerprint"]))
            throw new ApprovalInputException(409, "APPROVAL_BINDING_STALE", "Approval does not bind the exact plan, policy and provider hashes.");
        var requiredTier = ApprovalDecisionCore.RequiredTier(plan);
        if (Text(decision["tier"]) != requiredTier)
            throw new ApprovalInputException(409, "APPROVAL_TIER_MISMATCH", $"required={requiredTier}; supplied={decision["tier"]}");
    }

    /// <summary>A decision is consumed at most once.</summary>
    public static void RequireNotReplayed(JsonObject ledger, string decisionHash)
    {
        if ((ledger["entries"] as JsonArray ?? []).OfType<JsonObject>().Any(row => Text(row["decision_hash"]) == decisionHash))
            throw new ApprovalInputException(409, "APPROVAL_REPLAYED", decisionHash);
    }

    /// <summary>plan.review/approve/reject: a stamped plan with operations and blockers arrays.</summary>
    public static JsonObject ReadPlan(string path)
    {
        var plan = Read(path);
        RequireStamped(plan, null);
        if (plan["operations"] is not JsonArray || plan["blockers"] is not JsonArray)
            throw new ApprovalInputException(422, "PLAN_SHAPE_INVALID", "Plan requires operations and blockers arrays.");
        return plan;
    }

    /// <summary>plan.approve/reject: a stamped review bound to the exact plan.</summary>
    public static JsonObject ReadReview(string path, JsonObject plan)
    {
        var review = Read(path);
        RequireStamped(review, ReviewSchema);
        if (Text(review["plan_hash"]) != Text(plan["content_hash"]))
            throw new ApprovalInputException(409, "PLAN_REVIEW_STALE", "Review is not bound to the exact plan.");
        return review;
    }
}

/// <summary>A typed approval-input refusal; hosts map it onto their error surface unchanged.</summary>
public sealed class ApprovalInputException(int status, string code, string message, string? path = null) : Exception(message)
{
    public ApprovalInputException(string code, string message, string? path = null) : this(409, code, message, path) { }
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Path { get; } = path;
    /// <summary>Structured details of a pre-existing typed code (e.g. a stale-hash pair); file errors use <see cref="Path"/>.</summary>
    public JsonObject? Details { get; init; }
}
