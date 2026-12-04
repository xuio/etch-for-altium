using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// DORMANT. Per-component observed IR keyed by storage name + subtree
/// hash + codec. Production observe no longer consults this cache.
/// </summary>
public static class ComponentIrCache
{
    public const string Version = "v1";

    public sealed class Entry
    {
        public required string Name
        {
            get; init;
        }
        public required string Kind
        {
            get; init;
        }
        public required string Address
        {
            get; init;
        }
        public required string SubtreeHash
        {
            get; init;
        }
        public required string Codec
        {
            get; init;
        }
        public required JsonObject Resource
        {
            get; init;
        }
        public JsonArray Assets { get; init; } = [];
        public JsonArray Blockers { get; init; } = [];
    }

    public static string DirectoryFor(string assetDirectory, string kind) =>
        Path.Combine(assetDirectory, ".provider-cache", "component-ir", Version, kind);

    public static Entry? TryGet(string assetDirectory, string kind, string name, string subtreeHash, string codec)
    {
        var path = PathFor(assetDirectory, kind, name, subtreeHash);
        if (!File.Exists(path))
            return null;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
            if (root is null)
                return null;
            if (root["codec"]?.GetValue<string>() != codec)
                return null;
            if (!string.Equals(root["name"]?.GetValue<string>(), name, StringComparison.Ordinal))
                return null;
            if (!string.Equals(root["kind"]?.GetValue<string>(), kind, StringComparison.Ordinal))
                return null;
            if (!string.Equals(root["subtree_hash"]?.GetValue<string>(), subtreeHash, StringComparison.OrdinalIgnoreCase))
                return null;
            if (root["resource"] is not JsonObject resource)
                return null;
            return new Entry
            {
                Name = name,
                Kind = kind,
                Address = root["address"]?.GetValue<string>() ?? resource["address"]?.GetValue<string>() ?? "",
                SubtreeHash = subtreeHash.ToLowerInvariant(),
                Codec = codec,
                Resource = resource.DeepClone().AsObject(),
                Assets = (root["assets"] as JsonArray)?.DeepClone().AsArray() ?? [],
                Blockers = (root["blockers"] as JsonArray)?.DeepClone().AsArray() ?? []
            };
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
        {
            return null;
        }
    }

    public static void Put(string assetDirectory, Entry entry)
    {
        var path = PathFor(assetDirectory, entry.Kind, entry.Name, entry.SubtreeHash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var payload = new JsonObject
        {
            ["name"] = entry.Name,
            ["kind"] = entry.Kind,
            ["address"] = entry.Address,
            ["subtree_hash"] = entry.SubtreeHash.ToLowerInvariant(),
            ["codec"] = entry.Codec,
            ["resource"] = entry.Resource.DeepClone(),
            ["assets"] = entry.Assets.DeepClone(),
            ["blockers"] = entry.Blockers.DeepClone()
        };
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, payload.ToJsonString(), new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }

    private static string PathFor(string assetDirectory, string kind, string name, string subtreeHash)
    {
        var hex = Convert.ToHexString(Encoding.UTF8.GetBytes(name)).ToLowerInvariant();
        return Path.Combine(DirectoryFor(assetDirectory, kind), hex, subtreeHash.ToLowerInvariant() + ".json");
    }
}
