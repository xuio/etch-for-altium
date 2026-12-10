using System.Globalization;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>Schematic annotation planner (no Altium types; the action reads the parts and writes the result).
/// A designator is "unannotated" when it ends with '?'; "numbered" when it is a letter prefix followed by digits.
/// Any other designator (no digits, a suffix after the number, a number above the int range) is never changed and is reported as skipped.
/// Locked designators are never changed. With renumber=false the reset parts only go back to "prefix?". Numbers are the lowest unused number at or above the start index for the
/// prefix, across all sheets in scope, in sheet order and then the processing order of the part locations.
/// Multi-part components: unannotated parts of the same library reference fill a new package part by part (by their
/// current part id, which is never changed); a part whose id is already taken starts the next package.</summary>
public static partial class SchematicAnnotationCore
{
    public sealed record Part(string StableId, int Sheet, string Designator, bool Locked, long X, long Y, int PartId, int PartCount, string LibReference);
    public sealed record Change(string StableId, int Sheet, string Before, string After);
    public sealed record Skip(string StableId, int Sheet, string Designator, string Reason);
    public sealed record Result(IReadOnlyList<Change> Changes, IReadOnlyList<Skip> Skipped, int DuplicatesBefore, int DuplicatesAfter, int PartCount);

    public static readonly string[] Modes = ["annotate", "reset_duplicates", "reset_all"];
    public static readonly string[] Orders = ["across-then-down", "down-then-across", "up-then-across", "across-then-up"];

