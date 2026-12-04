using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Altium-free, low-tier planner for managed Draftsman documents.</summary>
public static class DraftsmanPlanCore
{
    public const string PlanSchema = "org.etch.draftsman-plan";

    public static JsonObject Build(string desiredManifestPath, string desiredRoot, string observedManifestPath, string observedRoot)
    {
        var desired = Read(desiredManifestPath, desiredRoot);
        var observed = Read(observedManifestPath, observedRoot);
        if (desired["document_kind"]?.GetValue<string>() != "pcbdwf" || observed["document_kind"]?.GetValue<string>() != "pcbdwf")
            throw new InvalidDataException("Draftsman planning requires two pcbdwf manifests.");
        if (desired["native"]?["provider_fingerprint"]?.GetValue<string>() != observed["native"]?["provider_fingerprint"]?.GetValue<string>())
            throw new InvalidDataException("Desired and observed Draftsman provider fingerprints differ.");
        if (desired["policy_hash"]?.GetValue<string>() != observed["policy_hash"]?.GetValue<string>())
            throw new InvalidDataException("Desired and observed Draftsman policy hashes differ.");
        RequireLossComplete(desiredManifestPath, desiredRoot, "desired");
        RequireLossComplete(observedManifestPath, observedRoot, "observed");
        var wanted = Index(DesignMerkle.ReadCollections(desiredManifestPath, desiredRoot));
        var actual = Index(DesignMerkle.ReadCollections(observedManifestPath, observedRoot));
        var operations = new JsonArray();
        var blockers = new JsonArray();
        foreach (var (address, after) in wanted.OrderBy(value => value.Key, StringComparer.Ordinal))
        {
            if (after["ownership"]?.GetValue<string>() != "managed")
                continue;
            actual.TryGetValue(address, out var before);
            var changes = Changes(before, after);
            if (changes.Count == 0)
                continue;
            var action = before is null ? "create" : "update";
            var operation = new JsonObject { { "address", address }, { "action", action }, { "before_hash", before is null ? null : DesignMerkle.QualifiedHash(before) }, { "after_hash", DesignMerkle.QualifiedHash(after) }, { "risk", "low" }, { "required_approvals", new JsonArray() }, { "changes", changes } };
            operations.Add(operation);
            var reason = UnsupportedReason(after, action, changes, actual);
            if (reason is not null)
            {
                var blocker = operation.DeepClone().AsObject();
                blocker["action"] = "blocked";
                blocker["reason"] = reason;
                blockers.Add(blocker);
            }
        }
        var affected = operations.OfType<JsonObject>().Select(value => Required(value, "address")).Order(StringComparer.Ordinal).ToArray();
        var plan = new JsonObject { { "schema", PlanSchema }, { "version", DesignMerkle.Version }, { "document_kind", "pcbdwf" }, { "desired_root", desired["content_hash"]?.DeepClone() }, { "observed_root", observed["content_hash"]?.DeepClone() }, { "native_sha256", observed["native"]?["sha256"]?.DeepClone() }, { "policy_hash", desired["policy_hash"]?.DeepClone() }, { "provider_fingerprint", observed["native"]?["provider_fingerprint"]?.DeepClone() }, { "operations", operations }, { "blockers", blockers }, { "approvals", new JsonArray() }, { "summary", new JsonObject { { "operation_count", operations.Count }, { "change_count", operations.OfType<JsonObject>().Sum(value => value["changes"]?.AsArray().Count ?? 0) }, { "blocker_count", blockers.Count }, { "approval_count", 0 }, { "affected_addresses", new JsonArray(affected.Select(value => (JsonNode?)value).ToArray()) } } } };
        plan["content_hash"] = DesignMerkle.QualifiedHash(plan);
        return plan;
    }

