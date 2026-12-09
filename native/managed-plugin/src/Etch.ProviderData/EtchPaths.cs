namespace Etch;

/// <summary>
/// Well-known Windows locations of etch (etch_product.py and windows/*.ps1 carry the same values):
/// %ProgramData%\Etch\Plugin (plugin config) and C:\Etch (work, canaries, candidates, release, evidence).
/// </summary>
public static class EtchPaths
{
    public const string AutomationRootNew = @"C:\Etch";

    private static string CommonAppData => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    /// <summary>%ProgramData%\Etch: product root (provider assets live beside the plugin root).</summary>
    public static string ProgramDataProductRoot => Path.Combine(CommonAppData, "Etch");

    /// <summary>%ProgramData%\Etch\Plugin: plugin config root (server.json, instances\&lt;id&gt;\, worker\, locks).</summary>
    public static string ProgramDataRoot => Path.Combine(CommonAppData, "Etch", "Plugin");

    /// <summary>C:\Etch.</summary>
    public static string AutomationRoot => AutomationRootNew;

    /// <summary>A sub-path of <see cref="AutomationRoot"/>.</summary>
    public static string Sub(params string[] parts) => Path.Combine([AutomationRoot, .. parts]);

    private static string[] workRoots = [AutomationRootNew];

    /// <summary>Work roots that canaries/candidates/governed roots are anchored at: C:\Etch first, then the
    /// server.json "additionalWorkRoots" (set by ServerConfig.Load on every load).</summary>
    public static IReadOnlyList<string> WorkRoots => Volatile.Read(ref workRoots);

    /// <summary>Replaces the additional work roots (already validated with <see cref="IsValidWorkRoot"/>).</summary>
    public static void SetAdditionalWorkRoots(IEnumerable<string>? roots)
    {
        var extra = (roots ?? []).Select(root => root.TrimEnd('\\'))
            .Where(root => !root.Equals(AutomationRootNew, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        Volatile.Write(ref workRoots, [AutomationRootNew, .. extra]);
    }

    /// <summary>Splits server.json "additionalWorkRoots" into the entries that are granted (a valid work root, see
    /// <see cref="IsValidWorkRoot"/>, that lies at or below one of <paramref name="allowedRoots"/>) and the ignored rest
    /// with a short reason each. An ignored entry is never granted; it no longer invalidates the whole configuration.</summary>
    public static (string[] Kept, (string Root, string Reason)[] Ignored) PartitionWorkRoots(IEnumerable<string?>? roots, IEnumerable<string>? allowedRoots)
    {
        var allowed = (allowedRoots ?? []).Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => root.Replace('/', '\\').TrimEnd('\\')).ToArray();
        var kept = new List<string>();
        var ignored = new List<(string, string)>();
        foreach (var root in roots ?? [])
        {
            if (!IsValidWorkRoot(root))
                ignored.Add((root ?? "", "not a plain absolute folder such as D:\\Work"));
            else if (!allowed.Any(anchor => root!.TrimEnd('\\').Equals(anchor, StringComparison.OrdinalIgnoreCase) ||
                                            root!.TrimEnd('\\').StartsWith(anchor + "\\", StringComparison.OrdinalIgnoreCase)))
                ignored.Add((root!, "outside this instance's allowedRoots"));
            else
                kept.Add(root!);
        }
        return ([.. kept], [.. ignored]);
    }

    /// <summary>A work root must be a plain absolute local folder such as <c>D:\Work</c>: drive letter, colon,
    /// backslash, at least one segment, no relative/empty/dot segments, no wildcards or forward slashes.</summary>
    public static bool IsValidWorkRoot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 4 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\')
            return false;
        if (value.IndexOf(':', 2) >= 0 || value.IndexOfAny(['/', '*', '?', '"', '<', '>', '|', '\0']) >= 0)
            return false;
        return value[3..].TrimEnd('\\').Split('\\').All(segment => segment.Length > 0 && segment != "." && segment != ".." && !segment.EndsWith('.') && !segment.EndsWith(' '));
    }

    /// <summary>The work root a path lies under (C:\Etch when it lies under none).</summary>
    public static string RootFor(string? path)
    {
        var value = (path ?? "").Replace('/', '\\');
        return WorkRoots.FirstOrDefault(root => value.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) ?? AutomationRootNew;
    }