    [GeneratedRegex(@"^(?<prefix>.*?[^0-9?])(?<number>[0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedPattern();

    /// <summary>Prefix of a designator for numbering: "R?" -> "R", "R12" -> "R"; null when it is neither form.</summary>
    public static string? Prefix(string designator)
    {
        if (designator.Length > 1 && designator.EndsWith('?') && !designator[..^1].EndsWith('?'))
            return designator[..^1];
        var match = NumberedPattern().Match(designator);
        return match.Success ? match.Groups["prefix"].Value : null;
    }

    public static int? Number(string designator)
    {
        var match = NumberedPattern().Match(designator);
        return match.Success && int.TryParse(match.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    public static IReadOnlyList<Part> Ordered(IEnumerable<Part> parts, string order) => order switch
    {
        "across-then-down" => [.. parts.OrderBy(p => p.Sheet).ThenByDescending(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.StableId, StringComparer.Ordinal)],
        "down-then-across" => [.. parts.OrderBy(p => p.Sheet).ThenBy(p => p.X).ThenByDescending(p => p.Y).ThenBy(p => p.StableId, StringComparer.Ordinal)],
        "up-then-across" => [.. parts.OrderBy(p => p.Sheet).ThenBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.StableId, StringComparer.Ordinal)],
        "across-then-up" => [.. parts.OrderBy(p => p.Sheet).ThenBy(p => p.Y).ThenBy(p => p.X).ThenBy(p => p.StableId, StringComparer.Ordinal)],
        _ => throw new ArgumentException($"order must be one of {string.Join(", ", Orders)}")
    };

    public static Result Plan(IReadOnlyList<Part> parts, string mode, string order, int startIndex, bool renumber = true)
    {
        if (Array.IndexOf(Modes, mode) < 0)
            throw new ArgumentException($"mode must be one of {string.Join(", ", Modes)}");
        if (startIndex < 0)
            throw new ArgumentException("start_index must be >= 0");
        var sharedIds = parts.GroupBy(p => p.StableId, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1)
            .Select(group => group.Key).Order(StringComparer.Ordinal).ToList();
        if (sharedIds.Count > 0)
            throw new AnnotateRefusal(409, "ANNOTATE_DUPLICATE_STABLE_ID", "Several parts share one unique id (copied objects); give them unique ids first.", new { stable_ids = sharedIds });
        var ordered = Ordered(parts, order);
        var skipped = new List<Skip>();
        var assigned = new Dictionary<string, string>(StringComparer.Ordinal);
        var pending = new List<Part>();
        // Pass 1: decide which parts keep their designator.
        var resetIds = mode switch
        {
            "reset_all" => ordered.Where(p => !p.Locked && Number(p.Designator) is not null).Select(p => p.StableId).ToHashSet(StringComparer.Ordinal),
            "reset_duplicates" => DuplicateLosers(ordered),
            _ => new HashSet<string>(StringComparer.Ordinal)
        };
        foreach (var part in ordered)
        {
            var prefix = Prefix(part.Designator);
            if (prefix is null)
            {
                skipped.Add(new(part.StableId, part.Sheet, part.Designator, "not-a-numbered-or-unannotated-designator"));
                assigned[part.StableId] = part.Designator;
                continue;
            }
            if (Number(part.Designator) is null && NumberedPattern().IsMatch(part.Designator))
            {
                // A numbered designator whose number does not fit the numbering range is never renamed.
                skipped.Add(new(part.StableId, part.Sheet, part.Designator, "number-out-of-range"));
                assigned[part.StableId] = part.Designator;
                continue;
            }
            var unannotated = Number(part.Designator) is null;
            if (part.Locked)
            {
                if (unannotated || resetIds.Contains(part.StableId))
                    skipped.Add(new(part.StableId, part.Sheet, part.Designator, "designator-locked"));
                assigned[part.StableId] = part.Designator;
                continue;
            }
            if (unannotated || resetIds.Contains(part.StableId))
                pending.Add(part);
            else
                assigned[part.StableId] = part.Designator;
        }
        // Pass 2: number the pending parts.
        var used = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var value in assigned.Values)
            if (Prefix(value) is { } prefix && Number(value) is { } number)
                (used.TryGetValue(prefix, out var set) ? set : used[prefix] = []).Add(number);
        var openPackages = new List<(string Prefix, string LibReference, int PartCount, string Designator, HashSet<int> PartIds)>();
        foreach (var part in pending)
        {
            var prefix = Prefix(part.Designator)!;
            // renumber=false is Altium's "Reset (Duplicate) Schematic Designators": back to "prefix?" only.
            if (!renumber)
            {
                assigned[part.StableId] = prefix + "?";
                continue;
            }
            if (part.PartCount > 1)
            {
                var index = openPackages.FindIndex(p => p.Prefix == prefix && p.LibReference == part.LibReference && p.PartCount == part.PartCount && !p.PartIds.Contains(part.PartId));
                if (index >= 0)
                {
                    openPackages[index].PartIds.Add(part.PartId);
                    assigned[part.StableId] = openPackages[index].Designator;
                    continue;
                }
            }
            var numbers = used.TryGetValue(prefix, out var taken) ? taken : used[prefix] = [];
            var next = startIndex;
            while (numbers.Contains(next))
                next++;
            numbers.Add(next);
            var designator = prefix + next.ToString(CultureInfo.InvariantCulture);
            assigned[part.StableId] = designator;
            if (part.PartCount > 1)
                openPackages.Add((prefix, part.LibReference, part.PartCount, designator, [part.PartId]));
        }
        var changes = ordered.Where(p => assigned[p.StableId] != p.Designator).Select(p => new Change(p.StableId, p.Sheet, p.Designator, assigned[p.StableId])).ToList();
        var after = ordered.Select(p => p with { Designator = assigned[p.StableId] }).ToList();
        return new(changes, skipped, DuplicateLosers(ordered).Count, DuplicateLosers(after).Count, parts.Count);
    }

    /// <summary>Parts whose numbered designator is already used by an earlier part (locked parts claim first): a single-part
    /// component, a different library reference or part count, or the same part id of the same multi-part package.</summary>
    public static HashSet<string> DuplicateLosers(IReadOnlyList<Part> ordered)
    {
        var packages = new Dictionary<string, (string LibReference, int PartCount, HashSet<int> PartIds)>(StringComparer.Ordinal);
        var losers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in ordered.Where(p => p.Locked).Concat(ordered.Where(p => !p.Locked)))
        {
            if (!NumberedPattern().IsMatch(part.Designator))
                continue;
            if (!packages.TryGetValue(part.Designator, out var package))
            {
                packages[part.Designator] = (part.LibReference, part.PartCount, [part.PartId]);
                continue;
            }
            if (part.PartCount <= 1 || package.PartCount <= 1 || package.LibReference != part.LibReference || package.PartCount != part.PartCount || !package.PartIds.Add(part.PartId))
                losers.Add(part.StableId);
        }
        return losers;
    }
}
