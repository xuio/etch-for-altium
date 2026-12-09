using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>A post-job check (the document lifecycle reconciliation, new native Messages errors) runs after the action
/// has returned. For a writing action that check cannot undo the write any more, so its failure must not hide what the
/// action did: the job stays failed (never success), and its error keeps the action's own result, the evidence files
/// the result names (receipt, journal, backup, ...), the declared target files with their current SHA-256 and whether
/// they changed during the job, and the rollback decision. Read-only actions keep the plain error.</summary>
public static class PostJobOutcomeCore
{
    /// <summary>The action returned success and may have written; a check after it failed.</summary>
    public const string CommittedUnverified = "committed_unverified";

    /// <summary>Result fields that name the action's own evidence files.</summary>
    private static readonly string[] EvidenceWords = ["receipt", "journal", "backup", "rollback", "ledger", "approval", "manifest", "verification"];

    /// <summary>A declared target file as it was when the job started (length and write time; no hashing on the hot path).</summary>
    public sealed record FileAtStart(string Path, bool Existed, long Length, DateTime LastWriteUtc);

    /// <summary>A declared target file now.</summary>
    public sealed record FileNow(string Path, bool Exists, long Length, DateTime LastWriteUtc, string? Sha256);

    /// <summary>A file the action's transaction journal backed up before it wrote: whether it existed and its SHA-256 then.</summary>
    public sealed record JournalFile(string Path, bool Existed, string? Sha256);

    /// <summary>The backed-up files of a transaction journal (<c>resources[]</c> with <c>path</c>, <c>existed</c>,
    /// <c>sha256</c>). A journal without that list yields none. Never throws on shape.</summary>
    public static JournalFile[] JournalFiles(JsonNode? journal)
    {
        if (journal is not JsonObject root || root["resources"] is not JsonArray resources)
            return [];
        return resources.OfType<JsonObject>().Select(item =>
        {
            var path = item["path"] is JsonValue p && p.TryGetValue<string>(out var text) ? text : null;
            var existed = item["existed"] is JsonValue e && e.TryGetValue<bool>(out var flag) ? flag : true;
            var sha = item["sha256"] is JsonValue h && h.TryGetValue<string>(out var hash) ? hash : null;
            return string.IsNullOrWhiteSpace(path) ? null : new JournalFile(path, existed, sha);
        }).OfType<JournalFile>().ToArray();
    }

    /// <summary>Change of a journal-backed file, by its SHA-256 at backup time against now ("unknown" without both hashes).</summary>
    public static string Change(JournalFile start, FileNow now) => (start.Existed, now.Exists) switch
    {
        (false, true) => "created",
        (true, false) => "deleted",
        (false, false) => "absent",
        _ => Bare(start.Sha256) is { } before && Bare(now.Sha256) is { } after
            ? string.Equals(before, after, StringComparison.OrdinalIgnoreCase) ? "unchanged" : "changed"
            : "unknown"
    };

    private static string? Bare(string? sha) => string.IsNullOrWhiteSpace(sha) ? null : sha.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? sha[7..] : sha;

    /// <summary>True when the post-job failure must carry the preserved action result: only a writing action
    /// (unknown capability = treated as writing, fail-closed) whose own call returned success.</summary>
    public static bool Applies(bool? actionMutating, bool actionReturned) => actionReturned && actionMutating != false;

