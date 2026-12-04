using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Etch.ProviderData;

/// <summary>
/// Durable raw-compressed-STEP-hash → semantic identity. Deleting this
/// cache costs only time. Fail closed: missing, corrupt, or unverifiable
/// entries are misses.
/// </summary>
public static class RawStepByteCache
{
    public const string Version = "v1";

    public sealed record Entry(string RawSha256, string SemanticSha256, string AssetSha256, string AssetName);

    public static string DirectoryFor(string assetDirectory) =>
        Path.Combine(assetDirectory, ".provider-cache", "step-raw-bytes", Version);

    public static Entry? TryGet(string assetDirectory, string rawSha256, bool requireAsset = true)
    {
        if (!IsSha256(rawSha256))
            return null;
        var path = Path.Combine(DirectoryFor(assetDirectory), rawSha256 + ".json");
        if (!File.Exists(path))
            return null;
        try
        {
            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(path, Encoding.UTF8));
            if (entry is null || !IsSha256(entry.RawSha256) || !IsSha256(entry.SemanticSha256) || !IsSha256(entry.AssetSha256))
                return null;
            if (!string.Equals(entry.RawSha256, rawSha256, StringComparison.OrdinalIgnoreCase))
                return null;
            if (!string.Equals(entry.AssetName, entry.SemanticSha256 + ".step", StringComparison.OrdinalIgnoreCase))
                return null;
            if (requireAsset)
            {
                var asset = Path.Combine(assetDirectory, entry.AssetName);
                if (!File.Exists(asset))
                    return null;
                var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(asset))).ToLowerInvariant();
                if (!string.Equals(actual, entry.AssetSha256, StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            return entry;
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    public static void Put(string assetDirectory, string rawSha256, string semanticSha256, string assetPath)
    {
        if (!IsSha256(rawSha256) || !IsSha256(semanticSha256) || !File.Exists(assetPath))
            throw new InvalidDataException("Raw STEP cache put requires SHA-256 keys and an existing asset.");
        var assetSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assetPath))).ToLowerInvariant();
        var assetName = semanticSha256 + ".step";
        var stable = Path.Combine(assetDirectory, assetName);
        if (!string.Equals(Path.GetFullPath(assetPath), Path.GetFullPath(stable), StringComparison.OrdinalIgnoreCase))
            File.Copy(assetPath, stable, true);
        var directory = DirectoryFor(assetDirectory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, rawSha256.ToLowerInvariant() + ".json");
        var payload = JsonSerializer.Serialize(new Entry(rawSha256.ToLowerInvariant(), semanticSha256.ToLowerInvariant(), assetSha, assetName));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, payload, new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(character => char.IsAsciiHexDigit(character));
}
