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
}
