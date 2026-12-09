using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class ApprovalAttributionActions
{
    [ThreadStatic] private static CompositeContext? _composite;

    /// <summary>True inside a composite member execution, where the composite approval rules (no candidate exception).</summary>
    internal static bool InComposite => _composite is not null;

    /// <summary>
    /// Plan-independent refusal of the generic <c>approval_path</c> channel, called by every attributed
    /// apply before any lock, backup, document open, UI or mutation: a missing, unreadable, corrupt or
    /// non-object approval/ledger file refuses as 409 <c>APPROVAL_INPUT_INVALID</c> (details <c>{path}</c>);
    /// schema, stamp, decision and ledger-shape failures keep their typed codes. No-op when no approval
    /// is supplied (daily/no-op routes) or inside a composite member, where <see cref="Require"/> rules.
    /// </summary>
    internal static void Preflight(JsonElement parameters)
    {
        if (_composite is null && parameters.TryGetProperty("approval_path", out _))
            _ = ReadInputs(parameters);
    }

    internal static Attribution Require(JsonElement parameters, JsonObject plan)
    {
        if (_composite is not null)
        {
            var memberPlanHash = ApprovalInputs.Text(plan["content_hash"]);
            if (memberPlanHash is null || ProviderDocuments.QualifiedHash(plan) != memberPlanHash)
                throw new ApiException(409, "PLAN_HASH_STALE", memberPlanHash ?? "missing");
            var member = _composite.Current ?? throw new ApiException(500, "COMPOSITE_MEMBER_CONTEXT_MISSING", "Composite member attribution was requested outside an active member execution.");
            if (member.PlanHash != memberPlanHash)
                throw new ApiException(409, "COMPOSITE_MEMBER_PLAN_MISMATCH", $"member={member.Id}; expected={member.PlanHash}; actual={memberPlanHash}");
            return _composite.Attribution with
            {
                CompositeMemberId = member.Id
            };
        }
        var inputs = ReadInputs(parameters);
        ApprovalInputGuard.Run(() => ApprovalInputs.Bind(inputs.Approval, inputs.Decision, plan));
        var assertionHash = ApprovalInputs.Text(inputs.Decision["assertion_hash"]);
        if (assertionHash is null || !ServerConfig.Load().ApprovalAssertionAllowlist().Contains(assertionHash))
            throw new ApiException(403, "PRINCIPAL_ASSERTION_REVOKED", assertionHash ?? "missing");
        var decisionHash = ApprovalInputs.Text(inputs.Decision["content_hash"])!;
        ApprovalInputGuard.Run(() => ApprovalInputs.RequireNotReplayed(inputs.Ledger, decisionHash));
        // F8: single use is decided by the plugin-owned ledger; the caller's ledger is an audit copy only.
        ApprovalInputGuard.Run(() => ApprovalLedgerStore.RequireUnused(ServerConfig.Root, decisionHash));
        return new Attribution(inputs.ApprovalPath, ApprovalInputs.Text(inputs.Approval["content_hash"])!, inputs.LedgerPath, decisionHash, inputs.Decision.DeepClone().AsObject(), null);
    }

    /// <summary>
    /// N3: <see cref="Require"/> for a route whose old approval was unsealed (variant ledger, sheet-plan
    /// <c>operator_approval</c>). Without <c>approval_path</c> it refuses 403 <c>APPROVAL_DECISION_UNSEALED</c>
    /// ("re-approve with this version"); with it, the sealed, single-use generic channel rules.
    /// Call before any lock, backup, document open, UI step or mutation.
    /// </summary>
    internal static Attribution RequireSealedRoute(JsonElement parameters, JsonObject plan, string route, string legacyInput)
    {
        if (_composite is null && !parameters.TryGetProperty("approval_path", out _))
            throw new ApiException(403, ApprovalAuthority.UnsealedCode, ApprovalAuthority.LegacyRouteMessage(route, legacyInput));
        return Require(parameters, plan);
    }

    private static Inputs ReadInputs(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        // A supplied approval_path that is not a string is bad approval input (documented channel code), not a missing field.
        if (parameters.TryGetProperty("approval_path", out var supplied) && supplied.ValueKind != JsonValueKind.String)
            ApprovalInputGuard.Run(() => throw new ApprovalInputException(409, ApprovalInputs.Code, "approval_path must be a path string."));
        var approvalPath = config.RequireAllowedPath(Required(parameters, "approval_path"));
        var ledgerPath = config.RequireAllowedPath(Required(parameters, "attribution_ledger_path"));
        JsonObject approval, decision;
        try
        {
            (approval, decision) = ApprovalInputGuard.Run(() => ApprovalInputs.ReadApproval(approvalPath));
        }
        catch (ApprovalContractException error) { throw new ApiException(409, error.Code, error.Message); }
        // Decision A / F1: the decision must carry this host's seal and match its still-pinned assertion.
        ApprovalInputGuard.Run(() => ApprovalAuthority.RequireSealed(approval, decision, ApprovalHostKey.Load(), config.ApprovalAssertionAllowlist()));
        var ledger = ApprovalInputGuard.Run(() => ApprovalInputs.ReadAttributionLedger(ledgerPath));
        return new Inputs(approvalPath, approval, decision, ledgerPath, ledger);
    }

    internal static void Attach(JsonObject receipt, Attribution attribution)
    {
        var value = new JsonObject
        {
            ["approval_path"] = attribution.ApprovalPath,
            ["approval_hash"] = attribution.ApprovalHash,
            ["decision_hash"] = attribution.DecisionHash,
            ["decision"] = attribution.Decision.DeepClone(),
            ["query"] = "plan.attribution.query"
        };
        if (attribution.CompositeMemberId is not null)
            value["composite_member_id"] = attribution.CompositeMemberId;
        if (attribution.TestOnly)
        {
            value["test_only"] = true;
            value["instance_id"] = attribution.TestInstanceId;
            receipt["test_only"] = true;
            receipt["test_instance_id"] = attribution.TestInstanceId;
        }
        receipt["approval_attribution"] = value;
    }

    internal static void Commit(Attribution attribution, string receiptPath, string receiptHash)
    {
        if (attribution.CompositeMemberId is not null)
            return;
        var ledger = ApprovalInputGuard.Run(() => ApprovalInputs.ReadAttributionLedger(attribution.LedgerPath));
        ApprovalInputGuard.Run(() => ApprovalInputs.RequireNotReplayed(ledger, attribution.DecisionHash));
        var entries = ledger["entries"]!.AsArray();
        var entry = new JsonObject { { "decision_hash", attribution.DecisionHash }, { "approval_hash", attribution.ApprovalHash }, { "plan_hash", attribution.Decision["plan_hash"]?.DeepClone() }, { "receipt_path", receiptPath }, { "receipt_hash", receiptHash }, { "applied_unix_ms", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
        if (attribution.TestOnly)
        {
            entry["test_only"] = true;
            entry["instance_id"] = attribution.TestInstanceId;
        }
        // F8: the atomic, plugin-owned consumption record comes first; a second consume refuses APPROVAL_REPLAYED.
        ApprovalInputGuard.Run(() => ApprovalLedgerStore.Consume(ServerConfig.Root, attribution.DecisionHash, entry.DeepClone().AsObject()));
        entries.Add(entry);
        Stamp(attribution.LedgerPath, ledger);
    }

    internal static object Query(JsonElement parameters)
    {
        JsonFields.Only(parameters, "plan.attribution.query params", "receipt_path", "artifact_path");
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "receipt_path"));
        var receipt = ProviderDocuments.Read(path);
        ApprovalInputGuard.Run(() => ApprovalInputs.RequireStamped(receipt, null));
        var attribution = receipt["approval_attribution"] as JsonObject ?? throw new ApiException(404, "APPROVAL_ATTRIBUTION_NOT_FOUND", path);
        var decision = attribution["decision"] as JsonObject ?? throw new ApiException(422, "APPROVAL_DECISION_MISSING", path);
        if (attribution.ContainsKey("test_only") || TestHostApprovalCore.IsTestMarked(decision))
            return TestOnlyQuery(path, receipt, attribution, decision);
        try
        {
            decision = ApprovalDecisionCore.Verify(decision);
        }
        catch (ApprovalContractException error) { throw new ApiException(409, error.Code, error.Message); }
        return new
        {
            status = "attributed",
            receipt_path = path,
            receipt_hash = receipt["content_hash"]?.GetValue<string>(),
            plan_hash = decision["plan_hash"]?.GetValue<string>(),
            policy_hash = decision["policy_hash"]?.GetValue<string>(),
            provider_hash = decision["provider_hash"]?.GetValue<string>(),
            principal = decision["principal"]?.DeepClone(),
            channel = decision["channel"]?.GetValue<string>(),
            mode = decision["mode"]?.GetValue<string>(),
            tier = decision["tier"]?.GetValue<string>(),
            directive_ref = decision["directive_ref"]?.GetValue<string>(),
            decision_hash = decision["content_hash"]?.GetValue<string>(),
            assertion_hash = decision["assertion_hash"]?.GetValue<string>(),
            altium_object_model_touched = false
        };
    }

    /// <summary>A TEST-ONLY receipt reports as such and is verified against the test contract only.</summary>
    private static object TestOnlyQuery(string path, JsonObject receipt, JsonObject attribution, JsonObject decision)
    {
        var instance = ApprovalInputs.Text(attribution["instance_id"]) ?? ApprovalInputs.Text(decision["instance_id"]) ?? "missing";
        decision = ApprovalInputGuard.Run(() => TestHostApprovalCore.VerifyDecision(decision, instance, path));
        return new
        {
            status = "test-only-attributed",
            test_only = true,
            instance_id = instance,
            receipt_path = path,
            receipt_hash = receipt["content_hash"]?.GetValue<string>(),
            plan_hash = decision["plan_hash"]?.GetValue<string>(),
            policy_hash = decision["policy_hash"]?.GetValue<string>(),
            provider_hash = decision["provider_hash"]?.GetValue<string>(),
            principal = decision["principal"]?.DeepClone(),
            tier = decision["tier"]?.GetValue<string>(),
            decision_hash = decision["content_hash"]?.GetValue<string>(),
            altium_object_model_touched = false
        };
    }

    private static void Stamp(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    internal static IDisposable BeginComposite(Attribution attribution, IReadOnlyDictionary<string, string> members)
    {
        if (_composite is not null)
            throw new ApiException(409, "COMPOSITE_APPROVAL_NESTED", "Nested composite approval scopes are forbidden.");
        if (attribution.TestOnly)
            throw new ApiException(403, TestHostApprovalCore.Code, "reason=composite; test-only approvals never authorize composite scopes.");
        _composite = new CompositeContext(attribution, members);
        return new CompositeScope();
    }

    internal static IDisposable BeginCompositeMember(string id)
    {
        var context = _composite ?? throw new ApiException(500, "COMPOSITE_APPROVAL_CONTEXT_MISSING", id);
        if (context.Current is not null)
            throw new ApiException(500, "COMPOSITE_MEMBER_CONTEXT_NESTED", id);
        if (!context.Members.TryGetValue(id, out var hash))
            throw new ApiException(409, "COMPOSITE_MEMBER_NOT_APPROVED", id);
        context.Current = new Member(id, hash);
        return new MemberScope(context);
    }

    private sealed record Inputs(string ApprovalPath, JsonObject Approval, JsonObject Decision, string LedgerPath, JsonObject Ledger);
    /// <summary><paramref name="TestInstanceId"/> is set only by the TEST-ONLY host channel (<see cref="TestHostApproval"/>).</summary>
    internal sealed record Attribution(string ApprovalPath, string ApprovalHash, string LedgerPath, string DecisionHash, JsonObject Decision, string? CompositeMemberId, string? TestInstanceId = null)
    {
        internal bool TestOnly => TestInstanceId is not null;
    }
    private sealed record Member(string Id, string PlanHash);
    private sealed class CompositeContext(Attribution attribution, IReadOnlyDictionary<string, string> members)
    {
        internal Attribution Attribution { get; } = attribution; internal IReadOnlyDictionary<string, string> Members { get; } = members; internal Member? Current
        {
            get; set;
        }
    }
    private sealed class CompositeScope : IDisposable
    {
        public void Dispose()
        {
            _composite = null;
        }
    }
    private sealed class MemberScope(CompositeContext context) : IDisposable
    {
        public void Dispose()
        {
            context.Current = null;
        }
    }
}

/// <summary>
/// The host-only approval sealing key (decision A) under the plugin instance folder. On first use the key
/// file gets a protected ACL: SYSTEM, Administrators and the runtime user (the plugin's own account) only.
/// It is never part of server.json, health, receipts or logs.
/// </summary>
internal static class ApprovalHostKey
{
    internal static byte[] Load() => ApprovalInputGuard.Run(() => ApprovalKeyStore.LoadOrCreate(ServerConfig.Root, Restrict));

    private static void Restrict(string path)
    {
        var security = new System.Security.AccessControl.FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var runtimeUser = System.Security.Principal.WindowsIdentity.GetCurrent().User
            ?? throw new ApiException(500, "APPROVAL_KEY_ACL_FAILED", "The plugin account has no SID.");
        foreach (var sid in new[]
                 {
                     new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
                     new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null),
                     runtimeUser
                 })
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(sid, System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }
}

/// <summary>
/// The one Poc mapping of the shared ProviderData approval-input refusals (<see cref="ApprovalInputs"/>)
/// onto the HTTP error surface: status and code unchanged, details <c>{path}</c> when a file is involved.
/// Every approval channel reads through it: the generic <c>approval_path</c> channel and the plan
/// lifecycle (default code <c>APPROVAL_INPUT_INVALID</c>), the design.pcb ledger, and the variant chain
/// (<see cref="VariantApprovalInputs"/>, own code <c>VARIANT_APPROVAL_INVALID</c>).
/// </summary>
internal static class ApprovalInputGuard
{
    internal static JsonObject Read(string path, string code = ApprovalInputs.Code) => Run(() => ApprovalInputs.Read(path, code));

    internal static T Core<T>(Func<T> action, string code = ApprovalInputs.Code) => Run(() => ApprovalInputs.Core(action, code));

    /// <summary>Saved-plan channel: one <see cref="SavedPlanInputs"/> reader, refused as <c>PLAN_INPUT_INVALID</c> or its kept typed code.</summary>
    internal static JsonObject Plan(Func<JsonObject> read) => Run(read);

    internal static void Run(Action action) => Run(() => { action(); return true; });

    internal static T Run<T>(Func<T> action)
    {
        try { return action(); }
        catch (ApprovalInputException error) { throw new ApiException(error.Status, error.Code, error.Message, (object?)error.Details ?? (error.Path is null ? null : new { path = error.Path })); }
    }
}
