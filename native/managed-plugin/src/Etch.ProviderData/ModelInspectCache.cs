using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Native-file-hash → slim model-index (transforms + semantic STEP ids).
/// GetModel/SaveModelToFile inflate a process-lifetime 3D heap that
/// DestroyPCBLibrary and StopServer("PCB") do not return. A keep-warm
/// observe must replay this index when the PcbLib bytes are unchanged.
/// </summary>
public static class ModelInspectCache
{
    public const string Version = "v1";

    public static string DirectoryFor(string assetDirectory) =>
        Path.Combine(assetDirectory, ".provider-cache", "model-inspect", Version);

    public static JsonObject? TryGet(string assetDirectory, string nativeSha256, string codec, out int modelCount, out long bytesHashed)
    {
        modelCount = 0;
        bytesHashed = 0;
        if (!IsSha256(nativeSha256))
            return null;
        var path = Path.Combine(DirectoryFor(assetDirectory), nativeSha256.ToLowerInvariant() + ".json");
        if (!File.Exists(path))
            return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            if (root is null)
                return null;
            if (!string.Equals(root["native_sha256"]?.GetValue<string>(), nativeSha256, StringComparison.OrdinalIgnoreCase))
                return null;
            if (root["codec"]?.GetValue<string>() != codec)
                return null;
            if (root["components"] is not JsonObject components)
                return null;
            modelCount = root["model_count"]?.GetValue<int>() ?? 0;
            bytesHashed = root["bytes_hashed"]?.GetValue<long>() ?? 0;
            return components.DeepClone().AsObject();
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    public static void Put(string assetDirectory, string nativeSha256, string codec, JsonObject components, int modelCount, long bytesHashed)
    {
        if (!IsSha256(nativeSha256))
            throw new InvalidDataException("model-inspect cache requires a SHA-256 native hash.");
        var directory = DirectoryFor(assetDirectory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, nativeSha256.ToLowerInvariant() + ".json");
        var payload = new JsonObject
        {
            ["native_sha256"] = nativeSha256.ToLowerInvariant(),
            ["codec"] = codec,
            ["model_count"] = modelCount,
            ["bytes_hashed"] = bytesHashed,
            ["components"] = components.DeepClone()
        };
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, payload.ToJsonString(), new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    private static bool IsSha256(string value) =>
        value.Length == 64 && value.All(character => char.IsAsciiHexDigit(character));
}
