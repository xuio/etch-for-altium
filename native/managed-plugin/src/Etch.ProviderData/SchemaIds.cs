namespace Etch;

/// <summary>
/// Schema identities of etch documents: current <c>org.etch.*</c> and (monorepo builds, LegacyNames) the pre-rename ids.
/// Writers emit only current ids; readers that check the schema of a persisted document compare through
/// <see cref="Matches"/> so documents written by earlier builds stay readable. Mirrors schema_ids.py.
/// </summary>
public static class SchemaIds
{
    public const string CurrentRoot = "org.etch.";
    // Longest prefix first (LegacyNames.SchemaPrefixes); empty in a public build.
    private static readonly string[] LegacyPrefixes = LegacyNames.SchemaPrefixes;

    public static bool IsLegacy(string? schema) => schema is not null && LegacyNames.SchemaRoot is { } root && schema.StartsWith(root, StringComparison.Ordinal);

    /// <summary>Current id for a legacy schema id; anything else unchanged.</summary>
    public static string? Canonical(string? schema)
    {
        if (!IsLegacy(schema))
            return schema;
        foreach (var prefix in LegacyPrefixes)
            if (schema!.StartsWith(prefix, StringComparison.Ordinal))
                return CurrentRoot + schema[prefix.Length..];
        return schema;
    }

    /// <summary>True when <paramref name="actual"/> is <paramref name="expected"/> or a legacy id of it.</summary>
    public static bool Matches(string? actual, string expected) => actual is not null && Canonical(actual) == Canonical(expected);
}
