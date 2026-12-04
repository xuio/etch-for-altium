using System.IO;

namespace Etch.Plugin;

/// <summary>
/// Per-job error logs (job-&lt;id&gt;-error.txt, job-&lt;id&gt;-lifecycle-error.txt) under
/// &lt;config root&gt;\logs\jobs. Retention: the newest <see cref="Keep"/> files and none older than
/// <see cref="MaxAge"/>; pruned at plugin start and after every <see cref="PruneEvery"/>th write.
/// Writing and pruning never throw, and pruning never touches anything outside logs\jobs.
/// Other status files (loaded.txt, http-listening.txt, ...) stay in the config root.
/// </summary>
internal static class JobErrorLog
{
    internal const int Keep = 200;
    internal const int PruneEvery = 50;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    private const string Pattern = "job-*error.txt";
    private static int _writes;
    private static readonly object PruneGate = new();

    internal static string Folder => Path.Combine(ServerConfig.Root, "logs", "jobs");

    /// <summary><paramref name="kind"/> is "error" or "lifecycle-error".</summary>
    internal static void Write(string jobId, string kind, string content)
    {
        try
        {
            var folder = Folder;
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"job-{jobId}-{kind}.txt"), content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (Interlocked.Increment(ref _writes) % PruneEvery == 0)
            Prune();
    }

    /// <summary>Deletes job error logs beyond the newest <see cref="Keep"/> or older than <see cref="MaxAge"/>; returns the count deleted.</summary>
    internal static int Prune() => Prune(Folder, DateTime.UtcNow);

    internal static int Prune(string folder, DateTime nowUtc)
    {
        lock (PruneGate)
        {
            try
            {
                var directory = new DirectoryInfo(folder);
                // A redirected logs\jobs (junction/symlink) could point anywhere: leave it alone.
                if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    return 0;
                var files = directory.EnumerateFiles(Pattern, SearchOption.TopDirectoryOnly)
                    .Where(file => (file.Attributes & FileAttributes.ReparsePoint) == 0)
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .ToList();
                var deleted = 0;
                for (var index = 0; index < files.Count; index++)
                {
                    var file = files[index];
                    if (index < Keep && nowUtc - file.LastWriteTimeUtc <= MaxAge)
                        continue;
                    try { file.Delete(); deleted++; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                return deleted;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return 0; }
        }
    }
}
