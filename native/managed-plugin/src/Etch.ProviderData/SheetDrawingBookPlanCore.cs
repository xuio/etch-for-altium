using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Deterministic, Altium-free per-sheet change plan. The native provider must
/// bind the prior source to byte-verified SchDocs before trusting this diff.
/// </summary>
public static class SheetDrawingBookPlanCore
{
    public static JsonObject Build(JsonObject desired, JsonObject? prior = null)
    {
        RequireV2(desired);
        if (prior is not null)
            RequireV2(prior);
        var desiredSheets = Sheets(desired);
        var priorSheets = prior is null ? new Dictionary<string, JsonObject>(StringComparer.Ordinal) : Sheets(prior);
        var operations = new JsonArray();
        var documents = new JsonArray();
        var count = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["create"] = 0,
            ["update"] = 0,
            ["delete"] = 0,
            ["no-op"] = 0
        };

        foreach (var page in desiredSheets.Keys.OrderBy(value => value, StringComparer.Ordinal))
        {
            var sheet = desiredSheets[page];
            priorSheets.TryGetValue(page, out var beforeSheet);
            var beforeObjects = beforeSheet is null ? new Dictionary<string, JsonObject>(StringComparer.Ordinal) : Objects(beforeSheet);
            var afterObjects = Objects(sheet);
            foreach (var address in beforeObjects.Keys.Union(afterObjects.Keys, StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal))
            {
                beforeObjects.TryGetValue(address, out var before);
                afterObjects.TryGetValue(address, out var after);
                var action = before is null ? "create" : after is null ? "delete" : JsonNode.DeepEquals(before, after) ? "no-op" : "update";
                count[action]++;
                operations.Add(new JsonObject
                {
                    ["page_key"] = page,
                    ["address"] = address,
                    ["action"] = action,
                    ["kind"] = after is null ? Text(before!, "kind") : Text(after, "kind"),
                    ["before_hash"] = before is null ? null : ProviderDocuments.QualifiedHash(before),
                    ["after_hash"] = after is null ? null : ProviderDocuments.QualifiedHash(after),
                    ["after"] = after?.DeepClone()
                });
            }
            var optionsChanged = !JsonNode.DeepEquals(beforeSheet?["sheet"], sheet["sheet"]);
            var provisionalChanged = !JsonNode.DeepEquals(beforeSheet?["provisional"] ?? new JsonArray(), sheet["provisional"] ?? new JsonArray());
            var identityChanged = beforeSheet is null || Text(beforeSheet, "doc_name") != Text(sheet, "doc_name");
            documents.Add(new JsonObject
            {
                ["page_key"] = page,
                ["doc_name"] = Text(sheet, "doc_name"),
                ["created"] = beforeSheet is null,
                ["identity_changed"] = identityChanged,
                ["sheet_options_changed"] = optionsChanged,
                ["provisional_changed"] = provisionalChanged,
                ["object_change_count"] = operations.OfType<JsonObject>().Count(value => Text(value, "page_key") == page && Text(value, "action") != "no-op")
            });
        }
        foreach (var removed in priorSheets.Keys.Except(desiredSheets.Keys, StringComparer.Ordinal))
            throw new InvalidDataException($"Removing sheet {removed} requires an explicit hierarchy-retirement contract; plan refused.");

