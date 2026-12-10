using System;
using System.Collections.Generic;
using System.Linq;

namespace Etch.Plugin;

/// <summary>
/// Altium-free bookkeeping for an action that has to close and reopen a project (CSTRSCH28, ruling main 06:10): the
/// documents open before the close that belong to the project and were already open when the job started (the
/// operator's documents) are reopened afterwards, in their open order and without duplicates. Documents the job itself
/// opened stay closed; the project file (ResolveProject restores it) and excluded paths (files the action deleted) are
/// left out. Paths compare case-insensitively, as Altium reports them.
/// </summary>
internal static class ProjectReopenSet
{
    internal static string[] DocumentsToReopen(IEnumerable<string> openBeforeClose, IEnumerable<string> openAtJobStart,
        IEnumerable<string> projectDocuments, IEnumerable<string> excluded)
    {
        var atStart = new HashSet<string>(openAtJobStart, StringComparer.OrdinalIgnoreCase);
        var project = new HashSet<string>(projectDocuments, StringComparer.OrdinalIgnoreCase);
        var skip = new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase);
        return openBeforeClose
            .Where(path => !string.IsNullOrWhiteSpace(path) && !IsProjectFile(path) && atStart.Contains(path) && project.Contains(path) && !skip.Contains(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// The project file is never reopened here (ruling main 06:25): ResolveProject owns it, so it is left out even when
    /// it is reported open, open at job start and among the project documents.
    /// </summary>
    internal static bool IsProjectFile(string path) =>
        path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase);

    /// <summary>The paths of <paramref name="expected"/> that are open in <paramref name="openAfter"/>, in order: the
    /// reopened[] of a success reply (CSTRSCH30).</summary>
    internal static string[] Reopened(IEnumerable<string> expected, IEnumerable<string> openAfter)
    {
        var open = new HashSet<string>(openAfter, StringComparer.OrdinalIgnoreCase);
        return expected.Where(path => open.Contains(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The paths of <paramref name="expected"/> that are not open in <paramref name="openAfter"/>, in order.</summary>
    internal static string[] NotReopened(IEnumerable<string> expected, IEnumerable<string> openAfter)
    {
        var open = new HashSet<string>(openAfter, StringComparer.OrdinalIgnoreCase);
        return expected.Where(path => !open.Contains(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
