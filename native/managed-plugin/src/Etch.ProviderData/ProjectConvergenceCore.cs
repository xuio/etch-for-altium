using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Altium-free whole-project plan composition. Native planners remain the
/// authorities for every member; this core binds their immutable plan hashes
/// into one explicit dependency graph and approval unit.
/// </summary>
public static class ProjectConvergenceCore
{
    public const string RequestSchema = "org.etch.project-convergence-request";
    public const string PlanSchema = "org.etch.project-convergence-plan";
    public const string ReceiptSchema = "org.etch.project-convergence-receipt";
    public const string Version = "0.1.0-experimental";

    private static readonly Dictionary<string, (string Apply, string Stage)> Pairs = new(StringComparer.Ordinal)
    {
        ["library.state.plan"] = ("library.state.apply", "library"),
        ["schematic.sheet_plan.plan"] = ("schematic.sheet_plan.apply", "schematic"),
        ["design.pcb.plan"] = ("design.pcb.apply", "board"),
        ["design.variant.plan"] = ("design.variant.apply", "output"),
        ["design.outjob.plan"] = ("design.outjob.apply", "output"),
        ["design.draftsman.plan"] = ("design.draftsman.apply", "output"),
        ["design.workspace.plan"] = ("design.workspace.apply", "output")
    };
    private static readonly Dictionary<string, int> StageRank = new(StringComparer.Ordinal)
    {
        ["library"] = 0,
        ["schematic"] = 1,
        ["board"] = 2,
        ["output"] = 3
    };

