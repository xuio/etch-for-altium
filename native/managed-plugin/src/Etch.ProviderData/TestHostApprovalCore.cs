using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// TEST-ONLY host approvals (owner decision 2026-10-06, option "b"). Lets a session prove an ELEVATED
/// apply live on a scratch host that has no operator principal, without weakening or touching the real
/// operator gate. It is a separate, explicitly requested channel (<c>"test_operator": true</c>) with
/// its own schemas, so a test approval can never be mistaken for, or replayed as, an operator approval:
/// <list type="number">
/// <item>never on the primary: instance <c>default</c> is refused first, before the host configuration
/// or any other input is read;</item>
/// <item>never in production: only the test-machine instances (<c>HostInstances</c>, private overlay only) whose HOST
/// <c>server.json</c> sets <c>testOnlyHostApprovals: true</c>; no request field can set it;</item>
/// <item>scratch only: every <c>*_path</c> (and every derived document resource) lies under
/// <see cref="CanaryRoot"/>;</item>
/// <item>explicit and marked: <c>test_only: true</c> plus the instance id in the approval, the
/// decision, the receipt, the journal and the consumption ledger; bound to the exact plan, policy and
/// provider hashes; consumed at most once; tier LOW or ELEVATED only;</item>
/// <item>no key or credential material: there is no principal assertion and no allowlist pin;</item>
/// <item>every refusal is 403 <see cref="Code"/>, raised before any lock, open, backup or UI.</item>
/// </list>
/// The real channel refuses any document carrying the test markers with the same code
/// (<see cref="RefuseOnRealPath"/>), so the replay direction is closed on both channels.
/// </summary>
public static partial class TestHostApprovalCore
{
    public const string Code = "TEST_APPROVAL_NOT_PERMITTED";
    public const string RequestField = "test_operator";
    public const string HostFlag = "testOnlyHostApprovals";
    public const string ApprovalSchema = "org.etch.test-only-plan-approval";
    public const string DecisionSchema = "org.etch.test-only-approval-decision";
    public const string Version = "1.0.0";
    public const string PrincipalKind = "test-operator";
    public const string CanaryRoot = @"C:\Etch\canaries\";
    private static readonly HashSet<string> Tiers = ["low", "elevated"];

