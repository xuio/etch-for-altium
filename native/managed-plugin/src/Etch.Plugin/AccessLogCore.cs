using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>One access-log row: who asked (client kind, optional label and MCP access mode from the X-Etch-Client
/// header), which action or route, read or change, the target file paths, the result (ok or the error code) and the
/// duration. Never a token, never a parameter value other than file paths, never document contents.</summary>
internal sealed record AccessEntry(
    DateTimeOffset Utc,
    string Client,
    string? ClientLabel,
    string? McpAccess,
    string Action,
    string Kind,
    string[] Targets,
    string Result,
    int HttpStatus,
    double DurationMs,
    string? JobId,
    string? Remote = null)
{
    internal bool IsChange => Kind == "change";
    internal bool IsError => Result != "ok";
}

/// <summary>
/// The access log without Altium or Windows types (the test tool compiles this file as is). JSONL, one file per UTC day
/// (access-yyyyMMdd.jsonl) under &lt;config root&gt;\logs\access; retention: the newest <see cref="KeepFiles"/> files and
/// none older than <see cref="MaxAge"/>. Appending, pruning and reading never throw; a redirected (reparse point)
/// folder is left alone. No route writes or clears the log.
/// </summary>
internal static class AccessLogCore
{
    internal const int KeepFiles = 30;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
    internal const int MaxTargets = 16;
    internal const int MaxTargetLength = 260;
    internal const int MaxLabelLength = 64;
    internal const int MaxReadLimit = 1000;
    private const string Pattern = "access-*.jsonl";
    private static readonly object FileGate = new();

    internal static string FileNameFor(DateTimeOffset utc) => "access-" + utc.UtcDateTime.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + ".jsonl";

    /// <summary>A refused request that is an expected existence probe, not a refusal: a GET for an artifact that is not
    /// there yet (clients check before staging). Not logged, so these rows do not crowd out the real ones.</summary>
    internal static bool IsExpectedProbe(string method, string? code) =>
        string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && code == "ARTIFACT_NOT_FOUND";

    /// <summary>X-Etch-Client: "cli", "mcp; mode=restricted", "mcp; mode=full; label=my-agent". Anything else (or no
    /// header) is "other". The label keeps only [A-Za-z0-9 ._:/@+-] and at most 64 characters; mode only a known value.</summary>
    internal static (string Kind, string? Label, string? Mode) ParseClient(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return ("other", null, null);
        var parts = header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var kind = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        kind = kind is "cli" or "mcp" ? kind : "other";
        string? label = null, mode = null;
        foreach (var part in parts.Skip(1))
        {
            var split = part.IndexOf('=');
            if (split <= 0) continue;
            var key = part[..split].Trim().ToLowerInvariant();
            var value = part[(split + 1)..].Trim();
            if (key == "label")
                label = Clean(value, MaxLabelLength);
            else if (key == "mode" && value.ToLowerInvariant() is "full" or "restricted" or "read-only")
                mode = value.ToLowerInvariant();
        }
        return (kind, string.IsNullOrEmpty(label) ? null : label, kind == "mcp" ? mode : null);
    }

    private static string Clean(string value, int max)
    {
        var builder = new StringBuilder();
        foreach (var character in value)
        {
            if (builder.Length >= max) break;
            if (char.IsAsciiLetterOrDigit(character) || " ._:/@+-".Contains(character))
                builder.Append(character);
        }
        return builder.ToString().Trim();
    }

    /// <summary>File paths named in job parameters: string values (or string arrays) of properties whose name contains
    /// "path", "file", "document" or "folder" and that look like a path. Nothing else of the parameters is kept.</summary>
    internal static string[] Targets(JsonElement parameters)
    {
        var found = new List<string>();
        void Add(string? value)
        {
            if (found.Count >= MaxTargets || string.IsNullOrWhiteSpace(value) || value.Length > 4096) return;
            if (value.Any(char.IsControl) || !(value.Contains('\\') || value.Contains('/') || Path.HasExtension(value))) return;
            var trimmed = value.Length > MaxTargetLength ? value[..MaxTargetLength] : value;
            if (!found.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) found.Add(trimmed);
        }
        void Walk(JsonElement element, bool pathProperty, int depth)
        {
            if (depth > 8 || found.Count >= MaxTargets) return;
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        var name = property.Name.ToLowerInvariant();
                        Walk(property.Value, name.Contains("path") || name.Contains("file") || name.Contains("document") || name.Contains("folder"), depth + 1);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Walk(item, pathProperty, depth + 1);
                    break;
                case JsonValueKind.String when pathProperty:
                    Add(element.GetString());
                    break;
            }
        }
        try { Walk(parameters, false, 0); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
        return found.ToArray();
    }

    internal static JsonObject ToJson(AccessEntry entry) => new()
    {
        ["time_utc"] = entry.Utc.ToUniversalTime().ToString("o"),
        ["client"] = entry.Client,
        ["client_label"] = entry.ClientLabel,
        ["mcp_access"] = entry.McpAccess,
        ["action"] = entry.Action,
        ["kind"] = entry.Kind,
        ["targets"] = new JsonArray(entry.Targets.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
        ["result"] = entry.Result,
        ["http_status"] = entry.HttpStatus,
        ["duration_ms"] = Math.Round(entry.DurationMs, 1),
        ["job_id"] = entry.JobId,
        ["remote"] = entry.Remote
    };

    internal static AccessEntry? FromJson(JsonNode? node)
    {
        try
        {
            if (node is not JsonObject value) return null;
            return new AccessEntry(
                DateTimeOffset.Parse((string)value["time_utc"]!, System.Globalization.CultureInfo.InvariantCulture),
                (string?)value["client"] ?? "other", (string?)value["client_label"], (string?)value["mcp_access"],
                (string?)value["action"] ?? "", (string?)value["kind"] ?? "read",
                value["targets"] is JsonArray targets ? targets.Select(t => (string?)t ?? "").Where(t => t.Length > 0).ToArray() : [],
                (string?)value["result"] ?? "", (int?)value["http_status"] ?? 0, (double?)value["duration_ms"] ?? 0, (string?)value["job_id"],
                (string?)value["remote"]);
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException or JsonException) { return null; }
    }

    private static bool Redirected(DirectoryInfo directory) => (directory.Attributes & FileAttributes.ReparsePoint) != 0;

    /// <summary>Appends one row to the day's file. Never throws; returns false when the row could not be written.</summary>
    internal static bool Append(string folder, AccessEntry entry)
    {
        try
        {
            var directory = new DirectoryInfo(folder);
            if (directory.Exists && Redirected(directory)) return false;
            directory.Create();
            var line = ToJson(entry).ToJsonString() + "\n";
            lock (FileGate)
            {
                using var stream = new FileStream(Path.Combine(folder, FileNameFor(entry.Utc)), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                var bytes = Encoding.UTF8.GetBytes(line);
                stream.Write(bytes, 0, bytes.Length);
            }
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Deletes day files beyond the newest <see cref="KeepFiles"/> or older than <see cref="MaxAge"/>; never throws.</summary>
    internal static int Prune(string folder, DateTime nowUtc)
    {
        try
        {
            var directory = new DirectoryInfo(folder);
            if (!directory.Exists || Redirected(directory)) return 0;
            var files = directory.EnumerateFiles(Pattern, SearchOption.TopDirectoryOnly)
                .Where(file => (file.Attributes & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(file => file.Name, StringComparer.Ordinal).ToList();
            var deleted = 0;
            for (var index = 0; index < files.Count; index++)
            {
                if (index < KeepFiles && nowUtc - files[index].LastWriteTimeUtc <= MaxAge) continue;
                try { files[index].Delete(); deleted++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return deleted;
        }
        catch (Exception) { return 0; }
    }

    /// <summary>Newest first, at most <paramref name="limit"/> rows (1..1000) at or after <paramref name="since"/>. Never
    /// throws; unreadable lines and files are skipped.</summary>
    internal static List<AccessEntry> Read(string folder, int limit, DateTimeOffset? since)
    {
        limit = Math.Clamp(limit, 1, MaxReadLimit);
        var result = new List<AccessEntry>();
        try
        {
            var directory = new DirectoryInfo(folder);
            if (!directory.Exists || Redirected(directory)) return result;
            foreach (var file in directory.EnumerateFiles(Pattern, SearchOption.TopDirectoryOnly).OrderByDescending(f => f.Name, StringComparer.Ordinal))
            {
                string[] lines;
                try
                {
                    using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                var older = false;
                for (var index = lines.Length - 1; index >= 0 && result.Count < limit; index--)
                {
                    AccessEntry? entry;
                    try { entry = FromJson(JsonNode.Parse(lines[index])); }
                    catch (JsonException) { continue; }
                    if (entry is null) continue;
                    if (since is not null && entry.Utc < since) { older = true; continue; }
                    result.Add(entry);
                }
                if (result.Count >= limit || older) break;
            }
        }
        catch (Exception) { }
        return result.OrderByDescending(e => e.Utc).Take(limit).ToList();
    }

    /// <summary>Panel filter: "all", "changes" (change rows) or "errors" (rows whose result is not ok).</summary>
    internal static bool Matches(string filter, AccessEntry entry) => filter switch
    {
        "changes" => entry.IsChange,
        "errors" => entry.IsError,
        _ => true
    };
}

/// <summary>The newest rows in memory for the panel (bounded); a version number tells the panel whether to redraw.</summary>
internal sealed class AccessLogRing(int capacity)
{
    private readonly LinkedList<AccessEntry> _rows = new();
    private long _version;
    internal int Capacity { get; } = capacity;
    internal long Version => Interlocked.Read(ref _version);

    internal void Add(AccessEntry entry)
    {
        lock (_rows)
        {
            _rows.AddFirst(entry);
            while (_rows.Count > Capacity) _rows.RemoveLast();
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Newest first.</summary>
    internal AccessEntry[] Snapshot()
    {
        lock (_rows) return _rows.ToArray();
    }
}
