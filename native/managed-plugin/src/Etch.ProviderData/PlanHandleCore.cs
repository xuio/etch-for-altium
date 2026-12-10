using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Plan handles for the IR plan/apply triads: a plan call returns a short <c>plan_id</c> and a compact summary, the full
/// plan stays in a server-side handle folder, and <c>apply plan_id=</c> resolves every path and the plan hash from it.
/// Binding: a handle records a scope hash over every resource address the plan reads (declared in the desired bundle) or
/// writes (its operations and blockers), taken from the observed bundle it was planned against. When the document changed
/// elsewhere, the plugin re-observes and compares the scope hash; equal = the plan is rebased onto the fresh observation,
/// different = a stale refusal with the fresh hash. <c>strict=true</c> keeps the whole-document binding. Pure: no Altium.
/// </summary>
public static class PlanHandleCore
{
    public const string Schema = "etch.plan-handle/v1";

    public sealed class HandleException(string code, string message, JsonObject? details = null) : Exception(message)
    {
        public string Code { get; } = code;
        public JsonObject? Details { get; } = details;
    }

    /// <summary>One plan/apply triad. <c>ApplyKeys</c> = the apply action's accepted params (catalogue); <c>Bundles</c> =
    /// IR-v2 bundles with manifest.json, so the scope hash and the rebase are available.</summary>
    public sealed record Family(string Prefix, string PlanAction, string ApplyAction, string? PullAction, string PathKey,
        bool Bundles, string[] ApplyKeys);

    static readonly string[] Sidecars = ["journal_path", "receipt_path"];

    public static readonly Family[] Families =
    [
        new("pcb", "design.pcb.plan", "design.pcb.apply", "design.pcb.pull", "path", true,
            ["approval_ledger_path", "approval_path", "approval_request_path", "artifact_path", "attribution_ledger_path",
             "desired_bundle_path", "expected_plan_hash", "fault_after", "import_state", "journal_path", "migration_registry_fingerprint",
             "observed_bundle_path", "path", "plan_path", "receipt_path", "state_path"]),
        new("outjob", "design.outjob.plan", "design.outjob.apply", "design.outjob.pull", "path", true,
            ["approval_path", "artifact_path", "attribution_ledger_path", "desired_bundle_path", "expected_plan_hash",
             "fault_after", "journal_path", "observed_bundle_path", "path", "plan_path", "project_path", "receipt_path"]),
        new("draftsman", "design.draftsman.plan", "design.draftsman.apply", "design.draftsman.pull", "path", true,
            ["approval_path", "artifact_path", "attribution_ledger_path", "desired_bundle_path", "expected_plan_hash",
             "fault_after", "journal_path", "observed_bundle_path", "path", "pdf_path", "plan_path", "receipt_path"]),
        new("workspace", "design.workspace.plan", "design.workspace.apply", "design.workspace.pull", "path", true,
            ["approval_path", "artifact_path", "attribution_ledger_path", "desired_bundle_path", "expected_plan_hash",
             "fault_after", "journal_path", "observed_bundle_path", "path", "plan_path", "receipt_path"]),
        new("variant", "design.variant.plan", "design.variant.apply", "design.variant.pull", "project_path", true,
            ["approval_ledger_path", "approval_path", "approval_request_path", "artifact_path", "attribution_ledger_path",
             "desired_bundle_path", "expected_plan_hash", "fault_after", "journal_path", "observed_bundle_path", "plan_path",
             "project_path", "receipt_path"]),
        new("library", "library.state.plan", "library.state.apply", null, "path", false,
            ["allow_delete", "approval_output_path", "approval_path", "approvals", "approvals_path", "approve_electrical_risks",
             "artifact_path", "asset_directory", "attribution_ledger_path", "desired_bundle_path", "layer_profile", "path",
             "plan_path", "prior_state_path", "receipt_path", "require_layer_profile", "state_path", "summary_path"]),
        new("state", "design.state.plan", "design.state.apply", null, "project_path", false,
            ["change_set", "desired_state_path", "expected_plan_hash", "project_path"]),
    ];

