using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// The plugin's approval authority (security decision A, review F1/F8). Only the plugin mints approval
/// decisions: <see cref="Mint"/> verifies the pinned principal assertion, creates the shared decision,
/// embeds the verified assertion and seals the decision with an HMAC-SHA256 under a host-only key
/// (<see cref="ApprovalKeyStore"/>). The key is separate from the client HMAC secret, lives only in the
/// plugin instance folder and is never sent to a client, written to server.json, health, receipts or logs.
/// At apply <see cref="RequireSealed"/> checks the seal in constant time and re-checks that the decision's
/// principal, kind, channel, mode and tier match the embedded assertion, which must still be pinned.
/// Approvals made before this version carry no seal and refuse with "re-approve with this version".
/// Limit (documented in SECURITY.md): this guards against mistakes and against prompt injection through
/// MCP, not against a hostile local user or an agent with a shell on the runtime account, who can read
/// the key or run the CLI.
/// </summary>
public static class ApprovalAuthority
{
    public const string MacField = "decision_mac";
    public const string AssertionField = "principal_assertion";
    public const string MacPrefix = "hmac-sha256:";
    public const string UnsealedCode = "APPROVAL_DECISION_UNSEALED";
    public const string MacInvalidCode = "APPROVAL_DECISION_MAC_INVALID";
    public const string PrincipalMismatchCode = "APPROVAL_PRINCIPAL_MISMATCH";
    private const string Domain = "org.etch.approval-decision-mac\nv1\n";
    private static readonly Regex MacText = new("^hmac-sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    /// <summary>Mint a sealed plan-approval envelope (unstamped; the caller stamps and writes it).</summary>
    public static JsonObject Mint(JsonObject plan, string planPath, JsonObject review, string reviewPath, JsonObject assertion,
        IReadOnlySet<string> allowlist, string tier, string? directiveRef, long decisionUnixMs, byte[] key)
    {
        JsonObject verified;
        try { verified = ApprovalDecisionCore.VerifyAssertion(assertion, allowlist); }
        catch (ApprovalContractException error) { throw new ApprovalInputException(403, error.Code, error.Message); }
        var principal = verified["principal"]!.AsObject();
        if (!(verified["allowed_tiers"] as JsonArray ?? []).Any(value => ApprovalInputs.Text(value) == tier))
            throw new ApprovalInputException(403, "PRINCIPAL_TIER_NOT_ALLOWLISTED", tier);
        JsonObject decision;
        try
        {
            decision = ApprovalDecisionCore.Create(plan, Text(principal, "identity"), Text(principal, "kind"), Text(verified, "channel"),
                Text(verified, "mode"), tier, directiveRef, decisionUnixMs, Text(verified, "content_hash"));
        }
        catch (ApprovalContractException error) { throw new ApprovalInputException(409, error.Code, error.Message); }
        return new JsonObject
        {
            ["schema"] = ApprovalInputs.ApprovalSchema,
            ["version"] = ApprovalDecisionCore.Version,
            ["status"] = "approved",
            ["plan_path"] = planPath,
            ["plan_hash"] = plan["content_hash"]?.DeepClone(),
            ["review_path"] = reviewPath,
            ["review_hash"] = review["content_hash"]?.DeepClone(),
            ["decision"] = decision,
            ["decision_hash"] = decision["content_hash"]?.DeepClone(),
            ["approvals"] = RequiredApprovals(plan),
            ["principal_assertion_hash"] = verified["content_hash"]?.DeepClone(),
            [AssertionField] = verified,
            [MacField] = Mac(key, decision),
            ["authority"] = "shared .NET exact-plan/policy/provider approval contract; plugin-pinned channel principal assertion; decision sealed by the plugin host key"
        };
    }

    /// <summary>Apply-side check: constant-time seal, then the decision must match the still-pinned embedded assertion.</summary>
    public static void RequireSealed(JsonObject approval, JsonObject decision, byte[] key, IReadOnlySet<string> allowlist)
    {
        var supplied = ApprovalInputs.Text(approval[MacField]);
        if (supplied is null || approval[AssertionField] is not JsonObject assertion)
            throw new ApprovalInputException(403, UnsealedCode, "This approval was not sealed by the plugin (made before approval sealing, or not made by `etch release approve`); re-approve with this version.");
        if (!MacText.IsMatch(supplied) || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), Encoding.ASCII.GetBytes(Mac(key, decision))))
            throw new ApprovalInputException(403, MacInvalidCode, "The approval decision seal does not verify on this host; re-approve with this version on this host.");
        JsonObject verified;
        try { verified = ApprovalDecisionCore.VerifyAssertion(assertion, allowlist); }
        catch (ApprovalContractException error) { throw new ApprovalInputException(403, error.Code == "PRINCIPAL_ASSERTION_NOT_ALLOWLISTED" ? "PRINCIPAL_ASSERTION_REVOKED" : error.Code, error.Message); }
        var principal = decision["principal"] as JsonObject;
        var asserted = verified["principal"]!.AsObject();
        var tier = ApprovalInputs.Text(decision["tier"]);
        if (ApprovalInputs.Text(decision["assertion_hash"]) != ApprovalInputs.Text(verified["content_hash"]) ||
            ApprovalInputs.Text(approval["principal_assertion_hash"]) != ApprovalInputs.Text(verified["content_hash"]) ||
            ApprovalInputs.Text(principal?["identity"]) != ApprovalInputs.Text(asserted["identity"]) ||
            ApprovalInputs.Text(principal?["kind"]) != ApprovalInputs.Text(asserted["kind"]) ||
            ApprovalInputs.Text(decision["channel"]) != ApprovalInputs.Text(verified["channel"]) ||
            ApprovalInputs.Text(decision["mode"]) != ApprovalInputs.Text(verified["mode"]))
            throw new ApprovalInputException(403, PrincipalMismatchCode, "The decision's principal, kind, channel or mode does not match its pinned assertion.");
        if (!(verified["allowed_tiers"] as JsonArray ?? []).Any(value => ApprovalInputs.Text(value) == tier))
            throw new ApprovalInputException(403, "PRINCIPAL_TIER_NOT_ALLOWLISTED", tier ?? "missing");
    }

    /// <summary>
    /// N3: routes that used to accept an unsealed approval (the variant approval ledger of
    /// <c>design.variant.apply</c>/<c>design.variant.delete</c>, the echoed plan hash in
    /// <c>schematic.sheet_plan.apply</c>'s <c>operator_approval</c>) now need a sealed approval of the exact plan.
    /// The old input alone refuses with this message.
    /// </summary>
    public static string LegacyRouteMessage(string route, string legacyInput) =>
        $"{route} needs a sealed approval of the exact plan: {legacyInput} alone is no longer an approval. Re-approve with this version " +
        "(`etch release approve` on the plan: plan.review + plan.approve), then pass approval_path and attribution_ledger_path.";

    /// <summary>HMAC-SHA256 over a domain tag and the decision's binding fields (its content hash covers every field).</summary>
    public static string Mac(byte[] key, JsonObject decision)
    {
        var principal = decision["principal"] as JsonObject;
        var text = Domain + string.Join("\n",
            ApprovalInputs.Text(decision["content_hash"]), ApprovalInputs.Text(decision["plan_hash"]), ApprovalInputs.Text(decision["assertion_hash"]),
            ApprovalInputs.Text(principal?["identity"]), ApprovalInputs.Text(principal?["kind"]), ApprovalInputs.Text(decision["tier"]));
        return MacPrefix + Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string Text(JsonObject value, string field) =>
        ApprovalInputs.Text(value[field]) ?? throw new ApprovalInputException(422, "FIELD_REQUIRED", field);

    private static JsonArray RequiredApprovals(JsonObject plan)
    {
        var result = new JsonArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in (plan["operations"] as JsonArray)?.OfType<JsonObject>() ?? [])
            foreach (var tuple in operation["required_approvals"] as JsonArray ?? [])
            {
                var text = tuple is JsonObject objectTuple ? DesignMerkle.QualifiedHash(objectTuple) : "null";
                if (seen.Add(text))
                    result.Add(tuple?.DeepClone());
            }
        return result;
    }
}

