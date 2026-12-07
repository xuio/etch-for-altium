using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Differential pairs from nets (pcb.diff_pairs.plan/apply), without the SDK: finds net pairs by suffix pattern
/// (<c>_P/_N</c>, <c>+/-</c>, <c>_DP/_DN</c> or any <c>A/B</c> suffix pair), merges explicit pairs, compares the
/// result with the board's pairs and one optional diff-pair class, and lists create / update / delete / noop
/// changes, blockers, unpaired look-alike nets and single legs. Net and pair names compare case-insensitively,
/// as Altium does. The plugin feeds it native readback and applies the changes.
/// </summary>
public static class DiffPairCore
{
    public static readonly string[] DefaultPatterns = ["_P/_N", "+/-", "_DP/_DN"];

    public sealed record Existing(string Name, string? Positive, string? Negative);
    public sealed record Desired(string? Name, string? Positive, string? Negative, bool Present);
    public sealed record Request(string[] Nets, Existing[] Pairs, Desired[] Explicit, string[] Patterns, string? ClassName, string[]? ClassMembers);
    public sealed record Change(string Op, string Name, string? Positive, string? Negative, string Source, string? ExistingName, string[] Reasons);
    public sealed record ClassChange(string Op, string Name, string[] Members, string[] Add, string[] Remove);
    public sealed record Candidate(string Name, string Positive, string Negative, string Pattern);
    public sealed record Leg(string Net, string Pattern, string Polarity, string MissingPartner);
    public sealed record Blocker(string Code, string Subject, string Detail);
    public sealed record Plan(Change[] Changes, ClassChange? Class, Candidate[] Unpaired, Leg[] SingleLegs, Blocker[] Blockers)
    {
        public int ChangeCount => Changes.Count(change => change.Op != "noop") + (Class is { Op: not "noop" } ? 1 : 0);
    }

    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    public static (string Positive, string Negative) ParsePattern(string pattern)
    {
        var parts = pattern.Split('/');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0 || Names.Equals(parts[0], parts[1]))
            throw new ArgumentException($"Pattern '{pattern}' must be two different suffixes joined by '/', e.g. _P/_N.");
        return (parts[0], parts[1]);
    }

    /// <summary>Net pairs that one suffix pattern finds: positive leg ends with the positive suffix and the same base with the negative suffix exists.</summary>
    public static Candidate[] Find(IEnumerable<string> nets, string pattern)
    {
        var (pos, neg) = ParsePattern(pattern);
        var byName = nets.Distinct(Names).ToDictionary(value => value, value => value, Names);
        var found = new List<Candidate>();
        foreach (var net in byName.Keys.Order(Names))
        {
            if (net.Length <= pos.Length || !net.EndsWith(pos, StringComparison.OrdinalIgnoreCase))
                continue;
            var stem = net[..^pos.Length];
            if (byName.TryGetValue(stem + neg, out var partner))
                found.Add(new Candidate(stem, net, partner, pattern));
        }
        return found.ToArray();
    }

    static Leg[] SingleLegs(string[] nets, string pattern)
    {
        var (pos, neg) = ParsePattern(pattern);
        var set = nets.ToHashSet(Names);
        var legs = new List<Leg>();
        foreach (var net in nets.Order(Names))
        {
            if (net.Length > pos.Length && net.EndsWith(pos, StringComparison.OrdinalIgnoreCase) && !set.Contains(net[..^pos.Length] + neg))
                legs.Add(new Leg(net, pattern, "positive", net[..^pos.Length] + neg));
            else if (net.Length > neg.Length && net.EndsWith(neg, StringComparison.OrdinalIgnoreCase) && !set.Contains(net[..^neg.Length] + pos))
                legs.Add(new Leg(net, pattern, "negative", net[..^neg.Length] + pos));
        }
        return legs.ToArray();
    }

    static string Canonical(string[] nets, string name) => nets.FirstOrDefault(value => Names.Equals(value, name)) ?? name;

    public static Plan Compute(Request request)
    {
        var nets = request.Nets.Distinct(Names).ToArray();
        var netSet = nets.ToHashSet(Names);
        var blockers = new List<Blocker>();
        var desired = new List<(string Name, string Positive, string Negative, string Source, bool Named)>();
        var deletes = new List<Desired>();

        foreach (var entry in request.Explicit)
        {
            if (!entry.Present)
            {
                if (string.IsNullOrWhiteSpace(entry.Name) && (string.IsNullOrWhiteSpace(entry.Positive) || string.IsNullOrWhiteSpace(entry.Negative)))
                    blockers.Add(new Blocker("PAIR_DELETE_NEEDS_NAME_OR_NETS", entry.Name ?? "", "A pair to delete needs its name or both nets."));
                else
                    deletes.Add(entry);
                continue;
            }
            if (string.IsNullOrWhiteSpace(entry.Positive) || string.IsNullOrWhiteSpace(entry.Negative))
            {
                blockers.Add(new Blocker("PAIR_NETS_REQUIRED", entry.Name ?? "", "An explicit pair needs positive_net and negative_net."));
                continue;
            }
            if (Names.Equals(entry.Positive, entry.Negative))
            {
                blockers.Add(new Blocker("PAIR_NETS_IDENTICAL", entry.Name ?? entry.Positive, entry.Positive));
                continue;
            }
            var missing = new[] { entry.Positive, entry.Negative }.Where(net => !netSet.Contains(net)).ToArray();
            if (missing.Length > 0)
            {
                blockers.Add(new Blocker("NET_NOT_FOUND", entry.Name ?? entry.Positive, string.Join(", ", missing)));
                continue;
            }
            var name = entry.Name;
            if (string.IsNullOrWhiteSpace(name))
                name = DefaultPatterns.Concat(request.Patterns).Select(pattern => Find([entry.Positive, entry.Negative], pattern).FirstOrDefault())
                    .FirstOrDefault(candidate => candidate is not null && Names.Equals(candidate.Positive, entry.Positive))?.Name;
            if (string.IsNullOrWhiteSpace(name))
            {
                blockers.Add(new Blocker("PAIR_NAME_REQUIRED", entry.Positive, "No suffix pattern names this pair; give a name."));
                continue;
            }
            desired.Add((name, Canonical(nets, entry.Positive), Canonical(nets, entry.Negative), "explicit", !string.IsNullOrWhiteSpace(entry.Name)));
        }
        foreach (var pattern in request.Patterns)
            foreach (var candidate in Find(nets, pattern))
                // An explicit entry wins over a pattern match: explicit pairs replace it, explicit deletes drop it.
                if (!deletes.Any(entry => Names.Equals(entry.Name, candidate.Name) || (Names.Equals(entry.Positive, candidate.Positive) && Names.Equals(entry.Negative, candidate.Negative))
                        || request.Pairs.Any(pair => Names.Equals(pair.Name, entry.Name) && Names.Equals(pair.Positive, candidate.Positive)))
                    && !desired.Any(item => Names.Equals(item.Positive, candidate.Positive) || Names.Equals(item.Negative, candidate.Negative)
                        || Names.Equals(item.Positive, candidate.Negative) || Names.Equals(item.Negative, candidate.Positive)))
                    desired.Add((candidate.Name, candidate.Positive, candidate.Negative, "pattern " + pattern, false));

        // One net, one pair; one name, one pair.
        foreach (var group in desired.SelectMany(item => new[] { (Net: item.Positive, item.Name), (Net: item.Negative, item.Name) }).GroupBy(item => item.Net, Names).Where(group => group.Count() > 1))
            blockers.Add(new Blocker("NET_IN_TWO_PAIRS", group.Key, string.Join(", ", group.Select(item => item.Name))));
        foreach (var group in desired.GroupBy(item => item.Name, Names).Where(group => group.Count() > 1))
            blockers.Add(new Blocker("DUPLICATE_PAIR_NAME", group.Key, string.Join(", ", group.Select(item => item.Positive + "/" + item.Negative))));

        var changes = new List<Change>();
        var claimed = new HashSet<string>(Names);
        foreach (var item in desired.OrderBy(item => item.Name, Names))
        {
            var sameNets = request.Pairs.FirstOrDefault(pair => Names.Equals(pair.Positive, item.Positive) && Names.Equals(pair.Negative, item.Negative));
            var swapped = request.Pairs.FirstOrDefault(pair => Names.Equals(pair.Positive, item.Negative) && Names.Equals(pair.Negative, item.Positive));
            var byName = request.Pairs.FirstOrDefault(pair => Names.Equals(pair.Name, item.Name));
            if (sameNets is not null)
            {
                claimed.Add(sameNets.Name);
                var rename = item.Named && !string.Equals(sameNets.Name, item.Name, StringComparison.Ordinal);
                if (rename && byName is not null && !ReferenceEquals(byName, sameNets))
                    blockers.Add(new Blocker("PAIR_NAME_TAKEN", item.Name, "pair " + byName.Name + " = " + byName.Positive + "/" + byName.Negative));
                changes.Add(rename
                    ? new Change("update", item.Name, item.Positive, item.Negative, item.Source, sameNets.Name, ["name"])
                    : new Change("noop", sameNets.Name, item.Positive, item.Negative, item.Source, sameNets.Name, []));
                continue;
            }
            if (swapped is not null)
            {
                claimed.Add(swapped.Name);
                changes.Add(new Change("update", item.Named ? item.Name : swapped.Name, item.Positive, item.Negative, item.Source, swapped.Name, ["polarity"]));
                continue;
            }
            var holder = request.Pairs.FirstOrDefault(pair => new[] { pair.Positive, pair.Negative }.Any(net => Names.Equals(net, item.Positive) || Names.Equals(net, item.Negative)));
            if (holder is not null && !ReferenceEquals(holder, byName))
            {
                blockers.Add(new Blocker("NET_ALREADY_PAIRED", item.Name, "pair " + holder.Name + " = " + holder.Positive + "/" + holder.Negative));
                continue;
            }
            if (byName is not null)
            {
                if (!item.Named)
                {
                    blockers.Add(new Blocker("PAIR_NAME_TAKEN", item.Name, "pair " + byName.Name + " = " + byName.Positive + "/" + byName.Negative));
                    continue;
                }
                claimed.Add(byName.Name);
                changes.Add(new Change("update", item.Name, item.Positive, item.Negative, item.Source, byName.Name, ["nets"]));
                continue;
            }
            changes.Add(new Change("create", item.Name, item.Positive, item.Negative, item.Source, null, []));
        }
        foreach (var entry in deletes)
        {
            var target = request.Pairs.FirstOrDefault(pair => !string.IsNullOrWhiteSpace(entry.Name) ? Names.Equals(pair.Name, entry.Name)
                : Names.Equals(pair.Positive, entry.Positive) && Names.Equals(pair.Negative, entry.Negative));
            if (target is not null && claimed.Contains(target.Name))
                blockers.Add(new Blocker("PAIR_BOTH_KEPT_AND_DELETED", target.Name, "The pair is desired and deleted in the same request."));
            else if (target is null)
                changes.Add(new Change("noop", entry.Name ?? entry.Positive + "/" + entry.Negative, entry.Positive, entry.Negative, "explicit delete", null, ["absent"]));
            else
                changes.Add(new Change("delete", target.Name, target.Positive, target.Negative, "explicit delete", target.Name, []));
        }

        ClassChange? cls = null;
        if (!string.IsNullOrWhiteSpace(request.ClassName))
        {
            var current = request.ClassMembers ?? [];
            var removed = changes.Where(change => change.Op == "delete" || (change.Op == "update" && !Names.Equals(change.ExistingName, change.Name)))
                .Select(change => change.ExistingName!).ToHashSet(Names);
            var members = current.Where(member => !removed.Contains(member))
                .Concat(changes.Where(change => change.Op != "delete" && change.Reasons is not ["absent"]).Select(change => change.Name))
                .Distinct(Names).Order(Names).ToArray();
            var add = members.Where(member => !current.Contains(member, Names)).ToArray();
            var remove = current.Where(member => !members.Contains(member, Names)).Order(Names).ToArray();
            cls = new ClassChange(request.ClassMembers is null ? "create" : add.Length + remove.Length == 0 ? "noop" : "update", request.ClassName!, members, add, remove);
        }

        // Look-alike nets no pair covers after this plan (all default patterns plus the requested ones).
        var covered = request.Pairs.Where(pair => !changes.Any(change => change.Op == "delete" && Names.Equals(change.ExistingName, pair.Name)))
            .SelectMany(pair => new[] { pair.Positive, pair.Negative }).Concat(changes.Where(change => change.Op != "delete").SelectMany(change => new[] { change.Positive, change.Negative }))
            .Where(net => net is not null).Select(net => net!).ToHashSet(Names);
        var patterns = DefaultPatterns.Concat(request.Patterns).Distinct(Names).ToArray();
        var unpaired = patterns.SelectMany(pattern => Find(nets, pattern)).Where(candidate => !covered.Contains(candidate.Positive) && !covered.Contains(candidate.Negative))
            .GroupBy(candidate => candidate.Positive, Names).Select(group => group.First()).OrderBy(candidate => candidate.Name, Names).ToArray();
        var legs = patterns.SelectMany(pattern => SingleLegs(nets, pattern)).Where(leg => !covered.Contains(leg.Net))
            .GroupBy(leg => leg.Net, Names).Select(group => group.First()).OrderBy(leg => leg.Net, Names).ToArray();
        return new Plan(changes.OrderBy(change => change.Name, Names).ThenBy(change => change.Op, StringComparer.Ordinal).ToArray(), cls, unpaired, legs, blockers.ToArray());
    }

    // ------------------------------------------------------------------ JSON (CLI + plugin share the shapes)

    public static Request FromJson(JsonObject value)
    {
        static string[] Strings(JsonNode? node) => node?.AsArray().Select(item => item!.GetValue<string>()).ToArray() ?? [];
        return new Request(
            Strings(value["nets"]),
            value["pairs"]?.AsArray().Select(item => new Existing(item!["name"]!.GetValue<string>(), item["positive_net"]?.GetValue<string>(), item["negative_net"]?.GetValue<string>())).ToArray() ?? [],
            value["explicit"]?.AsArray().Select(item => new Desired(item!["name"]?.GetValue<string>(), item["positive_net"]?.GetValue<string>(), item["negative_net"]?.GetValue<string>(), item["present"]?.GetValue<bool>() ?? true)).ToArray() ?? [],
            Strings(value["patterns"]),
            value["class_name"]?.GetValue<string>(),
            value["class_members"] is null ? null : Strings(value["class_members"]));
    }

    public static JsonObject ToJson(Plan plan) => new()
    {
        ["change_count"] = plan.ChangeCount,
        ["changes"] = new JsonArray(plan.Changes.Select(change => (JsonNode)new JsonObject
        {
            ["op"] = change.Op, ["name"] = change.Name, ["positive_net"] = change.Positive, ["negative_net"] = change.Negative,
            ["source"] = change.Source, ["existing_name"] = change.ExistingName, ["reasons"] = new JsonArray(change.Reasons.Select(reason => (JsonNode)reason).ToArray())
        }).ToArray()),
        ["class"] = plan.Class is null ? null : new JsonObject
        {
            ["op"] = plan.Class.Op, ["name"] = plan.Class.Name,
            ["members"] = new JsonArray(plan.Class.Members.Select(member => (JsonNode)member).ToArray()),
            ["add"] = new JsonArray(plan.Class.Add.Select(member => (JsonNode)member).ToArray()),
            ["remove"] = new JsonArray(plan.Class.Remove.Select(member => (JsonNode)member).ToArray())
        },
        ["unpaired_candidates"] = new JsonArray(plan.Unpaired.Select(candidate => (JsonNode)new JsonObject
        {
            ["name"] = candidate.Name, ["positive_net"] = candidate.Positive, ["negative_net"] = candidate.Negative, ["pattern"] = candidate.Pattern
        }).ToArray()),
        ["single_legs"] = new JsonArray(plan.SingleLegs.Select(leg => (JsonNode)new JsonObject
        {
            ["net"] = leg.Net, ["pattern"] = leg.Pattern, ["polarity"] = leg.Polarity, ["missing_partner"] = leg.MissingPartner
        }).ToArray()),
        ["blockers"] = new JsonArray(plan.Blockers.Select(blocker => (JsonNode)new JsonObject
        {
            ["code"] = blocker.Code, ["subject"] = blocker.Subject, ["detail"] = blocker.Detail
        }).ToArray())
    };
}