    public static Family? ForPlan(string action) => Families.FirstOrDefault(f => f.PlanAction == action);
    public static Family? ForApply(string action) => Families.FirstOrDefault(f => f.ApplyAction == action);

    static readonly Regex IdPattern = new("^pl-([a-z]+)-([0-9]{8}T[0-9]{6})-([0-9a-f]{8})$", RegexOptions.CultureInvariant);

    public static string NewId(Family family, DateTime utc, ReadOnlySpan<byte> random4) =>
        $"pl-{family.Prefix}-{utc:yyyyMMdd'T'HHmmss}-{Convert.ToHexString(random4[..4]).ToLowerInvariant()}";

    /// <summary>The family a plan id belongs to; refuses anything that is not a well-formed id (ids name a folder).</summary>
    public static Family FamilyOf(string planId)
    {
        var match = IdPattern.Match(planId ?? "");
        var family = match.Success ? Families.FirstOrDefault(f => f.Prefix == match.Groups[1].Value) : null;
        return family ?? throw new HandleException("PLAN_ID_INVALID", $"Not a plan id: '{planId}' (expected pl-<family>-<utc>-<hex8>).");
    }

    /// <summary>Compact summary: operations per action and per resource type, blocker count, hashes.</summary>
    public static JsonObject Summary(JsonObject plan, string? planHash)
    {
        var ops = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var types = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var operations = plan["operations"] as JsonArray ?? [];
        foreach (var operation in operations.OfType<JsonObject>())
        {
            var verb = Text(operation, "action") ?? Text(operation, "op") ?? Text(operation, "kind") ?? "change";
            ops[verb] = ops.GetValueOrDefault(verb) + 1;
            var type = ResourceType(Text(operation, "address") ?? Text(operation, "resource_type") ?? "");
            types[type] = types.GetValueOrDefault(type) + 1;
        }
        var blockers = (plan["blockers"] as JsonArray)?.Count ?? 0;
        return new JsonObject
        {
            ["operations"] = operations.Count,
            ["ops"] = ToObject(ops),
            ["by_type"] = ToObject(types),
            ["blockers"] = blockers,
            ["plan_hash"] = planHash ?? Text(plan, "content_hash"),
        };
    }

    /// <summary>"pcb/rule/Clearance" -> "rule"; "pcb/document/main" -> "document"; one segment stays as is.</summary>
    public static string ResourceType(string address)
    {
        var parts = address.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[1] : parts.Length == 1 ? parts[0] : "unknown";
    }

