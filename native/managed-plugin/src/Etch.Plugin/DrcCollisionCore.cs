using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>
/// Altium-free rules for answering pcb.drc's collision block from the main batch pass instead of a separate
/// Component Clearance (kind 24) pass. The main pass may stand in only when it provably checked the same authored
/// kind-24 rules: the rules are used as authored, kind 24 is in the board's batch rule set, the pass creates violation
/// objects and at least one kind-24 rule is enabled (before the pass); afterwards the pass is not truncated, the kind-24
/// violations stay under the collision limit and the main report's kind-24 rows count exactly the typed kind-24
/// violations (the same two-source check the separate pass makes). Any doubt runs the separate pass as before.
/// </summary>
internal static class DrcCollisionCore
{
    internal const int ComponentClearanceKind = 24;
    private const string RowLabel = "Component Clearance Constraint";
    private static readonly Regex HtmlRow = new(
        @"<td[^>]*class=""column1""[^>]*>\s*(?:<a[^>]*>)?\s*(?<name>[^<]*?)\s*(?:</a>)?\s*</td>\s*<td[^>]*class=""column2""[^>]*>\s*(?<count>\d+)\s*</td>",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Before the main pass: may it stand in for the separate pass?</summary>
    internal static bool MainPassMayCover(bool collisionCheck, string rulePolicy, IReadOnlyCollection<int> batchRuleKinds, bool createViolationObjects, bool anyEnabledRule) =>
        collisionCheck && rulePolicy == "as-authored" && batchRuleKinds.Contains(ComponentClearanceKind) && createViolationObjects && anyEnabledRule;

    /// <summary>After the main pass: did it cover the kind-24 rules completely?</summary>
    internal static bool MainPassCovered(int mainViolations, int mainMaxViolations, int kind24Violations, int collisionMaxViolations, int? reportKind24Count) =>
        mainViolations < mainMaxViolations && kind24Violations < collisionMaxViolations && reportKind24Count == kind24Violations;

    /// <summary>The kind-24 violation count of a DRC report (text or HTML): the sum of the "Component Clearance
    /// Constraint" rule rows. Null when the report has no such row (then the main pass did not report the rule).</summary>
    internal static int? Kind24ReportCount(string reportText, bool html)
    {
        int? total = null;
        if (html)
        {
            foreach (Match match in HtmlRow.Matches(reportText))
                if (System.Net.WebUtility.HtmlDecode(match.Groups["name"].Value).StartsWith(RowLabel, StringComparison.OrdinalIgnoreCase))
                    total = (total ?? 0) + int.Parse(match.Groups["count"].Value, System.Globalization.CultureInfo.InvariantCulture);
            return total;
        }
        foreach (var line in reportText.Split('\n'))
        {
            var fields = line.TrimEnd('\r').Split('|');
            if (fields.Length == 3 && fields[0].Trim().Equals("Rule Violations", StringComparison.OrdinalIgnoreCase)
                && fields[1].Trim().StartsWith(RowLabel, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(fields[2].Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count))
                total = (total ?? 0) + count;
        }
        return total;
    }
    /// <summary>The stable sort key of a DRC violation: rule name, rule unique id, the unique ids of its two objects,
    /// then its short descriptor and description. It leaves out the violation's own unique id and its name, which
    /// carry values Altium makes up per run (the name starts with a run-local row number), so the same violations sort
    /// the same in every run and in both collision paths (separate pass and main pass).</summary>
    internal static string?[] ViolationKey(string? ruleName, string? ruleUniqueId, string? firstUniqueId, string? secondUniqueId, string? descriptor, string? description) =>
        [ruleName, ruleUniqueId, firstUniqueId, secondUniqueId, descriptor, description];

    /// <summary>The items in stable violation order (ordinal, field by field, null first); equal keys keep their
    /// incoming order.</summary>
    internal static T[] Ordered<T>(IEnumerable<T> items, Func<T, string?[]> key) =>
        items.Select(item => (Item: item, Key: key(item))).OrderBy(pair => pair.Key, KeyOrder.Instance).Select(pair => pair.Item).ToArray();

    private sealed class KeyOrder : IComparer<string?[]>
    {
        internal static readonly KeyOrder Instance = new();

        public int Compare(string?[]? left, string?[]? right)
        {
            if (ReferenceEquals(left, right))
                return 0;
            if (left is null || right is null)
                return left is null ? -1 : 1;
            for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
            {
                var order = string.CompareOrdinal(left[index], right[index]);
                if (order != 0)
                    return order;
            }
            return left.Length.CompareTo(right.Length);
        }
    }
}
