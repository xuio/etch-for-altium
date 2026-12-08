using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>A canonicalisation refusal; the plugin turns it into an ApiException with the same code.</summary>
internal sealed class LibraryIrCanonicalException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

/// <summary>Content-hash bases of library documents, shared by library.schema.plan/apply and their Mac test tool.
/// Library bundles and library state are provider documents: library.refresh and the state actions stamp them with
/// the provider canonical hash (ProviderDocuments), which by design leaves out model_path, native_path, raw_sha256,
/// model_checksum, model_asset_sha256 and unique_id (also nested) and the order of resources (sorted by address).
/// Component, symbol and release IR use the library IR canonical form below (keys sorted, id-keyed arrays sorted,
/// integral numbers only).</summary>
internal static class LibraryIrCanonical
{
    internal const string BundleSchema = "org.etch.library-bundle";
    internal const string StateSchema = "org.etch.library-state";
    internal static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = false, WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = false, WriteIndented = true };

    internal static bool ProviderHashed(JsonObject value) =>
        value["schema"] is JsonValue schema && schema.TryGetValue<string>(out var name) && name is BundleSchema or StateSchema;

    /// <summary>The document with its content_hash recomputed on its own basis, serialized as written.</summary>
    internal static string Document(JsonObject source)
    {
        var value = source.DeepClone().AsObject();
        value.Remove("content_hash");
        if (ProviderHashed(value))
        {
            value["content_hash"] = ProviderDocuments.QualifiedHash(value);
            return value.ToJsonString(Indented) + "\n";
        }
        var normalized = Node(value, null, true).AsObject();
        var hash = "sha256:" + HashBytes(Encoding.UTF8.GetBytes(normalized.ToJsonString(Compact) + "\n"));
        normalized["content_hash"] = hash;
        var final = Node(normalized, null, false);
        return final.ToJsonString(Indented) + "\n";
    }

    /// <summary>(supplied, expected) when a supplied content_hash does not match the document's basis, else null.</summary>
    internal static (string Supplied, string Expected)? StaleHash(JsonObject value)
    {
        if (value["content_hash"] is not JsonValue suppliedValue)
            return null;
        var supplied = suppliedValue.GetValue<string>();
        var expected = JsonNode.Parse(Document(value))!["content_hash"]!.GetValue<string>();
        return string.Equals(supplied, expected, StringComparison.Ordinal) ? null : (supplied, expected);
    }

    internal static JsonNode Node(JsonNode node, string? parent, bool root)
    {
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var pair in obj.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (root && pair.Key == "content_hash")
                    continue;
                result[pair.Key] = pair.Value is null ? null : Node(pair.Value, pair.Key, false);
            }
            return result;
        }
        if (node is JsonArray array)
        {
            var items = array.Select(item => item is null ? null : Node(item, parent, false)).ToList();
            if (parent is "parts" or "pins" or "graphics" or "footprints" or "components" or "sourcing" && items.All(item => item is JsonObject))
                items = items.OrderBy(item => item!["id"]?.GetValue<string>() ?? item["name"]?.GetValue<string>() ?? "", StringComparer.Ordinal).ToList();
            return new JsonArray(items.Select(item => item?.DeepClone()).ToArray());
        }
        if (node is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.Number)
        {
            if (scalar.TryGetValue<long>(out var nativeInteger))
                return JsonValue.Create(nativeInteger)!;
            if (!scalar.TryGetValue<JsonElement>(out var element))
                throw new LibraryIrCanonicalException("INVALID_LIBRARY_NUMBER", "Library IR number cannot be represented losslessly.");
            if (element.TryGetInt64(out var integer))
                return JsonValue.Create(integer)!;
            if (element.TryGetDouble(out var number) && double.IsFinite(number) && number == Math.Truncate(number) && number >= long.MinValue && number <= long.MaxValue)
                return JsonValue.Create((long)number)!;
            throw new LibraryIrCanonicalException("NON_INTEGRAL_LIBRARY_NUMBER", "Library IR permits only integral JSON numbers.");
        }
        return node.DeepClone();
    }

    internal static string HashBytes(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
}
