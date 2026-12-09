using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>
/// Altium-free file hashing for the BOM actions. One rule: a field named <c>sha256</c> (or <c>*_sha256</c>) that
/// describes a file is the SHA-256 of that file's bytes, so bom.export's <c>sha256</c> and bom.diff's
/// <c>before_sha256</c>/<c>after_sha256</c> agree for the same file. A hash of the canonical content is named
/// <c>content_sha256</c> (or <c>*_content_sha256</c>).
/// </summary>
internal static class BomFileHash
{
    internal static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>Reads a JSON BOM once: the parsed root and the SHA-256 of exactly the bytes that were parsed.</summary>
    internal static (JsonElement Root, string FileSha256) LoadJson(string path)
    {
        var bytes = File.ReadAllBytes(path);
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        using var document = JsonDocument.Parse(reader.ReadToEnd());
        return (document.RootElement.Clone(), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }
}
