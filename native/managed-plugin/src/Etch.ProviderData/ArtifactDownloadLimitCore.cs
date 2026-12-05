namespace Etch;

/// <summary>
/// Size limit for <c>GET /v1/artifacts/content</c>. The host streams the file (it never holds the body in memory),
/// so the limit bounds disk and transfer time, not host memory.
/// <list type="bullet">
/// <item>Any allowlisted artifact: 256 MiB.</item>
/// <item>A job result file under <c>&lt;work root&gt;\_results\</c> (an inspection the client asked to write as a file,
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
}