    /// <summary>A path is canary-scoped only as a plain absolute <c>&lt;work root&gt;\canaries\...</c> path
    /// (<see cref="CanaryRoot"/>, or below a server.json "additionalWorkRoots" entry).</summary>
    public static bool IsCanaryPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var value = path.Replace('/', '\\');
        var root = EtchPaths.WorkRoots.Select(work => work + "\\canaries\\")
            .FirstOrDefault(candidate => value.StartsWith(candidate, StringComparison.OrdinalIgnoreCase));
        if (root is null || value.Length == root.Length)
            return false;
        if (value.IndexOf(':', 2) >= 0 || value.IndexOfAny(['*', '?', '"', '<', '>', '|', '\0']) >= 0)
            return false;
        // No relative, empty or trailing-dot/space segments: the string must already be its own full path.
        return value[root.Length..].Split('\\').All(segment => segment.Length > 0 && segment != "." && segment != ".." && !segment.EndsWith('.') && !segment.EndsWith(' '));
    }

    public static void RequireCanary(string field, string? path)
    {
        if (!IsCanaryPath(path))
            throw Refuse("non-canary-path", $"{field} must lie under {CanaryRoot}: {path}", path);
    }

    /// <summary>Real channel: any approval or decision carrying a test marker is refused, never parsed as real.</summary>
    public static void RefuseOnRealPath(JsonObject document, string? path = null)
    {
        if (IsTestMarked(document) || (document["decision"] is JsonObject decision && IsTestMarked(decision)))
            throw Refuse("test-approval-on-real-path", "A test-only approval can never be used as an operator approval.", path);
    }

    public static bool IsTestMarked(JsonObject document) =>
        document.ContainsKey("test_only") || ApprovalInputs.Text(document["schema"]) is ApprovalSchema or DecisionSchema;

    /// <summary>Test channel, plan-independent: a stamped test approval for exactly this instance.</summary>
    public static (JsonObject Approval, JsonObject Decision) VerifyApproval(JsonObject approval, string instanceId, string? path = null)
    {
        if (ApprovalInputs.Text(approval["schema"]) != ApprovalSchema || approval["test_only"] is not JsonValue flag || !flag.TryGetValue<bool>(out var marked) || !marked)
            throw Refuse("not-a-test-approval", "The test-only channel accepts only test-only approvals; operator approvals use the real channel.", path);
        ApprovalInputs.RequireStamped(approval, ApprovalSchema);
        if (ApprovalInputs.Text(approval["instance_id"]) != instanceId)
            throw Refuse("instance-mismatch", $"approval instance={ApprovalInputs.Text(approval["instance_id"])}; this instance={instanceId}", path);
        var decision = approval["decision"] as JsonObject ?? throw new ApprovalInputException(422, "APPROVAL_DECISION_MISSING", path ?? "decision");
        decision = VerifyDecision(decision, instanceId, path);
        if (ApprovalInputs.Text(approval["decision_hash"]) != ApprovalInputs.Text(decision["content_hash"]))
            throw new ApprovalInputException(409, "APPROVAL_SIDECAR_BINDING_STALE", "Approval envelope does not bind the exact decision hash.");
        return (approval, decision);
    }

    public static JsonObject VerifyDecision(JsonObject decision, string instanceId, string? path = null)
    {
        var allowed = new HashSet<string>(["schema", "version", "test_only", "instance_id", "principal", "decision_unix_ms", "plan_hash", "policy_hash", "provider_hash", "tier", "content_hash"], StringComparer.Ordinal);
        var unknown = decision.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new ApprovalInputException(409, "UNKNOWN_FIELDS", "test approval decision: " + string.Join(", ", unknown));
        if (ApprovalInputs.Text(decision["schema"]) != DecisionSchema || ApprovalInputs.Text(decision["version"]) != Version || decision["test_only"] is not JsonValue flag || !flag.TryGetValue<bool>(out var marked) || !marked)
            throw Refuse("not-a-test-decision", "Decision is not a test-only decision.", path);
        var supplied = ApprovalInputs.Text(decision["content_hash"]);
        var actual = ProviderDocuments.QualifiedHash(decision);
        if (supplied != actual)
            throw new ApprovalInputException(409, "APPROVAL_DECISION_HASH_STALE", $"supplied={supplied}; actual={actual}");
        if (ApprovalInputs.Text(decision["instance_id"]) != instanceId)
            throw Refuse("instance-mismatch", $"decision instance={ApprovalInputs.Text(decision["instance_id"])}; this instance={instanceId}", path);
        var principal = decision["principal"] as JsonObject;
        if (principal is null || principal.Count != 2 || ApprovalInputs.Text(principal["kind"]) != PrincipalKind || ApprovalInputs.Text(principal["identity"]) != "test-host:" + instanceId)
            throw Refuse("principal-invalid", "Test decisions carry exactly the test-operator principal of their own host.", path);
        if (!Tiers.Contains(ApprovalInputs.Text(decision["tier"]) ?? string.Empty))
            throw Refuse("tier-not-permitted", "Test-only approvals cover low and elevated plans only.", path);
        _ = RequiredHash(decision, "plan_hash");
        _ = RequiredHash(decision, "policy_hash");
        _ = RequiredHash(decision, "provider_hash");
        return decision.DeepClone().AsObject();
    }

    private static string RequiredHash(JsonObject value, string field)
    {
        var text = ApprovalInputs.Text(value[field]);
        if (text is null || text.Length != 71 || !text.StartsWith("sha256:", StringComparison.Ordinal) || !text[7..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ApprovalInputException(409, "PLAN_BINDING_HASH_REQUIRED", field);
        return text;
    }

    public static ApprovalInputException Refuse(string reason, string message, string? path = null) =>
        new(403, Code, $"reason={reason}; {message}", path);
}
