using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Project-level pin-net referee for a native compiled graph. Hierarchy paths
/// come from Altium's compiled part UniqueIDs, not filename or display guesses.
/// </summary>
public static class SheetDrawingBookNetlistCore
{
    public static JsonObject Verify(JsonObject plan, JsonObject compiled, IReadOnlySet<string>? noErcMembers = null)
    {
        var pagePaths = HierarchyPaths(plan);
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var net in plan["expected_netlist"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var name = Text(net, "net") ?? throw new InvalidDataException("Expected net has no name.");
            foreach (var value in net["members"]?.AsArray() ?? [])
            {
                var member = value?.GetValue<string>() ?? throw new InvalidDataException("Expected net member is not a string.");
                if (!expected.TryAdd(member, name))
                    throw new InvalidDataException("Duplicate expected pin member: " + member);
            }
        }
        var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new JsonArray();
        foreach (var net in compiled["nets"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var name = Text(net, "name") ?? Text(net, "full_name") ?? "";
            var pins = net["pins"] as JsonArray ?? new JsonArray();
            foreach (var pin in pins.OfType<JsonObject>())
            {
                var owner = Text(pin, "part_unique_id");
                var segments = owner?.Split('\\', StringSplitOptions.RemoveEmptyEntries) ?? [];
                if (segments.Length == 0)
                {
                    unresolved.Add(new JsonObject { ["reason"] = "MISSING_NATIVE_PART_ID", ["part_unique_id"] = owner, ["net"] = name });
                    continue;
                }
                var path = segments.Length == 1 ? "" : "\\" + string.Join('\\', segments[..^1]);
                if (!pagePaths.TryGetValue(path, out var page))
                {
                    unresolved.Add(new JsonObject { ["reason"] = "HIERARCHY_PATH_UNRESOLVED", ["part_unique_id"] = owner, ["net"] = name });
                    continue;
                }
                var pinNumber = Text(pin, "pin");
                var physical = Text(pin, "designator");
                var logical = Text(pin, "logical_designator");
                if (string.IsNullOrWhiteSpace(pinNumber) || string.IsNullOrWhiteSpace(physical) && string.IsNullOrWhiteSpace(logical))
                {
                    unresolved.Add(new JsonObject { ["reason"] = "PIN_IDENTITY_INCOMPLETE", ["part_unique_id"] = owner, ["net"] = name });
                    continue;
                }
                var physicalKey = physical is null ? null : $"sheet:{page}::{physical}.{pinNumber}";
                var logicalKey = logical is null ? null : $"sheet:{page}::{logical}.{pinNumber}";
                var physicalExpected = physicalKey is not null && expected.ContainsKey(physicalKey);
                var logicalExpected = logicalKey is not null && expected.ContainsKey(logicalKey);
                if (physicalExpected && logicalExpected && !string.Equals(physicalKey, logicalKey, StringComparison.OrdinalIgnoreCase))
                {
                    unresolved.Add(new JsonObject { ["reason"] = "DESIGNATOR_AMBIGUOUS", ["part_unique_id"] = owner, ["physical"] = physicalKey, ["logical"] = logicalKey });
                    continue;
                }
                var key = physicalExpected ? physicalKey! : logicalExpected ? logicalKey! : physicalKey ?? logicalKey!;
                if (noErcMembers?.Contains(key) == true && pins.Count == 1 && !expected.ContainsKey(key))
                    continue;
                // Altium can list an unconnected pin of a child sheet twice under the same net name; that is one
                // membership, not a duplicate. A pin under two different net names stays unresolved.
                if (!actual.TryAdd(key, name) && !string.Equals(actual[key], name, StringComparison.OrdinalIgnoreCase))
                    unresolved.Add(new JsonObject { ["reason"] = "COMPILED_PIN_DUPLICATE", ["member"] = key, ["net"] = name });
            }
        }
        var missing = new JsonArray();
        foreach (var pair in expected.OrderBy(value => value.Key, StringComparer.Ordinal))
            if (!actual.TryGetValue(pair.Key, out var observed) || !string.Equals(pair.Value, observed, StringComparison.OrdinalIgnoreCase))
                missing.Add(new JsonObject { ["member"] = pair.Key, ["expected_net"] = pair.Value, ["actual_net"] = observed });
        var unexpected = new JsonArray();
        foreach (var pair in actual.OrderBy(value => value.Key, StringComparer.Ordinal))
            if (!expected.TryGetValue(pair.Key, out var wanted) || !string.Equals(pair.Value, wanted, StringComparison.OrdinalIgnoreCase))
                unexpected.Add(new JsonObject { ["member"] = pair.Key, ["actual_net"] = pair.Value, ["expected_net"] = wanted });
        var result = new JsonObject
        {
            ["schema"] = "org.etch.sheet-drawing-book-netlist-verification",
            ["version"] = "0.2.0",
            ["match"] = missing.Count == 0 && unexpected.Count == 0 && unresolved.Count == 0,
            ["expected_member_count"] = expected.Count,
            ["actual_member_count"] = actual.Count,
            ["missing_or_wrong"] = missing,
            ["unexpected_or_wrong"] = unexpected,
            ["unresolved_native_identity"] = unresolved,
            ["authority"] = "Altium compiled pin-net graph keyed by native hierarchy-part UniqueIDs"
        };
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        return result;
    }

    private static Dictionary<string, string> HierarchyPaths(JsonObject plan)
    {
        var byId = plan["children"]?.AsArray().OfType<JsonObject>().ToDictionary(value => Text(value, "id") ?? throw new InvalidDataException("Child id missing."), StringComparer.Ordinal) ?? new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.Ordinal) { [""] = Text(plan["project"]!.AsObject(), "page_key") ?? throw new InvalidDataException("Top page key missing.") };
        void Walk(JsonArray objects, string prefix)
        {
            foreach (var symbol in objects.OfType<JsonObject>().Where(value => Text(value, "kind") == "sheet_symbol"))
            {
                var childId = Text(symbol, "child_sheet") ?? throw new InvalidDataException("Child reference missing.");
                var stableId = Text(symbol, "id") ?? throw new InvalidDataException("Sheet symbol id missing.");
                if (!byId.TryGetValue(childId, out var child))
                    throw new InvalidDataException("Child reference unresolved: " + childId);
                var path = prefix + "\\" + stableId;
                if (!result.TryAdd(path, Text(child, "page_key") ?? throw new InvalidDataException("Child page key missing.")))
                    throw new InvalidDataException("Duplicate native hierarchy path: " + path);
                Walk(child["objects"]!.AsArray(), path);
            }
        }
        Walk(plan["objects"]!.AsArray(), "");
        return result;
    }

    private static string? Text(JsonObject row, string field) => row[field] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