/// <summary>
/// The host-only approval key: 32 random bytes in <c>approval-decision.key</c> under the plugin instance
/// folder, created on first use. A host-supplied <c>restrict</c> callback applies the ACL (SYSTEM,
/// Administrators, runtime user) before the key bytes are written. A present but malformed key refuses
/// (fail closed); it is never silently regenerated.
/// </summary>
public static class ApprovalKeyStore
{
    public const string FileName = "approval-decision.key";
    private static readonly object Gate = new();

    public static byte[] LoadOrCreate(string directory, Action<string>? restrict = null)
    {
        var path = Path.Combine(directory, FileName);
        lock (Gate)
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(directory);
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (File.Create(temporary)) { }
                    restrict?.Invoke(temporary);
                    File.WriteAllText(temporary, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), Encoding.ASCII);
                    try { File.Move(temporary, path, overwrite: false); }
                    catch (IOException) when (File.Exists(path)) { }   // another process created it first: use theirs
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            try
            {
                var key = Convert.FromBase64String(File.ReadAllText(path, Encoding.ASCII).Trim());
                if (key.Length == 32)
                    return key;
            }
            catch (FormatException) { }
            throw new ApprovalInputException(500, "APPROVAL_KEY_INVALID", "The plugin's approval key file is malformed; an administrator must remove it (existing approvals then need re-approval).");
        }
    }
}

/// <summary>
/// The plugin-owned single-use ledger (review F8): one file per consumed decision under the instance
/// folder, named by the decision hash and created atomically (CreateNew). A caller-named ledger is only
/// an audit copy and never decides replay.
/// </summary>
public static class ApprovalLedgerStore
{
    public const string DirectoryName = "approval-ledger";
    private static readonly Regex Hash = new("^sha256:([0-9a-f]{64})$", RegexOptions.CultureInvariant);

    public static void RequireUnused(string root, string decisionHash)
    {
        if (File.Exists(EntryPath(root, decisionHash)))
            throw new ApprovalInputException(409, "APPROVAL_REPLAYED", decisionHash);
    }

    public static void Consume(string root, string decisionHash, JsonObject entry)
    {
        var path = EntryPath(root, decisionHash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var bytes = Encoding.UTF8.GetBytes(entry.ToJsonString());
            stream.Write(bytes);
            stream.Flush(true);
        }
        catch (IOException) when (File.Exists(path))
        {
            throw new ApprovalInputException(409, "APPROVAL_REPLAYED", decisionHash);
        }
    }

    private static string EntryPath(string root, string decisionHash)
    {
        var match = Hash.Match(decisionHash ?? string.Empty);
        if (!match.Success)
            throw new ApprovalInputException(422, "PLAN_BINDING_HASH_REQUIRED", "decision_hash");
        return Path.Combine(root, DirectoryName, match.Groups[1].Value + ".json");
    }
}