    /// <summary>Whether a full path lies below <c>&lt;work root&gt;\&lt;segment&gt;\</c>. Anchored at a work root, like
    /// TestHostApprovalCore.IsCanaryPath: a clone such as <c>D:\src\etch\canaries\x</c> is not a candidate.</summary>
    public static bool HasRootSegment(string normalized, string segment)
    {
        var path = normalized.Replace('/', '\\');
        return WorkRoots.Any(root => path.StartsWith(root + "\\" + segment + "\\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Candidate target of the apply-without-approval exception (sheet book, sheet plan, design.pcb.apply):
    /// below <c>&lt;work root&gt;\canaries\</c>, or below the daily work root and below no release root. An anchored
    /// string test on a plain absolute path: a relative, <c>..</c>, <c>.</c>, dot/space-tail, stream, device or UNC
    /// form is never a candidate, and a sibling that only shares a prefix (<c>work2</c>, <c>work.bak</c>) is not below.</summary>
    public static bool IsCandidateTarget(string? path, string? dailyWorkRoot, IEnumerable<string>? releaseRoots)
    {
        var full = PlainAbsolute(path);
        if (full is null)
            return false;
        if (HasRootSegment(full, "canaries"))
            return true;
        var daily = PlainAbsolute(dailyWorkRoot);
        if (daily is null || !Below(full, daily))
            return false;
        return !(releaseRoots ?? DefaultReleaseRoots).Select(PlainAbsolute).Any(root => root is not null && (Below(full, root) || full.Equals(root, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Governed interactive candidate below the calling instance's own <c>&lt;work root&gt;\canaries\</c>:
    /// both paths plain absolute (no <c>..</c>, <c>.</c>, stream or device form), the target strictly below that
    /// folder, and no existing segment from the drive root down to the target a reparse point (fails closed).
    /// Another instance's work root never matches because only the caller's own root is passed in.</summary>
    public static bool IsOwnInstanceCanary(string? path, string? ownWorkRoot, Func<string, FileAttributes?> attributes)
    {
        var full = PlainAbsolute(path);
        var root = PlainAbsolute(ownWorkRoot);
        if (full is null || root is null || !Below(full, root + "\\canaries"))
            return false;
        return !HasReparseSegment(full, attributes);
    }

    /// <summary><c>X:\a\b</c> with no empty, <c>.</c>, <c>..</c>, dot/space-tail or colon segment; null otherwise.</summary>
    public static string? PlainAbsolute(string? path)
    {
        var p = (path ?? "").Replace('/', '\\');
        if (p.Length < 3 || !char.IsAsciiLetter(p[0]) || p[1] != ':' || p[2] != '\\' || p.IndexOf('\0') >= 0)
            return null;
        var parts = p[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(s => s == "." || s == ".." || s.EndsWith('.') || s.EndsWith(' ') || s.Contains(':')))
            return null;
        return char.ToUpperInvariant(p[0]) + @":\" + string.Join('\\', parts);
    }

    /// <summary>True when any existing segment from the drive root down to <paramref name="full"/> (the target included) is a
    /// reparse point (junction, symlink, mount point), so a candidate-looking path could lead into a release root. Fails
    /// closed: a path that is not plain absolute, or a lookup that throws, counts as a reparse point.
    /// <paramref name="attributes"/> returns null for a segment that does not exist; it must not follow the last link.</summary>
    public static bool HasReparseSegment(string? full, Func<string, FileAttributes?> attributes)
    {
        var plain = PlainAbsolute(full);
        if (plain is null)
            return true;
        var current = plain[..3];
        var segments = plain[3..].Split('\\');
        for (var i = -1; i < segments.Length; i++)
        {
            if (i >= 0)
                current = i == 0 ? current + segments[0] : current + "\\" + segments[i];
            FileAttributes? found;
            try { found = attributes(current); }
            catch { return true; }
            if (found is { } value && (value & FileAttributes.ReparsePoint) != 0)
                return true;
        }
        return false;
    }

    /// <summary>True when <paramref name="path"/> is plain absolute and lies below one of <paramref name="roots"/> (default:
    /// the granted <see cref="WorkRoots"/>). Fails closed: a relative, dotted or empty path is outside.</summary>
    public static bool IsInWorkRoot(string? path, IEnumerable<string>? roots = null)
    {
        var plain = PlainAbsolute(path);
        return plain is not null && (roots ?? WorkRoots).Select(PlainAbsolute).Any(root => root is not null && Below(plain, root));
    }

    private static bool Below(string full, string root) => full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Default release roots: C:\Etch\release.</summary>
    public static string[] DefaultReleaseRoots => [AutomationRootNew + "\\release"];
}
