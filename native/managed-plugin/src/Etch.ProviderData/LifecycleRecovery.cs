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
/// the sheet still modified: the sheet path, the restored file's sha256, the rollback job id and the project.</summary>
public sealed record HeldReleaseEntry(string SheetPath, string Sha256, string JobId, string? Project);

/// <summary>DIRTYFIX6: the pending-release ledger. Lives with the worker state (this process), so it survives within
/// the instance session and is cleared on instance restart. Keyed by full path; a newer entry replaces an older one.</summary>
public sealed class HeldReleaseLedger
{
    public static HeldReleaseLedger Shared { get; } = new();

    /// <summary>The id of the job running on the calling thread (the rollback job an entry records). Set by the
    /// plugin's DocumentLifecycleSession; the Worker links the rollback code without that session ("unknown").</summary>
    public static Func<string?> CurrentJobId { get; set; } = () => null;

    private readonly object _gate = new();
    private readonly List<HeldReleaseEntry> _entries = new();

    public IReadOnlyList<HeldReleaseEntry> Entries
    {
        get { lock (_gate) return _entries.ToArray(); }
    }

    public void Record(HeldReleaseEntry entry)
    {
        lock (_gate)
        {
            _entries.RemoveAll(item => LifecycleRecovery.SamePath(item.SheetPath, entry.SheetPath));
            _entries.Add(entry);
        }
    }

    public HeldReleaseEntry? Find(string path)
    {
        lock (_gate) return _entries.FirstOrDefault(item => LifecycleRecovery.SamePath(item.SheetPath, path));
    }

    /// <summary>Removes the entry for <paramref name="path"/> (after a completed release, or when the sheet is no longer
    /// modified so the entry could only ever discard later operator edits). True = an entry was removed.</summary>
    public bool Remove(string path)
    {
        lock (_gate) return _entries.RemoveAll(item => LifecycleRecovery.SamePath(item.SheetPath, path)) > 0;
    }
}
