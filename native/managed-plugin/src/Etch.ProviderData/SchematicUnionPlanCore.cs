using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Schematic union create/break planning (schematic.unions.plan/apply, S14), without the SDK. Input is the SchDoc's
/// top-level membership snapshot (unique id, object id, union index, locked) and a request of unions to create (each
/// a list of at least two unique ids) and unions to break (union indexes). Breaks run first, so a member of a union
/// being broken may join a new union in the same request. New unions take max(existing index) + 1, + 2, ... in
/// request order; broken indexes are not reused. The if_hash binds the plan to the source hash, the full membership
/// snapshot and the assignments, so an apply refuses any drift. Unique ids compare case-insensitively.
/// </summary>
public static class SchematicUnionPlanCore
{
    public sealed record Member(string UniqueId, int ObjectId, int UnionIndex, bool Locked);
    public sealed record Request(IReadOnlyList<IReadOnlyList<string>> Create, IReadOnlyList<int> Break);
    public sealed record Assignment(string UniqueId, int ObjectId, int From, int To);
    public sealed record Plan(string SourceSha256, IReadOnlyList<Assignment> Assignments, IReadOnlyList<int> Created,
        IReadOnlyList<int> Broken, SortedDictionary<int, List<string>> Before, SortedDictionary<int, List<string>> After, string IfHash);

    /// <summary>A refused request; Status is the HTTP status the plugin answers with.</summary>
    public sealed class PlanException(int status, string code, string message, object? details = null) : Exception(message)
    {
        public int Status { get; } = status;
        public string Code { get; } = code;
        public object? Details { get; } = details;
    }

    public static Plan Compute(string sourceSha256, IReadOnlyList<Member> members, Request request)
    {
        var source = (sourceSha256 ?? "").Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
        if (request.Create.Count == 0 && request.Break.Count == 0)
            throw new PlanException(400, "UNION_REQUEST_EMPTY", "Give at least one create group or one break index.");
        var byId = new Dictionary<string, List<Member>>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in members.Where(value => !string.IsNullOrWhiteSpace(value.UniqueId)))
        {
            if (!byId.TryGetValue(member.UniqueId, out var list))
                byId[member.UniqueId] = list = [];
            list.Add(member);
        }
        var before = Groups(members.Select(value => (value.UniqueId, value.UnionIndex)));

        var breaks = new SortedSet<int>();
        foreach (var index in request.Break)
        {
            if (index <= 0)
                throw new PlanException(400, "UNION_INDEX_INVALID", $"Union index {index} is not a union (indexes start at 1).", new { union_index = index });
            if (!breaks.Add(index))
                throw new PlanException(400, "UNION_BREAK_REPEATED", $"Union {index} is listed twice.", new { union_index = index });
            if (!before.ContainsKey(index))
                throw new PlanException(404, "UNION_NOT_FOUND", $"No object carries union index {index}.", new { union_index = index, unions = before.Keys.ToArray() });
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var groups = new List<Member[]>();
        foreach (var group in request.Create)
        {
            var ids = group.Select(value => (value ?? "").Trim()).ToArray();
            if (ids.Length < 2 || ids.Any(string.IsNullOrEmpty))
                throw new PlanException(400, "UNION_CREATE_TOO_SMALL", "A union needs at least two non-empty unique ids.", new { group = ids });
            var resolved = new List<Member>();
            foreach (var id in ids)
            {
                if (!seen.Add(id))
                    throw new PlanException(400, "UNION_MEMBER_REPEATED", $"Unique id {id} is listed more than once.", new { unique_id = id });
                if (!byId.TryGetValue(id, out var found))
                    throw new PlanException(404, "UNION_MEMBER_NOT_FOUND", $"No top-level object has unique id {id}.", new { unique_id = id });
                if (found.Count != 1)
                    throw new PlanException(422, "UNION_MEMBER_AMBIGUOUS", $"Unique id {id} occurs {found.Count} times.", new { unique_id = id, count = found.Count });
                var member = found[0];
                if (member.UnionIndex > 0 && !breaks.Contains(member.UnionIndex))
                    throw new PlanException(409, "UNION_MEMBER_ALREADY_IN_UNION", $"{id} is in union {member.UnionIndex}; break that union in the same request first.", new { unique_id = id, union_index = member.UnionIndex });
                resolved.Add(member);
            }
            groups.Add([.. resolved]);
        }

        var targets = new Dictionary<Member, int>(ReferenceEqualityComparer.Instance);
        foreach (var member in members.Where(value => breaks.Contains(value.UnionIndex)))
            targets[member] = 0;
        var next = members.Select(value => value.UnionIndex).DefaultIfEmpty(0).Max();
        var created = new List<int>();
        foreach (var group in groups)
        {
            created.Add(++next);
            foreach (var member in group)
                targets[member] = next;
        }
        var locked = targets.Keys.Where(value => value.Locked).Select(value => value.UniqueId).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        if (locked.Length > 0)
            throw new PlanException(409, "UNION_MEMBER_LOCKED", "Locked objects cannot join or leave a union; unlock them first.", new { unique_ids = locked });

        var assignments = targets.Where(pair => pair.Key.UnionIndex != pair.Value)
            .Select(pair => new Assignment(pair.Key.UniqueId.ToUpperInvariant(), pair.Key.ObjectId, pair.Key.UnionIndex, pair.Value))
            .OrderBy(value => value.UniqueId, StringComparer.Ordinal).ThenBy(value => value.ObjectId).ToArray();
        var after = Groups(members.Select(value => (value.UniqueId, targets.TryGetValue(value, out var to) ? to : value.UnionIndex)));
        return new Plan(source, assignments, created, [.. breaks], before, after, IfHash(source, members, assignments));
    }

