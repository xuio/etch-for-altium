namespace Etch.ProviderData;

/// <summary>
/// HARNESS-STALE-PREVENT: Altium keeps a document in its open-document list after its file is deleted from disk, and the
/// next OpenNewDocument in that session throws "same key" (409 ALTIUM_DOCUMENT_LIST_STALE) for every create, not only for
/// that path (live par5: a deleted B.WirDoc failed creates of B and C). These rules let etch refuse before the native call
/// and never delete a file Altium still lists. Windows path semantics on every host.
/// </summary>
public static class StaleDocumentCore
{
    private static readonly string[] HarnessExtensions = [".WirDoc", ".LdrDoc"];

    public static bool SamePath(string a, string b) =>
        string.Equals(Key(a), Key(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Listed file-backed documents whose file is gone and that poison a native create of <paramref name="target"/>:
    /// the target itself or any harness document (the only kind proven to poison).</summary>
    public static string[] ListedButMissing(IEnumerable<string?> listed, string target, Func<string, bool> exists) =>
        listed.OfType<string>()
            .Where(path => IsFileBacked(path) && (SamePath(path, target) || HarnessExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))))
            .Where(path => !exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static bool IsListed(IEnumerable<string?> listed, string path) =>
        listed.OfType<string>().Any(candidate => SamePath(candidate, path));

    private static string Key(string path) => path.Replace('/', '\\').TrimEnd('\\');

    private static bool IsFileBacked(string path)
    {
        var key = Key(path);
        return key.Length >= 3 && key[1] == ':' && key[2] == '\\' || key.StartsWith("\\\\", StringComparison.Ordinal);
    }
}
