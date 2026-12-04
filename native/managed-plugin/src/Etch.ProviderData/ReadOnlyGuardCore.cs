using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>SDK-free decision of the read-only document guard (Poc ReadOnlyDocumentGuard). A read-only action records
/// the document modified flag and the on-disk SHA-256 before it reads and compares both afterwards. It NEVER resets the
/// flag: a change made by the read stays visible in Altium. A document that was already modified before the call cannot
/// prove its in-memory state stayed clean, so only the file hash is verified and the result says so.</summary>
public static class ReadOnlyGuardCore
{
    public const string UnverifiedAlreadyModified = "unverified_document_already_modified";

    /// <summary>Shared marker in every guard mutation error's details: identifies a read-only violation independent of
    /// the caller's error code name (design.state never absorbs one into failed_scopes).</summary>
    public const string MarkerKey = "read_only_guard";

    public sealed record Verdict(bool Mutated, bool HashChanged, bool FlagSetDuringCall, JsonNode ReadOnlyUnchanged);

    public static Verdict Evaluate(bool initiallyModified, bool modifiedAfter, string hashBefore, string hashAfter)
    {
        var hashChanged = !string.Equals(hashBefore, hashAfter, StringComparison.Ordinal);
        var flagSet = !initiallyModified && modifiedAfter;
        JsonNode unchanged = initiallyModified ? JsonValue.Create(UnverifiedAlreadyModified) : JsonValue.Create(true);
        return new Verdict(hashChanged || flagSet, hashChanged, flagSet, unchanged);
    }

    public static string MutationMessage(string action, string path) =>
        "Read-only " + action + " detected a change; the document modified flag was left as found (not reset) and nothing was saved: " + path;

    public static JsonObject MutationDetails(string hashBefore, string hashAfter, bool initiallyModified, bool modifiedAfter) => new()
    {
        ["before"] = hashBefore,
        ["after"] = hashAfter,
        ["modified"] = modifiedAfter,
        ["initially_modified"] = initiallyModified,
        ["modified_flag_left_set"] = modifiedAfter,
        [MarkerKey] = true
    };

    /// <summary>True when an error is a read-only violation: details carry the guard marker (any code name), or a legacy
    /// hand-rolled read-only check used a *_MUTATED* / *_MODIFIED_DOCUMENT code (not yet on the shared guard).</summary>
    public static bool IsReadOnlyViolation(string code, JsonNode? details)
    {
        if (details is JsonObject value && value[MarkerKey] is JsonValue marker && marker.TryGetValue<bool>(out var marked) && marked)
            return true;
        return code.Contains("_MUTATED", StringComparison.Ordinal) || code.EndsWith("_MODIFIED_DOCUMENT", StringComparison.Ordinal);
    }
}
