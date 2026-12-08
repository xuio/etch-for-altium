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

    /// <summary>True when the preflight finding refuses this action; false for the recovery actions on stale documents.</summary>
    public static bool Blocks(string finding, string action) =>
        !(finding == StaleFinding && Actions.Contains(action, StringComparer.Ordinal));
}
