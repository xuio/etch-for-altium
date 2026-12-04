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
        var directory = Path.Combine(cacheRoot, "step-semantic", "v1");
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

    internal static string Hash(string payload)
    {
        var text = payload.Replace("\r\n", "\n", StringComparison.Ordinal);
        text = Regex.Replace(text, "(FILE_NAME\\s*\\(\\s*'[^']*'\\s*,\\s*)'[^']*'", "$1'<timestamp>'", RegexOptions.CultureInvariant);
        text = Regex.Replace(text, "(NEXT_ASSEMBLY_USAGE_OCCURRENCE\\s*\\(\\s*)'[^']*'", "$1'<occurrence>'", RegexOptions.CultureInvariant);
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
