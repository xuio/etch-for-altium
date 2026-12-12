using System.Text.Json.Nodes;
namespace Etch.ProviderData;

/// <summary>
/// A document that is open in Altium but whose file was deleted on disk (STALE_OPEN_DOCUMENTS) refuses every job in
/// the lifecycle preflight, because a job could read or save it. The recovery jobs must still run, or only an Altium
/// restart clears the state: the health ping, the workspace census, and closing documents (a path-less
/// workspace.close_documents also closes the stale ones). For these the finding is reported, not blocking.
/// </summary>
public static class LifecycleRecovery
{
    public const string StaleFinding = "STALE_OPEN_DOCUMENTS";

    public static readonly IReadOnlyList<string> Actions =
        ["system.ping", "workspace.inspect", "workspace.close_document", "workspace.close_documents"];

    public const string StaleModifiedReason = "stale-modified: the file is gone, so the open copy holds the only edits";

    /// <summary>What workspace.close_documents does with one open document: "close", "skip-modified" (unsaved edits and
    /// no force_modified) or "skip-stale-modified". A document whose file is gone AND that has unsaved edits is always
    /// skipped, also with force_modified: the in-memory copy is the only copy, and closing it would lose the edits.</summary>
    public static string CloseDecision(bool modified, bool stale, bool forceModified) =>
        !modified ? "close" : stale ? "skip-stale-modified" : forceModified ? "discard" : "skip-modified";

    /// <summary>True when the preflight finding refuses this action; false for the recovery actions on stale documents.</summary>
    public static bool Blocks(string finding, string action) =>
        !(finding == StaleFinding && Actions.Contains(action, StringComparer.Ordinal));

    /// <summary>DIRTYFIX2 (DIRTYFIXLIVE1: closed-case replies said rollback_verified=true while the lifecycle probe found
    /// the project-held SchDoc modified): a rollback is verified only when the reload succeeded, no document the server
    /// modules hold at the path is modified (<paramref name="heldModified"/> = the probe's own walk), and the client open
    /// state is what the operator had: open and clean when it was open before, not open when the job opened it.
    /// <paramref name="clientModified"/> null = the client lists no document at the path.</summary>
    public static bool RollbackVerified(bool reloaded, bool wasOpen, bool? clientModified, IReadOnlyList<bool> heldModified) =>
        reloaded && !heldModified.Contains(true) && (wasOpen ? clientModified == false : clientModified is null);

    /// <summary>DIRTYFIX3 (DIRTYFIXLIVE2: closed-case replies still said true while the next job's open found the SchDoc
    /// modified): the closed case also needs the rollback's own reopen at the path to have come back clean
    /// (<paramref name="reopenModified"/> false; null = no reopen ran = not proven). The open case ignores it.</summary>
    public static bool RollbackVerified(bool reloaded, bool wasOpen, bool? clientModified, IReadOnlyList<bool> heldModified, bool? reopenModified) =>
        RollbackVerified(reloaded, wasOpen, clientModified, heldModified) && (wasOpen || reopenModified == false);

    /// <summary>DIRTYFIX4 (DIRTYFIXLIVE3: in the closed case every reopen came back modified although the rollback's own
    /// clear/reload/clear/close ran three times; a workspace.close_documents force_modified close after the reopen did
    /// clear it): the closed-case reopen probe. Up to <paramref name="tries"/> reopens at the path. A clean reopen is
    /// closed clean (<paramref name="closeClean"/>) and is the proof (true). A modified reopen is closed with the
    /// force_modified routine (<paramref name="forceClose"/>, null = closed, else why not; never saves) and the path is
    /// reopened again; the last modified reopen is still force-closed so nothing stays open. <paramref name="reopen"/>
    /// returns the reopened document's modified flag, null = the open failed. <paramref name="reopenModified"/> = the
    /// last reopen's flag. Each step goes to <paramref name="trace"/> (rollback_diag.trace).</summary>
    public static bool ReopenProbe(Func<int, bool?> reopen, Func<int, string?> forceClose, Func<int, bool> closeClean,
        List<string>? trace, out bool? reopenModified, int tries = 3)
    {
        reopenModified = null;
        for (var probe = 0; probe < tries; probe++)
        {
            reopenModified = reopen(probe);
            if (reopenModified is null)
            {
                trace?.Add($"reopen {probe}: open failed");
                return false;
            }
            trace?.Add($"reopen {probe}: modified={(reopenModified == true ? "true" : "false")}");
            if (reopenModified == false)
            {
                if (closeClean(probe))
                    return true;
                trace?.Add($"reopen {probe}: clean close failed");
                return false;
            }
            var note = forceClose(probe);
            trace?.Add($"force close {probe}: {note ?? "ok"}");
            if (note is not null)
                return false;
        }
        return false;
    }

