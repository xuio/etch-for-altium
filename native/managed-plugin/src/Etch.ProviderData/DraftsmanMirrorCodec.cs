using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

public sealed record DraftsmanProjection(JsonObject BundleInput, string[] DirtyAddresses, string[] ReusedAddresses, string[] RemovedAddresses);

public static class DraftsmanMirrorCodec
{
    public const string SnapshotSchema = "org.etch.draftsman-native-snapshot";
    public static readonly string ProviderFingerprint = DesignMerkle.QualifiedHash(new JsonObject { { "codec", "org.etch.draftsman-mirror" }, { "version", DesignMerkle.Version }, { "revision", "m9-drill-documentation-dip-calibrated" }, { "coverage", "document,page,item,drill-intent,generated-drill-topology,scalar-property-types,source-binding,loss" } });
    public static readonly string DefaultPolicyHash = DesignMerkle.QualifiedHash(new JsonObject { { "policy", "org.etch.draftsman-observe-v1" }, { "unknown_fields", "block" }, { "native_generated", "addressed-disposition" } });

    public static DraftsmanProjection Project(JsonObject snapshot, JsonObject? priorCollections = null, string? policyHash = null)
    {
        Only(snapshot, "Draftsman snapshot", "schema", "version", "document_id", "path", "native_sha256", "source_document", "source_drill_topology", "document_kind", "document_runtime_type", "document_properties", "pages", "blockers", "property_dispositions");
        if (Required(snapshot, "schema") != SnapshotSchema || Required(snapshot, "version") != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported Draftsman snapshot.");
        var blockers = (snapshot["blockers"] as JsonArray)?.DeepClone().AsArray() ?? throw new InvalidDataException("Draftsman blockers required.");
        var resources = new List<JsonObject>();
        var documentAddress = "draftsman/document/root";
        var documentProps = RequiredObject(snapshot, "document_properties");
        resources.Add(Resource(documentAddress, "document", new JsonObject { { "name", NativeLeafName(Required(snapshot, "path")) }, { "source_pcb_path", snapshot["source_document"]?.DeepClone() }, { "template_path", null }, { "units", PropertyValue(documentProps, "Units") } }, snapshot["document_runtime_type"]?.GetValue<string>() ?? "PcbDrawingDocument", new JsonObject { { "document_kind", snapshot["document_kind"]?.DeepClone() }, { "properties", documentProps.DeepClone() }, { "property_dispositions", snapshot["property_dispositions"]?.DeepClone() } }));
        var seenPages = new HashSet<string>(StringComparer.Ordinal);
        var seenItems = new HashSet<string>(StringComparer.Ordinal);
        var drillSummaries = new JsonArray();
        var sourceTopology = snapshot["source_drill_topology"]?.DeepClone();
        foreach (var pageNode in snapshot["pages"]?.AsArray() ?? throw new InvalidDataException("Draftsman pages required."))
        {
            var page = pageNode as JsonObject ?? throw new InvalidDataException("Draftsman page must be object.");
            Only(page, "Draftsman page", "index", "caption", "runtime_type", "properties", "items");
            var index = page["index"]?.GetValue<int>() ?? throw new InvalidDataException("page index required");
            var caption = page["caption"]?.GetValue<string>() ?? $"Page {index}";
            var props = RequiredObject(page, "properties");
            var key = caption + "\n" + index;
            var pageAddress = "draftsman/page/p-" + StableId(key);
            if (!seenPages.Add(pageAddress))
            {
                blockers.Add(Blocker("DRAFTSMAN_PAGE_IDENTITY_AMBIGUOUS", pageAddress));
                continue;
            }
            var size = PropertyValue(props, "Size") as JsonObject;
            resources.Add(Resource(pageAddress, "page", new JsonObject { { "name", caption }, { "index", index }, { "width_nm", DipToNm(size?["width"]) }, { "height_nm", DipToNm(size?["height"]) }, { "template_path", null } }, page["runtime_type"]?.GetValue<string>() ?? "PcbDrawingPage", props.DeepClone().AsObject()));
            foreach (var itemNode in page["items"]?.AsArray() ?? throw new InvalidDataException("Draftsman items required."))
            {
                var item = itemNode as JsonObject ?? throw new InvalidDataException("Draftsman item must be object.");
                Only(item, "Draftsman item", "id", "type", "runtime_type", "properties", "generated");
                var id = item["id"]?.GetValue<int>() ?? -1;
                if (id < 0)
                {
                    blockers.Add(Blocker("DRAFTSMAN_ITEM_ID_MISSING", pageAddress));
                    continue;
                }
                var address = ItemAddress(pageAddress, id);
                if (!seenItems.Add(address))
                {
                    blockers.Add(Blocker("DRAFTSMAN_ITEM_IDENTITY_AMBIGUOUS", address));
                    continue;
                }
                var itemProps = RequiredObject(item, "properties");
                var location = PropertyValue(itemProps, "Location") as JsonObject;
                var bounds = PropertyValue(itemProps, "Size") as JsonObject;
                var kind = Required(item, "type");
                var generated = item["generated"] as JsonObject;
                resources.Add(Resource(address, "item", new JsonObject { { "item_kind", kind }, { "page_address", pageAddress }, { "unique_id", id.ToString() }, { "at_nm", Point(location) }, { "bounds_nm", Size(bounds) }, { "rotation_udeg", Rotation(PropertyValue(itemProps, "Rotation")) }, { "source_address", documentAddress }, { "settings", itemProps.DeepClone() }, { "text", PropertyValue(itemProps, "Text") }, { "asset_hash", null }, { "drill_intent", DrillIntent(kind, itemProps, generated, sourceTopology as JsonObject, blockers, address) } }, item["runtime_type"]?.GetValue<string>() ?? kind, itemProps.DeepClone().AsObject()));
                if (kind is "DrillTable" or "BoardDrillView" or "LayerStackLegend")
                    drillSummaries.Add(new JsonObject { { "item_address", address }, { "item_kind", kind }, { "generated", generated?.DeepClone() } });
            }
        }
        if (sourceTopology is not null || drillSummaries.Count > 0)
            resources.Add(Resource("draftsman/drill-evidence/main", "drill-evidence", new JsonObject { { "source_topology", sourceTopology }, { "item_summaries", drillSummaries } }, "AltiumGeneratedDrillEvidence", new JsonObject()));
        var prior = Index(priorCollections?["resources"] as JsonArray);
        var projected = resources.OrderBy(value => Required(value, "address"), StringComparer.Ordinal).ToArray();
        var dirty = projected.Where(value => !prior.TryGetValue(Required(value, "address"), out var old) || DesignMerkle.QualifiedHash(old) != DesignMerkle.QualifiedHash(value)).Select(value => Required(value, "address")).ToArray();
        var reused = projected.Where(value => prior.TryGetValue(Required(value, "address"), out var old) && DesignMerkle.QualifiedHash(old) == DesignMerkle.QualifiedHash(value)).Select(value => Required(value, "address")).ToArray();
        var current = projected.Select(value => Required(value, "address")).ToHashSet(StringComparer.Ordinal);
        var removed = prior.Keys.Where(value => !current.Contains(value)).Order(StringComparer.Ordinal).ToArray();
        var bundle = new JsonObject { { "document_kind", "pcbdwf" }, { "document_id", Required(snapshot, "document_id") }, { "native", new JsonObject { { "path", Required(snapshot, "path") }, { "sha256", Required(snapshot, "native_sha256") }, { "provider_fingerprint", ProviderFingerprint } } }, { "policy_hash", policyHash ?? DefaultPolicyHash }, { "collections", new JsonObject { { "resources", new JsonArray(projected.Select(value => (JsonNode?)value).ToArray()) } } }, { "loss_report", new JsonObject { { "schema", "org.etch.design-loss-report" }, { "version", DesignMerkle.Version }, { "complete", blockers.Count == 0 }, { "blockers", blockers } } }, { "assets", new JsonObject { { "schema", "org.etch.asset-index" }, { "version", DesignMerkle.Version }, { "assets", new JsonArray() } } } };
        return new(bundle, dirty, reused, removed);
    }

    public static JsonObject Query(string manifestPath, string objectRoot, JsonObject? prior = null)
    {
        _ = DesignMerkle.VerifyBundle(manifestPath, objectRoot);
        var manifest = ProviderDocuments.Read(manifestPath);
        var resources = DesignMerkle.ReadCollections(manifestPath, objectRoot)["resources"]!.AsArray().OfType<JsonObject>().ToArray();
        var pages = resources.Where(value => value["resource_type"]?.GetValue<string>() == "page").OrderBy(value => value["spec"]?["index"]?.GetValue<int>()).ToArray();
        var items = resources.Where(value => value["resource_type"]?.GetValue<string>() == "item").ToArray();
        var drill = resources.SingleOrDefault(value => value["resource_type"]?.GetValue<string>() == "drill-evidence");
        var families = items.GroupBy(value => value["spec"]?["item_kind"]?.GetValue<string>() ?? "unknown", StringComparer.Ordinal).OrderBy(value => value.Key, StringComparer.Ordinal).ToDictionary(value => value.Key, value => value.Count(), StringComparer.Ordinal);
        var dirty = (prior?["dirty_addresses"] as JsonArray)?.Select(value => value!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? resources.Select(value => Required(value, "address")).ToHashSet(StringComparer.Ordinal);
        var captures = new JsonArray();
        foreach (var page in pages)
        {
            var address = Required(page, "address");
            if (dirty.Contains(address) || items.Any(item => item["spec"]?["page_address"]?.GetValue<string>() == address && dirty.Contains(Required(item, "address"))))
                captures.Add(new JsonObject { { "page_address", address }, { "page_index", page["spec"]?["index"]?.DeepClone() }, { "reason", "changed-resource-hash" } });
        }
        var drillItems = new JsonArray(items.Where(value => value["spec"]?["drill_intent"] is not null).OrderBy(value => Required(value, "address"), StringComparer.Ordinal).Select(value => (JsonNode?)new JsonObject { { "address", Required(value, "address") }, { "intent", value["spec"]?["drill_intent"]?.DeepClone() } }).ToArray());
        var result = new JsonObject { { "schema", "org.etch.draftsman-query" }, { "version", DesignMerkle.Version }, { "manifest_hash", manifest["content_hash"]?.DeepClone() }, { "page_count", pages.Length }, { "item_count", items.Length }, { "families", JsonSerializer.SerializeToNode(families) }, { "drill_documentation", new JsonObject { { "items", drillItems }, { "generated_evidence", drill?["spec"]?.DeepClone() } } }, { "capture_requests", captures }, { "altium_object_model_touched", false } };
        result["content_hash"] = DesignMerkle.QualifiedHash(result);
        return result;
    }

    public static string ItemAddress(string pageAddress, int nativeId) => "draftsman/item/i-" + StableId(pageAddress + "\n" + nativeId);

    private static JsonNode? DrillIntent(string kind, JsonObject properties, JsonObject? generated, JsonObject? topology, JsonArray blockers, string address)
    {
        var pair = CanonicalLayerPair(generated, topology, out var error);
        if (error is not null)
            blockers.Add(new JsonObject { { "code", "DRAFTSMAN_LAYER_PAIR_UNRESOLVED" }, { "address", address + "/spec/drill_intent/layer_pair" }, { "detail", error } });
        return kind switch
        {
            "DrillTable" => new JsonObject { { "kind", "drill-table" }, { "scope", new JsonObject { { "pads_vias", PropertyValue(properties, "PadsViasVisibility") }, { "plating", PropertyValue(properties, "PlatedNonPlatedVisibility") } } }, { "columns", Columns(PropertyValue(properties, "Columns")) }, { "layer_pair", pair } },
            "BoardDrillView" => new JsonObject { { "kind", "drill-drawing" }, { "view_side", PropertyValue(properties, "ViewSide") }, { "layer_pair", pair } },
            "LayerStackLegend" => LayerStackIntent(properties, blockers, address),
            _ => null
        };
    }
    private static JsonObject LayerStackIntent(JsonObject properties, JsonArray blockers, string address)
    {
        var source = PropertyValue(properties, "SourceStackId");
        if (source is JsonValue scalar && scalar.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text))
            source = null;
        if (source is null)
            blockers.Add(new JsonObject { { "code", "DRAFTSMAN_SOURCE_STACK_ID_MISSING" }, { "address", address + "/spec/drill_intent/source_stack_id" }, { "detail", "Native LayerStackLegend exposes no source stack identity; retained observe-only." } });
        return new JsonObject { { "kind", "layer-stack-legend" }, { "source_stack_id", source }, { "show_drill_pairs", Boolean(PropertyValue(properties, "IsShowDrillPairs")) } };
    }
    private static JsonNode? CanonicalLayerPair(JsonObject? generated, JsonObject? topology, out string? error)
    {
        error = null;
        if (generated?["layer_pair"] is null)
            return null;
        if (generated["layer_pair"] is not JsonObject raw || raw["values"] is not JsonObject values)
        {
            error = "native LayerPair is not a structured DrillLayerPair";
            return null;
        }
        var low = values["LowLayerName"]?.GetValue<string>();
        var high = values["HighLayerName"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(low) || string.IsNullOrWhiteSpace(high))
        {
            error = "native LayerPair lacks layer names";
            return null;
        }
        var backdrill = BoolValue(values["IsBackdrill"]);
        var direction = values["CounterHoleDirection"]?.GetValue<string>();
        var matches = new List<JsonObject>();
        foreach (var node in topology?["pairs"] as JsonArray ?? [])
        {
            if (node is not JsonObject pair)
                continue;
            var inverted = BoolValue(pair["inverted"]);
            var expectedLow = pair[inverted ? "stop_layer" : "start_layer"]?.GetValue<string>();
            var expectedHigh = pair[inverted ? "start_layer" : "stop_layer"]?.GetValue<string>();
            var kind = pair["kind"]?.GetValue<string>();
            if (expectedLow == low && expectedHigh == high && (kind == "backdrill") == backdrill && (kind != "counterhole" || direction == (inverted ? "FromBottomToTop" : "FromTopToBottom")))
                matches.Add(pair);
        }
        if (matches.Count != 1)
        {
            error = $"native LayerPair resolved to {matches.Count} source drill pairs";
            return null;
        }
        var selected = matches[0];
        var substacks = new JsonArray((selected["substack_ids"] as JsonArray ?? []).Select(value => value?.GetValue<string>()).Order(StringComparer.Ordinal).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
        return new JsonObject { { "kind", selected["kind"]?.DeepClone() }, { "start_layer_address", selected["start_layer_address"]?.DeepClone() }, { "stop_layer_address", selected["stop_layer_address"]?.DeepClone() }, { "inverted", BoolValue(selected["inverted"]) }, { "substack_ids", substacks } };
    }
    private static JsonArray Columns(JsonNode? node)
    {
        var rows = new List<JsonObject>();
        foreach (var entry in node as JsonArray ?? [])
        {
            if (entry is not JsonObject item || item["key"]?.GetValue<string>() is not { Length: > 0 } key || item["value"]?["values"] is not JsonObject values)
                continue;
            rows.Add(new JsonObject { { "key", key }, { "visible", Boolean(values["Visible"]) }, { "position", Integer(values["Position"]) }, { "sort_ascending", NullableBoolean(values["SortOrder"]) }, { "width_nm", DipToNm(values["Width"]) }, { "horizontal_alignment", values["HAlign"]?.DeepClone() }, { "vertical_alignment", values["VAlign"]?.DeepClone() } });
        }
        return new JsonArray(rows.OrderBy(value => value["position"]?.GetValue<int>() ?? int.MaxValue).ThenBy(value => value["key"]?.GetValue<string>(), StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
    }
    private static bool BoolValue(JsonNode? value)
    {
        if (value is JsonValue scalar && scalar.TryGetValue<bool>(out var result))
            return result;
        return value is not null && bool.Parse(value.GetValue<string>());
    }
    private static JsonNode? Boolean(JsonNode? value) => value is null ? null : JsonValue.Create(BoolValue(value)); private static JsonNode? NullableBoolean(JsonNode? value) => value is null ? null : Boolean(value); private static JsonNode? Integer(JsonNode? value) => value is null ? null : JsonValue.Create(int.Parse(value.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));

    private static JsonObject Resource(string address, string type, JsonObject spec, string kind, JsonObject props)
    {
        var value = new JsonObject { { "schema", "org.etch.draftsman-resource" }, { "version", DesignMerkle.Version }, { "address", address }, { "resource_type", type }, { "ownership", "observe" }, { "spec", spec }, { "altium", new JsonObject { { "object_kind", kind }, { "round_trip_required", true }, { "properties", props } } } };
        _ = Domain4State.ValidateResource(value);
        return value;
    }
    private static JsonNode? PropertyValue(JsonObject envelope, string name) => (envelope["values"] as JsonObject)?[name]?.DeepClone();
    // Draftsman's WPF geometry and table widths are 96-DPI device-independent
    // pixels. Convert the native scalar to physical nm at the IR boundary.
    private static JsonNode? DipToNm(JsonNode? value) => value is null ? null : JsonValue.Create((long)Math.Round(Number(value) * 25_400_000d / 96d));
    private static double Number(JsonNode value)
    {
        if (value is JsonValue scalar && scalar.TryGetValue<double>(out var number))
            return number;
        if (value is JsonValue text && text.TryGetValue<string>(out var lexical) && double.TryParse(lexical, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number))
            return number;
        throw new InvalidDataException("Draftsman numeric property is not numeric.");
    }
    private static JsonNode? Point(JsonObject? value) => value is null ? null : new JsonArray(DipToNm(value["x"]), DipToNm(value["y"])); private static JsonNode? Size(JsonObject? value) => value is null ? null : new JsonArray(DipToNm(value["width"]), DipToNm(value["height"]));
    private static JsonNode? Rotation(JsonNode? value)
    {
        if (value is null)
            return null;
        var text = value.GetValue<string>();
        return JsonValue.Create(text switch
        {
            "Ccw0" => 0L,
            "Ccw90" => 90_000_000L,
            "Ccw180" => 180_000_000L,
            "Ccw270" => 270_000_000L,
            _ => 0L
        });
    }
    private static Dictionary<string, JsonObject> Index(JsonArray? values) => (values?.OfType<JsonObject>() ?? []).ToDictionary(value => Required(value, "address"), value => value, StringComparer.Ordinal); private static JsonObject RequiredObject(JsonObject value, string name) => value[name] as JsonObject ?? throw new InvalidDataException(name + " required"); private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } result ? result : throw new InvalidDataException(name + " required"); private static JsonObject Blocker(string code, string detail) => new() { { "code", code }, { "detail", detail } }; private static string StableId(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Normalize(NormalizationForm.FormC)))).ToLowerInvariant()[..20]; private static void Only(JsonObject value, string context, params string[] fields)
    {
        var allowed = fields.ToHashSet(StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new InvalidDataException(context + " has unknown fields: " + string.Join(", ", unknown));
    }
    private static string NativeLeafName(string value)
    {
        var normalized = value.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? normalized : normalized[(slash + 1)..];
    }
}
