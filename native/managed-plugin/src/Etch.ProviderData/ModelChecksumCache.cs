using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Object-model model identity (checksum + filename) → content-addressed STEP.
/// Not compound-storage. A miss or missing asset file fails closed to export.
/// </summary>
public static class ModelChecksumCache
{
    public const string Version = "v1";

    public static string DirectoryFor(string assetDirectory) =>
        Path.Combine(assetDirectory, ".provider-cache", "model-checksum", Version);

    public static bool TryGet(string assetDirectory, string checksum, string fileName,
        out string semanticSha256, out string rawSha256)
    {
        semanticSha256 = "";
        rawSha256 = "";
        if (string.IsNullOrWhiteSpace(checksum))
            return false;
        var path = Path.Combine(DirectoryFor(assetDirectory), FileName(checksum, fileName));
        if (!File.Exists(path))
            return false;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            if (root is null)
                return false;
            if (!string.Equals(root["checksum"]?.GetValue<string>(), checksum, StringComparison.Ordinal))
                return false;
            if (!string.Equals(root["file_name"]?.GetValue<string>() ?? "", fileName, StringComparison.Ordinal))
                return false;
            var semantic = root["semantic_sha256"]?.GetValue<string>();
            var raw = root["raw_sha256"]?.GetValue<string>();
            if (!IsSha256(semantic) || !IsSha256(raw))
                return false;
            semanticSha256 = semantic!;
            rawSha256 = raw!;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
        {
            return false;
        }
    }

    public static void Put(string assetDirectory, string checksum, string fileName,
        string semanticSha256, string rawSha256)
    {
        if (string.IsNullOrWhiteSpace(checksum) || !IsSha256(semanticSha256) || !IsSha256(rawSha256))
            return;
        var directory = DirectoryFor(assetDirectory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName(checksum, fileName));
        var payload = new JsonObject
        {
            ["checksum"] = checksum,
            ["file_name"] = fileName,
            ["semantic_sha256"] = semanticSha256.ToLowerInvariant(),
            ["raw_sha256"] = rawSha256.ToLowerInvariant()
        };
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, payload.ToJsonString(), new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    private static string FileName(string checksum, string fileName)
    {
        var key = checksum + "\n" + fileName;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return hash + ".json";
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character => char.IsAsciiHexDigit(character));
}