    public static void RequirePlan(JsonObject plan)
    {
        if (ApprovalInputs.Text(plan["schema"]) != PlanSchema || ApprovalInputs.Text(plan["version"]) != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported Draftsman plan.");
        if (ApprovalInputs.Text(plan["content_hash"]) != DesignMerkle.QualifiedHash(plan))
            throw new InvalidDataException("Draftsman plan hash mismatch.");
    }

    private static string? UnsupportedReason(JsonObject resource, string action, JsonArray changes, IReadOnlyDictionary<string, JsonObject> observed)
    {
        var type = resource["resource_type"]?.GetValue<string>();
        if (type is not ("document" or "page" or "item"))
            return "writer not promoted for resource_type=" + type;
        if (type == "item" && ViewAliasConflict(resource) is { } conflict)
            return conflict;
        if (action == "create")
            return type switch
            {
                "document" => "document creation requires the explicit template-bound initialize preflight",
                "item" => ItemCreateReason(resource, observed),
                _ => null
            };
        var unsupported = changes.OfType<JsonObject>().Select(value => value["path"]?.GetValue<string>() ?? "").Where(path => !Allowed(resource, type!, path)).ToArray();
        return unsupported.Length == 0 ? null : "unpromoted Draftsman fields: " + string.Join(", ", unsupported);
    }
    private static string? ViewAliasConflict(JsonObject resource)
    {
        foreach (var envelope in new[] { resource["spec"]?["settings"] as JsonObject, resource["altium"]?["properties"] as JsonObject })
        {
            if (envelope?["values"] is not JsonObject values || values["ViewComponentDisplaySettings"]?["values"] is not JsonObject nested)
                continue;
            foreach (var (name, value) in nested)
                if (values[name] is JsonNode top && !JsonNode.DeepEquals(top, value))
                    return "conflicting Draftsman view aliases: " + name;
        }
        return null;
    }
    private static string? ItemCreateReason(JsonObject resource, IReadOnlyDictionary<string, JsonObject> observed)
    {
        var spec = resource["spec"] as JsonObject;
        if (spec is null)
            return "item create requires spec";
        var page = spec["page_address"]?.GetValue<string>();
        var kind = spec["item_kind"]?.GetValue<string>();
        var idText = spec["unique_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(page) || !observed.TryGetValue(page, out var pageResource) || pageResource["resource_type"]?.GetValue<string>() != "page")
            return "item create references an unknown observed page";
        if (string.IsNullOrWhiteSpace(kind))
            return "item create requires item_kind";
        if (!int.TryParse(idText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) || id < 1)
            return "item create requires a positive numeric unique_id";
        var ids = observed.Values.Where(value => value["resource_type"]?.GetValue<string>() == "item").Select(value => int.TryParse(value["spec"]?["unique_id"]?.GetValue<string>(), out var nativeId) ? nativeId : 0).ToArray();
        var reserved = (ids.Length == 0 ? 0 : ids.Max()) + 1;
        if (id != reserved)
            return $"item create unique_id must reserve the next native id {reserved}";
        if (Required(resource, "address") != DraftsmanMirrorCodec.ItemAddress(page, id))
            return "item create address does not match its reserved native id";
        if (!observed.Values.Any(value => value["resource_type"]?.GetValue<string>() == "item" && value["spec"]?["item_kind"]?.GetValue<string>() == kind))
            return "item create requires an observed native template item of the same family";
        return null;
    }
    private static bool Allowed(JsonObject resource, string type, string path) => type switch
    {
        "document" => path is "/spec/source_pcb_path" or "/spec/units" || ScalarProperty(resource, path, "/altium/properties/properties/", ["SourceDocumentName"]),
        "page" => path is "/spec/name" or "/spec/width_nm" or "/spec/height_nm" || ScalarProperty(resource, path, "/altium/properties/", []),
        "item" => path is "/spec/at_nm" or "/spec/bounds_nm" or "/spec/rotation_udeg" or "/spec/text" || path.StartsWith("/spec/drill_intent", StringComparison.Ordinal) && resource["spec"]?["item_kind"]?.GetValue<string>() is "DrillTable" or "BoardDrillView" or "LayerStackLegend" || CanonicalItemProperty(path) || ScalarProperty(resource, path, "/spec/settings/", []) || ScalarProperty(resource, path, "/altium/properties/", []),
        _ => false
    };
    private static bool CanonicalItemProperty(string path) => new[] { "/spec/settings/values/Location", "/spec/settings/values/Size", "/spec/settings/values/Rotation", "/spec/settings/values/Text", "/altium/properties/values/Location", "/altium/properties/values/Size", "/altium/properties/values/Rotation", "/altium/properties/values/Text" }.Any(prefix => path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal));
    private static bool ScalarProperty(JsonObject resource, string path, string prefix, string[] extraProtected)
    {
        var valuesPrefix = prefix + "values/";
        if (!path.StartsWith(valuesPrefix, StringComparison.Ordinal))
            return false;
        var parts = path[valuesPrefix.Length..].Split('/');
        if (parts.Length == 0 || parts.Length % 2 == 0 || parts.Where((_, index) => index % 2 == 1).Any(value => value != "values"))
            return false;
        var protectedNames = new HashSet<string>(["Id", "Document", "Page", "BoardReference", "ItemType", "ItemTypeName", "Stored", "NeedBoardData", .. extraProtected], StringComparer.OrdinalIgnoreCase);
        if (parts.Where((_, index) => index % 2 == 0).Any(protectedNames.Contains))
            return false;
        JsonNode? envelope = resource["altium"]?["properties"];
        if (prefix == "/altium/properties/properties/")
            envelope = envelope?["properties"];
        else if (prefix == "/spec/settings/")
            envelope = resource["spec"]?["settings"];
        for (var index = 0; index < parts.Length - 1; index += 2)
            envelope = envelope?["values"]?[parts[index]];
        var name = parts[^1];
        var value = envelope?["values"]?[name];
        var nativeType = envelope?["types"]?[name]?.GetValue<string>();
        return value is null || value is JsonValue && SupportedScalarType(nativeType);
    }
    private static bool SupportedScalarType(string? type) => type is "System.String" or "System.Boolean" or "System.Int32" or "System.UInt32" or "System.Double" or "System.Single" or "System.Windows.Point" or "System.Windows.Size" or "System.Windows.Media.Color" || type?.StartsWith("Altium.Designer.PcbDrawing.", StringComparison.Ordinal) == true;
    private static JsonObject Read(string path, string root)
    {
        _ = DesignMerkle.VerifyBundle(path, root);
        return JsonNode.Parse(File.ReadAllBytes(path))!.AsObject();
    }
    private static void RequireLossComplete(string path, string root, string label)
    {
        var loss = DesignMerkle.ReadRootDocument(path, root, "loss");
        if (loss["complete"]?.GetValue<bool>() != true || (loss["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new InvalidDataException($"The {label} Draftsman bundle is observe-only.");
    }
    private static Dictionary<string, JsonObject> Index(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).ToDictionary(value => Required(value, "address"), value => value, StringComparer.Ordinal);
    private static JsonArray Changes(JsonObject? before, JsonObject after)
    {
        var result = new JsonArray();
        Walk("/spec", before?["spec"], after["spec"], result);
        Walk("/altium", before?["altium"], after["altium"], result);
        if (after["spec"]?["drill_intent"] is not null)
        {
            var kind = after["spec"]?["item_kind"]?.GetValue<string>();
            for (var index = result.Count - 1; index >= 0; index--)
            {
                var path = result[index]?["path"]?.GetValue<string>() ?? "";
                if (IsDrillAlias(kind, path))
                    result.RemoveAt(index);
            }
        }
        return result;
    }
    private static bool IsDrillAlias(string? kind, string path)
    {
        if (kind == "DrillTable" && (path == "/spec/bounds_nm" || path.StartsWith("/spec/settings/values/Size/", StringComparison.Ordinal) || path.StartsWith("/altium/properties/values/Size/", StringComparison.Ordinal)))
            return true;
        var leaf = path.StartsWith("/spec/settings/values/", StringComparison.Ordinal) ? path[22..] : path.StartsWith("/altium/properties/values/", StringComparison.Ordinal) ? path[26..] : "";
        if (leaf.Length == 0)
            return false;
        return kind switch
        {
            "DrillTable" => leaf is "PadsViasVisibility" or "PlatedNonPlatedVisibility" or "Columns" or "VisibleColumns" or "LayerPair",
            "BoardDrillView" => leaf is "ViewSide" or "LayerPair",
            "LayerStackLegend" => leaf is "SourceStackId" or "IsShowDrillPairs",
            _ => false
        };
    }
    private static void Walk(string path, JsonNode? before, JsonNode? after, JsonArray result)
    {
        if (JsonNode.DeepEquals(before, after))
            return;
        if (before is JsonObject left && after is JsonObject right)
        {
            foreach (var key in left.Select(value => value.Key).Union(right.Select(value => value.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Walk(path + "/" + key.Replace("~", "~0").Replace("/", "~1"), left[key], right[key], result);
            return;
        }
        result.Add(new JsonObject { { "path", path }, { "before", before?.DeepClone() }, { "after", after?.DeepClone() } });
    }
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException(name + " is required.");
}
