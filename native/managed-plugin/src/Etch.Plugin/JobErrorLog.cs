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
        // Atomic and no-follow (AtomicDiagnosticFile); I/O errors stay inside the helper.
        Etch.ProviderData.AtomicDiagnosticFile.Write(Folder, $"job-{jobId}-{kind}.txt", content);
        if (Interlocked.Increment(ref _writes) % PruneEvery == 0)
            Prune();
    }

    /// <summary>Deletes job error logs beyond the newest <see cref="Keep"/> or older than <see cref="MaxAge"/>; returns the count deleted.</summary>
    internal static int Prune() => Prune(Folder, DateTime.UtcNow) + Prune(Folder, DateTime.UtcNow, JobActivityLog.Pattern);

    internal static int Prune(string folder, DateTime nowUtc) => Prune(folder, nowUtc, Pattern);

    /// <summary>The same retention for the files matching <paramref name="pattern"/> (error logs, activity trails).</summary>
    internal static int Prune(string folder, DateTime nowUtc, string pattern)
    {
        lock (PruneGate)
        {
            try
            {
                var directory = new DirectoryInfo(folder);
                // A redirected logs\jobs (junction/symlink) could point anywhere: leave it alone.
                if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    return 0;
                var files = directory.EnumerateFiles(pattern, SearchOption.TopDirectoryOnly)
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

/// <summary>
/// Per-job activity trails (job-&lt;id&gt;-activity.jsonl beside the error logs in logs\jobs): the steps a job went
/// through, appended line by line as it runs, so a slow or hung job names its last step even after a restart.
/// Bounded by <see cref="JobActivityTrail"/> (lines per job) and the <see cref="JobErrorLog"/> retention (files).
/// Appending swallows every error and never follows a redirected folder or file.
/// </summary>
internal static class JobActivityLog
{
    internal const string Pattern = "job-*-activity.jsonl";
    private static int _jobs;

    internal static string FileName(string jobId) => $"job-{jobId}-activity.jsonl";

    /// <summary>The trail of a starting job; every <see cref="JobErrorLog.PruneEvery"/>th job also prunes old trails.</summary>
    internal static JobActivityTrail Start(string jobId)
    {
        var folder = JobErrorLog.Folder;
        if (Interlocked.Increment(ref _jobs) % JobErrorLog.PruneEvery == 0)
            JobErrorLog.Prune(folder, DateTime.UtcNow, Pattern);
        var name = FileName(jobId);
        return new JobActivityTrail(line => Append(folder, name, line));
    }

    internal static void Append(string folder, string name, string line)
    {
        try
        {
            var directory = new DirectoryInfo(folder);
            if (!directory.Exists)
                directory.Create();
            directory.Refresh();
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            var file = new FileInfo(Path.Combine(folder, name));
            if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            using var stream = new FileStream(file.FullName, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = System.Text.Encoding.UTF8.GetBytes(line + "\n");
            stream.Write(bytes, 0, bytes.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException) { }
    }
}
