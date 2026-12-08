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

    /// <summary>Files written twice in one container. Netlist and report outputs write <c>&lt;project&gt;.&lt;ext&gt;</c>
    /// into the container's folder (<c>Writes</c>: the extensions each output writes, as Altium names them), so two
    /// outputs in one container that write the same extension overwrite each other's file and only the last one
    /// survives. Rows are the same output when their <c>Identity</c> matches (null: the output name), as in
    /// <see cref="SharedValidationContainers(IEnumerable{ValueTuple{string, string, string}})"/>. Returns container -> extension
    /// (upper case) -> the output names writing it (one entry per output), only where two or more outputs write it.</summary>
    public static SortedDictionary<string, SortedDictionary<string, string[]>> SharedOutputFiles(IEnumerable<(string Container, string Output, string? Identity, IReadOnlyList<string> Writes)> outputs) =>
        new(outputs
            .GroupBy(row => row.Container, StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.Key, Files: new SortedDictionary<string, string[]>(group
                .GroupBy(row => row.Identity ?? "name:" + row.Output, StringComparer.OrdinalIgnoreCase)
                .Select(output => (output.First().Output, Writes: output.SelectMany(row => row.Writes).Select(ext => ext.Trim().TrimStart('.').ToUpperInvariant()).Where(ext => ext.Length > 0).Distinct()))
                .SelectMany(output => output.Writes.Select(ext => (Ext: ext, output.Output)))
                .GroupBy(row => row.Ext, StringComparer.Ordinal)
                .Where(file => file.Count() > 1)
                .ToDictionary(file => file.Key, file => file.Select(row => row.Output).OrderBy(name => name, StringComparer.Ordinal).ToArray()), StringComparer.Ordinal)))
            .Where(group => group.Files.Count > 0)
            .ToDictionary(group => group.Key, group => group.Files, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    /// <summary>Name-keyed form: rows with the same container and output name are one output.</summary>
    public static SortedDictionary<string, string[]> SharedValidationContainers(IEnumerable<(string Container, string Output)> validationOutputs) =>
        SharedValidationContainers(validationOutputs.Select(row => (row.Container, row.Output, (string?)null)));
}