    /// <summary>DIRTYFIX4B (DIRTYDIAG1: within an open project nothing clears the SCH server's held sheet; close_project
    /// does, and a reopen before it blocks close_project until a force close; ruling B): what the closed-case rollback
    /// does after its discard passes and before any reopen. "not-closed-case" = the job document was open (the rollback
    /// reloads it in place); "no-project" = no open project holds the path (the reopen probe alone); "skip-other-modified"
    /// = the project file or another open member is modified, so closing the project would lose or prompt for edits:
    /// nothing is closed and the rollback is not verified; "check-sheet" (DIRTYFIX6, was "cycle-project": no in-job
    /// project cycle any more) = check the sheet once, then the reopen probe when clean, else a pending-release entry.</summary>
    public static string HeldReleaseDecision(bool documentOpen, bool projectFound, bool projectModified, IReadOnlyList<bool> membersModified) =>
        documentOpen ? "not-closed-case"
        : !projectFound ? "no-project"
        : projectModified || membersModified.Contains(true) ? "skip-other-modified"
        : "check-sheet";

    /// <summary>DIRTYFIX4B: the hint rollback_diag.held_release carries for a skipped release.</summary>
    public const string HeldReleaseSkipHint = "save, then close_project releases it";

    /// <summary>DIRTYFIX6 (ruling 08:52; DIRTYFIX4/5/5C in-job releases all failed live: the hold only ends after the
    /// rollback job ends): the rollback checks the sheet ONCE, with no project cycle and no force close.
    /// <paramref name="modified"/> = the sheet's raw flag (null = not checked). Failed null only for a clean check;
    /// HELD_SHEET_STILL_MODIFIED (then a pending-release ledger entry is written) or HELD_SHEET_NOT_CHECKED; a failed
    /// check never verifies the rollback.</summary>
    public static string? HeldSheetCheck(bool? modified) =>
        modified is null ? "HELD_SHEET_NOT_CHECKED" : modified.Value ? "HELD_SHEET_STILL_MODIFIED" : null;

    /// <summary>DIRTYFIX6 (ruling 08:52, deferred release): the hint rollback_diag.held_release.sheet carries with
    /// pending true. The hold only ends after the rollback job ends (DIRTYFIXLIVE6 c8a7d4a1 + 7b8d2a74).</summary>
    public const string HeldReleasePendingHint = "pending: the next job (or workspace.close_project) force-closes the sheet and closes/reopens its project, only while the file on disk still has the restored sha256";

    /// <summary>HELDREPLY1 (DIRTYFIXLIVE10 Flag 5): one outcome vocabulary for a ledger entry that stays: always
    /// "kept" plus a code. A changed or unreadable file ("hash-mismatch", "hash-unreadable") = HELD_SHEET_HASH_MISMATCH,
    /// a sha-matching release that failed (any other reason) = HELD_SHEET_RELEASE_REFUSED. Whether a job is refused is
    /// said by that job's own error, never by an entry outcome (a job in another project is not refused).</summary>
    public static (string Outcome, string Code) HeldEntryKept(string reason) =>
        ("kept", reason is "hash-mismatch" or "hash-unreadable" ? "HELD_SHEET_HASH_MISMATCH" : "HELD_SHEET_RELEASE_REFUSED");

    /// <summary>LOADMOD1 (ruling main 11:19, DIRTYFIXLIVE13: a hash-mismatch entry was never cleared): outcomes of a
    /// dropped hash-mismatch entry (reason stays "hash-mismatch"). Read source was disk, so the entry only guards a
    /// memory residue; it is obsolete once its project is closed or a write job saved that sheet.</summary>
    public const string DroppedProjectClosed = "dropped-project-closed";
    public const string DroppedSavedByWrite = "dropped-saved-by-write";

