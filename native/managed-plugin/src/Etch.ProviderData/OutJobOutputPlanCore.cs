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
    /// container. Rows are the same output when their <c>Identity</c> matches (an existing outputer's index; a wanted
    /// output that matched an existing one carries that index); a null identity falls back to the output name. Two
    /// existing outputs with the same name are two outputs. Returns each such container with its validation output
    /// names (one entry per output, so a name can repeat).</summary>
    public static SortedDictionary<string, string[]> SharedValidationContainers(IEnumerable<(string Container, string Output, string? Identity)> validationOutputs) =>
        new(validationOutputs
            .GroupBy(row => row.Container, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.Key, Outputs: group
                .GroupBy(row => row.Identity ?? "name:" + row.Output, StringComparer.OrdinalIgnoreCase)
                .Select(output => output.First().Output)
                .OrderBy(name => name, StringComparer.Ordinal).ToArray()))
            .Where(group => group.Outputs.Length > 1)
            .ToDictionary(group => group.Key, group => group.Outputs, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    /// <summary>Name-keyed form: rows with the same container and output name are one output.</summary>
    public static SortedDictionary<string, string[]> SharedValidationContainers(IEnumerable<(string Container, string Output)> validationOutputs) =>
        SharedValidationContainers(validationOutputs.Select(row => (row.Container, row.Output, (string?)null)));
}