    /// <summary>Every address the plan reads (declared in the desired collections) or writes (operations, blockers).</summary>
    public static string[] ScopeAddresses(JsonObject plan, JsonObject? desiredCollections)
    {
        var scope = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in new[] { "operations", "blockers" })
            foreach (var row in (plan[name] as JsonArray ?? []).OfType<JsonObject>())
                if (Text(row, "address") is { } address)
                    scope.Add(address);
        foreach (var resource in Resources(desiredCollections))
            if (Text(resource, "address") is { } address)
                scope.Add(address);
        return [.. scope];
    }

    /// <summary>sha256 over the sorted (address, observed resource hash or "absent") rows of the scope.</summary>
    public static string ScopeHash(IEnumerable<string> scope, JsonObject? observedCollections)
    {
        var observed = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var resource in Resources(observedCollections))
            if (Text(resource, "address") is { } address)
                observed[address] = resource;
        var rows = new JsonArray();
        foreach (var address in scope.Distinct(StringComparer.Ordinal).OrderBy(a => a, StringComparer.Ordinal))
            rows.Add(new JsonArray(address, observed.TryGetValue(address, out var r) ? DesignMerkle.QualifiedHash(r) : "absent"));
        return "sha256:" + Convert.ToHexString(SHA256.HashData(DesignMerkle.CanonicalBytes(rows))).ToLowerInvariant();
    }

    /// <summary>Operation identity used to prove a rebased plan does the same writes: address, action, after hash.</summary>
    public static string OperationsHash(JsonObject plan)
    {
        var rows = new JsonArray();
        foreach (var operation in (plan["operations"] as JsonArray ?? []).OfType<JsonObject>()
                     .OrderBy(o => Text(o, "address") ?? "", StringComparer.Ordinal))
            rows.Add(new JsonArray(Text(operation, "address"), Text(operation, "action"), Text(operation, "after_hash")));
        return "sha256:" + Convert.ToHexString(SHA256.HashData(DesignMerkle.CanonicalBytes(rows))).ToLowerInvariant();
    }

    public static JsonObject Handle(string planId, Family family, JsonObject planParams, string? planHash, string? scopeHash,
        int scopeSize, string? operationsHash, bool strict, DateTime utc) => new()
    {
        ["schema"] = Schema,
        ["plan_id"] = planId,
        ["plan_action"] = family.PlanAction,
        ["apply_action"] = family.ApplyAction,
        ["params"] = planParams.DeepClone(),
        ["plan_hash"] = planHash,
        ["binding"] = strict || scopeHash is null ? "document" : "scope",
        ["scope_hash"] = scopeHash,
        ["scope_size"] = scopeSize,
        ["operations_hash"] = operationsHash,
        ["created_utc"] = utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
    };

    /// <summary>Apply params from a handle: the plan's params the apply accepts, the exact plan hash, server-side sidecars
    /// (journal/receipt always; approval/attribution only when the review/approve step left them in the handle folder).
    /// Explicit params win for sidecars; a conflicting target, bundle, plan path or plan hash is refused.</summary>
    public static JsonObject ResolveApply(Family family, JsonObject handle, JsonObject explicitParams, string handleDir, Func<string, bool> exists)
    {
        if (Text(handle, "schema") != Schema || Text(handle, "apply_action") != family.ApplyAction)
            throw new HandleException("PLAN_ID_FAMILY_MISMATCH", $"Plan handle is not a {family.ApplyAction} plan.");
        var stored = handle["params"] as JsonObject ?? [];
        var result = new JsonObject();
        foreach (var (key, value) in stored)
            if (family.ApplyKeys.Contains(key))
                result[key] = value?.DeepClone();
        if (Text(handle, "plan_hash") is { } hash && family.ApplyKeys.Contains("expected_plan_hash"))
            result["expected_plan_hash"] = hash;
        foreach (var sidecar in Sidecars)
            if (family.ApplyKeys.Contains(sidecar))
                result[sidecar] = Path.Combine(handleDir, sidecar[..^5] + ".json");
        foreach (var (key, file) in new[] { ("approval_path", "approval.json"), ("attribution_ledger_path", "attribution-ledger.json") })
            if (family.ApplyKeys.Contains(key) && exists(Path.Combine(handleDir, file)))
                result[key] = Path.Combine(handleDir, file);
        var bound = new[] { family.PathKey, "desired_bundle_path", "observed_bundle_path", "plan_path", "expected_plan_hash", "change_set", "desired_state_path" };
        foreach (var (key, value) in explicitParams)
        {
            if (!family.ApplyKeys.Contains(key))
                throw new HandleException("PLAN_ID_PARAM_UNKNOWN", $"{family.ApplyAction} does not accept '{key}'.");
            if (bound.Contains(key) && result[key] is { } have && !JsonNode.DeepEquals(have, value))
                throw new HandleException("PLAN_ID_PARAM_CONFLICT", $"'{key}' differs from the plan handle; omit it or re-plan.",
                    new JsonObject { ["param"] = key, ["handle"] = have.DeepClone(), ["given"] = value?.DeepClone() });
            result[key] = value?.DeepClone();
        }
        return result;
    }

    static IEnumerable<JsonObject> Resources(JsonObject? collections) =>
        collections is null ? [] : collections.SelectMany(pair => (pair.Value as JsonArray ?? []).OfType<JsonObject>());

    static string? Text(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    static JsonObject ToObject(SortedDictionary<string, int> counts)
    {
        var result = new JsonObject();
        foreach (var (key, count) in counts)
            result[key] = count;
        return result;
    }
}
