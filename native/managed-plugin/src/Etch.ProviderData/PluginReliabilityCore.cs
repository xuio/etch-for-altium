using System.Security.Cryptography;

namespace Etch.ProviderData;

/// <summary>SHA-256 of a file's raw bytes: the one implementation behind every plugin <c>HashFile</c> that hashes bytes.
/// <see cref="Hex"/> is bare lower-case hex; <see cref="Prefixed"/> adds "sha256:". The two formats are different
/// receipt fields on purpose; callers keep whichever their receipts, pins and golden data already use.</summary>
public static class FileSha256
{
    public static string Hex(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static string Prefixed(string path) => "sha256:" + Hex(path);

    /// <summary>An expected hash a caller sends back, in either printed form (bare hex or "sha256:" + hex, any case),
    /// as bare lower-case hex: the one normalization behind every hash-bound check that accepts both forms.</summary>
    public static string Bare(string value)
    {
        var text = value.Trim();
        return (text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? text[7..] : text).ToLowerInvariant();
    }

    /// <summary>True when <paramref name="expected"/> (either printed form) names the same SHA-256 as <paramref name="actual"/>.</summary>
    public static bool Matches(string? expected, string? actual) =>
        expected is not null && actual is not null && Bare(expected).Length == 64 && Bare(expected) == Bare(actual);
}

/// <summary>SDK-free rules behind the plugin reliability fixes, so ProviderDataCli tests can check them.</summary>
public static class PluginReliabilityCore
{
    /// <summary>Library apply readback falls back to one full native observe when the incremental readback fails. It must
    /// not do that for a refusal (unsaved changes) or for a lifecycle memory ceiling: a full observe needs more memory than
    /// the incremental pass it replaces, so a MEMORY_BUDGET_* error propagates.</summary>
    public static bool ApplyReadbackFallsBack(string? apiErrorCode) =>
        apiErrorCode is not "UNSAVED_DOCUMENT_CHANGES" && !(apiErrorCode?.StartsWith("MEMORY_BUDGET", StringComparison.Ordinal) ?? false);

    /// <summary>An OutJob BOM template path as Altium resolves it: rooted paths stay, relative ones are relative to the
    /// project folder; null when the OutJob names no template.</summary>
    public static string? ResolveBomTemplate(string projectPath, string? template) =>
        string.IsNullOrWhiteSpace(template) ? null
        : Path.IsPathRooted(template) ? template
        : Path.Combine(Path.GetDirectoryName(projectPath) ?? "", template);

    /// <summary>A net's own track+arc length is only reported when every copper primitive on the net could be read: a
    /// skipped primitive would make the sum silently short.</summary>
    public static (double? Mm, string? Reason) TrackLength(double summedMm, int unreadable) =>
        unreadable > 0
            ? (null, $"unreadable-primitives: {unreadable} copper primitive(s) on this net could not be read, so a sum would undercount")
            : (Math.Round(summedMm, 6), null);
}

/// <summary>Writes a diagnostic text file atomically: a new temp file in the same folder (CreateNew, so it never opens
/// an existing file or link), then a move over the target. Refuses (returns false, writes nothing) when the folder or the
/// target is a link (reparse point), the same no-follow rule as the elevated scripts. Never throws for I/O.</summary>
public static class AtomicDiagnosticFile
{
    public static bool Write(string folder, string fileName, string content)
    {
        if (fileName.IndexOfAny(['/', '\\']) >= 0 || fileName is "" or "." or "..")
            throw new ArgumentException("Diagnostic file name must be a single path segment.", nameof(fileName));
        var temporary = Path.Combine(folder, "." + fileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(folder);
            var target = Path.Combine(folder, fileName);
            if (IsLink(folder) || IsLink(target))
                return false;
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                writer.Write(content);
            if (IsLink(target))
                return false;
            File.Move(temporary, target, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // GetAttributes does not follow a link, so a dangling link counts too.
    private static bool IsLink(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }
}
