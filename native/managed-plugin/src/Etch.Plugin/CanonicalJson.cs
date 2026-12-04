using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

internal static class CanonicalJson
{
    internal static JsonElement Element(object value) => Canonical(JsonSerializer.SerializeToElement(value, JsonOptions.Default));
    internal static string Hash(object value) => Hash(Element(value));
    internal static string Hash(JsonElement value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Canonical(value), JsonOptions.Default)))).ToLowerInvariant();

    internal static JsonElement Canonical(JsonElement value)
    {
        JsonNode? Walk(JsonElement item) => item.ValueKind switch
        {
            JsonValueKind.Object => new JsonObject(item.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => KeyValuePair.Create<string, JsonNode?>(p.Name, Walk(p.Value)))),
            JsonValueKind.Array => new JsonArray(item.EnumerateArray().Select(Walk).ToArray()),
            JsonValueKind.String => JsonValue.Create(item.GetString()),
            JsonValueKind.Number => JsonNode.Parse(item.GetRawText()),
            JsonValueKind.True => JsonValue.Create(true),
            JsonValueKind.False => JsonValue.Create(false),
            _ => null
        };
        return JsonSerializer.SerializeToElement(Walk(value), JsonOptions.Default);
    }
}
