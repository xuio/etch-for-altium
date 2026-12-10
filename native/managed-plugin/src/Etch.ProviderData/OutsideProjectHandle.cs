using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Etch;

/// <summary>
/// Opaque handle of a project that lies outside the granted work roots (OUTSIDE-ROOT-NO-CLOSE). workspace.inspect lists
/// such projects only as <c>outside:&lt;n&gt;-&lt;hash&gt;</c>, where the hash is an HMAC-SHA256 of the case-folded full path
/// under a per-process random salt (first 16 hex digits): the handle names no path or file name, cannot be checked
/// against a guessed path from outside the process, and expires with the worker. workspace.close_project resolves the
/// hash part only, so the ordinal may shift after another outside project closes.
/// </summary>
public static partial class OutsideProjectHandle
{
    public const string Prefix = "outside:";

    public static string Of(int ordinal, string path, byte[] salt) => $"{Prefix}{ordinal}-{Hash(path, salt)}";

    public static string Hash(string path, byte[] salt)
    {
        var payload = Encoding.UTF8.GetBytes((path ?? "").Trim().ToUpperInvariant());
        return Convert.ToHexString(HMACSHA256.HashData(salt, payload)).ToLowerInvariant()[..16];
    }

    /// <summary>RECEIPT-OUTSIDE-PATHS: the path a lifecycle receipt (advisory.leases) may name. A document inside the work
    /// roots keeps its path; any other document (an owner file open next to the job, an unsaved or relative one) is
    /// written as <c>outside:&lt;hash&gt;</c> under the caller's per-process salt, never by path or file name.</summary>
    public static string ReceiptPath(string? path, IEnumerable<string>? roots, byte[] salt) =>
        path is not null && EtchPaths.IsInWorkRoot(path, roots) ? path : Prefix + Hash(path ?? "", salt);

    /// <summary>The lifecycle's resource hash of a document (DocumentLifecycle.ResourceHash, which runs in the host): the
    /// file's content SHA-256 when it exists, else the transient-document hash of its kind. The worker reports the
    /// released members of an outside project this way (resource_actuals.released_resource_hashes), never by path.</summary>
    public static string ReleaseHash(string path, string kind)
    {
        if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && File.Exists(path))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("transient-document\n" + kind.ToLowerInvariant()))).ToLowerInvariant();
    }

    /// <summary>The hash part of a well-formed handle, else null (a path or anything else is refused).</summary>
    public static string? TryParse(string? handle)
    {
        var match = handle is null ? null : Shape().Match(handle);
        return match is { Success: true } ? match.Groups[1].Value : null;
    }

    [GeneratedRegex("^outside:[0-9]{1,4}-([0-9a-f]{16})$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