    /// <summary>Evidence paths the action result names: top-level and one nested level, string values of fields whose
    /// name ends in <c>_path</c> and contains an evidence word. Sorted by field, then path.</summary>
    public static JsonArray EvidencePaths(JsonNode? result)
    {
        var found = new HashSet<(string Field, string Path)>();
        void Visit(JsonObject node, string prefix, int depth)
        {
            foreach (var (key, value) in node)
            {
                var field = prefix.Length == 0 ? key : prefix + "." + key;
                if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
                    && key.EndsWith("_path", StringComparison.OrdinalIgnoreCase)
                    && EvidenceWords.Any(word => key.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    found.Add((field, text));
                else if (value is JsonObject child && depth < 1)
                    Visit(child, field, depth + 1);
            }
        }
        if (result is JsonObject root)
            Visit(root, "", 0);
        return new JsonArray(found.OrderBy(item => item.Field, StringComparer.Ordinal).ThenBy(item => item.Path, StringComparer.Ordinal).Select(item => (JsonNode?)new JsonObject { { "field", item.Field }, { "path", item.Path } }).ToArray());
    }

    /// <summary>"created", "deleted", "changed", "unchanged" (same length and write time) for one declared file.</summary>
    public static string Change(FileAtStart start, FileNow now) => (start.Existed, now.Exists) switch
    {
        (false, true) => "created",
        (true, false) => "deleted",
        (false, false) => "absent",
        _ => start.Length == now.Length && start.LastWriteUtc == now.LastWriteUtc ? "unchanged" : "changed"
    };

    /// <summary>Rollback decision. etch rolls back only inside an action (its own journal, before it returns); after the
    /// action returned there is no generic, journal-bound undo, and a post-job check failure (a dialog, a document left
    /// open, a Messages error) does not prove the write wrong. So: never automatic; name the journals the result
    /// carries so the caller can restore its backups explicitly, or revert through version control.</summary>
    public static JsonObject Rollback(JsonArray evidence)
    {
        var journals = new JsonArray(evidence.OfType<JsonObject>()
            .Where(item => item["field"]?.GetValue<string>() is { } field && (field.Contains("journal", StringComparison.OrdinalIgnoreCase) || field.Contains("rollback", StringComparison.OrdinalIgnoreCase) || field.Contains("backup", StringComparison.OrdinalIgnoreCase)))
            .Select(item => (JsonNode?)item.DeepClone()).ToArray());
        return new JsonObject
        {
            ["automatic"] = false,
            ["reason"] = "post-job-check-after-action-returned",
            ["journal_available"] = journals.Count > 0,
            ["journals"] = journals,
            ["next_step"] = journals.Count > 0
                ? "Check the changed files. To undo, close the documents in Altium and restore the named journal's backups: for each entry in its resources list, copy backup over path (check the copy's SHA-256 against the entry's sha256), or revert the files through version control."
                : "Check the changed files. The action names no journal: revert the files through version control if the change is unwanted."
        };
    }

    /// <summary>The error details of a post-job failure after a writing action: the check's own details (kept as they
    /// were), plus the preserved action outcome. <paramref name="actionResult"/> is the result itself, or the spilled
    /// result reference when it was over the in-memory job limit.</summary>
    public static JsonObject Details(string action, JsonNode? checkDetails, JsonNode? actionResult, bool resultSpilled, JsonNode? evidenceSource, IReadOnlyList<FileAtStart> starts, IReadOnlyList<FileNow> nows, IReadOnlyList<JournalFile>? journalFiles = null)
    {
        var details = checkDetails is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
        if (checkDetails is not null and not JsonObject)
            details["check_details"] = checkDetails.DeepClone();
        var evidence = EvidencePaths(evidenceSource);
        var byPath = nows.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        var files = new JsonArray(starts.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).Select(start =>
        {
            var now = byPath.TryGetValue(start.Path, out var value) ? value : new FileNow(start.Path, false, 0, default, null);
            return (JsonNode?)new JsonObject { { "path", start.Path }, { "change", Change(start, now) }, { "sha256", now.Sha256 } };
        }).ToArray());
        // Every file the journal backed up is a target too (PS-RECEIPT-UNDECLARED): add the ones the params did not declare.
        var declared = new HashSet<string>(starts.Select(item => item.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var backed in (journalFiles ?? []).GroupBy(item => item.Path, StringComparer.OrdinalIgnoreCase).Select(group => group.First())
                     .Where(item => !declared.Contains(item.Path)).OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
        {
            var now = byPath.TryGetValue(backed.Path, out var value) ? value : new FileNow(backed.Path, false, 0, default, null);
            files.Add(new JsonObject { { "path", backed.Path }, { "change", Change(backed, now) }, { "sha256", now.Sha256 }, { "source", "journal" } });
        }
        details["action"] = action;
        details["action_ran"] = true;
        details["action_outcome"] = CommittedUnverified;
        details["result_preserved"] = actionResult is not null;
        details["result_spilled"] = resultSpilled;
        details["action_result"] = actionResult?.DeepClone();
        details["evidence_paths"] = evidence;
        details["declared_files"] = files;
        details["rollback"] = Rollback(evidence);
        return details;
    }
}
