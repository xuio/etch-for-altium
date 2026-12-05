namespace Etch;

/// <summary>
/// Size limit for <c>GET /v1/artifacts/content</c>. The host streams the file (it never holds the body in memory),
/// so the limit bounds disk and transfer time, not host memory.
/// <list type="bullet">
/// <item>Any allowlisted artifact: 256 MiB.</item>
/// <item>A job result file under <c>&lt;work root&gt;\_results\</c>, for the host's work root or any work root a client
/// configured inside an allowed root (an inspection the client asked to write as a file,
/// because its inline reply is over the 16 MiB job-result limit): 2 GiB. A post-ECO design.annotation_swap.inspect
/// on a 1000-part board is about 324 MB. 2 GiB is the largest file the plugin's JSON writer can produce
/// (one .NET buffer), so a bigger file is never a result the plugin wrote.</item>
/// </list>
/// Paths are compared as Windows paths (backslash, case-insensitive); the caller passes full paths.
/// </summary>
public static class ArtifactDownloadLimitCore
{
    public const long GeneralMaximum = 256L * 1024 * 1024;
    public const long JobResultMaximum = 2L * 1024 * 1024 * 1024;
    public const string ResultsFolder = "_results";

    /// <summary>The download limit for <paramref name="fullPath"/> given the instance work root.</summary>
    public static long MaximumFor(string fullPath, string? workRoot) =>
        IsJobResultFile(fullPath, workRoot) ? JobResultMaximum : GeneralMaximum;

    /// <summary>The download limit for <paramref name="fullPath"/> given every root the host's path guard accepts
    /// (its allowed roots plus its own work roots). A client may set its own <c>host_work_root</c> (any folder the
    /// path guard allows, e.g. <c>C:\Etch\work\proj</c>) and asks for result files under <c>&lt;that root&gt;\_results\</c>;
    /// those get the job-result limit too. Everything else keeps the general limit.</summary>
    public static long MaximumFor(string fullPath, IEnumerable<string?> acceptedRoots) =>
        acceptedRoots.Any(root => IsJobResultFileBelow(fullPath, root)) ? JobResultMaximum : GeneralMaximum;

    /// <summary>True only for a file strictly below <c>&lt;work root&gt;\_results\</c> where the work root is
    /// <paramref name="acceptedRoot"/> itself or any folder below it, with no empty or dot segments.</summary>
    public static bool IsJobResultFileBelow(string fullPath, string? acceptedRoot)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(acceptedRoot))
            return false;
        var path = fullPath.Replace('/', '\\');
        var prefix = acceptedRoot.Replace('/', '\\').TrimEnd('\\') + "\\";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var segments = path[prefix.Length..].Split('\\');
        if (segments.Any(segment => segment.Length == 0 || segment == "." || segment == ".."))
            return false;
        var results = Array.FindIndex(segments, segment => segment.Equals(ResultsFolder, StringComparison.OrdinalIgnoreCase));
        return results >= 0 && results < segments.Length - 1;
    }

    /// <summary>True only for a file strictly below <c>&lt;workRoot&gt;\_results\</c> with no dot segments.</summary>
    public static bool IsJobResultFile(string fullPath, string? workRoot)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(workRoot))
            return false;
        var path = fullPath.Replace('/', '\\');
        var prefix = workRoot.Replace('/', '\\').TrimEnd('\\') + "\\" + ResultsFolder + "\\";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || path.Length == prefix.Length)
            return false;
        var segments = path[prefix.Length..].Split('\\');
        return segments.All(segment => segment.Length > 0 && segment != "." && segment != "..");
    }

    /// <summary>True only for a folder exactly one level below <c>&lt;workRoot&gt;\_results\</c> (one job's or one
    /// file-result key's folder), with a plain name: not hidden (leading dot), no dot segment, no stream or drive
    /// syntax. <c>etch clean</c> may remove such a folder (work.remove); nothing else under or beside
    /// <c>_results</c> is a result slot.</summary>
    public static bool IsResultSlot(string fullPath, string? workRoot)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(workRoot))
            return false;
        var path = fullPath.Replace('/', '\\').TrimEnd('\\');
        var prefix = workRoot.Replace('/', '\\').TrimEnd('\\') + "\\" + ResultsFolder + "\\";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var name = path[prefix.Length..];
        return name.Length > 0 && !name.StartsWith('.') && name.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) < 0
               && name.Trim().Length == name.Length && name.TrimEnd('.').Length == name.Length;
    }
}
