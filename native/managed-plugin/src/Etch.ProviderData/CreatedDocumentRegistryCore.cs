namespace Etch.ProviderData;

/// <summary>
/// HARNESS-RECREATE: re-creating a harness document path that was already created in the same Altium process (and then
/// deleted) fails natively with "same key", and every later create in that process fails too until a restart (live par2,
/// HARNESS-STALE-LIVE1). etch records each harness path it creates in a per-process file and refuses a re-create of a
/// recorded path before any native call. The file is keyed by the Altium process id and start time, so a Worker reload
/// keeps it and a new (or pid-reusing) process starts empty. Windows path semantics on every host.
/// </summary>
public static class CreatedDocumentRegistryCore
{
    private static readonly string[] HarnessExtensions = [".WirDoc", ".LdrDoc"];

    /// <summary>Only harness kinds are recorded and guarded (the only kind proven to poison).</summary>
    public static bool IsHarnessPath(string path) =>
        HarnessExtensions.Any(extension => path.TrimEnd().EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>Normalised path key: forward slashes to backslashes, repeated separators collapsed, <c>.</c> and <c>..</c>
    /// segments resolved (never above the root), no trailing separator. Case is kept; compare with
    /// <see cref="StringComparison.OrdinalIgnoreCase"/>.</summary>
    public static string Key(string path)
    {
        var text = path.Trim().Replace('/', '\\');
        var unc = text.StartsWith("\\\\", StringComparison.Ordinal);
        var segments = new List<string>();
        var rootSegments = 0;
        foreach (var segment in text.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count > rootSegments)
                    segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
            if (segments.Count == 1 && (segment.EndsWith(':') || unc))
                rootSegments = unc ? 2 : 1;
        }
        return (unc ? "\\\\" : "") + string.Join('\\', segments);
    }

    /// <summary>Whether <paramref name="target"/> is among the recorded keys of this process.</summary>
    public static bool WasCreated(IEnumerable<string?> recorded, string target)
    {
        var key = Key(target);
        return recorded.OfType<string>().Any(line => line.Trim().Length > 0 && string.Equals(Key(line), key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Registry file name of one Altium process: <c>x2-&lt;pid&gt;-&lt;start ticks UTC&gt;.txt</c>.</summary>
    public static string FileName(int processId, long processStartedTicks) => $"x2-{processId}-{processStartedTicks}.txt";

    /// <summary>Registry files of earlier processes (any other <c>x2-*.txt</c>); the current one is kept.</summary>
    public static string[] Obsolete(IEnumerable<string?> fileNames, string current) =>
        fileNames.OfType<string>()
            .Where(name => name.StartsWith("x2-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            .Where(name => !string.Equals(name, current, StringComparison.OrdinalIgnoreCase))
            .ToArray();
}
