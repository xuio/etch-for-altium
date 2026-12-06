using System.IO;
using System.Security.Cryptography;

namespace Etch.Plugin;

/// <summary>A queued job as the hand-off rule sees it: its action, whether it is a write, its <c>drc</c> flag
/// (render.document) and the document paths it names.</summary>
internal sealed record QueuedDocumentJob(string Action, bool Mutating, bool Drc, IReadOnlyCollection<string> Paths);

/// <summary>
/// Altium-free rule and record for keeping a document open for the next queued job on the same document (owner's
/// condition: only when another job for that document is already queued). A job closes the documents it opened, as
/// before, unless every one of these holds: the job succeeded, the document is not modified, the job is a read that
/// opens documents only to read or render them, and the first queued job that names the document is such a read too.
/// A board that still carries DRC violation objects (after pcb.drc or design.check) is only handed to a job that
/// clears them first (pcb.drc, design.check, render.document with drc), so no other render shows stale markers.
/// A kept document is closed when its file content (SHA-256) changed, when it is modified, when it waited 30 minutes,
/// and as soon as no queued job names it any more.
/// </summary>
internal static class DocumentHandoffCore
{
    internal const string KeptOwnership = "job-kept-open-for-next-queued-job";
    internal static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(30);

    /// <summary>Reads that open a document only to read or render it.</summary>
    internal static readonly string[] Actions = ["render.document", "pcb.drc", "design.check", "render.library", "library.inspect", "library.model_transform.preview"];

    internal static bool Eligible(string action, bool mutating) => !mutating && Array.IndexOf(Actions, action) >= 0;

    internal static bool LeavesViolations(string action) => action is "pcb.drc" or "design.check";

    internal static bool ClearsViolationsFirst(string action, bool drc) => action is "pcb.drc" or "design.check" || action == "render.document" && drc;

    /// <summary>Whether the board still carries DRC violation objects after <paramref name="action"/> ran on it.</summary>
    /// <summary>(render.document with drc clears its own violations after the capture.)</summary>
    internal static bool ViolationsAfter(bool before, string action, bool drc) => LeavesViolations(action) || before && !ClearsViolationsFirst(action, drc);

    /// <summary>The first queued job that names <paramref name="path"/>, in queue order.</summary>
    internal static QueuedDocumentJob? NextFor(string path, IEnumerable<QueuedDocumentJob> queue) =>
        queue.FirstOrDefault(job => job.Paths.Any(value => string.Equals(Normalize(value), Normalize(path), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Keep the document open for the next queued job? <paramref name="violations"/>: the board carries DRC
    /// violation objects now.</summary>
    internal static bool Keep(bool succeeded, bool modified, bool eligibleJob, bool violations, string path, IEnumerable<QueuedDocumentJob> queue)
    {
        if (!succeeded || modified || !eligibleJob)
            return false;
        var next = NextFor(path, queue);
        if (next is null || !Eligible(next.Action, next.Mutating))
            return false;
        return !violations || ClearsViolationsFirst(next.Action, next.Drc);
    }

    internal static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    internal static string? ContentHash(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch { return null; }
    }
}

/// <summary>The documents currently kept open for a queued job (Altium's UI thread only).</summary>
internal sealed class DocumentHandoffStore
{
    internal sealed record Entry(string Path, string ContentHash, bool Violations, DateTimeOffset Since);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    internal int Count => _entries.Count;
    internal IReadOnlyCollection<Entry> Entries => _entries.Values.ToArray();
    internal Entry? Find(string path) => _entries.TryGetValue(DocumentHandoffCore.Normalize(path), out var entry) ? entry : null;
    internal bool Holds(string path) => _entries.ContainsKey(DocumentHandoffCore.Normalize(path));

    /// <summary>Records a kept document with the SHA-256 of its file now; false (not kept) when the file cannot be read.</summary>
    internal bool Keep(string path, bool violations, DateTimeOffset now)
    {
        var full = DocumentHandoffCore.Normalize(path);
        if (DocumentHandoffCore.ContentHash(full) is not { } hash)
            return false;
        _entries[full] = new(full, hash, violations, now);
        return true;
    }

    internal void Forget(string path) => _entries.Remove(DocumentHandoffCore.Normalize(path));

    /// <summary>Stale: the file's content (SHA-256, not length or time) differs from the kept one, the file is gone,
    /// or the document waited longer than the maximum age.</summary>
    internal bool Stale(string path, DateTimeOffset now) =>
        Find(path) is not { } entry || now - entry.Since >= DocumentHandoffCore.MaximumAge || DocumentHandoffCore.ContentHash(entry.Path) != entry.ContentHash;
}
