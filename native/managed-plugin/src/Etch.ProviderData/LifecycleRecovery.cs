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
}
