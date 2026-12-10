using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Etch.Plugin;

/// <summary>
/// Altium-free core of pcb.constraints.schematic.plan/apply (CSTRSCH30): the schematic constraints etch manages are the
/// rows of the flattened schematic constraint manager whose comment is <see cref="ManagedComment"/>. The request names the
/// full desired set of managed rows (net + kind); the plan lists per row add, change (a managed row whose attributes
/// differ from what the writer stores today: removed and added again), remove (managed rows not desired, and duplicates)
/// or keep. Rows etch does not manage are never touched. Nets and kinds compare case-insensitively.
/// </summary>
internal static class SchematicConstraintPlan
{
    internal const string ManagedComment = "etch-schematic-constraint";
    /// <summary>Kinds the native route writes (the CSTRSCH5..29 probe route: the default Width rule of the board).</summary>
    internal static readonly string[] Kinds = ["width"];

    internal sealed record Row(string Net, string Kind, string UniqueId, bool AttributesCurrent);
    internal sealed record Desired(string Net, string Kind);
    internal sealed record Step(string Op, string Net, string Kind, string? UniqueId);

    internal static Step[] Diff(IReadOnlyList<Row> current, IReadOnlyList<Desired> desired)
    {
        var steps = new List<Step>();
        var wanted = desired.Select(item => (Net: item.Net.Trim(), Kind: item.Kind.Trim().ToLowerInvariant()))
            .DistinctBy(item => (item.Net.ToUpperInvariant(), item.Kind)).ToList();
        var used = new HashSet<Row>();
        foreach (var (net, kind) in wanted)
        {
            var rows = current.Where(row => Same(row, net, kind)).ToList();
            if (rows.Count == 0)
                steps.Add(new Step("add", net, kind, null));
            else
            {
                var first = rows[0];
                steps.Add(new Step(first.AttributesCurrent ? "keep" : "change", first.Net, kind, first.UniqueId));
                used.Add(first);
            }
        }
        foreach (var row in current.Where(row => !used.Contains(row)))
            steps.Add(new Step("remove", row.Net, row.Kind, row.UniqueId));
        return steps.ToArray();
    }

    /// <summary>The steps that change the manager (everything but keep).</summary>
    internal static Step[] Writes(IEnumerable<Step> steps) => steps.Where(step => step.Op != "keep").ToArray();

    /// <summary>The state the plan was made on: the project file hash and the Constraints.xml hash (absent = none).</summary>
    internal static string StateHash(string projectSha256, string? constraintsXmlSha256) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "schematic-constraints/1\n" + projectSha256.ToLowerInvariant() + "\n" + (constraintsXmlSha256?.ToLowerInvariant() ?? "absent"))))
            .ToLowerInvariant();

    /// <summary>Why an apply refuses its if_hash (null = it matches): IF_HASH_REQUIRED or SCHEMATIC_PLAN_STALE.</summary>
    internal static string? IfHashRefusal(string? ifHash, string actual) =>
        string.IsNullOrWhiteSpace(ifHash) ? "IF_HASH_REQUIRED"
        : string.Equals(ifHash.Trim().Replace("sha256:", ""), actual, StringComparison.OrdinalIgnoreCase) ? null
        : "SCHEMATIC_PLAN_STALE";

    /// <summary>An unknown kind or an empty net in the request (null = valid).</summary>
    internal static string? InvalidDesired(IReadOnlyList<Desired> desired) =>
        desired.FirstOrDefault(item => string.IsNullOrWhiteSpace(item.Net)) is not null ? "SCHEMATIC_CONSTRAINT_NET_REQUIRED"
        : desired.Any(item => !Kinds.Contains(item.Kind.Trim(), StringComparer.OrdinalIgnoreCase)) ? "SCHEMATIC_CONSTRAINT_KIND_UNSUPPORTED"
        : null;

    /// <summary>Two Altium parameter strings ("|Key=Value|...") hold the same pairs, in any order.</summary>
    internal static bool SameAttributes(string? left, string? right) => Pairs(left).SequenceEqual(Pairs(right));

    private static string[] Pairs(string? value) =>
        (value ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).OrderBy(pair => pair, StringComparer.Ordinal).ToArray();

    private static bool Same(Row row, string net, string kind) =>
        string.Equals(row.Net, net, StringComparison.OrdinalIgnoreCase) && string.Equals(row.Kind, kind, StringComparison.OrdinalIgnoreCase);
}
