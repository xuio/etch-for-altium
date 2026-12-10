using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>Which candidate-primitive changes a read-only native compile may make (shared with the Mac test tool).
/// Compile re-evaluates clock special strings (e.g. =CurrentTime) on parameters (object id 27) and on free text
/// strings (object id 22, as on Altium's SpiritLevel example sheets): only the displayed clock text may change;
/// the object id, unique id and every other property must stay equal. Rows with raw_text compare the raw text instead.</summary>
internal static class CompileTransientRules
{
    internal static readonly IReadOnlyDictionary<int, string> ClockTextObjects = new Dictionary<int, string> { [27] = "Parameter ", [22] = "Text String " };
    // 12-hour ("4:17:21 PM") or 24-hour ("16:17:21") clock text.
    private static readonly Regex Clock = new(@"^(?:\d{1,2}:[0-5]\d:[0-5]\d (?:AM|PM)|(?:[01]?\d|2[0-3]):[0-5]\d:[0-5]\d)$", RegexOptions.CultureInvariant);

    internal static bool PermittedChange(JsonObject before, JsonObject after)
    {
        var objectId = before["object_id"]?.GetValue<int>();
        if (objectId is not int id || !ClockTextObjects.TryGetValue(id, out var prefix) || after["object_id"]?.GetValue<int>() != id ||
            !JsonNode.DeepEquals(before["unique_id"], after["unique_id"]))
            return false;
        // Rows that carry the raw (unevaluated) text: identifier and description are two separate evaluated reads and
        // a clock special string may tick between them (CLOCK-SNAPSHOT-RACE). Equal raw text = unchanged record.
        if (before["raw_text"] is JsonValue oldRaw && after["raw_text"] is JsonValue newRaw)
        {
            if (oldRaw.GetValue<string>() != newRaw.GetValue<string>())
                return false;
            var oldRest = (JsonObject)before.DeepClone();
            var newRest = (JsonObject)after.DeepClone();
            foreach (var key in new[] { "identifier", "description" })
            {
                oldRest.Remove(key);
                newRest.Remove(key);
            }
            return JsonNode.DeepEquals(oldRest, newRest);
        }
        var oldValue = before["identifier"]?.GetValue<string>();
        var newValue = after["identifier"]?.GetValue<string>();
        if (before["description"]?.GetValue<string>() != prefix + (oldValue ?? "") ||
            after["description"]?.GetValue<string>() != prefix + (newValue ?? ""))
            return false;
        var oldShape = (JsonObject)before.DeepClone();
        var newShape = (JsonObject)after.DeepClone();
        oldShape.Remove("identifier");
        oldShape.Remove("description");
        newShape.Remove("identifier");
        newShape.Remove("description");
        if (!JsonNode.DeepEquals(oldShape, newShape))
            return false;
        return oldValue is not null && newValue is not null && Clock.IsMatch(oldValue) && Clock.IsMatch(newValue)
            || id == 27 && oldValue == "Free Documents" && string.IsNullOrEmpty(newValue);
    }

    /// <summary>Schematic object kinds (ObjectRecords kind names) that can show an evaluated clock special string.</summary>
    internal static readonly IReadOnlySet<string> ClockTextKinds = new HashSet<string>(StringComparer.Ordinal) { "parameter", "label" };

    /// <summary>Per sheet path (case-insensitive), the unique ids the guarded compile's census permitted as a clock-text
    /// change (the compile's candidate_compile_transient_cleanup rows).</summary>
    internal static Dictionary<string, HashSet<string>> PermittedClockIds(JsonNode? cleanup)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (cleanup is not JsonArray rows)
            return result;
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (row["path"] is not JsonValue pathValue || pathValue.GetValue<string>() is not { Length: > 0 } path)
                continue;
            if (!result.TryGetValue(path, out var ids))
                result[path] = ids = new HashSet<string>(StringComparer.Ordinal);
            if (row["permitted_generated_parameter_changes"] is JsonArray permitted)
                foreach (var change in permitted.OfType<JsonObject>())
                    if (change["unique_id"] is JsonValue id && id.GetValue<string>() is { Length: > 0 } uniqueId)
                        ids.Add(uniqueId);
        }
        return result;
    }

    /// <summary>SWAP-COMPILE-FALSE-CHANGE: the swap's object diff fingerprints a schematic object with its bounding
    /// rectangle, which follows the evaluated text, so a clock special string that changes width across the compile
    /// ("12:59:55 AM" -> "1:00:55 AM") changes only the bounds. Such a "changed" row is the clock tick, not a real change,
    /// only when the object is a parameter or text string, the guarded compile's census permitted exactly this unique id
    /// on this sheet as a clock-text change, and the object's fingerprint without bounds is equal before and after.</summary>
    internal static bool ClockBoundsOnly(string kind, string? uniqueId, string? stableBefore, string? stableAfter, IReadOnlySet<string>? permittedIds) =>
        ClockTextKinds.Contains(kind) && !string.IsNullOrEmpty(uniqueId) && permittedIds is not null && permittedIds.Contains(uniqueId) &&
        stableBefore is { Length: > 0 } && stableBefore == stableAfter;

    /// <summary>SWAP-TEMPLATE-REIDENTIFIED (PS-MEM-PEAK7C m4): on the apply's save/reopen Altium re-instantiates a sheet
    /// template (same template path, new unique id; reported as "reidentified"), and a parameter on that sheet may come
    /// back with another fingerprint although nothing about it changed. Such a "changed" row is benign only when the sheet
    /// has at least one reidentified template, the object is a parameter before and after under the same unique id, its
    /// raw text is byte-identical, its fingerprint without owner and bounds (kind, id, location, text, part, display mode,
    /// name) is equal, and its owner is unchanged or is exactly that template's old -> new unique id. Everything else
    /// (moved, renamed, other text, other owner, other kind, no template reidentified) stays a change.</summary>
    internal static bool TemplateParameterBenign(string kindBefore, string kindAfter, string? uniqueIdBefore, string? uniqueIdAfter, string? textBefore, string? textAfter,
        string? ownerBefore, string? ownerAfter, string? stableNoOwnerBefore, string? stableNoOwnerAfter, IReadOnlyDictionary<string, string>? reidentifiedTemplates) =>
        kindBefore == "parameter" && kindAfter == "parameter" && !string.IsNullOrEmpty(uniqueIdBefore) && string.Equals(uniqueIdBefore, uniqueIdAfter, StringComparison.Ordinal) &&
        textBefore is not null && string.Equals(textBefore, textAfter, StringComparison.Ordinal) &&
        stableNoOwnerBefore is { Length: > 0 } && string.Equals(stableNoOwnerBefore, stableNoOwnerAfter, StringComparison.Ordinal) &&
        reidentifiedTemplates is { Count: > 0 } &&
        (string.Equals(ownerBefore, ownerAfter, StringComparison.Ordinal) ||
         ownerBefore is not null && reidentifiedTemplates.TryGetValue(ownerBefore, out var renewed) && string.Equals(renewed, ownerAfter, StringComparison.Ordinal));
}
