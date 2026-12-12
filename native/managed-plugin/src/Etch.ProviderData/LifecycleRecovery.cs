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
    /// nothing is closed and the rollback is not verified; "cycle-project" = close the project, reopen it and the members
    /// that were open, then the reopen probe.</summary>
    public static string HeldReleaseDecision(bool documentOpen, bool projectFound, bool projectModified, IReadOnlyList<bool> membersModified) =>
        documentOpen ? "not-closed-case"
        : !projectFound ? "no-project"
        : projectModified || membersModified.Contains(true) ? "skip-other-modified"
        : "cycle-project";

    /// <summary>DIRTYFIX4B: the hint rollback_diag.held_release carries for a skipped release.</summary>
    public const string HeldReleaseSkipHint = "save, then close_project releases it";

    /// <summary>DIRTYFIX5 (DIRTYFIXLIVE4: DM_CloseProject + DM_OpenProject in one job left the SCH server's sheet held and
    /// modified, so the reopen bound it again; DIRTYPROBE1: a force close alone, project open, does not clear it either,
    /// a force close FOLLOWED BY the project close does): the sheet step of the cycle, in DIRTYPROBE1's order.
    /// <paramref name="heldBeforeClose"/> = the SCH server returns the sheet for the path (GetSchDocumentByPath) with the
    /// project still open; then it is closed as close_documents force_modified does (reload from the restored file,
    /// discard, close; <paramref name="forceCloseFailure"/> = its failure code, null = closed), THEN the project is closed
    /// and the path looked up again (<paramref name="heldAfterClose"/>). Step "force-close" (the sheet was held) or
    /// "project-close"; Failed null only when the server holds no sheet at the path before the reopen:
    /// HELD_SHEET_FORCE_CLOSE_FAILED or HELD_SHEET_STILL_HELD otherwise, and the rollback is then never verified.</summary>
    public static (string Step, string? Failed) HeldSheetRelease(bool heldBeforeClose, string? forceCloseFailure, bool heldAfterClose)
    {
        var step = heldBeforeClose ? "force-close" : "project-close";
        if (heldBeforeClose && forceCloseFailure is not null)
            return (step, "HELD_SHEET_FORCE_CLOSE_FAILED");
        return heldAfterClose ? (step, "HELD_SHEET_STILL_HELD") : (step, null);
    }
}
