using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>An OutJob validation output (DRC, ERC, differences, footprint comparison, ...) reports what it finds in
/// Altium's Messages panel, often as errors ("Footprint Comparison Validation failed", ERC violations). Those are the
/// design's findings, the product of a run that worked, not a failed run. <see cref="Classify"/> decides, after
/// <c>outjob.run</c> returned success, whether every new native error came from a validation output of that same run:
/// then the run stays succeeded and the errors are returned as <c>validation_findings</c>. Any other new error (or
/// errors that could not all be read) keeps the run failed with NATIVE_MESSAGES_ERROR, as before.</summary>
public static class ValidationFindingsCore
{
    /// <summary>A new native error row: Messages panel class, source, text and document.</summary>
    public sealed record NativeError(string MessageClass, string Source, string Text, string Document);

    /// <summary>The Messages "Source" a validation output's errors carry: its output name, its generator (native or
    /// stock name) and, for ERC, the compiler (ERC violations are compiler messages).</summary>
    public static SortedSet<string> FindingSources(JsonNode? result)
    {
        var sources = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in (result?["native_results"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (row["accepted"]?.GetValue<bool>() != true)
                continue;
            var output = row["output"]?.GetValue<string>();
            var generator = row["generator"]?.GetValue<string>();
            var member = OutputFamilyCore.Members.FirstOrDefault(item => item.Family == "validation" && generator is not null && OutputFamilyCore.SameGenerator(item, generator));
            if (member is null)
                continue;
            if (!string.IsNullOrWhiteSpace(output)) sources.Add(output);
            sources.Add(member.Generator);
            sources.Add(member.View);
            foreach (var alias in member.Aliases ?? []) sources.Add(alias);
            if (member.Type == "erc") sources.Add("Compiler");
        }
        return sources;
    }

    /// <summary>The <c>validation_findings</c> object when the new native errors of a successful <c>outjob.run</c>
    /// are all validation findings of that run; null when the run must fail (other action, an error from another
    /// source, or fewer captured error rows than the panel reported).</summary>
    public static JsonObject? Classify(string action, JsonNode? result, int newErrorCount, IReadOnlyList<NativeError> newErrors)
    {
        if (action != "outjob.run" || newErrorCount <= 0 || newErrors.Count != newErrorCount)
            return null;
        var sources = FindingSources(result);
        if (sources.Count == 0 || newErrors.Any(error => !sources.Contains(error.Source.Trim())))
            return null;
        var rows = new JsonArray();
        foreach (var error in newErrors)
            rows.Add(new JsonObject
            {
                ["source"] = error.Source,
                ["message_class"] = error.MessageClass,
                ["text"] = error.Text,
                ["document"] = string.IsNullOrEmpty(error.Document) ? null : error.Document,
            });
        return new JsonObject
        {
            ["count"] = newErrorCount,
            ["authority"] = "native_messages",
            ["meaning"] = "Altium errors written by this run's validation outputs: design findings, not a run failure.",
            ["findings"] = rows,
        };
    }
}