    /// <summary>Readback check after reopen: every object must carry its planned index; other objects keep theirs.</summary>
    public static string[] Verify(Plan plan, IReadOnlyList<Member> reopened)
    {
        var actual = Groups(reopened.Select(value => (value.UniqueId, value.UnionIndex)));
        var mismatches = new List<string>();
        foreach (var index in plan.After.Keys.Union(actual.Keys).OrderBy(value => value))
        {
            var want = plan.After.TryGetValue(index, out var w) ? w : [];
            var got = actual.TryGetValue(index, out var g) ? g : [];
            if (!want.SequenceEqual(got, StringComparer.Ordinal))
                mismatches.Add($"union {index}: expected [{string.Join(",", want)}] got [{string.Join(",", got)}]");
        }
        return [.. mismatches];
    }

    public static string IfHash(string source, IReadOnlyList<Member> members, IReadOnlyList<Assignment> assignments)
    {
        var text = new StringBuilder("schematic.unions/1\n").Append(source).Append('\n');
        foreach (var member in members.OrderBy(value => value.UniqueId.ToUpperInvariant(), StringComparer.Ordinal).ThenBy(value => value.ObjectId).ThenBy(value => value.UnionIndex))
            text.Append(member.UniqueId.ToUpperInvariant()).Append('|').Append(member.ObjectId).Append('|').Append(member.UnionIndex).Append('|').Append(member.Locked ? 'T' : 'F').Append('\n');
        text.Append("--\n");
        foreach (var assignment in assignments)
            text.Append(assignment.UniqueId).Append('|').Append(assignment.From).Append('>').Append(assignment.To).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    /// <summary>Param that lists the union indexes to break (renamed from the Python keyword `break`).</summary>
    public const string BreakParam = "break_indexes";

    /// <summary>Refuses the pre-rename param `break` (a Python keyword) with the new name in the hint.</summary>
    public static void RefuseRenamedParams(IEnumerable<string> names)
    {
        if (names.Contains("break", StringComparer.Ordinal))
            throw new PlanException(400, "UNKNOWN_FIELD", $"Param 'break' was renamed to '{BreakParam}'.", new
            {
                unknown_fields = new[] { "break" },
                hint = $"Pass the union indexes to break as '{BreakParam}' (array of integers)."
            });
    }

    public static Request RequestFromJson(JsonObject request)
    {
        RefuseRenamedParams(request.Select(property => property.Key));
        var create = new List<IReadOnlyList<string>>();
        if (request["create"] is JsonArray groups)
            foreach (var group in groups)
                create.Add(group is JsonArray ids
                    ? ids.Select(value => value is JsonValue item && item.TryGetValue<string>(out var text) ? text : "").ToArray()
                    : throw new PlanException(400, "UNION_CREATE_INVALID", "create must be an array of unique-id arrays."));
        else if (request["create"] is not null)
            throw new PlanException(400, "UNION_CREATE_INVALID", "create must be an array of unique-id arrays.");
        var breaks = new List<int>();
        if (request[BreakParam] is JsonArray indexes)
            foreach (var index in indexes)
                breaks.Add(index is JsonValue item && item.TryGetValue<int>(out var value) ? value
                    : throw new PlanException(400, "UNION_INDEX_INVALID", $"{BreakParam} must be an array of union indexes (integers)."));
        else if (request[BreakParam] is not null)
            throw new PlanException(400, "UNION_INDEX_INVALID", $"{BreakParam} must be an array of union indexes (integers).");
        return new Request(create, breaks);
    }

    public static Member MemberFromJson(JsonObject value) => new(
        value["unique_id"]?.GetValue<string>() ?? "", value["object_id"]?.GetValue<int>() ?? 0,
        value["union_index"]?.GetValue<int>() ?? 0, value["locked"]?.GetValue<bool>() ?? false);

    public static JsonObject ToJson(Plan plan) => new()
    {
        ["source_sha256"] = plan.SourceSha256,
        ["if_hash"] = plan.IfHash,
        ["created"] = new JsonArray([.. plan.Created.Select(value => (JsonNode)value)]),
        ["broken"] = new JsonArray([.. plan.Broken.Select(value => (JsonNode)value)]),
        ["assignments"] = new JsonArray([.. plan.Assignments.Select(value => (JsonNode)new JsonObject
        {
            ["unique_id"] = value.UniqueId, ["object_id"] = value.ObjectId, ["from"] = value.From, ["to"] = value.To
        })]),
        ["unions_before"] = UnionsJson(plan.Before),
        ["unions_after"] = UnionsJson(plan.After)
    };

    /// <summary>ProviderDataCli entry: {source_sha256, members:[...], request:{create, break}, reopened?:[...]}.</summary>
    public static JsonObject Run(JsonObject spec)
    {
        try
        {
            var members = (spec["members"] as JsonArray ?? []).Select(value => MemberFromJson(value!.AsObject())).ToArray();
            var plan = Compute(spec["source_sha256"]?.GetValue<string>() ?? "", members, RequestFromJson(spec["request"] as JsonObject ?? []));
            var result = ToJson(plan);
            if (spec["reopened"] is JsonArray reopened)
                result["mismatches"] = new JsonArray([.. Verify(plan, [.. reopened.Select(value => MemberFromJson(value!.AsObject()))]).Select(value => (JsonNode)value)]);
            return result;
        }
        catch (PlanException error)
        {
            return new JsonObject { ["error"] = error.Message, ["code"] = error.Code, ["status"] = error.Status };
        }
    }

    private static JsonArray UnionsJson(SortedDictionary<int, List<string>> groups) =>
        [.. groups.Select(pair => (JsonNode)new JsonObject
        {
            ["union_index"] = pair.Key,
            ["member_count"] = pair.Value.Count,
            ["unique_ids"] = new JsonArray([.. pair.Value.Select(value => (JsonNode)value)])
        })];

    private static SortedDictionary<int, List<string>> Groups(IEnumerable<(string UniqueId, int UnionIndex)> rows)
    {
        var groups = new SortedDictionary<int, List<string>>();
        foreach (var (uid, index) in rows.Where(row => row.UnionIndex > 0))
        {
            if (!groups.TryGetValue(index, out var list))
                groups[index] = list = [];
            list.Add((uid ?? "").ToUpperInvariant());
        }
        foreach (var list in groups.Values)
            list.Sort(StringComparer.Ordinal);
        return groups;
    }
}
