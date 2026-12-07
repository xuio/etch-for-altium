namespace Etch.ProviderData;

/// <summary>Finds the operator-controlled dialog-policy registry for code that runs in the worker. A release worker
/// runs from its shadow copy (<c>worker\shadow\&lt;generation&gt;\</c>), which holds no registry, so the file next to
/// the worker DLL is never used. The registry is the one next to the loaded host plugin assembly (<c>Etch.Plugin</c>,
/// the installed release folder the dialog monitor loads it from), so a registry update applies without a new shadow
/// generation. A host plugin under an automation root (lane, candidate or work folders) is refused, and so is any
/// ambiguity (no host plugin, or two different host plugin locations). Pure string logic: testable off Windows.</summary>
public static class DialogRegistryLocator
{
    public const string FileName = "dialog-policy-registry.json";
    public const string HostAssemblyName = "Etch.Plugin";

    /// <summary>Default refused roots: the automation roots that hold lane, candidate and work folders.</summary>
    public static string[] DefaultRefusedRoots => [EtchPaths.AutomationRootNew, @"C:\AltiumAutomation"];

    /// <summary>The registry path, or null (fail closed) when it cannot be resolved to an existing file in the
    /// install folder of exactly one loaded host plugin assembly outside the refused roots.</summary>
    public static string? Resolve(IEnumerable<(string? Name, string? Location)> loaded, Func<string, bool> fileExists,
        IEnumerable<string>? refusedRoots = null)
    {
        var hosts = loaded
            .Where(item => string.Equals(item.Name, HostAssemblyName, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(item.Location))
            .Select(item => Normalize(item.Location!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (hosts.Length != 1)
            return null;
        var cut = hosts[0].LastIndexOf('\\');
        if (cut <= 2 || !IsAbsolute(hosts[0]))
            return null;
        var directory = hosts[0][..cut];
        foreach (var root in (refusedRoots ?? DefaultRefusedRoots).Select(Normalize).Select(value => value.TrimEnd('\\')))
        {
            if (root.Length == 0)
                continue;
            if (directory.Equals(root, StringComparison.OrdinalIgnoreCase) || directory.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                return null;
        }
        var file = directory + "\\" + FileName;
        return fileExists(file) ? file : null;
    }

    private static string Normalize(string path) => path.Replace('/', '\\');

    private static bool IsAbsolute(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' && !path.Contains("\\..\\", StringComparison.Ordinal) && !path.EndsWith("\\..", StringComparison.Ordinal);
}
