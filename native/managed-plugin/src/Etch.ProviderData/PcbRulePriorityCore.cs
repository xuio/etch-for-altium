using System;
using System.Collections.Generic;
using System.Linq;

namespace Etch.ProviderData;

/// <summary>The planned order of one rule kind (index 0 = priority 1), or the refusal.</summary>
public sealed record PcbRulePriorityPlan(string[]? Order, PcbRulePriorityFailure? Failure);

/// <summary>A refused priority request: <paramref name="Code"/> is the ApiException code.</summary>
public sealed record PcbRulePriorityFailure(string Code, string Message);

/// <summary>RULE-PRIORITY1: rule priority is per kind (1 = highest, contiguous 1..n). AD26's managed IPCB_Rule has
/// Priority() and no setter, so pcb.rules.apply re-adds the rules of a kind in the order planned here: every requested
/// rule takes its slot, the other rules of the kind fill the free slots in their stored order.</summary>
public static class PcbRulePriorityCore
{
    /// <param name="current">Names of the kind's rules in stored priority order.</param>
    /// <param name="wanted">Requested priority by rule name (names compare case-insensitively, as rule names do).</param>
    public static PcbRulePriorityPlan Order(IReadOnlyList<string> current, IReadOnlyDictionary<string, int> wanted)
    {
        var count = current.Count;
        var slots = new string?[count];
        foreach (var (name, priority) in wanted.OrderBy(pair => pair.Value))
        {
            var stored = current.FirstOrDefault(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase));
            if (stored is null)
                return Fail($"{name}: not a rule of this kind on the board.");
            if (priority < 1 || priority > count)
                return Fail($"{name}: priority {priority} is outside 1..{count} (the kind has {count} rules).");
            if (slots[priority - 1] is { } taken)
                return Fail($"{name}: priority {priority} is already requested by {taken}.");
            slots[priority - 1] = stored;
        }
        var rest = new Queue<string>(current.Where(value => !slots.Contains(value, StringComparer.OrdinalIgnoreCase)));
        for (var index = 0; index < count; index++)
            slots[index] ??= rest.Dequeue();
        return new PcbRulePriorityPlan([.. slots.Select(value => value!)], null);
    }

    private static PcbRulePriorityPlan Fail(string message) => new(null, new PcbRulePriorityFailure("RULE_PRIORITY_INVALID", message));
}
