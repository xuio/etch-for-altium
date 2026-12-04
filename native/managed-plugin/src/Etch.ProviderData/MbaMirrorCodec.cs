using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Pure-.NET native MbaDoc snapshot to canonical IR-v2 projection.</summary>
public static class MbaMirrorCodec
{
    public const string SnapshotSchema = "org.etch.mba-native-snapshot";
    public const string BindingsSchema = "org.etch.mba-child-bindings";
    public static readonly string ProviderFingerprint = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["codec"] = "org.etch.mba-mirror-codec",
        ["version"] = DesignMerkle.Version,
        ["identity"] = "mint-on-first-observation; child manifests and contracts hash-bound",
        ["writes"] = "none"
    });

    public sealed record Projection(JsonObject BundleInput, string[] DirtyAddresses, string[] ReusedAddresses, string[] RemovedAddresses);

    public static Projection Project(JsonObject snapshot, JsonObject bindings, JsonObject? priorCollections)
    {
        if (snapshot["schema"]?.GetValue<string>() != SnapshotSchema || snapshot["version"]?.GetValue<string>() != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported MbaDoc native snapshot.");
        if (bindings["schema"]?.GetValue<string>() != BindingsSchema || bindings["version"]?.GetValue<string>() != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported MbaDoc child bindings.");
        var prior = (priorCollections ?? new JsonObject()).SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? [])
            .Where(row => row["address"] is JsonValue).ToDictionary(row => row["address"]!.GetValue<string>(), row => row, StringComparer.Ordinal);
        var priorParts = PriorIndex(prior.Values, "board-instance", row => row["altium"]?["properties"]?["correlation_key"]?.GetValue<string>());
        var bindingRows = Items(bindings, "bindings").GroupBy(row => row["design_file"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase).ToArray();
        var bindingMap = bindingRows.Where(group => group.Key.Length > 0 && group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
        var ambiguousBindings = bindingRows.Where(group => group.Key.Length == 0 || group.Count() != 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var blockers = new JsonArray();
        var reviewed = new JsonArray();
        var resources = new List<JsonObject>();
        var partAddresses = new Dictionary<int, string>();
        var connectorAddresses = new Dictionary<(int Part, int Component), string>();

        foreach (var part in Items(snapshot, "parts").OrderBy(row => row["part_id"]?.GetValue<int>()))
        {
            var id = part["part_id"]!.GetValue<int>();
            var name = part["name"]?.GetValue<string>() ?? "";
            var design = part["design_file"]?.GetValue<string>() ?? "";
            var key = design + "\n" + name;
            var address = priorParts.GetValueOrDefault(key) ?? Mint("mba/board-instance/b-", key);
            if (partAddresses.Values.Contains(address, StringComparer.Ordinal))
            {
                Block(blockers, "BOARD_INSTANCE_IDENTITY_AMBIGUOUS", address, "More than one native part maps to the same stable identity.", part);
                continue;
            }
            partAddresses[id] = address;
            if (ambiguousBindings.Contains(design) || !bindingMap.TryGetValue(design, out var binding))
            {
                Block(blockers, ambiguousBindings.Contains(design) ? "CHILD_BINDING_AMBIGUOUS" : "CHILD_BINDING_MISSING", address,
                    "Every native board instance requires exactly one verified child binding.", part);
                continue;
            }
            var manifestHash = RequiredHash(binding, "board_manifest_hash");
            var contractHash = RequiredHash(binding, "project_contract_hash");
            resources.Add(Resource(address, "board-instance", new JsonObject
            {
                ["name"] = name,
                ["board_manifest_hash"] = manifestHash,
                ["project_contract_hash"] = contractHash
            }, new JsonObject { ["part_id"] = id, ["design_file"] = design, ["correlation_key"] = key }));
            resources.Add(Resource(address.Replace("board-instance", "transform", StringComparison.Ordinal), "transform", new JsonObject
            {
                ["board_instance_address"] = address,
                ["matrix_nm_udeg"] = part["matrix_nm_udeg"]?.DeepClone()
            }, new JsonObject { ["encoding"] = "rotation coefficients q1e9; translation nanometres" }));

            var nativeComponents = Items(part, "components").ToDictionary(row => row["name"]?.GetValue<string>() ?? "", row => row, StringComparer.OrdinalIgnoreCase);
            foreach (var connector in Items(binding, "connectors").OrderBy(row => row["component_name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
            {
                var componentName = connector["component_name"]?.GetValue<string>() ?? "";
                if (!nativeComponents.TryGetValue(componentName, out var nativeComponent))
                {
                    Block(blockers, "CONNECTOR_COMPONENT_MISSING", address + "/connector/unresolved", "Bound connector is absent from the native child board instance.", connector);
                    continue;
                }
                var componentId = nativeComponent["component_id"]!.GetValue<int>();
                var connectorAddress = address + "/connector/" + Escape(componentName);
                if (!connectorAddresses.TryAdd((id, componentId), connectorAddress))
                {
                    Block(blockers, "CONNECTOR_IDENTITY_AMBIGUOUS", connectorAddress, "Native connector identity is ambiguous.", connector);
                    continue;
                }
                resources.Add(Resource(connectorAddress, "connector-instance", new JsonObject
                {
                    ["name"] = componentName,
                    ["board_instance_address"] = address,
                    ["component_address"] = RequiredString(connector, "component_address"),
                    ["connector_contract_address"] = RequiredString(connector, "connector_contract_address")
                }, new JsonObject { ["component_id"] = componentId }));
            }
        }

        var mateKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mate in Items(snapshot, "mates").OrderBy(row => row["mate_id"]?.GetValue<int>()))
        {
            string? Resolve(JsonNode? item) => item is JsonObject value
                && value["part_id"] is JsonValue partValue && value["component_id"] is JsonValue componentValue
                && connectorAddresses.TryGetValue((partValue.GetValue<int>(), componentValue.GetValue<int>()), out var resolved) ? resolved : null;
            var left = Resolve(mate["item_a"]);
            var right = Resolve(mate["item_b"]);
            var unresolvedAddress = "mba/mated-pair/unresolved-" + (mate["mate_id"]?.GetValue<int>() ?? -1);
            if (left is null || right is null)
            {
                Block(blockers, "MATE_ITEM_UNRESOLVED", unresolvedAddress, "Native mate endpoint is not bound to a child connector contract.", mate);
                continue;
            }
            var ordered = new[] { left, right }.Order(StringComparer.Ordinal).ToArray();
            var key = string.Join("\n", ordered);
            var address = Mint("mba/mated-pair/m-", key);
            if (!mateKeys.Add(key))
            {
                Block(blockers, "MATE_IDENTITY_AMBIGUOUS", address, "Multiple native mates map to the same connector pair.", mate);
                continue;
            }
            resources.Add(Resource(address, "mated-pair", new JsonObject
            {
                ["item_a"] = ordered[0],
                ["item_b"] = ordered[1],
                ["mate_type"] = mate["mate_type"]?.DeepClone(),
                ["name"] = mate["orientation"]?.DeepClone()
            }, new JsonObject { ["mate_id"] = mate["mate_id"]?.DeepClone(), ["settings"] = mate["settings"]?.DeepClone() }));
        }
        resources.Add(Resource("mba/validation/native-model", "validation-result", new JsonObject
        {
            ["validation_kind"] = "native-model-census",
            ["rows"] = new JsonArray(new JsonObject
            {
                ["part_count"] = snapshot["part_count"]?.DeepClone(),
                ["mate_count"] = snapshot["mate_count"]?.DeepClone()
            })
        }, new JsonObject { ["unit"] = snapshot["unit"]?.DeepClone() }));

        foreach (var row in Items(snapshot, "reviewed_observe_only"))
            reviewed.Add(row.DeepClone());
        var collections = new JsonObject();
        foreach (var group in resources.GroupBy(row => (row["resource_type"]?.GetValue<string>() ?? "native") + "s").OrderBy(group => group.Key, StringComparer.Ordinal))
            collections[group.Key] = new JsonArray(group.OrderBy(row => row["address"]!.GetValue<string>(), StringComparer.Ordinal).Select(row => (JsonNode?)row).ToArray());
        var loss = new JsonObject
        {
            ["schema"] = "org.etch.design-loss-report",
            ["version"] = DesignMerkle.Version,
            ["complete"] = blockers.Count == 0,
            ["blockers"] = blockers,
            ["reviewed_observe_only"] = reviewed
        };
        var policyHash = DesignMerkle.QualifiedHash(new JsonObject { ["policy"] = "org.etch.mba-observe-v1", ["bindings_hash"] = DesignMerkle.QualifiedHash(bindings) });
        var input = new JsonObject
        {
            ["document_kind"] = "mbadoc",
            ["document_id"] = snapshot["document_id"]?.DeepClone(),
            ["native"] = new JsonObject { ["path"] = snapshot["path"]?.DeepClone(), ["sha256"] = snapshot["native_sha256"]?.DeepClone(), ["provider_fingerprint"] = ProviderFingerprint },
            ["policy_hash"] = policyHash,
            ["collections"] = collections,
            ["loss_report"] = loss,
            ["assets"] = new JsonObject { ["schema"] = "org.etch.asset-index", ["version"] = DesignMerkle.Version, ["assets"] = new JsonArray() }
        };
        var current = resources.ToDictionary(row => row["address"]!.GetValue<string>(), DesignMerkle.QualifiedHash, StringComparer.Ordinal);
        var old = prior.ToDictionary(row => row.Key, row => DesignMerkle.QualifiedHash(row.Value), StringComparer.Ordinal);
        return new Projection(input,
            current.Where(row => old.GetValueOrDefault(row.Key) != row.Value).Select(row => row.Key).Order(StringComparer.Ordinal).ToArray(),
            current.Where(row => old.GetValueOrDefault(row.Key) == row.Value).Select(row => row.Key).Order(StringComparer.Ordinal).ToArray(),
            old.Keys.Except(current.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    private static JsonObject Resource(string address, string type, JsonObject spec, JsonObject properties) => new()
    {
        ["schema"] = "org.etch.multiboard-resource",
        ["version"] = DesignMerkle.Version,
        ["address"] = address,
        ["resource_type"] = type,
        ["ownership"] = "observe",
        ["spec"] = spec,
        ["altium"] = new JsonObject { ["round_trip_required"] = true, ["properties"] = properties }
    };
    private static Dictionary<string, string> PriorIndex(IEnumerable<JsonObject> rows, string type, Func<JsonObject, string?> key)
    {
        var groups = rows.Where(row => row["resource_type"]?.GetValue<string>() == type).Select(row => (Key: key(row), Address: row["address"]!.GetValue<string>())).Where(row => !string.IsNullOrWhiteSpace(row.Key)).GroupBy(row => row.Key!, StringComparer.Ordinal);
        return groups.Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().Address, StringComparer.Ordinal);
    }
    private static IEnumerable<JsonObject> Items(JsonObject parent, string name) => (parent[name] as JsonArray)?.OfType<JsonObject>() ?? [];
    private static string Mint(string prefix, string seed) => prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant()[..20];
    private static string Escape(string value) => Uri.EscapeDataString(value.Normalize(NormalizationForm.FormC)).Replace("%", "~", StringComparison.Ordinal).ToLowerInvariant();
    private static string RequiredString(JsonObject row, string name) => row[name]?.GetValue<string>() is string value && !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidDataException("Required binding field: " + name);
    private static string RequiredHash(JsonObject row, string name)
    {
        var value = RequiredString(row, name);
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid binding hash: " + name);
        return value;
    }
    private static void Block(JsonArray rows, string code, string address, string message, JsonNode native) => rows.Add(new JsonObject
    {
        ["id"] = Mint("loss-", code + ":" + address),
        ["code"] = code,
        ["address"] = address,
        ["message"] = message,
        ["capability"] = "multiboard-correlation",
        ["native"] = native.DeepClone()
    });
}