        var projectChanged = prior is null || !JsonNode.DeepEquals(prior["project"], desired["project"]);
        var orderChanged = prior is null || !JsonNode.DeepEquals(prior["apply_order"], desired["apply_order"]);
        var definitionsChanged = prior is null || !JsonNode.DeepEquals(prior["harness_definitions"] ?? new JsonArray(), desired["harness_definitions"] ?? new JsonArray());
        var expectedNetlistChanged = prior is null || !JsonNode.DeepEquals(prior["expected_netlist"], desired["expected_netlist"]);
        var documentChangeCount = documents.OfType<JsonObject>().Count(value => value["identity_changed"]!.GetValue<bool>() || value["sheet_options_changed"]!.GetValue<bool>() || value["provisional_changed"]!.GetValue<bool>());
        var changeCount = count["create"] + count["update"] + count["delete"] + documentChangeCount + (projectChanged ? 1 : 0) + (orderChanged ? 1 : 0) + (definitionsChanged ? 1 : 0) + (expectedNetlistChanged ? 1 : 0);
        var result = new JsonObject
        {
            ["schema"] = "org.etch.sheet-drawing-book-native-plan",
            ["version"] = "0.2.0",
            ["source_plan_hash"] = ProviderDocuments.QualifiedHash(desired),
            ["prior_book_state"] = prior is null ? "new" : BookStateHash(prior),
            ["desired_book_state"] = BookStateHash(desired),
            ["project_state_hash"] = ProjectStateHash(desired),
            ["page_state_hashes"] = DictionaryNode(PageStateHashes(desired)),
            ["apply_order"] = desired["apply_order"]?.DeepClone(),
            ["operations"] = operations,
            ["documents"] = documents,
            ["project_changed"] = projectChanged,
            ["order_changed"] = orderChanged,
            ["harness_definitions_changed"] = definitionsChanged,
            ["expected_netlist_changed"] = expectedNetlistChanged,
            ["summary"] = new JsonObject
            {
                ["change_count"] = changeCount,
                ["empty"] = changeCount == 0,
                ["create"] = count["create"],
                ["update"] = count["update"],
                ["delete"] = count["delete"],
                ["no_op"] = count["no-op"]
            }
        };
        // The warning is derived from the plan alone and stays outside content_hash, so plan hashes of
        // pre-0.3.0 books are unchanged (ruling main 14:54: old books are not migrated).
        result["content_hash"] = ProviderDocuments.QualifiedHash(result);
        if (SheetDrawingPlanCore.DesignatorIdWarning(desired) is { } warning)
            result["warnings"] = new JsonArray(warning);
        return result;
    }

    public static string BookStateHash(JsonObject plan)
    {
        RequireV2(plan);
        var state = new JsonObject
        {
            ["project"] = plan["project"]?.DeepClone(),
            ["sheet"] = plan["sheet"]?.DeepClone(),
            ["objects"] = plan["objects"]?.DeepClone(),
            ["children"] = plan["children"]?.DeepClone(),
            ["apply_order"] = plan["apply_order"]?.DeepClone(),
            ["harness_definitions"] = plan["harness_definitions"]?.DeepClone(),
            ["provisional"] = plan["provisional"]?.DeepClone(),
            ["expected_netlist"] = plan["expected_netlist"]?.DeepClone()
        };
        return ProviderDocuments.QualifiedHash(state);
    }

    public static string ProjectStateHash(JsonObject plan)
    {
        RequireV2(plan);
        var state = new JsonObject
        {
            ["project"] = plan["project"]?.DeepClone(),
            ["apply_order"] = plan["apply_order"]?.DeepClone(),
            ["harness_definitions"] = plan["harness_definitions"]?.DeepClone(),
            ["expected_netlist"] = plan["expected_netlist"]?.DeepClone()
        };
        return ProviderDocuments.QualifiedHash(state);
    }

    public static Dictionary<string, string> PageStateHashes(JsonObject plan)
    {
        RequireV2(plan);
        return Sheets(plan).ToDictionary(pair => pair.Key, pair => ProviderDocuments.QualifiedHash(pair.Value), StringComparer.Ordinal);
    }

    private static Dictionary<string, JsonObject> Sheets(JsonObject plan)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var top = plan["project"]?.AsObject() ?? throw new InvalidDataException("Missing top project.");
        var topKey = Text(top, "page_key") ?? throw new InvalidDataException("Missing top page key.");
        result.Add(topKey, new JsonObject
        {
            ["doc_name"] = Text(top, "doc_name"),
            ["sheet"] = plan["sheet"]?.DeepClone(),
            ["objects"] = plan["objects"]?.DeepClone(),
            ["provisional"] = plan["provisional"]?.DeepClone()
        });
        foreach (var child in plan["children"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var page = Text(child, "page_key") ?? throw new InvalidDataException("Missing child page key.");
            result.Add(page, child);
        }
        return result;
    }

    private static Dictionary<string, JsonObject> Objects(JsonObject sheet)
    {
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var value in sheet["objects"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var address = SheetDrawingPlanCore.ObjectAddress(value);
            if (!result.TryAdd(address, value))
                throw new InvalidDataException($"Duplicate object address: {address}");
        }
        return result;
    }

    private static void RequireV2(JsonObject plan)
    {
        if (Text(plan, "schema") != SheetDrawingPlanCore.Schema || !SheetDrawingPlanCore.IsBookVersion(Text(plan, "version")))
            throw new InvalidDataException("Expected org.etch.sheet-drawing-plan 0.2.0 or 0.3.0.");
    }

    private static string? Text(JsonObject value, string name) => value[name] is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject DictionaryNode(Dictionary<string, string> values)
    {
        var result = new JsonObject();
        foreach (var pair in values.OrderBy(value => value.Key, StringComparer.Ordinal))
            result[pair.Key] = pair.Value;
        return result;
    }
}
