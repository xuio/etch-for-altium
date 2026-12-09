using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Server-side plan handles around the IR plan/apply triads (<see cref="PlanHandleCore"/>). A plan call gets a handle
/// folder (&lt;instance work root&gt;\_plans\&lt;plan_id&gt;) holding the full plan, the approval request and handle.json; the reply
/// gains <c>plan_id</c> and <c>plan_summary</c>. <c>apply plan_id=</c> and <c>plan.review/approve/reject plan_id=</c>
/// resolve paths and the plan hash from the handle and default every sidecar into its folder. Explicit plan_path /
/// expected_plan_hash calls are untouched (old shape). Apply-time preconditions are the inner action's, unchanged:
/// when it refuses NATIVE_STATE_STALE (board: DESIGN_PLAN_STALE) and the handle is scope-bound, the document is re-observed into the handle folder,
/// the scope hash compared, and the plan rebased (re-planned against the fresh observation, same operations) or refused
/// PLAN_SCOPE_STALE with the fresh hash and the re-plan call as <c>next</c>.
/// </summary>
internal static class PlanHandles
{
    // Inside the instance work root: an allowed root of every instance, and one instance never sees another's plans.
    internal static string Root => Path.Combine(ServerConfig.DailyWorkRoot, "_plans");

    static readonly (string Action, string Key, string File)[] LifecycleSidecars =
    [
        ("plan.review", "review_path", "review.json"),
        ("plan.approve", "review_path", "review.json"),
        ("plan.approve", "approval_path", "approval.json"),
        ("plan.reject", "review_path", "review.json"),
        ("plan.reject", "rejection_path", "rejection.json"),
    ];

    internal static object Run(string action, JsonElement parameters, Func<string, JsonElement, object> inner)
    {
        try
        {
            if (PlanHandleCore.ForPlan(action) is { } planFamily)
                return Plan(planFamily, parameters, inner);
            var hasId = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("plan_id", out _);
            if (hasId && PlanHandleCore.ForApply(action) is { } applyFamily)
                return Apply(applyFamily, parameters, inner);
            if (hasId && action is "plan.review" or "plan.approve" or "plan.reject")
                return Lifecycle(action, parameters, inner);
            return inner(action, parameters);
        }
        catch (PlanHandleCore.HandleException error)
        {
            throw new ApiException(error.Code.EndsWith("_NOT_FOUND", StringComparison.Ordinal) ? 404 : 400, error.Code, error.Message, error.Details);
        }
    }

