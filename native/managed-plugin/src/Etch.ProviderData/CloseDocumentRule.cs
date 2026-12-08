namespace Etch.ProviderData;

/// <summary>workspace.close_documents: what happens to one open document.</summary>
public static class CloseDocumentRule
{
    /// <summary>"close", "skip-modified" (unsaved edits, no force_modified) or "skip-stale-modified" (unsaved edits and
    /// the file is gone from disk: closing would lose the edits for good, so force_modified does not apply).</summary>
    public static string Decide(bool stale, bool modified, bool forceModified) =>
        !modified ? "close" : stale ? "skip-stale-modified" : forceModified ? "close" : "skip-modified";
}
