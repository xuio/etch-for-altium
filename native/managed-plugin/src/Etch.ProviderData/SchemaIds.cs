namespace Etch;

/// <summary>Schema identities of etch documents (<c>org.etch.*</c>); readers accept only current ids.</summary>
public static class SchemaIds
{
    public const string CurrentRoot = "org.etch.";

    /// <summary>True when <paramref name="actual"/> is <paramref name="expected"/>.</summary>
    public static bool Matches(string? actual, string expected) => actual is not null && actual == expected;
}