    static object Plan(PlanHandleCore.Family family, JsonElement parameters, Func<string, JsonElement, object> inner)
    {
        var given = Parse(parameters);
        if (given.ContainsKey("plan_id"))
            throw new ApiException(400, "PLAN_ID_NOT_A_PLAN_PARAM", $"{family.PlanAction} creates a plan_id; pass plan_id to {family.ApplyAction}.");
        var strict = TakeBool(given, "strict");
        var id = PlanHandleCore.NewId(family, DateTime.UtcNow, RandomNumberGenerator.GetBytes(4));
        var dir = HandleDir(id);
        Directory.CreateDirectory(dir);
        if (family.Prefix != "state")
            given["plan_path"] ??= Path.Combine(dir, "plan.json");
        if (family.Prefix is "pcb" or "variant")
            given["approval_request_path"] ??= Path.Combine(dir, "approval-request.json");
        var reply = Node(inner(family.PlanAction, Element(given)));
        var plan = PlanDocument(given, reply);
        var planHash = Text(reply, "plan_hash") ?? Text(plan, "content_hash");
        string? scopeHash = null;
        var scopeSize = 0;
        string? scopeNote = null;
        if (family.Bundles && !strict)
        {
            try
            {
                var scope = PlanHandleCore.ScopeAddresses(plan, Collections(given, "desired_bundle_path"));
                scopeHash = PlanHandleCore.ScopeHash(scope, Collections(given, "observed_bundle_path"));
                scopeSize = scope.Length;
            }
            catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or KeyNotFoundException
                                              or UnauthorizedAccessException or PlanHandleCore.HandleException)
            {
                scopeNote = $"scope hash unavailable ({error.GetType().Name}); whole-document binding";
            }
        }
        var handle = PlanHandleCore.Handle(id, family, given, planHash, scopeHash, scopeSize,
            family.Bundles ? PlanHandleCore.OperationsHash(plan) : null, strict, DateTime.UtcNow);
        File.WriteAllText(Path.Combine(dir, "handle.json"), handle.ToJsonString());
        var summary = PlanHandleCore.Summary(plan, planHash);
        summary["binding"] = handle["binding"]?.DeepClone();
        summary["scope_hash"] = scopeHash;
        summary["scope_size"] = scopeSize;
        if (scopeNote is not null)
            summary["note"] = scopeNote;
        summary["plan_path"] = given["plan_path"]?.DeepClone();
        reply["plan_id"] = id;
        reply["plan_summary"] = summary;
        reply["next"] = new JsonObject { ["action"] = family.ApplyAction, ["params"] = new JsonObject { ["plan_id"] = id } };
        return reply;
    }

    static object Apply(PlanHandleCore.Family family, JsonElement parameters, Func<string, JsonElement, object> inner)
    {
        var given = Parse(parameters);
        var id = TakeString(given, "plan_id");
        var strict = TakeBool(given, "strict");
        if (PlanHandleCore.FamilyOf(id) != family)
            throw new ApiException(400, "PLAN_ID_FAMILY_MISMATCH", $"{id} is not a {family.ApplyAction} plan.");
        var dir = HandleDir(id);
        var handle = LoadHandle(dir, id);
        var resolved = PlanHandleCore.ResolveApply(family, handle, given, dir, File.Exists);
        // The job params carry only plan_id: declare the resolved document (and project) to the job's lifecycle as a
        // plain apply with explicit paths does, or the board the apply closes and reopens counts as unexpected.
        AutomationModule.LeaseDocumentPaths(LeasedPaths(family, resolved));
        try
        {
            return Stamp(Node(inner(family.ApplyAction, Element(resolved))), id, "as-planned", null);
        }
        catch (ApiException error) when (IsStaleRefusal(family, error.Code) && !strict && family.PullAction is not null
                                          && Text(handle, "binding") == "scope" && Text(handle, "scope_hash") is not null)
        {
            return Rebase(family, handle, resolved, dir, id, inner);
        }
    }

    // The board family's apply refuses a changed document with DESIGN_PLAN_STALE (it recomputes the plan from the live
    // board); every other family refuses NATIVE_STATE_STALE. Both mean "re-observe and compare the scope".
    static string[] LeasedPaths(PlanHandleCore.Family family, JsonObject resolved) =>
        new[] { Text(resolved, family.PathKey), Text(resolved, "project_path") }.OfType<string>().ToArray();

    static bool IsStaleRefusal(PlanHandleCore.Family family, string code) =>
        code == "NATIVE_STATE_STALE" || (code == "DESIGN_PLAN_STALE" && family.Prefix == "pcb");

    static object Rebase(PlanHandleCore.Family family, JsonObject handle, JsonObject resolved, string dir, string id,
        Func<string, JsonElement, object> inner)
    {
        var stored = handle["params"] as JsonObject ?? [];
        var plan = ReadObject(Text(stored, "plan_path")!);
        var revision = Directory.GetDirectories(dir, "observed-r*").Length + 1;
        var fresh = Path.Combine(dir, $"observed-r{revision}");
        var pull = new JsonObject { [family.PathKey] = stored[family.PathKey]?.DeepClone(), ["output_directory"] = fresh, ["force_refresh"] = true };
        if (family.Prefix == "outjob" && stored["project_path"] is { } project)
            pull["project_path"] = project.DeepClone();
        if (Text(plan, "policy_hash") is { } policy)
            pull["policy_hash"] = policy;
        if (family.Prefix == "pcb")
            pull["identity_seed_bundle_path"] = stored["desired_bundle_path"]?.DeepClone();
        inner(family.PullAction!, Element(pull));
        var scope = PlanHandleCore.ScopeAddresses(plan, Collections(stored, "desired_bundle_path"));
        var freshScope = PlanHandleCore.ScopeHash(scope, ReadCollections(fresh));
        var replan = (JsonObject)stored.DeepClone();
        replan["observed_bundle_path"] = fresh;
        replan["plan_path"] = Path.Combine(dir, $"plan-r{revision}.json");
        if (replan.ContainsKey("approval_request_path"))
            replan["approval_request_path"] = Path.Combine(dir, $"approval-request-r{revision}.json");
        if (freshScope != Text(handle, "scope_hash"))
            throw Stale(family, id, handle, freshScope, fresh, "an object the plan reads or writes changed", replan);
        var replanned = Node(inner(family.PlanAction, Element(replan)));
        var rebased = ReadObject(Text(replan, "plan_path")!);
        if (PlanHandleCore.OperationsHash(rebased) != Text(handle, "operations_hash"))
            throw Stale(family, id, handle, freshScope, fresh, "the re-planned operations differ", replan);
        var rebasedHash = Text(replanned, "plan_hash") ?? Text(rebased, "content_hash");
        resolved["observed_bundle_path"] = fresh;
        resolved["plan_path"] = replan["plan_path"]!.DeepClone();
        resolved["expected_plan_hash"] = rebasedHash;
        if (resolved.ContainsKey("approval_request_path"))
            resolved["approval_request_path"] = replan["approval_request_path"]!.DeepClone();
        var reply = Node(inner(family.ApplyAction, Element(resolved)));
        return Stamp(reply, id, "rebased", new JsonObject
        {
            ["from_plan_hash"] = Text(handle, "plan_hash"),
            ["to_plan_hash"] = rebasedHash,
            ["scope_hash"] = freshScope,
            ["observed_bundle_path"] = fresh
        });
    }

    static ApiException Stale(PlanHandleCore.Family family, string id, JsonObject handle, string freshScope, string fresh, string why, JsonObject replan)
    {
        replan.Remove("plan_path");
        replan.Remove("approval_request_path");
        return new ApiException(409, "PLAN_SCOPE_STALE", $"Plan {id} is stale: {why}. Re-plan against the fresh observation.", new JsonObject
        {
            ["plan_id"] = id,
            ["expected_scope_hash"] = Text(handle, "scope_hash"),
            ["fresh_scope_hash"] = freshScope,
            ["fresh_observed_bundle_path"] = fresh,
            ["retryable"] = false,
            ["next"] = new JsonObject { ["action"] = family.PlanAction, ["params"] = replan }
        });
    }

    static object Lifecycle(string action, JsonElement parameters, Func<string, JsonElement, object> inner)
    {
        var given = Parse(parameters);
        var id = TakeString(given, "plan_id");
        PlanHandleCore.FamilyOf(id);
        var dir = HandleDir(id);
        var handle = LoadHandle(dir, id);
        var planPath = Text(handle["params"] as JsonObject ?? [], "plan_path")
                       ?? throw new ApiException(400, "PLAN_ID_NO_PLAN_FILE", $"{id} has no plan file to review.");
        if (given["plan_path"] is { } explicitPlan && explicitPlan.GetValue<string>() != planPath)
            throw new ApiException(400, "PLAN_ID_PARAM_CONFLICT", "'plan_path' differs from the plan handle; omit it.");
        given["plan_path"] = planPath;
        foreach (var (owner, key, file) in LifecycleSidecars)
            if (owner == action)
                given[key] ??= Path.Combine(dir, file);
        var reply = Node(inner(action, Element(given)));
        reply["plan_id"] = id;
        return reply;
    }

    static JsonObject Stamp(JsonObject reply, string id, string binding, JsonObject? rebase)
    {
        reply["plan_id"] = id;
        reply["plan_binding"] = binding;
        if (rebase is not null)
            reply["rebase"] = rebase;
        return reply;
    }

    static string HandleDir(string id) => ServerConfig.Load().RequireAllowedPath(Path.Combine(Root, id));

    static JsonObject LoadHandle(string dir, string id)
    {
        var path = Path.Combine(dir, "handle.json");
        if (!File.Exists(path))
            throw new ApiException(404, "PLAN_ID_NOT_FOUND", $"No plan handle {id} on this host.", new { plan_id = id });
        return ReadObject(path);
    }

    static JsonObject PlanDocument(JsonObject given, JsonObject reply)
    {
        if (Text(given, "plan_path") is { } path && File.Exists(path))
            return ReadObject(path);
        return reply["plan"] as JsonObject ?? reply;
    }

    static JsonObject? Collections(JsonObject source, string key) =>
        Text(source, key) is { } root && File.Exists(Path.Combine(root, "manifest.json")) ? ReadCollections(root) : null;

    static JsonObject ReadCollections(string root) => DesignMerkle.ReadCollections(Path.Combine(root, "manifest.json"), root);

    static JsonObject ReadObject(string path) =>
        JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new ApiException(500, "PLAN_HANDLE_INVALID", path);

    static JsonObject Parse(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object ? JsonNode.Parse(parameters.GetRawText()) as JsonObject ?? [] : [];

    static JsonObject Node(object result) =>
        result as JsonObject ?? JsonSerializer.SerializeToNode(result, JsonOptions.Default) as JsonObject ?? new JsonObject { ["result"] = JsonSerializer.SerializeToNode(result, JsonOptions.Default) };

    static JsonElement Element(JsonObject value) => JsonSerializer.SerializeToElement(value, JsonOptions.Default);

    static bool TakeBool(JsonObject source, string key)
    {
        var value = source[key];
        source.Remove(key);
        if (value is null)
            return false;
        if (value is JsonValue scalar && scalar.TryGetValue<bool>(out var flag))
            return flag;
        throw new ApiException(400, "INVALID_PARAMETER", $"'{key}' must be a boolean.");
    }

    static string TakeString(JsonObject source, string key)
    {
        var value = Text(source, key) ?? throw new ApiException(400, "INVALID_PARAMETER", $"'{key}' must be a string.");
        source.Remove(key);
        return value;
    }

    static string? Text(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
