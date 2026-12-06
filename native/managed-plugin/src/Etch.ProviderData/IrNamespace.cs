using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// IR schema namespace: etch reads only <c>org.etch.*</c>. The registered namespace migration step keeps its
/// persisted id and rewrites nothing (no other namespace is read).
/// </summary>
public static class IrNamespace
{
    public const string CurrentPrefix = "org.etch.";
    /// <summary>Persisted step id of the namespace migration step.</summary>
    public const string StepId = "ir-namespace-legacy-to-org.etch";
    public const string FromVersion = "*";
    public const string ToVersion = "*";

    public static bool IsCurrent(string? schema) =>
        schema is not null && schema.StartsWith(CurrentPrefix, StringComparison.Ordinal);

    public static string RewriteId(string schema)
    {
        if (IsCurrent(schema))
            return schema;
        throw new InvalidDataException($"Unsupported IR schema namespace: {schema}");
    }

    public static bool Matches(string? actual, string expectedCurrent)
    {
        return actual is not null && actual == expectedCurrent;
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

    /// <summary>Schema ids rewritten in <paramref name="node"/>: always 0, every read document is already <c>org.etch.*</c>.</summary>
    public static int Rewrite(JsonNode? node) => 0;
}