    public static JsonObject Build(JsonObject request, IReadOnlyDictionary<string, JsonObject> memberPlans)
    {
        var ordered = ValidateRequest(request);
        if (memberPlans.Count != ordered.Length || ordered.Any(member => !memberPlans.ContainsKey(Required(member, "id"))))
            throw new InvalidDataException("Exactly one native member plan is required for every declared member.");
        var members = new JsonArray();
        var active = new JsonArray();
        var empty = new JsonArray();
        var blockers = new JsonArray();
        var operations = new JsonArray();
        var changeCount = 0;
        var requiredRank = 1;
        foreach (var (member, sequence) in ordered.Select((value, index) => (value, index)))
        {
            var id = Required(member, "id");
            var native = VerifyMemberPlan(memberPlans[id]);
            var hash = Required(native, "content_hash");
            var summary = Summarize(native);
            var isEmpty = summary["empty"]!.GetValue<bool>();
            var tier = ApprovalDecisionCore.RequiredTier(native);
            requiredRank = Math.Max(requiredRank, TierRank(tier));
            var row = new JsonObject
            {
                ["id"] = id,
                ["sequence"] = sequence,
                ["stage"] = Required(member, "stage"),
                ["depends_on"] = SortedStrings(member, "depends_on"),
                ["plan_action"] = Required(member, "plan_action"),
                ["apply_action"] = Required(member, "apply_action"),
                ["member_plan_hash"] = hash,
                ["required_tier"] = tier,
                ["summary"] = summary,
                ["plan_params"] = member["plan_params"]!.DeepClone(),
                ["apply_params"] = member["apply_params"]!.DeepClone(),
                ["plan_output_path"] = Required(member, "plan_output_path"),
                ["resource_paths"] = SortedStrings(member, "resource_paths")
            };
            members.Add(row);
            if (isEmpty)
                empty.Add(new JsonObject { { "id", id }, { "member_plan_hash", hash }, { "summary", summary.DeepClone() } });
            else
            {
                active.Add(row.DeepClone());
                changeCount += summary["change_count"]!.GetValue<int>();
                operations.Add(new JsonObject { { "address", "project/member/" + id }, { "action", Required(member, "apply_action") }, { "risk", tier }, { "required_tier", tier }, { "member_plan_hash", hash }, { "depends_on", SortedStrings(member, "depends_on") } });
            }
            foreach (var blocker in native["blockers"]?.AsArray() ?? [])
                blockers.Add(new JsonObject { { "member_id", id }, { "member_plan_hash", hash }, { "blocker", blocker?.DeepClone() } });
        }
        var requiredTier = TierName(requiredRank);
        var policy = DesignMerkle.QualifiedHash(new JsonObject { { "schema", "org.etch.project-convergence-policy" }, { "version", Version }, { "minimum_tier", "elevated" }, { "member_failure", "stop" }, { "ordering", "declared-dependency-graph" }, { "approval_scope", "exact-enumerated-member-set" } });
        var provider = DesignMerkle.QualifiedHash(new JsonObject { { "schema", "org.etch.project-convergence-provider" }, { "version", Version }, { "member_pairs", new JsonArray(Pairs.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (JsonNode?)new JsonObject { { "plan", pair.Key }, { "apply", pair.Value.Apply }, { "stage", pair.Value.Stage } }).ToArray()) }, { "authority", "shared .NET composition of existing native planners and gated applies" } });
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = Version,
            ["project_id"] = Required(request, "project_id"),
            ["request_hash"] = DesignMerkle.QualifiedHash(request),
            ["policy_hash"] = policy,
            ["provider_fingerprint"] = provider,
            ["required_tier"] = requiredTier,
            ["dependency_graph"] = members.DeepClone(),
            ["active_members"] = active,
            ["empty_members"] = empty,
            ["operations"] = operations,
            ["blockers"] = blockers,
            ["summary"] = new JsonObject { { "member_count", members.Count }, { "active_member_count", active.Count }, { "empty_member_count", empty.Count }, { "change_count", changeCount }, { "blocker_count", blockers.Count }, { "required_tier", requiredTier }, { "empty", active.Count == 0 && blockers.Count == 0 } }
        };
        plan["content_hash"] = DesignMerkle.QualifiedHash(plan);
        return Verify(plan);
    }

    public static JsonObject Verify(JsonObject plan)
    {
        Only(plan, "composite plan", "schema", "version", "project_id", "request_hash", "policy_hash", "provider_fingerprint", "required_tier", "dependency_graph", "active_members", "empty_members", "operations", "blockers", "summary", "content_hash");
        if (Required(plan, "schema") != PlanSchema || Required(plan, "version") != Version)
            throw new InvalidDataException("Unsupported project-convergence plan schema/version.");
        if (Required(plan, "content_hash") != DesignMerkle.QualifiedHash(plan))
            throw new InvalidDataException("Composite plan content hash mismatch.");
        RequireHash(plan, "request_hash");
        RequireHash(plan, "policy_hash");
        RequireHash(plan, "provider_fingerprint");
        var graph = Objects(plan, "dependency_graph").ToArray();
        var ids = graph.Select(row => Required(row, "id")).ToArray();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new InvalidDataException("Duplicate composite member id.");
        var expectedSequence = Enumerable.Range(0, graph.Length).ToArray();
        if (!graph.Select(row => row["sequence"] is JsonValue sequence && sequence.TryGetValue<int>(out var index) ? index : -1).SequenceEqual(expectedSequence))
            throw new InvalidDataException("Composite sequence is not contiguous.");
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in graph)
        {
            foreach (var dependency in Strings(row, "depends_on"))
                if (!emitted.Contains(dependency))
                    throw new InvalidDataException("Composite dependency is not ordered before its member: " + dependency);
            emitted.Add(Required(row, "id"));
            RequireHash(row, "member_plan_hash");
        }
        var active = Objects(plan, "active_members").ToArray();
        var empty = Objects(plan, "empty_members").ToArray();
        if (active.Length + empty.Length != graph.Length)
            throw new InvalidDataException("Every composite member must be active or recorded empty.");
        var activeIds = active.Select(row => Required(row, "id")).ToHashSet(StringComparer.Ordinal);
        var emptyIds = empty.Select(row => Required(row, "id")).ToHashSet(StringComparer.Ordinal);
        if (activeIds.Overlaps(emptyIds) || !activeIds.Union(emptyIds).ToHashSet(StringComparer.Ordinal).SetEquals(ids))
            throw new InvalidDataException("Composite active/empty partition mismatch.");
        var summary = plan["summary"] as JsonObject ?? throw new InvalidDataException("summary is required");
        var operations = plan["operations"] as JsonArray ?? throw new InvalidDataException("operations is required");
        var blockers = plan["blockers"] as JsonArray ?? throw new InvalidDataException("blockers is required");
        if (operations.Count != active.Length || Int(summary, "member_count") != graph.Length || Int(summary, "active_member_count") != active.Length || Int(summary, "empty_member_count") != empty.Length || Int(summary, "blocker_count") != blockers.Count)
            throw new InvalidDataException("Composite summary mismatch.");
        var rank = Math.Max(1, graph.Select(row => TierRank(Required(row, "required_tier"))).DefaultIfEmpty(0).Max());
        if (Required(plan, "required_tier") != TierName(rank) || ApprovalInputs.Text(summary["required_tier"]) != TierName(rank))
            throw new InvalidDataException("Composite tier escalation mismatch.");
        return plan;
    }

    public static JsonObject VerifyReceipt(JsonObject receipt)
    {
        if (Required(receipt, "schema") != ReceiptSchema || Required(receipt, "version") != Version)
            throw new InvalidDataException("Unsupported convergence receipt schema/version.");
        if (Required(receipt, "content_hash") != DesignMerkle.QualifiedHash(receipt))
            throw new InvalidDataException("Convergence receipt hash mismatch.");
        RequireHash(receipt, "plan_hash");
        return receipt;
    }

    public static JsonObject[] ValidateRequest(JsonObject request)
    {
        Only(request, "convergence request", "schema", "version", "project_id", "members");
        if (Required(request, "schema") != RequestSchema || Required(request, "version") != Version)
            throw new InvalidDataException("Unsupported project-convergence request schema/version.");
        Required(request, "project_id");
        var members = Objects(request, "members").ToArray();
        if (members.Length == 0)
            throw new InvalidDataException("members must be non-empty");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            Only(member, "convergence member", "id", "stage", "depends_on", "plan_action", "apply_action", "plan_params", "apply_params", "plan_output_path", "resource_paths");
            var id = Required(member, "id");
            if (!ids.Add(id))
                throw new InvalidDataException("Duplicate member id: " + id);
            var plan = Required(member, "plan_action");
            var apply = Required(member, "apply_action");
            var stage = Required(member, "stage");
            if (!Pairs.TryGetValue(plan, out var pair) || pair.Apply != apply || pair.Stage != stage)
                throw new InvalidDataException($"Unsupported or stage-mismatched member action pair: {plan} -> {apply} ({stage})");
            if (member["plan_params"] is not JsonObject || member["apply_params"] is not JsonObject)
                throw new InvalidDataException("plan_params and apply_params must be objects");
            Required(member, "plan_output_path");
            _ = Strings(member, "depends_on");
            _ = Strings(member, "resource_paths");
        }
        foreach (var member in members)
            foreach (var dependency in Strings(member, "depends_on"))
                if (!ids.Contains(dependency))
                    throw new InvalidDataException("Unknown member dependency: " + dependency);
        var pending = members.ToDictionary(row => Required(row, "id"), StringComparer.Ordinal);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<JsonObject>();
        while (pending.Count > 0)
        {
            var ready = pending.Values.Where(row => Strings(row, "depends_on").All(emitted.Contains)).OrderBy(row => StageRank[Required(row, "stage")]).ThenBy(row => Required(row, "id"), StringComparer.Ordinal).ToArray();
            if (ready.Length == 0)
                throw new InvalidDataException("Composite dependency graph contains a cycle.");
            foreach (var row in ready)
            {
                var stage = StageRank[Required(row, "stage")];
                foreach (var dependency in Strings(row, "depends_on"))
                    if (StageRank[Required(members.Single(candidate => Required(candidate, "id") == dependency), "stage")] > stage)
                        throw new InvalidDataException("Dependency points from an earlier stage to a later stage.");
                ordered.Add(row);
                emitted.Add(Required(row, "id"));
                pending.Remove(Required(row, "id"));
            }
        }
        for (var i = 1; i < ordered.Count; i++)
            if (StageRank[Required(ordered[i], "stage")] < StageRank[Required(ordered[i - 1], "stage")])
                throw new InvalidDataException("Dependency graph permits stage-order inversion; declare the missing dependency.");
        var byId = members.ToDictionary(row => Required(row, "id"), StringComparer.Ordinal);
        HashSet<string> Ancestors(JsonObject row)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(Strings(row, "depends_on"));
            while (pending.Count > 0)
            {
                var id = pending.Pop();
                if (!result.Add(id))
                    continue;
                foreach (var parent in Strings(byId[id], "depends_on"))
                    pending.Push(parent);
            }
            return result;
        }
        foreach (var member in members)
        {
            var rank = StageRank[Required(member, "stage")];
            var required = members.Where(other => StageRank[Required(other, "stage")] < rank).Select(other => Required(other, "id")).ToHashSet(StringComparer.Ordinal);
            if (!required.IsSubsetOf(Ancestors(member)))
                throw new InvalidDataException("Every later-stage member must transitively depend on every earlier-stage member: " + Required(member, "id"));
        }
        return [.. ordered];
    }

    private static JsonObject VerifyMemberPlan(JsonObject plan)
    {
        if (plan["operations"] is not JsonArray || plan["blockers"] is not JsonArray)
            throw new InvalidDataException("Member plan requires operations and blockers arrays.");
        RequireHash(plan, "content_hash");
        if (Required(plan, "content_hash") != ProviderDocuments.QualifiedHash(plan))
            throw new InvalidDataException("Member plan content hash mismatch.");
        return plan;
    }
    private static JsonObject Summarize(JsonObject plan)
    {
        var operations = plan["operations"]!.AsArray();
        var blockers = plan["blockers"]!.AsArray();
        var changes = plan["summary"]?["change_count"]?.GetValue<int>() ?? operations.OfType<JsonObject>().Count(row => row["action"]?.GetValue<string>() is not (null or "no-op" or "preserve"));
        return new JsonObject { { "change_count", changes }, { "blocker_count", blockers.Count }, { "operation_count", operations.Count }, { "empty", changes == 0 && blockers.Count == 0 } };
    }
    private static int TierRank(string value) => value switch { "top" => 2, "elevated" => 1, "low" => 0, _ => throw new InvalidDataException("Unknown approval tier: " + value) };
    private static string TierName(int rank) => rank switch { >= 2 => "top", 1 => "elevated", _ => "low" };
    private static IEnumerable<JsonObject> Objects(JsonObject value, string name) => value[name] is JsonArray rows ? rows.Select(row => row as JsonObject ?? throw new InvalidDataException(name + " entries must be objects")) : throw new InvalidDataException(name + " array is required");
    private static IEnumerable<string> Strings(JsonObject value, string name) => value[name] is JsonArray rows ? rows.Select(row => ApprovalInputs.Text(row) ?? throw new InvalidDataException(name + " values must be strings")) : throw new InvalidDataException(name + " array is required");
    private static JsonArray SortedStrings(JsonObject value, string name) => new(Strings(value, name).Order(StringComparer.Ordinal).Select(text => (JsonNode?)text).ToArray());
    private static int Int(JsonObject value, string name) => value[name] is JsonValue number && number.TryGetValue<int>(out var result) ? result : throw new InvalidDataException(name + " is required");
    private static string Required(JsonObject value, string name) => ApprovalInputs.Text(value[name]) is { Length: > 0 } text ? text : throw new InvalidDataException(name + " is required");
    private static void RequireHash(JsonObject value, string name)
    {
        var hash = Required(value, name);
        if (hash.Length != 71 || !hash.StartsWith("sha256:", StringComparison.Ordinal) || hash[7..].Any(character => !Uri.IsHexDigit(character)))
            throw new InvalidDataException(name + " must be qualified SHA-256");
    }
    private static void Only(JsonObject value, string context, params string[] fields)
    {
        var allowed = fields.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException($"Unknown {context} fields: {string.Join(", ", unknown)}");
    }
}
