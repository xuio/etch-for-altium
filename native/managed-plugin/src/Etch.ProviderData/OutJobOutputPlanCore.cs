namespace Etch.ProviderData;

/// <summary>Pure planning rules of <c>outjob.outputs.plan</c> (no Altium types).</summary>
public static class OutJobOutputPlanCore
{
    /// <summary>The containers to add: every wanted container the OutJob lacks, once, in first-wanted order
    /// (container names compare case-insensitively, like Altium's).</summary>
    public static string[] ContainersToAdd(IEnumerable<string> existing, IEnumerable<string> wanted)
    {
        var have = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        return wanted.Where(name => have.Add(name)).ToArray();
    }

    /// <summary>Containers that would hold more than one validation output (wanted, or existing and enabled there).
    /// Altium's validation outputs in one folder all write <c>&lt;project&gt;.html</c>, so all but the last report
    /// are overwritten, and a run's new Messages errors could not be told apart: one validation output per
    /// container. Returns each such container with its validation output names.</summary>
    public static SortedDictionary<string, string[]> SharedValidationContainers(IEnumerable<(string Container, string Output)> validationOutputs) =>
        new(validationOutputs
            .GroupBy(row => row.Container, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.Key, Outputs: group.Select(row => row.Output).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.Ordinal).ToArray()))
            .Where(group => group.Outputs.Length > 1)
            .ToDictionary(group => group.Key, group => group.Outputs, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
}
