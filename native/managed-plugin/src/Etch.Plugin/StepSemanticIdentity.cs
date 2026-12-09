using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.IO;

namespace Etch.Plugin;

/// <summary>Shared semantic identity for native STEP export and import.</summary>
internal static class StepSemanticIdentity
{
    internal static string HashFile(string path) => Hash(File.ReadAllText(path, Encoding.UTF8));

    /// <summary>
    /// True when <paramref name="expected"/> is the current semantic identity of
    /// the file, or its identity under the v1 normalizer (bundles pulled before
    /// the writer product counter was normalized stay valid).
    /// </summary>
    internal static bool Matches(string path, string expected, string? cacheRoot = null)
    {
        var want = NormalizeSha(expected);
        if (want is null)
            return false;
        var current = cacheRoot is null ? HashFile(path) : HashFileCached(path, cacheRoot);
        if (current == want)
            return true;
        return Hash(File.ReadAllText(path, Encoding.UTF8), legacy: true) == want;
    }

    /// <summary>
    /// Return the semantic identity of a STEP payload using a persistent,
    /// content-addressed cache.  The cache key is the raw payload SHA-256, so
    /// unchanged bytes are never parsed/normalized again.  There is
    /// deliberately no clock-based expiry; changing the normalizer requires a
    /// new cache version directory.
    /// </summary>
    internal static string HashFileCached(string path, string cacheRoot, string? rawSha256 = null)
    {
        var raw = NormalizeSha(rawSha256);
        if (raw is null)
            raw = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        var directory = Path.Combine(cacheRoot, "step-semantic", "v2");
        var cachePath = Path.Combine(directory, raw + ".sha256");
        if (File.Exists(cachePath))
        {
            var cached = File.ReadAllText(cachePath, Encoding.UTF8).Trim();
            if (IsSha256(cached))
                return cached;
        }
        var semantic = HashFile(path);
        Directory.CreateDirectory(directory);
        var temporary = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, semantic + "\n", new UTF8Encoding(false));
        File.Move(temporary, cachePath, true);
        return semantic;
    }

    internal static string Hash(string payload) => Hash(payload, legacy: false);

    private static string Hash(string payload, bool legacy)
    {
        var text = payload.Replace("\r\n", "\n", StringComparison.Ordinal);
        text = Regex.Replace(text, "(FILE_NAME\\s*\\(\\s*'[^']*'\\s*,\\s*)'[^']*'", "$1'<timestamp>'", RegexOptions.CultureInvariant);
        text = Regex.Replace(text, "(NEXT_ASSEMBLY_USAGE_OCCURRENCE\\s*\\(\\s*)'[^']*'", "$1'<occurrence>'", RegexOptions.CultureInvariant);
        // v2: the Open CASCADE writer names its assembly product
        // 'Open CASCADE STEP translator <version> <n>' where <n> is a
        // per-process counter, so every export of an unchanged model differed.
        if (!legacy)
            text = Regex.Replace(text, "'(Open CASCADE STEP translator [0-9.]+) [0-9]+'", "'$1 <n>'", RegexOptions.CultureInvariant);
        var presentation = text.IndexOf("MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION", StringComparison.Ordinal);
        if (presentation >= 0)
            text = text[..presentation];
        // STEP whitespace outside quoted strings is insignificant. Open
        // CASCADE reflows long entities across exports, so remove it while
        // preserving strings and doubled-apostrophe escapes exactly.
        var canonical = new StringBuilder(text.Length);
        var quoted = false;
        for (var index = 0; index < text.Length; index++)
        {
            var value = text[index];
            if (quoted)
            {
                canonical.Append(value);
                if (value == '\'' && index + 1 < text.Length && text[index + 1] == '\'')
                {
                    canonical.Append(text[++index]);
                    continue;
                }
                if (value == '\'')
                    quoted = false;
            }
            else if (value == '\'')
            {
                quoted = true;
                canonical.Append(value);
            }
            else if (!char.IsWhiteSpace(value))
                canonical.Append(value);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))).ToLowerInvariant();
    }

    private static string? NormalizeSha(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var normalized = value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value;
        normalized = normalized.Trim().ToLowerInvariant();
        return IsSha256(normalized) ? normalized : null;
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(character => (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f'));
}
