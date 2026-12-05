using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Lossless IR schema-namespace rewrite: the pre-rename IR prefix (LegacyNames, monorepo builds only) → org.etch.*.
/// Registered as the M9 namespace step. Only the schema identity string changes.
/// </summary>
public static class IrNamespace
{
    public static readonly string? LegacyPrefix = LegacyNames.IrNamespacePrefix;
    public const string CurrentPrefix = "org.etch.";
    /// <summary>Persisted step id; a public build has no legacy namespace and uses a neutral id.</summary>
    public static readonly string StepId = LegacyNames.IrNamespaceStepId ?? "ir-namespace-legacy-to-org.etch";
    public const string FromVersion = "*";
    public const string ToVersion = "*";

    public static bool IsLegacy(string? schema) =>
        schema is not null && LegacyPrefix is not null && schema.StartsWith(LegacyPrefix, StringComparison.Ordinal);

    public static bool IsCurrent(string? schema) =>
        schema is not null && schema.StartsWith(CurrentPrefix, StringComparison.Ordinal);

    public static string RewriteId(string schema)
    {
        if (IsCurrent(schema))
            return schema;
        if (!IsLegacy(schema))
            throw new InvalidDataException($"Unsupported IR schema namespace: {schema}");
        return CurrentPrefix + schema[LegacyPrefix!.Length..];
    }

    public static bool Matches(string? actual, string expectedCurrent)
    {
        if (actual is null)
            return false;
        return actual == expectedCurrent || (IsLegacy(actual) && RewriteId(actual) == expectedCurrent);
    }

    /// <summary>The refusal of a document whose "schema" or "version" etch does not read (for example a bundle written
    /// under a schema name etch does not know). The message names the value found and the expected org.etch. form;
    /// the details repeat both with a hint. Only the caller's own value is echoed.</summary>
    public static (string Message, JsonObject Details) Unsupported(string path, JsonNode? schema, JsonNode? version,
                                                                   string expectedSchema, string expectedVersion)
    {
        var found = Text(schema);
        var foundVersion = Text(version);
        var message = $"{path}: schema {Shown(schema)} version {Shown(version)} is not one this etch reads; " +
                      $"expected \"{expectedSchema}\" version \"{expectedVersion}\".";
        var hint = found is not null && !IsCurrent(found)
            ? $"If the file came from another or older etch build, set its \"schema\" to \"{expectedSchema}\" " +
              "(only the prefix before the document name changes; the content stays), then run the command again: " +
              "etch restamps content_hash for local files. Otherwise export the file again with this etch."
            : $"Export the file again with this etch (it writes \"{expectedSchema}\" version \"{expectedVersion}\").";
        return (message, new JsonObject
        {
            ["path"] = path,
            ["schema"] = found,
            ["version"] = foundVersion,
            ["expected_schema"] = expectedSchema,
            ["expected_version"] = expectedVersion,
            ["hint"] = hint
        });
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString();

    /// <summary>A string in quotes, any other JSON value as JSON, an absent one as "(missing)".</summary>
    private static string Shown(JsonNode? node) =>
        node is null ? "(missing)" : node is JsonValue value && value.TryGetValue<string>(out var text) ? "\"" + text + "\"" : node.ToJsonString();

    public static int Rewrite(JsonNode? node)
    {
        var count = 0;
        switch (node)
        {
            case JsonObject obj:
                if (obj["schema"] is JsonValue schemaValue && schemaValue.TryGetValue<string>(out var schema) && IsLegacy(schema))
                {
                    obj["schema"] = RewriteId(schema);
                    count++;
                }
                foreach (var pair in obj)
                    count += Rewrite(pair.Value);
                break;
            case JsonArray array:
                foreach (var item in array)
                    count += Rewrite(item);
                break;
        }
        return count;
    }

    public static JsonObject RewriteClone(JsonObject source, out int rewrites)
    {
        var clone = source.DeepClone().AsObject();
        rewrites = Rewrite(clone);
        return clone;
    }
}