    /// <summary>LOADMOD1: close_project (after its close succeeded) drops a hash-mismatch entry whose project is the
    /// closed one, or whose sheet was a member of it.</summary>
    public static bool MismatchDropOnClose(string sheet, string? entryProject, string closedProject, IEnumerable<string> members) =>
        (!string.IsNullOrWhiteSpace(entryProject) && SamePath(entryProject, closedProject)) || members.Any(member => SamePath(member, sheet));

    /// <summary>LOADMOD1: a job drops a hash-mismatch entry its preflight met only when every condition holds: the job
    /// succeeded, its action is mutating in the catalogue, the sheet's disk sha256 is readable and differs from the one
    /// at preflight (the job saved it) and the sheet is not modified in memory now.</summary>
    public static bool MismatchDropOnWrite(bool succeeded, bool? mutating, string? shaAtPreflight, string? shaNow, bool? modifiedNow) =>
        succeeded && mutating == true && !string.IsNullOrWhiteSpace(shaNow)
        && !string.Equals(shaAtPreflight, shaNow, StringComparison.OrdinalIgnoreCase) && modifiedNow != true;

    /// <summary>HELDREPLY1 (DIRTYFIXLIVE11 Flag 1: close_project's held_release was null although its own job preflight
    /// had completed a release; the preflight runs in the Plugin, the close in the Worker). The host merges the job's
    /// preflight walk (<paramref name="preflight"/> = job held_release) into the reply's held_release (same shape:
    /// ledger_files, completed, entries, failed; each distinct, preflight first) and its held_release_completed /
    /// held_release_entries mirrors when present. No preflight walk: the reply is returned unchanged.</summary>
    public static JsonObject MergeHeldReleaseReply(JsonObject reply, JsonNode? preflight)
    {
        if (preflight is not JsonObject pre)
            return reply;
        var own = reply["held_release"] as JsonObject;
        var merged = new JsonObject();
        foreach (var key in new[] { "ledger_files", "completed", "entries", "failed" })
        {
            var items = new JsonArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in new[] { pre, own })
                if (source?[key] is JsonArray array)
                    foreach (var item in array)
                        if (seen.Add(item?.ToJsonString() ?? "null"))
                            items.Add(item?.DeepClone());
            merged[key] = items;
        }
        reply["held_release"] = merged;
        if (reply.ContainsKey("held_release_completed"))
            reply["held_release_completed"] = merged["completed"]!.DeepClone();
        if (reply.ContainsKey("held_release_entries"))
            reply["held_release_entries"] = merged["entries"]!.DeepClone();
        return reply;
    }

    /// <summary>DIRTYFIX6: what a job does with one modified sheet against the pending-release ledger:
    /// "consume" (an entry for the same full path AND the on-disk sha256 still equals the entry's), else
    /// "no-entry" (empty ledger), "path-mismatch" (entries, none for this path) or "hash-mismatch" (file changed or
    /// unreadable). Only "consume" may discard; anything else refuses as before and keeps the entries.</summary>
    public static string HeldReleaseMatch(IEnumerable<HeldReleaseEntry> entries, string path, string? diskSha256)
    {
        var all = entries.ToList();
        if (all.Count == 0)
            return "no-entry";
        var entry = all.FirstOrDefault(item => SamePath(item.SheetPath, path));
        if (entry is null)
            return "path-mismatch";
        return diskSha256 is not null && string.Equals(entry.Sha256, diskSha256, StringComparison.OrdinalIgnoreCase) ? "consume" : "hash-mismatch";
    }

    /// <summary>DIRTYFIX6C: the sheets a job checks against the ledger: the census-modified .SchDoc paths plus every
    /// ledger entry whose sheet is modified by its own direct check (<paramref name="entries"/>: path, modified), even
    /// when the census lists it unloaded/unmodified. Distinct, census order first.</summary>
    public static List<string> HeldReleaseCandidates(IEnumerable<string> censusModified, IEnumerable<(string Path, bool Modified)> entries)
    {
        var all = new List<string>();
        foreach (var path in censusModified.Where(item => item.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            .Concat(entries.Where(item => item.Modified).Select(item => item.Path)))
            if (!all.Any(item => SamePath(item, path)))
                all.Add(path);
        return all;
    }

    /// <summary>DIRTYFIX6E (ruling main 10:06, DIRTYFIXLIVE9: load-then-check is not a reliable signal for a held
    /// sheet): what the pre-job walk does with one ledger entry. "drop" only when the sheet file no longer exists;
    /// "candidate" whenever the disk sha256 equals the entry's, WHATEVER the sheet's modified flag says (released
    /// unconditionally: force close -> project close -> reopen, entry removed only after that succeeded; disk = the
    /// rollback's restored state, memory = rollback residue); sha differs or unreadable: "refuse" while the sheet is
    /// modified, else "keep" (nothing discarded, entry kept either way).</summary>
    public static string HeldReleaseEntryStep(string entrySha256, string? diskSha256, bool? modified, bool sheetExists = true)
    {
        if (!sheetExists)
            return "drop";
        if (ShaMatches(entrySha256, diskSha256))
            return "candidate";
        return modified == true ? "refuse" : "keep";
    }

    /// <summary>DIRTYFIX6F (DIRTYFIXLIVE9B: after a completed held release two untouched sheets came back modified from
    /// the project reopen and were carried as operator-inherited modified): a member the release re-opened counts clean
    /// again (its load-time flag may be cleared, never saved) only when it was clean before the release, it is flagged
    /// modified now and its disk sha256 equals the one read right before the project close. Anything else keeps the flag.</summary>
    public static bool HeldReleaseReopenTransient(bool modifiedNow, bool cleanBeforeRelease, string? sha256BeforeClose, string? sha256Now) =>
        modifiedNow && cleanBeforeRelease && !string.IsNullOrWhiteSpace(sha256BeforeClose) && ShaMatches(sha256BeforeClose!, sha256Now);

    /// <summary>DIRTYFIX6E: whether a job touches a held sheet whose release failed: one of its declared paths is the
    /// sheet or lies in the folder of the sheet's project (or of the sheet, with no project).</summary>
    public static bool HeldReleaseTouches(string sheetPath, string? projectPath, IEnumerable<string?>? declared)
    {
        string folder;
        try { folder = Path.GetDirectoryName(Path.GetFullPath(projectPath ?? sheetPath)) ?? ""; }
        catch (Exception) { return true; }
        foreach (var item in declared ?? [])
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;
            if (SamePath(item, sheetPath))
                return true;
            try
            {
                var full = Path.GetFullPath(item);
                if (folder.Length > 0 && full.StartsWith(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    private static bool ShaMatches(string entrySha256, string? diskSha256) =>
        diskSha256 is not null && string.Equals(entrySha256, diskSha256, StringComparison.OrdinalIgnoreCase);

    public static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>DIRTYFIX6: one pending held-sheet release, written by a closed-case SCH rollback whose single check found
/// the sheet still modified: the sheet path, the restored file's sha256, the rollback job id, the project and (DIRTYFIX6C)
/// the UTC time it was written.</summary>
public sealed record HeldReleaseEntry(string SheetPath, string Sha256, string JobId, string? Project, string? Time = null);

/// <summary>DIRTYFIX6: the pending-release ledger, keyed by full sheet path (a newer entry replaces an older one).
/// DIRTYFIX6C (ruling main 09:2x, DIRTYFIXLIVE7/7B): the Worker loads its own copy of this assembly, so a static
/// in-memory ledger was two ledgers (the rollback and close_project wrote/read the Worker's, the Plugin's pre-job step
/// read its own, always empty) and a worker reload lost it. <see cref="Shared"/> is therefore FILE-backed, one file per
/// project at &lt;project dir&gt;/.etch/held-releases.json (no project: the sheet's folder), written atomically (temp +
/// rename), so every copy of this class in every load context (and a later worker generation) sees the same entries.
/// A scope (project or sheet paths) names the files: each path's folder and its ancestors that hold a ledger file.
/// <c>new HeldReleaseLedger()</c> stays in-memory (offline CLI tables).</summary>
public sealed class HeldReleaseLedger
{
    public const string FolderName = ".etch";
    public const string FileName = "held-releases.json";

    public static HeldReleaseLedger Shared { get; } = new(fileBacked: true);

    /// <summary>The id of the job running on the calling thread (the rollback job an entry records). Set by the
    /// plugin's DocumentLifecycleSession, and (DIRTYFIX6C) in the Worker's copy by WorkerEntry.AttachJobId for the
    /// duration of each Execute.</summary>
    public static Func<string?> CurrentJobId { get; set; } = () => null;

    /// <summary>DIRTYFIX6D (ruling 09:37): the reserved Execute parameter that carries the running job's id from the host
    /// to the worker in the params JSON the worker already gets, so the rollback records the real id without the
    /// AttachJobId reflection call (kept as the fallback for an older host).</summary>
    public const string JobIdParam = "etch_held_release_job_id";

    /// <summary>DIRTYFIX6D: host side: the params JSON with <see cref="JobIdParam"/> set (unchanged without an id or
    /// when the params are not a JSON object).</summary>
    public static string WithJobId(string parametersJson, string? jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId) || System.Text.Json.Nodes.JsonNode.Parse(parametersJson) is not System.Text.Json.Nodes.JsonObject obj)
            return parametersJson;
        obj[JobIdParam] = jobId;
        return obj.ToJsonString();
    }

    /// <summary>DIRTYFIX6D: worker side: (params without <see cref="JobIdParam"/>, the id or null).</summary>
    public static (string Params, string? JobId) SplitJobId(string parametersJson)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(parametersJson) is not System.Text.Json.Nodes.JsonObject obj || !obj.ContainsKey(JobIdParam))
            return (parametersJson, null);
        var id = obj[JobIdParam] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
        obj.Remove(JobIdParam);
        return (obj.ToJsonString(), id);
    }

    // One process-wide lock for every copy of this class (a per-type lock object would be one per load context).
    private const string MutexName = "Local\\Etch.HeldReleaseLedger";
    private readonly bool _fileBacked;
    private readonly object _gate = new();
    private readonly List<HeldReleaseEntry> _entries = new();

    public HeldReleaseLedger() : this(false) { }

    public HeldReleaseLedger(bool fileBacked) => _fileBacked = fileBacked;

    /// <summary>The ledger file of a project (or, with no project, of the sheet's folder).</summary>
    public static string LedgerFile(string projectOrSheetPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectOrSheetPath)) ?? ".", FolderName, FileName);

    /// <summary>The existing ledger files a scope names: for every path, its folder and each ancestor folder that holds
    /// a ledger file (a sheet below its project folder finds the project's file).</summary>
    public static IReadOnlyList<string> ScopeFiles(IEnumerable<string?> scope)
    {
        var files = new List<string>();
        foreach (var item in scope)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;
            string? folder;
            try { folder = Path.GetDirectoryName(Path.GetFullPath(item)); }
            catch (Exception) { continue; }
            for (; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            {
                var file = Path.Combine(folder, FolderName, FileName);
                if (File.Exists(file) && !files.Contains(file, StringComparer.OrdinalIgnoreCase))
                    files.Add(file);
            }
        }
        return files;
    }

    /// <summary>In-memory: every entry. File-backed: none (a file ledger is only read through a scope).</summary>
    public IReadOnlyList<HeldReleaseEntry> Entries => _fileBacked ? [] : Locked(() => _entries.ToArray());

    /// <summary>Every entry in the scope's ledger files (in-memory: every entry), one per sheet path.</summary>
    public IReadOnlyList<HeldReleaseEntry> EntriesIn(IEnumerable<string?> scope)
    {
        if (!_fileBacked)
            return Entries;
        return Locked(() =>
        {
            var all = new List<HeldReleaseEntry>();
            foreach (var file in ScopeFiles(scope))
                foreach (var entry in ReadFile(file))
                    if (!all.Any(item => LifecycleRecovery.SamePath(item.SheetPath, entry.SheetPath)))
                        all.Add(entry);
            return all.ToArray();
        });
    }

    /// <summary>Records the entry. File-backed: returns the full path of the ledger file written (the project's folder,
    /// else the sheet's) and (DIRTYFIX6E, DIRTYFIXLIVE9: a pending entry with no file) reads it back: a file that does
    /// not hold the entry afterwards throws IOException "HELD_RELEASE_LEDGER_WRITE_FAILED". In-memory: null.</summary>
    public string? Record(HeldReleaseEntry entry)
    {
        entry = entry with { Time = entry.Time ?? DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture) };
        return Locked<string?>(() =>
        {
            if (!_fileBacked)
            {
                _entries.RemoveAll(item => LifecycleRecovery.SamePath(item.SheetPath, entry.SheetPath));
                _entries.Add(entry);
                return null;
            }
            var file = Path.GetFullPath(LedgerFile(entry.Project ?? entry.SheetPath));
            var entries = ReadFile(file);
            entries.RemoveAll(item => LifecycleRecovery.SamePath(item.SheetPath, entry.SheetPath));
            entries.Add(entry);
            WriteFile(file, entries);
            if (!ReadFile(file).Any(item => LifecycleRecovery.SamePath(item.SheetPath, entry.SheetPath) && string.Equals(item.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("HELD_RELEASE_LEDGER_WRITE_FAILED: " + file);
            return file;
        });
    }

    public HeldReleaseEntry? Find(string path, IEnumerable<string?>? scope = null) =>
        EntriesIn([path, .. scope ?? []]).FirstOrDefault(item => LifecycleRecovery.SamePath(item.SheetPath, path));

    /// <summary>Removes the entry for <paramref name="path"/> (after a completed release, or when the sheet is no longer
    /// modified so the entry could only ever discard later operator edits) from every ledger file of the path and the
    /// scope. True = an entry was removed.</summary>
    public bool Remove(string path, IEnumerable<string?>? scope = null) => Locked(() =>
    {
        if (!_fileBacked)
            return _entries.RemoveAll(item => LifecycleRecovery.SamePath(item.SheetPath, path)) > 0;
        var removed = false;
        foreach (var file in ScopeFiles([path, .. scope ?? []]))
        {
            var entries = ReadFile(file);
            if (entries.RemoveAll(item => LifecycleRecovery.SamePath(item.SheetPath, path)) == 0)
                continue;
            WriteFile(file, entries);
            removed = true;
        }
        return removed;
    });

    private T Locked<T>(Func<T> body)
    {
        lock (_gate)
        {
            if (!_fileBacked)
                return body();
            using var mutex = new Mutex(false, MutexName);
            var owned = false;
            try
            {
                try { owned = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
                catch (AbandonedMutexException) { owned = true; }
                return body();
            }
            finally
            {
                if (owned)
                    mutex.ReleaseMutex();
            }
        }
    }

    /// <summary>The entries of one ledger file; a missing or unreadable file has none.</summary>
    public static List<HeldReleaseEntry> ReadFile(string file)
    {
        var entries = new List<HeldReleaseEntry>();
        try
        {
            if (!File.Exists(file))
                return entries;
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            if (!document.RootElement.TryGetProperty("entries", out var list) || list.ValueKind != System.Text.Json.JsonValueKind.Array)
                return entries;
            foreach (var item in list.EnumerateArray())
            {
                string? Text(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
                if (Text("path") is { Length: > 0 } path && Text("sha256") is { Length: > 0 } sha)
                    entries.Add(new HeldReleaseEntry(path, sha.ToLowerInvariant(), Text("job_id") ?? "unknown", Text("project"), Text("time")));
            }
        }
        catch (Exception) { }
        return entries;
    }

    /// <summary>Writes the entries atomically (temp file in the same folder, then rename over the ledger file); no
    /// entries left: the file is deleted.</summary>
    private static void WriteFile(string file, List<HeldReleaseEntry> entries)
    {
        if (entries.Count == 0)
        {
            if (File.Exists(file))
                File.Delete(file);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = File.Create(temp))
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteStartArray("entries");
            foreach (var entry in entries)
            {
                writer.WriteStartObject();
                writer.WriteString("path", Path.GetFullPath(entry.SheetPath));
                writer.WriteString("sha256", entry.Sha256.ToLowerInvariant());
                writer.WriteString("job_id", entry.JobId);
                writer.WriteString("project", entry.Project);
                writer.WriteString("time", entry.Time);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        File.Move(temp, file, overwrite: true);
    }
}
