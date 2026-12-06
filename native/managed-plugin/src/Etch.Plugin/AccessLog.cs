using System.IO;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>The plugin's access log (format, retention and reading: <see cref="AccessLogCore"/>). Every job that ran or
/// was refused, every changing HTTP route call and every refused request (auth failures, 409s, ...) gets one row in
/// &lt;config root&gt;\logs\access and in the in-memory ring the etch panel shows. Recording never throws.</summary>
internal static class AccessLog
{
    internal const int PanelRows = 500;
    private static readonly AccessLogRing Ring = new(PanelRows);
    private static int _seeded;
    private static string? _lastFile;

    internal static string Folder => Path.Combine(ServerConfig.Root, "logs", "access");

    /// <summary>Newest rows for the panel (seeded once from the files, then live).</summary>
    internal static AccessEntry[] Recent()
    {
        Seed();
        return Ring.Snapshot();
    }

    internal static long Version => Ring.Version;

    private static void Seed()
    {
        if (Interlocked.Exchange(ref _seeded, 1) != 0) return;
        try
        {
            foreach (var entry in AccessLogCore.Read(Folder, PanelRows, null).AsEnumerable().Reverse())
                Ring.Add(entry);
        }
        catch (Exception) { }
    }

    internal static void Record(AccessEntry entry)
    {
        try
        {
            Seed();
            Ring.Add(entry);
            if (entry.IsChange && !entry.IsError && entry.Client != "panel")
                EtchClients.Table.Changed(entry.Remote, entry.Client, entry.ClientLabel, entry.McpAccess);
            AccessLogCore.Append(Folder, entry);
            var file = AccessLogCore.FileNameFor(entry.Utc);
            if (!string.Equals(_lastFile, file, StringComparison.Ordinal))
            {
                _lastFile = file;                          // first row of the session or of a new day
                AccessLogCore.Prune(Folder, DateTime.UtcNow);
            }
        }
        catch (Exception) { }
    }

    /// <summary>A job reached a terminal state (or was refused before it ran).</summary>
    internal static void RecordJob(ManagedJob job, bool mutating, string outcome, double durationMs)
    {
        try
        {
            var client = AccessLogCore.ParseClient(job.ClientHeader);
            Record(new AccessEntry(DateTimeOffset.UtcNow, client.Kind, client.Label, client.Mode, job.Action,
                mutating || job.SelfTest is not null ? "change" : "read", AccessLogCore.Targets(job.Params),
                outcome == "succeeded" ? "ok" : job.Error?.Code ?? outcome, outcome == "succeeded" ? 200 : job.Error?.Code == EtchPauseCore.Code ? 409 : 0, durationMs, job.Id, job.RemoteAddress));
        }
        catch (Exception) { }
    }

    /// <summary>An HTTP request: a changing route call, or any refused request (then <paramref name="result"/> is the code).</summary>
    internal static void RecordRequest(string? clientHeader, string action, bool change, string[] targets, string result, int status, double durationMs, string? jobId = null, string? remote = null)
    {
        var client = AccessLogCore.ParseClient(clientHeader);
        Record(new AccessEntry(DateTimeOffset.UtcNow, client.Kind, client.Label, client.Mode, action, change ? "change" : "read",
            targets, result, status, durationMs, jobId, remote));
    }

    /// <summary>GET /v1/access-log?limit=&amp;since= (read-only).</summary>
    internal static object Payload(int limit, DateTimeOffset? since)
    {
        var rows = AccessLogCore.Read(Folder, limit, since);
        return new
        {
            schema = "org.etch.access-log",
            version = 1,
            folder = Folder,
            count = rows.Count,
            paused = EtchPause.IsPaused,
            rows = rows.Select(AccessLogCore.ToJson).ToArray()
        };
    }

    internal static string[] TargetsOf(JsonElement parameters) => AccessLogCore.Targets(parameters);
}
