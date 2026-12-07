using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>
/// Multi-channel plan logic without Altium: the <c>Repeat(name,first,last)</c> sheet-symbol designator and the
/// project's channel naming options (Project Options » Multi-Channel). schematic.channels.plan/apply use it; the
/// ProviderDataCli "channel-plan" verb runs it offline for the tests.
/// </summary>
public static class ChannelPlanCore
{
    /// <summary>Room naming styles in Altium's TChannelRoomNamingStyle order (value = index).</summary>
    public static readonly string[] RoomNamingStyles = ["FlatNumericWithNames", "FlatAlphaWithNames", "NumericNamePath", "AlphaNamePath", "MixedNamePath"];

    public sealed record Repeat(string Name, int First, int Last)
    {
        public int Count => Last - First + 1;
        public string Text => $"Repeat({Name},{First.ToString(CultureInfo.InvariantCulture)},{Last.ToString(CultureInfo.InvariantCulture)})";
    }

    // Plain Regex fields, not [GeneratedRegex]: the Altium surface manifest compiles without source generators.
    private static readonly Regex RepeatRegex = new(@"^\s*repeat\s*\(\s*([A-Za-z_][A-Za-z0-9_]*)\s*,\s*(\d{1,4})\s*,\s*(\d{1,4})\s*\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NameRegex = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary>The Repeat() of a sheet-symbol designator, or null for a plain (single-channel) sheet symbol.</summary>
    public static Repeat? ParseRepeat(string? designator)
    {
        var match = RepeatRegex.Match(designator ?? "");
        if (!match.Success)
            return null;
        var first = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var last = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        return last >= first ? new(match.Groups[1].Value, first, last) : null;
    }

    /// <summary>Validated desired channel row; null error means valid.</summary>
    public static string? ValidateChannel(string? name, int first, int last)
    {
        if (string.IsNullOrWhiteSpace(name) || !NameRegex.IsMatch(name))
            return "channel name must be an identifier (letters, digits, underscore; not starting with a digit)";
        if (first < 0 || last < first)
            return "first must be >= 0 and last >= first";
        if (last - first + 1 > 256)
            return "at most 256 channels per sheet symbol";
        return null;
    }

    /// <summary>Room naming style name for a native value, or null when out of range.</summary>
    public static string? StyleName(int value) => value >= 0 && value < RoomNamingStyles.Length ? RoomNamingStyles[value] : null;

    public static int StyleValue(string name)
    {
        var index = Array.FindIndex(RoomNamingStyles, value => value.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : throw new ArgumentException("unknown room naming style: " + name);
    }

    /// <summary>
    /// Operations that take <paramref name="observed"/> to <paramref name="desired"/>. Both use the same shape:
    /// <c>{"channels":[{"document","stable_id","designator"}], "naming":{"room_naming_style","designator_format","room_level_separator"}}</c>
    /// where a desired channel row carries name/first/last (or "single": true to remove the Repeat) instead of designator.
    /// Sheet symbols not named in desired are left alone; naming fields not named in desired are left alone.
    /// Optional <c>"rooms":{"Child.SchDoc": true}</c> against observed <c>"rooms":{"Child.SchDoc": bool}</c> turns the
    /// per-channel component classes and rooms of that sheet on (or the rooms off).
    /// </summary>
    public static (JsonArray Operations, JsonArray Blockers) Diff(JsonObject desired, JsonObject observed)
    {
        var operations = new JsonArray();
        var blockers = new JsonArray();
        var symbols = (observed["channels"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(row => Key(row["document"]?.GetValue<string>(), row["stable_id"]?.GetValue<string>()), StringComparer.OrdinalIgnoreCase);
        foreach (var row in (desired["channels"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var document = row["document"]?.GetValue<string>() ?? "";
            var stableId = row["stable_id"]?.GetValue<string>() ?? "";
            var key = Key(document, stableId);
            if (!symbols.TryGetValue(key, out var current))
            {
                blockers.Add(new JsonObject { { "code", "CHANNEL_SHEET_SYMBOL_NOT_FOUND" }, { "document", document }, { "stable_id", stableId } });
                continue;
            }
            var before = current["designator"]?.GetValue<string>() ?? "";
            string after;
            if (row["single"]?.GetValue<bool>() == true)
            {
                var plain = row["name"]?.GetValue<string>() ?? ParseRepeat(before)?.Name ?? before;
                after = plain;
            }
            else
            {
                var name = row["name"]?.GetValue<string>();
                var first = row["first"]?.GetValue<int>() ?? 1;
                var last = row["last"]?.GetValue<int>() ?? -1;
                if (ValidateChannel(name, first, last) is { } error)
                {
                    blockers.Add(new JsonObject { { "code", "CHANNEL_SPEC_INVALID" }, { "document", document }, { "stable_id", stableId }, { "reason", error } });
                    continue;
                }
                after = new Repeat(name!, first, last).Text;
            }
            if (string.Equals(Normalise(before), Normalise(after), StringComparison.Ordinal))
                continue;
            operations.Add(new JsonObject
            {
                { "address", "channels/" + document + "/" + stableId }, { "kind", "sheet-symbol-repeat" }, { "document", document },
                { "stable_id", stableId }, { "before", before }, { "after", after },
                { "channel_count_before", ParseRepeat(before)?.Count ?? 1 }, { "channel_count_after", ParseRepeat(after)?.Count ?? 1 }
            });
        }
        if (desired["naming"] is JsonObject naming && observed["naming"] is JsonObject live)
            foreach (var field in new[] { "room_naming_style", "designator_format", "room_level_separator" })
            {
                if (naming[field] is not JsonValue value)
                    continue;
                var want = value.GetValue<string>();
                if (field == "room_naming_style" && Array.FindIndex(RoomNamingStyles, name => name.Equals(want, StringComparison.OrdinalIgnoreCase)) < 0)
                {
                    blockers.Add(new JsonObject { { "code", "CHANNEL_ROOM_NAMING_STYLE_UNKNOWN" }, { "value", want }, { "allowed", new JsonArray(RoomNamingStyles.Select(name => (JsonNode?)name).ToArray()) } });
                    continue;
                }
                if (field == "designator_format" && string.IsNullOrWhiteSpace(want))
                {
                    blockers.Add(new JsonObject { { "code", "CHANNEL_DESIGNATOR_FORMAT_EMPTY" } });
                    continue;
                }
                var have = live[field]?.GetValue<string>() ?? "";
                if (field == "room_naming_style" ? !want.Equals(have, StringComparison.OrdinalIgnoreCase) : !string.Equals(want, have, StringComparison.Ordinal))
                    operations.Add(new JsonObject { { "address", "naming/" + field }, { "kind", "project-channel-option" }, { "field", field }, { "before", have }, { "after", field == "room_naming_style" ? RoomNamingStyles[StyleValue(want)] : want } });
            }
        // Class generation per repeated child sheet (Project Options » Class Generation, per document): a component
        // class per channel and, with rooms on, one room per channel class on the next ECO.
        if (desired["rooms"] is JsonObject rooms)
        {
            var liveRooms = observed["rooms"] as JsonObject ?? new JsonObject();
            foreach (var (document, value) in rooms.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (value is not JsonValue flag || !flag.TryGetValue<bool>(out var want))
                {
                    blockers.Add(new JsonObject { { "code", "CHANNEL_ROOMS_SPEC_INVALID" }, { "document", document }, { "reason", "rooms.<document> must be true or false" } });
                    continue;
                }
                if (liveRooms[LeafName(document)] is not JsonValue current || !current.TryGetValue<bool>(out var have))
                {
                    blockers.Add(new JsonObject { { "code", "CHANNEL_ROOMS_DOCUMENT_NOT_IN_PROJECT" }, { "document", document } });
                    continue;
                }
                if (want != have)
                    operations.Add(new JsonObject { { "address", "rooms/" + LeafName(document) }, { "kind", "document-class-generation" }, { "document", LeafName(document) }, { "field", "rooms" }, { "before", have }, { "after", want } });
            }
        }
        return (operations, blockers);
    }

    private static string Key(string? document, string? stableId) => (LeafName(document) + "|" + (stableId ?? "")).ToUpperInvariant();
    /// <summary>File name of a Windows or POSIX path (the plan runs on the host; tests run it anywhere).</summary>
    public static string LeafName(string? path) => (path ?? "").Split('\\', '/').Last();
    private static string Normalise(string designator) => ParseRepeat(designator)?.Text ?? designator.Trim();
}
