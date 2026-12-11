using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Pure-.NET native-snapshot to canonical PcbDoc IR-v2 projection.</summary>
public static class PcbMirrorCodec
{
    /// <summary>Internal plane test for a pre-M7 snapshot layer: the Altium member name (<c>layer_kind</c>) wins; the
    /// number range 39..54 (the TV6_Layer numbering those snapshots were written under) is used only without a name.</summary>
    internal static bool IsLegacyInternalPlane(JsonObject layer)
        => layer["layer_kind"] is JsonValue kind && kind.TryGetValue<string>(out var name)
            ? name.StartsWith("eV6_InternalPlane", StringComparison.Ordinal)
            : (layer["layer_id"]?.GetValue<int>() ?? 0) is >= 39 and <= 54;

    public const string SnapshotSchema = "org.etch.pcb-native-snapshot";
    public static readonly string DefaultPolicyHash = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["policy"] = "org.etch.pcb-observe-v1",
        ["route_geometry"] = "observe",
        ["component_xy"] = "observe",
        ["rooms"] = "first-class-native-confinement-state",
        ["mechanical_layers"] = "explicit-profile"
    });
    public static readonly string ProviderFingerprint = DesignMerkle.QualifiedHash(new JsonObject
    {
        ["codec"] = "org.etch.pcb-mirror-codec",
        ["version"] = "2.7.2",
        ["route_geometry"] = "observe-only-by-net; footprint-owned-segments-tagged-with-component-key",
        ["component_xy"] = "observe-only",
        ["identity"] = "mint-on-first-observation-correlate-from-prior",
        ["layer_stack"] = "nanometres-and-plane-net-addresses",
        ["native_classes"] = "explicit-net-component-differential-pair-managed-generated-observed; etch-unique-id-retains-address-across-name-change",
        ["typed_rules"] = "supported-durable-native-constraints-exact",
        ["via_profiles"] = "internal-pad-via-library-exact",
        ["impedance_profiles"] = "master-stack-intent-exact-calculated-observed",
        ["xsignals"] = "native-from-to-endpoint-intent; routed-and-tuning-geometry-observed",
        ["rooms"] = "native-confinement-rule-identity-exact-storage-shape-layer-lock-membership-and-bound-rules; etch-unique-id-retains-address-across-name-change",
        ["polygons"] = "native-outline-net-layer-settings-intent; poured-copper-derived",
        ["document_resources"] = "typed-document-options-visible-layer-set-standard-and-user-grids-guides-and-layer-sets",
        ["keepouts"] = "typed-track-arc-fill-region; keepout-layer-and-is-keepout; placement-and-routing-class; footprint-owned-tagged-with-component-key",
        ["dimensions"] = "typed-native-dimension-kind-layer-references-text-and-arrow-style; provider-owned-union-index; footprint-owned-tagged-with-component-key",
        ["polygon_manager"] = "document-scoped-canonical-pour-order-and-shelved-state; native-repour-derived",
        ["free_primitives"] = "board-text-fill-region-not-component-polygon-dimension-or-coordinate-owned; provider-owned-union-index; net-observed",
        ["layer_sets"] = "named-layer-ids-and-active-flag; no-per-set-active-layer-id",
        ["duplicate_addresses"] = "provider-owned-rows-claim-first; then-canonical-order"
    });

    public sealed record Projection(JsonObject BundleInput, string[] DirtyAddresses, string[] ReusedAddresses, string[] RemovedAddresses);

    public static Projection Project(JsonObject snapshot, JsonObject? priorCollections, string policyHash)
    {
        if (snapshot["schema"]?.GetValue<string>() != SnapshotSchema || snapshot["version"]?.GetValue<string>() != DesignMerkle.Version)
            throw new InvalidDataException("Unsupported PcbDoc native snapshot.");
        RequireHash(snapshot["native_sha256"]?.GetValue<string>(), "native snapshot hash");
        RequireHash(policyHash, "policy hash");
        var prior = (priorCollections ?? new JsonObject()).SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? [])
            .Where(resource => resource["address"] is JsonValue).ToDictionary(resource => resource["address"]!.GetValue<string>(), resource => resource, StringComparer.Ordinal);
        var priorComponent = IndexPrior(prior.Values, "component", resource => resource["spec"]?["source_link"]?["correlation_key"]?.GetValue<string>());
        var priorNet = IndexPrior(prior.Values, "net", resource => EndpointKey(resource["spec"]?["endpoint_addresses"]?.AsArray().Select(item => item!.GetValue<string>()) ?? []));
        var priorPolygon = IndexPrior(prior.Values, "polygon", resource => resource["spec"]?["name"]?.GetValue<string>());
        var priorClass = IndexPrior(prior.Values, "class", resource => resource["altium"]?["properties"]?["native_unique_id"]?.GetValue<string>());
        var priorRoom = IndexPrior(prior.Values, "room", resource => resource["altium"]?["properties"]?["native_unique_id"]?.GetValue<string>());
        var keepoutPrior = KeepoutPrior(prior.Values);
        var dimensionPrior = DimensionPrior(prior.Values);
        var freePrior = FreePrimitiveFamilies.ToDictionary(family => family, family => FreePrimitivePrior(family, prior.Values), StringComparer.Ordinal);
        var ambiguousPriorNetKeys = prior.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "net")
            .Select(resource => EndpointKey(resource["spec"]?["endpoint_addresses"]?.AsArray().Select(item => item!.GetValue<string>()) ?? []))
            .Where(key => key.Length > 0).GroupBy(key => key, StringComparer.Ordinal).Where(group => group.Count() > 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var priorNetRows = prior.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "net")
            .Select(resource => (Address: resource["address"]!.GetValue<string>(), Endpoints: resource["spec"]?["endpoint_addresses"]?.AsArray().Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? []))
            .ToArray();
        var blockers = new JsonArray();
        var reviewed = new JsonArray();
        var resources = new List<JsonObject>();
        var componentAddresses = new Dictionary<string, string>(StringComparer.Ordinal);
        var componentByDesignator = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var documentSpec = snapshot["document_state"]?.DeepClone().AsObject()
            ?? new JsonObject { ["units"] = "mm" };
        documentSpec["name"] = snapshot["document_name"]?.DeepClone();
        resources.Add(Resource("pcb/document/main", "document", "observe", documentSpec,
            "IPCB_Board", new JsonObject { ["native_file_name"] = snapshot["document_name"]?.DeepClone(), ["scope"] = "document-persisted-only" }));
        foreach (var grid in Items(snapshot, "user_grids").OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var name = grid["name"]?.GetValue<string>() ?? "";
            if (name.Length == 0)
            {
                AddBlocker(blockers, "PCB_GRID_NAME_EMPTY", "pcb/grid/unresolved", "A native user grid has no stable name.", "document-grid", grid);
                continue;
            }
            resources.Add(Resource("pcb/grid/" + Escape(name), "grid", "observe", grid.DeepClone().AsObject(), "IPCB_PlacementGrid",
                new JsonObject { ["identity"] = "case-insensitive native grid name", ["native_scope"] = "all-layers" }));
        }
        var guideRows = Items(snapshot, "guides").ToArray();
        var guideAddresses = DistinctAddresses(guideRows, row => (Mint("pcb/guide/g-", DesignMerkle.QualifiedHash(row.DeepClone().AsObject())), false), "pcb/guide/g-");
        foreach (var guideIndex in Enumerable.Range(0, guideRows.Length).OrderBy(index => CanonicalSeed(guideRows[index]), StringComparer.Ordinal))
        {
            var spec = guideRows[guideIndex].DeepClone().AsObject();
            var (address, _, occurrence) = guideAddresses[guideIndex];
            if (occurrence > 1)
                AddReviewed(reviewed, address, "GUIDE_DUPLICATE_DISAMBIGUATED",
                    $"Native guide repeats an earlier guide exactly; occurrence {occurrence} got its own stable address.");
            resources.Add(Resource(address, "guide", "observe", spec, "IPCB_RealPlacementGuide",
                new JsonObject { ["identity"] = "exact native guide semantics; coordinate edits are delete/create", ["native_name"] = "unavailable" }));
        }
        foreach (var layerSet in Items(snapshot, "layer_sets").OrderBy(item => item["position"]?.GetValue<int>() ?? int.MaxValue))
        {
            var name = layerSet["name"]?.GetValue<string>() ?? "";
            if (name.Length == 0)
            {
                AddBlocker(blockers, "PCB_LAYER_SET_NAME_EMPTY", "pcb/layer-set/unresolved", "A native layer set has no stable name.", "layer-set", layerSet);
                continue;
            }
            // Hosts up to 1.8.9 sent the board's current layer as a per-set active_layer_id; Altium has no such read.
            var layerSetSpec = layerSet.DeepClone().AsObject();
            layerSetSpec.Remove("active_layer_id");
            resources.Add(Resource("pcb/layer-set/" + Escape(name), "layer-set", "observe", layerSetSpec, "IPCB_BoardLayerSet",
                new JsonObject { ["identity"] = "case-insensitive native layer-set name", ["delete"] = "native-api-unavailable" }));
        }
        resources.Add(Resource("pcb/board-geometry/main", "board-geometry", "observe", new JsonObject
        {
            ["name"] = "board-outline",
            ["outline"] = snapshot["outline"]?.DeepClone(),
            ["cutouts"] = new JsonArray()
        }, "IPCB_BoardOutline", new JsonObject()));

        foreach (var component in Items(snapshot, "components").OrderBy(ComponentKey, StringComparer.Ordinal))
        {
            var key = ComponentKey(component);
            if (string.IsNullOrWhiteSpace(key))
            {
                // SL1KEY2: only this component (and the rows it owns) is observe-only, not the board.
                AddReviewed(reviewed, "pcb/component/unresolved", "COMPONENT_IDENTITY_UNAVAILABLE", UnkeyedComponentReview(component));
                continue;
            }
            var address = priorComponent.GetValueOrDefault(key) ?? Mint("pcb/component/c-", key);
            var boardOnly = key.StartsWith("board-only:", StringComparison.Ordinal);
            var designatorOnly = key.StartsWith(DesignatorOnlyKeyPrefix, StringComparison.Ordinal);
            if (!componentAddresses.TryAdd(key, address))
            {
                AddBlocker(blockers, "COMPONENT_IDENTITY_AMBIGUOUS", address, "More than one native component has the same correlation key.", "identity", component);
                continue;
            }
            var sourceLink = new JsonObject
            {
                ["correlation_key"] = key,
                ["source_unique_id"] = component["source_unique_id"]?.DeepClone(),
                ["source_hierarchical_path"] = component["source_hierarchical_path"]?.DeepClone(),
                ["source_designator"] = component["source_designator"]?.DeepClone(),
                ["source_library"] = component["source_library"]?.DeepClone(),
                ["source_reference"] = component["source_reference"]?.DeepClone()
            };
            var componentResource = Resource(address, "component", "observe", new JsonObject
            {
                ["library_address"] = component["library_address"]?.DeepClone() ?? JsonValue.Create("observe:unknown"),
                ["designator"] = component["designator"]?.DeepClone(),
                ["comment"] = component["comment"]?.DeepClone(),
                ["side"] = component["side"]?.DeepClone(),
                ["at_nm"] = component["at_nm"]?.DeepClone(),
                ["rotation_udeg"] = component["rotation_udeg"]?.DeepClone(),
                ["locked"] = component["locked"]?.DeepClone(),
                ["source_link"] = sourceLink
            }, "IPCB_Component", new JsonObject { ["identity"] = boardOnly ? "board-only: native board UniqueID, else designator (no schematic link)"
                : designatorOnly ? "designator only (reviewed): not a stable identity"
                : "source correlation; volatile native UniqueID excluded" });
            componentResource["ignore_changes"] = new JsonArray("/spec/room_address", "/spec/room_addresses");
            // locked = position lock (Moveable); primitive_lock = the group's primitive lock, only when the pull read it.
            if (component["primitive_lock"] is JsonNode primitiveLock)
                componentResource["spec"]!["primitive_lock"] = primitiveLock.DeepClone();
            resources.Add(componentResource);
            var designator = component["designator"]?.GetValue<string>() ?? "";
            if (designator.Length > 0 && !componentByDesignator.TryAdd(designator, address))
                AddBlocker(blockers, "COMPONENT_DESIGNATOR_AMBIGUOUS", address, "More than one native component has the same designator.", "class-membership", component);
            if (boardOnly)
                AddReviewed(reviewed, address, "COMPONENT_BOARD_ONLY", "Component has no schematic link; keyed by its native board UniqueID (else designator).");
            if (designatorOnly)
                AddReviewed(reviewed, address, "COMPONENT_KEY_DESIGNATOR_ONLY", "Component is keyed only by its source designator (no source UniqueID or hierarchy); reviewed, not a stable identity: a re-annotation re-keys it.");
            AddReviewed(reviewed, address, "COMPONENT_PLACEMENT_OBSERVED", "Component XY/rotation/side are mirrored for review and are not writable or adoptable.");
        }

        var netAddresses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var netEndpoints = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var currentEndpointKeys = new HashSet<string>(StringComparer.Ordinal);
        var netRows = new List<(JsonObject Native, string Name, string[] Endpoints, string Address, bool Exact)>();
        foreach (var net in Items(snapshot, "nets").OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var name = net["name"]?.GetValue<string>() ?? "";
            var endpoints = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var endpoint in Items(net, "endpoints"))
            {
                var componentKey = endpoint["component_key"]?.GetValue<string>() ?? "";
                var pad = endpoint["pad"]?.GetValue<string>() ?? "";
                if (componentAddresses.TryGetValue(componentKey, out var componentAddress) && pad.Length > 0)
                    endpoints.Add(componentAddress + "/pad/" + Escape(pad));
            }
            var endpointKey = EndpointKey(endpoints);
            var unkeyedOwner = Items(net, "endpoints").Any(endpoint => (endpoint["pad"]?.GetValue<string>() ?? "").Length > 0 && (endpoint["component_key"]?.GetValue<string>() ?? "").Length == 0);
            if (endpointKey.Length == 0 && !unkeyedOwner)
                AddBlocker(blockers, "NET_ENDPOINT_MEMBERSHIP_EMPTY", Mint("pcb/net/unresolved-", name), "Net has no correlatable component-pad endpoints.", "identity", net);
            var address = endpointKey.Length > 0 && priorNet.TryGetValue(endpointKey, out var retained) ? retained : Mint("pcb/net/n-", endpointKey.Length > 0 ? endpointKey : "unresolved:" + name);
            if (unkeyedOwner)
                AddReviewed(reviewed, address, "NET_ENDPOINT_OWNER_UNKEYED", "Net has pads of a component without any key; those pads are left out of its endpoint membership (observe-only).");
            if (endpointKey.Length > 0 && (ambiguousPriorNetKeys.Contains(endpointKey) || !currentEndpointKeys.Add(endpointKey)))
            {
                AddBlocker(blockers, "NET_IDENTITY_AMBIGUOUS", address, "Endpoint membership maps to more than one net identity.", "identity", net);
                continue;
            }
            if (!netAddresses.TryAdd(name, address))
            {
                AddBlocker(blockers, "NET_NAME_AMBIGUOUS", address, "Native board contains duplicate net names.", "identity", net);
                continue;
            }
            var endpointAddresses = endpoints.ToArray();
            netEndpoints[address] = endpointAddresses;
            netRows.Add((net, name, endpointAddresses, address, endpointKey.Length > 0 && priorNet.ContainsKey(endpointKey)));
        }
        foreach (var row in netRows)
        {
            var endpointSet = row.Endpoints.ToHashSet(StringComparer.Ordinal);
            var predecessors = row.Exact ? [] : priorNetRows.Where(priorRow => priorRow.Endpoints.Overlaps(endpointSet)).Select(priorRow => priorRow.Address).Order(StringComparer.Ordinal).ToArray();
            var splitPredecessors = predecessors.Where(predecessor => netRows.Count(candidate => !candidate.Exact && priorNetRows.First(priorRow => priorRow.Address == predecessor).Endpoints.Overlaps(candidate.Endpoints.ToHashSet(StringComparer.Ordinal))) > 1).ToArray();
            resources.Add(Resource(row.Address, "net", "observe", new JsonObject
            {
                ["net_name"] = row.Name,
                ["aliases"] = new JsonArray(),
                ["endpoint_addresses"] = new JsonArray(row.Endpoints.Select(value => (JsonNode?)value).ToArray()),
                ["predecessor_addresses"] = new JsonArray(predecessors.Select(value => (JsonNode?)value).ToArray()),
                ["successor_addresses"] = new JsonArray()
            }, "IPCB_Net", new JsonObject { ["correlation"] = "compiled endpoint membership; volatile native UniqueID excluded" }));
            if (predecessors.Length > 1)
                AddReviewed(reviewed, row.Address, "NET_MERGE_LINEAGE_OBSERVED", $"Net has {predecessors.Length} predecessor resources by endpoint overlap.");
            if (splitPredecessors.Length > 0)
                AddReviewed(reviewed, row.Address, "NET_SPLIT_LINEAGE_OBSERVED", $"Net is one of multiple successors of {string.Join(", ", splitPredecessors)}.");
        }

        var differentialPairByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Items(snapshot, "differential_pairs").OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var name = pair["name"]?.GetValue<string>() ?? "";
            var positiveName = pair["positive_net_name"]?.GetValue<string>() ?? "";
            var negativeName = pair["negative_net_name"]?.GetValue<string>() ?? "";
            var positive = netAddresses.GetValueOrDefault(positiveName);
            var negative = netAddresses.GetValueOrDefault(negativeName);
            var address = Mint("pcb/differential-pair/dp-", (positive ?? positiveName) + "\n" + (negative ?? negativeName));
            if (name.Length == 0 || positive is null || negative is null || !differentialPairByName.TryAdd(name, address))
            {
                AddBlocker(blockers, "DIFFERENTIAL_PAIR_IDENTITY_UNRESOLVED", address,
                    "Differential pair requires a unique name and two stable net addresses.", "class-membership", pair);
                continue;
            }
            resources.Add(Resource(address, "differential-pair", "observe", new JsonObject
            {
                ["name"] = name,
                ["positive_net_address"] = positive,
                ["negative_net_address"] = negative
            }, "IPCB_DifferentialPair", new JsonObject { ["identity"] = "ordered stable positive/negative net addresses; native name is correlation" }));
        }

        var xsignalByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fromTo in Items(snapshot, "from_tos").OrderBy(item => item["unique_id"]?.GetValue<string>(), StringComparer.Ordinal))
        {
            var uniqueId = fromTo["unique_id"]?.GetValue<string>() ?? "";
            var nativeFrom = fromTo["from"]?["native_name"]?.GetValue<string>() ?? "";
            var nativeTo = fromTo["to"]?["native_name"]?.GetValue<string>() ?? "";
            var name = uniqueId.Length > 0 ? uniqueId : nativeFrom + " -> " + nativeTo;
            var netName = fromTo["net_name"]?.GetValue<string>() ?? "";
            var netAddress = netAddresses.GetValueOrDefault(netName);
            string? Endpoint(JsonObject? endpoint)
            {
                var componentKey = endpoint?["component_key"]?.GetValue<string>() ?? "";
                var pad = endpoint?["pad"]?.GetValue<string>() ?? "";
                return componentAddresses.GetValueOrDefault(componentKey) is string component && pad.Length > 0
                    ? component + "/pad/" + Escape(pad) : null;
            }
            var from = Endpoint(fromTo["from"] as JsonObject);
            var to = Endpoint(fromTo["to"] as JsonObject);
            var address = Mint("pcb/xsignal/x-", (from ?? "") + "\n" + (to ?? ""));
            if (nativeFrom.Length == 0 || nativeTo.Length == 0 || netAddress is null || from is null || to is null || !xsignalByName.TryAdd(name, address))
            {
                AddBlocker(blockers, "XSIGNAL_IDENTITY_UNRESOLVED", address,
                    "Native From-To requires a unique name, stable net address and two stable component-pad endpoints.", "xsignal-intent", fromTo);
                continue;
            }
            resources.Add(Resource(address, "from-to", "observe", new JsonObject
            {
                ["name"] = name,
                ["net_address"] = netAddress,
                ["from_endpoint_address"] = from,
                ["to_endpoint_address"] = to
            }, "IPCB_FromTo", new JsonObject
            {
                ["native_from_pad"] = fromTo["from"]?["native_name"]?.DeepClone(),
                ["native_to_pad"] = fromTo["to"]?["native_name"]?.DeepClone(),
                ["routed_length_nm"] = fromTo["routed_length_nm"]?.DeepClone(),
                ["tuning_geometry"] = "observe-only"
            }));
        }

        var layerRows = new JsonArray();
        var layerUsers = new JsonObject();
        var layerRemoval = new JsonObject();
        foreach (var sourceLayer in Items(snapshot, "layers").OrderBy(item => item["index"]?.GetValue<int>() ?? int.MaxValue))
        {
            var layer = sourceLayer.DeepClone().AsObject();
            var planeNetName = layer["plane_net_name"]?.GetValue<string>() ?? "";
            layer.Remove("plane_net_name");
            // H215: the objects that keep this layer in use are evidence on the stack resource, not a layer field.
            if (layer["users"] is JsonArray users && users.Count > 0)
                layerUsers[(layer["layer_id"]?.GetValue<int>() ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)] = new JsonArray(users
                    .Select(value => value?.GetValue<string>() ?? "").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            layer.Remove("users");
            // STACK-APPLY8: what removing this plane drops (split planes, plane connections) is evidence too.
            if (layer["removal"] is JsonObject removal)
                layerRemoval[(layer["layer_id"]?.GetValue<int>() ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture)] = removal.DeepClone();
            layer.Remove("removal");
            // Deterministic migration for evidence snapshots produced before
            // M7 normalized the native census. Such snapshots remain useful
            // for cross-checks but their defaulted dielectric data is not
            // suitable for managed apply.
            if (layer["copper_thickness_internal"]?.GetValue<long>() is long copperInternal)
            {
                layer["copper_thickness_nm"] = (long)Math.Round(copperInternal * 2.54d);
                layer.Remove("copper_thickness_internal");
                layer["role"] = IsLegacyInternalPlane(layer) ? "internal-plane" : "signal";
                var material = layer["dielectric_material"]?.GetValue<string>() ?? "";
                var dielectricInternal = layer["dielectric_height_internal"]?.GetValue<long>() ?? 0;
                layer.Remove("dielectric_material");
                layer.Remove("dielectric_height_internal");
                layer["dielectric"] = new JsonObject
                {
                    ["material"] = material,
                    ["height_nm"] = (long)Math.Round(dielectricInternal * 2.54d),
                    ["dielectric_constant_ppm"] = 0,
                    ["loss_tangent_ppb"] = 0,
                    ["type"] = 0,
                    ["is_stiffener"] = false
                };
            }
            if (planeNetName.Length == 0)
                layer["plane_net_address"] = null;
            else if (netAddresses.TryGetValue(planeNetName, out var planeNetAddress))
                layer["plane_net_address"] = planeNetAddress;
            else
            {
                layer["plane_net_address"] = null;
                AddBlocker(blockers, "PLANE_NET_UNRESOLVED", "pcb/layer-stack/physical",
                    $"Internal plane '{layer["name"]?.GetValue<string>()}' references native net '{planeNetName}' without a stable IR address.",
                    "plane-assignment", sourceLayer);
            }
            // layer_kind (the Altium member name) is snapshot evidence; the IR names layers by "name" and keeps its shape.
            layer.Remove("layer_kind");
            layerRows.Add(layer);
        }
        resources.Add(Resource("pcb/layer-stack/physical", "layer-stack", "observe", new JsonObject
        {
            ["name"] = "physical-stack",
            ["region_id"] = "physical",
            ["layers"] = layerRows
        }, "IPCB_LayerStack_V7", new JsonObject
        {
            ["stack_region_count"] = 1,
            ["mechanical_roles"] = "explicit-layer-profile-required",
            ["plane_binding"] = "stable net address; native name is correlation-only"
        }.WithLayerUsers(layerUsers).WithLayerRemoval(layerRemoval)));

        foreach (var profile in Items(snapshot, "via_profiles").OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var name = profile["name"]?.GetValue<string>() ?? "";
            var spec = profile.DeepClone().AsObject();
            foreach (var row in (spec["stack"] as JsonArray ?? []).OfType<JsonObject>())
                row.Remove("layer_kind");
            resources.Add(Resource(Mint("pcb/via-profile/", name), "via-profile", "observe", spec,
                "IPCB_ViaTemplate", new JsonObject { ["identity"] = "internal pad/via library template name" }));
        }
        foreach (var profile in Items(snapshot, "impedance_profiles").OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var name = profile["name"]?.GetValue<string>() ?? "";
            var spec = profile.DeepClone().AsObject();
            var calculated = spec["calculated"]?.DeepClone();
            spec.Remove("calculated");
            resources.Add(Resource(Mint("pcb/impedance-profile/", name), "impedance-profile", "observe", spec,
                "IPCB_ImpedanceProfile", new JsonObject { ["identity"] = "master-stack profile name", ["calculated"] = calculated }));
        }

        var componentClassAddresses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var usedClassAddresses = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cls in Items(snapshot, "classes").OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item["native_member_kind"]?.ToJsonString() ?? "", StringComparer.Ordinal)
            .ThenBy(item => item["name"]?.GetValue<string>(), StringComparer.Ordinal))
        {
            var name = cls["name"]?.GetValue<string>() ?? "";
            var kind = cls["class_kind"]?.GetValue<string>() ?? "native";
            // Altium allows one name in several native member kinds (e.g. a pad class and a layer class): the first keeps
            // the plain address, later ones add the member kind (then an ordinal) so every class address stays unique.
            var memberKind = cls["native_member_kind"]?.ToJsonString() ?? "";
            var mintedClass = Mint("pcb/class/", kind + ":" + name);
            if (usedClassAddresses.Contains(mintedClass))
                mintedClass = Mint("pcb/class/", kind + ":" + memberKind + ":" + name);
            for (var ordinal = 2; usedClassAddresses.Contains(mintedClass); ordinal++)
                mintedClass = Mint("pcb/class/", kind + ":" + memberKind + ":" + name + "#" + ordinal);
            var members = new JsonArray();
            foreach (var member in cls["members"]?.AsArray().Select(item => item?.GetValue<string>() ?? "") ?? [])
            {
                var resolved = kind == "net" ? netAddresses.GetValueOrDefault(member)
                    : kind == "component" ? componentByDesignator.GetValueOrDefault(member)
                    : kind == "differential-pair" ? differentialPairByName.GetValueOrDefault(member)
                    : kind is "from-to" or "xsignal" ? xsignalByName.GetValueOrDefault(member) : null;
                if (resolved is null)
                {
                    if (kind is "net" or "component" or "differential-pair" or "from-to" or "xsignal")
                        AddBlocker(blockers, "CLASS_MEMBER_UNRESOLVED", mintedClass, $"Class member '{member}' cannot be mapped to a stable {kind} resource address.", "class-membership", cls);
                    else
                        AddReviewed(reviewed, mintedClass, "NATIVE_CLASS_MEMBERSHIP_OBSERVED",
                            $"Native {kind} class member '{member}' is retained by Altium but has no promoted stable-address projection.");
                }
                else
                    members.Add(resolved);
            }
            var classUniqueId = cls["native_unique_id"]?.GetValue<string>() ?? "";
            var classAddress = classUniqueId.Length > 0 && priorClass.TryGetValue(classUniqueId, out var retainedClass)
                && !usedClassAddresses.Contains(retainedClass) ? retainedClass : mintedClass;
            usedClassAddresses.Add(classAddress);
            var classOwnership = classUniqueId.StartsWith("etch:", StringComparison.Ordinal)
                && (classUniqueId == "etch:" + classAddress || priorClass.GetValueOrDefault(classUniqueId) == classAddress) ? "managed" : "observe";
            var classResource = Resource(classAddress, "class", classOwnership, new JsonObject
            {
                ["name"] = name,
                ["class_kind"] = kind,
                ["member_addresses"] = members,
                ["generated"] = cls["generated"]?.DeepClone() ?? JsonValue.Create(false)
            }, "IPCB_ObjectClass", new JsonObject
            {
                ["native_member_kind"] = cls["native_member_kind"]?.DeepClone(),
                ["native_member_names"] = kind is "net" or "component" or "differential-pair" or "from-to" or "xsignal" ? null : cls["members"]?.DeepClone(),
                ["native_unique_id"] = classUniqueId
            });
            classResource["ignore_changes"] = new JsonArray("/altium/properties/native_unique_id");
            resources.Add(classResource);
            if (kind == "component" && !componentClassAddresses.TryAdd(name, classAddress))
                AddBlocker(blockers, "ROOM_COMPONENT_CLASS_AMBIGUOUS", classAddress, $"More than one component class is named '{name}'.", "room-assignment", cls);
        }
        var componentRooms = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var room in Items(snapshot, "rooms").OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var name = room["name"]?.GetValue<string>() ?? "";
            var className = room["component_class_name"]?.GetValue<string>() ?? "";
            var roomUniqueId = room["native_unique_id"]?.GetValue<string>() ?? "";
            var address = roomUniqueId.Length > 0 && priorRoom.TryGetValue(roomUniqueId, out var retainedRoom)
                ? retainedRoom : Mint("pcb/room/", name);
            if (name.Length == 0 || !componentClassAddresses.TryGetValue(className, out var classAddress))
            {
                AddBlocker(blockers, "ROOM_COMPONENT_CLASS_UNRESOLVED", address,
                    "Native confinement room requires a unique name and an exact component-class scope.", "room-assignment", room);
                continue;
            }
            var boundRuleAddresses = Items(snapshot, "rules")
                .Where(rule => ReferencesRoom(rule["scope1"]?.GetValue<string>(), name) || ReferencesRoom(rule["scope2"]?.GetValue<string>(), name))
                .Select(rule => Mint("pcb/rule/", (rule["native_kind"]?.ToJsonString() ?? "") + ":" + (rule["name"]?.GetValue<string>() ?? "")))
                .Order(StringComparer.Ordinal).ToArray();
            var classMembers = DesiredMembers(resources, classAddress);
            foreach (var componentAddress in classMembers)
            {
                if (!componentRooms.TryGetValue(componentAddress, out var roomAddresses))
                    componentRooms[componentAddress] = roomAddresses = [];
                roomAddresses.Add(address);
            }
            var roomOwnership = roomUniqueId.StartsWith("etch:", StringComparison.Ordinal)
                && (roomUniqueId == "etch:" + address || priorRoom.GetValueOrDefault(roomUniqueId) == address) ? "managed" : "observe";
            var roomResource = Resource(address, "room", roomOwnership, new JsonObject
            {
                ["name"] = name,
                ["component_class_address"] = classAddress,
                ["boundary_nm"] = room["boundary_nm"]?.DeepClone(),
                ["shape_kind"] = room["shape_kind"]?.DeepClone(),
                ["rectangle_nm"] = room["rectangle_nm"]?.DeepClone(),
                ["constraint_layer_id"] = room["constraint_layer_id"]?.DeepClone(),
                ["constraint_layer_name"] = room["constraint_layer_name"]?.DeepClone(),
                ["confinement_style"] = room["confinement_style"]?.DeepClone(),
                ["lock_components"] = room["lock_components"]?.DeepClone(),
                ["locked"] = room["lock_components"]?.DeepClone(),
                ["membership_rule"] = new JsonObject { ["scope1"] = room["scope1"]?.DeepClone(), ["scope2"] = room["scope2"]?.DeepClone(), ["component_class_address"] = classAddress },
                ["rule_addresses"] = new JsonArray(boundRuleAddresses.Select(value => (JsonNode?)value).ToArray()),
                ["priority"] = room["priority"]?.DeepClone(),
                ["enabled"] = room["enabled"]?.DeepClone()
            }, "IPCB_ConfinementConstraint", new JsonObject
            {
                ["native_rule_kind"] = room["native_kind"]?.DeepClone(),
                ["native_unique_id"] = room["native_unique_id"]?.DeepClone(),
                ["scope_expression"] = room["scope1"]?.DeepClone(),
                ["native_storage"] = room["native_storage"]?.DeepClone(),
                ["component_placement"] = "observe-only"
            });
            roomResource["ignore_changes"] = new JsonArray(
                "/altium/properties/native_unique_id", "/altium/properties/native_storage");
            resources.Add(roomResource);
        }
        foreach (var resource in resources.Where(resource => resource["resource_type"]?.GetValue<string>() == "component"))
        {
            var address = resource["address"]!.GetValue<string>();
            var roomAddresses = componentRooms.GetValueOrDefault(address) ?? [];
            resource["spec"]!["room_addresses"] = new JsonArray(roomAddresses.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray());
            resource["spec"]!["room_address"] = roomAddresses.Count == 1 ? roomAddresses[0] : null;
        }
        foreach (var rule in Items(snapshot, "rules").OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var name = rule["name"]?.GetValue<string>() ?? "";
            resources.Add(Resource(Mint("pcb/rule/", (rule["native_kind"]?.ToJsonString() ?? "") + ":" + name), "rule", "observe", new JsonObject
            {
                ["name"] = name,
                ["rule_kind"] = rule["rule_kind"]?.DeepClone(),
                ["priority"] = rule["priority"]?.DeepClone(),
                ["enabled"] = rule["enabled"]?.DeepClone(),
                ["scope1"] = rule["scope1"]?.DeepClone(),
                ["scope2"] = rule["scope2"]?.DeepClone(),
                ["constraints"] = rule["constraints"]?.DeepClone() ?? new JsonObject()
            }, "IPCB_Rule", new JsonObject { ["native_kind"] = rule["native_kind"]?.DeepClone() }));
        }
        var polygonNameCounts = Items(snapshot, "polygons").GroupBy(item => item["name"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var polygonManagerRows = new List<(string Address, int PourIndex, bool Shelved)>();
        var polygonRows = Items(snapshot, "polygons").ToArray();
        // Two polygons with the same name, layer, net and outline (or a copied etch polygon) share a semantic address.
        var polygonAddresses = DistinctAddresses(polygonRows, row =>
        {
            var rowName = row["name"]?.GetValue<string>() ?? "";
            var rowUniqueId = row["unique_id"]?.GetValue<string>() ?? "";
            var rowManaged = rowUniqueId.StartsWith("etch:pcb/polygon/", StringComparison.Ordinal) ? rowUniqueId["etch:".Length..] : null;
            return (rowManaged ?? (polygonNameCounts.GetValueOrDefault(rowName) == 1 ? priorPolygon.GetValueOrDefault(rowName) : null)
                ?? Mint("pcb/polygon/", row["semantic_key"]?.GetValue<string>() ?? CanonicalSeed(row)), false);
        }, "pcb/polygon/");
        foreach (var polygonIndex in Enumerable.Range(0, polygonRows.Length).OrderBy(index => polygonRows[index]["semantic_key"]?.GetValue<string>(), StringComparer.Ordinal))
        {
            var polygon = polygonRows[polygonIndex];
            var netName = polygon["net_name"]?.GetValue<string>() ?? "";
            var name = polygon["name"]?.GetValue<string>() ?? "";
            var (address, _, occurrence) = polygonAddresses[polygonIndex];
            if (occurrence > 1)
                AddReviewed(reviewed, address, "POLYGON_DUPLICATE_DISAMBIGUATED",
                    $"Native polygon repeats an earlier polygon's identity; occurrence {occurrence} got its own stable address.");
            var pourSettings = polygon["pour_settings"]?.DeepClone().AsObject() ?? new JsonObject();
            var pourIndex = pourSettings["pour_index"]?.GetValue<int>() ?? 0;
            pourSettings.Remove("pour_index");
            var shelved = polygon["shelved"]?.GetValue<bool>() ?? false;
            var resource = Resource(address, "polygon", "observe", new JsonObject
            {
                ["name"] = name,
                ["layer_id"] = polygon["layer_id"]?.DeepClone(),
                ["layer_name"] = polygon["layer_name"]?.DeepClone(),
                ["net_address"] = netAddresses.GetValueOrDefault(netName) is string netAddress ? JsonValue.Create(netAddress) : null,
                ["boundary"] = polygon["boundary"]?.DeepClone(),
                ["pour_settings"] = pourSettings,
                ["enabled"] = polygon["enabled"]?.DeepClone(),
                ["locked"] = polygon["locked"]?.DeepClone()
            }, "IPCB_Polygon", new JsonObject
            {
                ["identity"] = "unique native name correlated from prior observation",
                ["derived_result"] = polygon["derived_result"]?.DeepClone()
            });
            resource["ignore_changes"] = new JsonArray("/altium/properties/derived_result");
            resources.Add(resource);
            polygonManagerRows.Add((address, pourIndex, shelved));
        }
        if (polygonManagerRows.Count > 0)
        {
            var ordered = polygonManagerRows.OrderBy(row => row.PourIndex).ThenBy(row => row.Address, StringComparer.Ordinal).ToArray();
            resources.Add(Resource("pcb/polygon-manager/main", "polygon-manager", "observe", new JsonObject
            {
                ["order"] = new JsonArray(ordered.Select(row => (JsonNode?)row.Address).ToArray()),
                ["shelved_polygon_addresses"] = new JsonArray(ordered.Where(row => row.Shelved).Select(row => (JsonNode?)row.Address).ToArray())
            }, "IPCB_Polygon collection", new JsonObject
            {
                ["ordering_authority"] = "IPCB_Polygon.PourIndex ascending; numeric gaps are canonicalized away",
                ["shelving_authority"] = "PCBInterfaces.IPCB_Polygon2 Shelve/UnShelve and GetState_Shelved; poured copper remains derived"
            }));
        }
        var keepoutRows = Items(snapshot, "keepouts").ToArray();
        var keepoutAddresses = KeepoutAddresses(keepoutRows, keepoutPrior);
        foreach (var keepoutIndex in Enumerable.Range(0, keepoutRows.Length).OrderBy(index => CanonicalSeed(keepoutRows[index]), StringComparer.Ordinal))
        {
            var keepout = keepoutRows[keepoutIndex];
            var uniqueId = keepout["unique_id"]?.GetValue<string>() ?? "";
            var ownershipIndex = keepout["ownership_index"]?.GetValue<int>() ?? 0;
            var (address, providerOwned, occurrence) = keepoutAddresses[keepoutIndex];
            if (occurrence > 1)
                AddReviewed(reviewed, address, "KEEPOUT_DUPLICATE_DISAMBIGUATED",
                    $"Native keepout repeats an earlier keepout's identity; occurrence {occurrence} got its own stable address.");
            var managedAddress = providerOwned ? address : null;
            // A board keepout written by the provider (durable UnionIndex) is managed, like an etch room or class: removing
            // it from the desired state deletes it. A footprint's own keepout always belongs to its component.
            // An owner without any key (SL1KEY2) still owns the keepout: presence of component_key, not its value, decides.
            var keepoutOwnership = providerOwned && !keepout.ContainsKey("component_key") ? "managed" : "observe";
            if (keepout["component_key"]?.GetValue<string>() is { Length: 0 })
                AddReviewed(reviewed, address, "KEEPOUT_OWNER_UNKEYED", "Keepout belongs to a component without any key; observe-only.");
            var keepoutResource = Resource(address, "keepout", keepoutOwnership, new JsonObject
            {
                ["family"] = keepout["family"]?.DeepClone(),
                ["source_mode"] = keepout["source_mode"]?.DeepClone(),
                ["keepout_class"] = keepout["keepout_class"]?.DeepClone(),
                ["layer_id"] = keepout["layer_id"]?.DeepClone(),
                ["layer_name"] = keepout["layer_name"]?.DeepClone(),
                ["locked"] = keepout["locked"]?.DeepClone(),
                ["geometry"] = keepout["geometry"]?.DeepClone()
            }, "IPCB_Primitive keepout", new JsonObject
            {
                ["identity"] = managedAddress is null ? "native UniqueID correlated from prior observation; semantic mint fallback" : "provider-owned durable UnionIndex correlated from prior state",
                ["ownership_index"] = ownershipIndex,
                ["native_unique_id"] = managedAddress is null ? uniqueId : null
            });
            // A footprint keepout carries its component's key (it moves with the component); board keepouts carry none.
            if (keepout["component_key"]?.GetValue<string>() is { Length: > 0 } componentKey)
                keepoutResource["altium"]!["component_key"] = componentKey;
            resources.Add(keepoutResource);
        }
        var dimensionRows = Items(snapshot, "dimensions").ToArray();
        var dimensionAddresses = DimensionAddresses(dimensionRows, dimensionPrior);
        foreach (var dimensionIndex in Enumerable.Range(0, dimensionRows.Length).OrderBy(index => CanonicalSeed(dimensionRows[index]), StringComparer.Ordinal))
        {
            var dimension = dimensionRows[dimensionIndex];
            var (address, providerOwned, occurrence) = dimensionAddresses[dimensionIndex];
            if (occurrence > 1)
                AddReviewed(reviewed, address, "DIMENSION_DUPLICATE_DISAMBIGUATED",
                    $"Native dimension repeats an earlier dimension's identity; occurrence {occurrence} got its own stable address.");
            var componentKey = dimension["component_key"]?.GetValue<string>();
            // A dimension written by the provider (durable UnionIndex) is managed: removing it from the desired state deletes it.
            var dimensionResource = Resource(address, "dimension", providerOwned && !dimension.ContainsKey("component_key") ? "managed" : "observe", new JsonObject
            {
                ["kind"] = dimension["kind"]?.DeepClone(),
                ["layer_name"] = dimension["layer_name"]?.DeepClone(),
                ["locked"] = dimension["locked"]?.DeepClone(),
                ["geometry"] = dimension["geometry"]?.DeepClone()
            }, "IPCB_Dimension", new JsonObject
            {
                ["identity"] = providerOwned ? "provider-owned durable UnionIndex correlated from prior state" : "native UniqueID correlated from prior observation; semantic mint fallback",
                ["ownership_index"] = dimension["ownership_index"]?.GetValue<int>() ?? 0,
                ["native_unique_id"] = providerOwned ? null : dimension["unique_id"]?.GetValue<string>() ?? ""
            });
            if (componentKey is { Length: > 0 })
                dimensionResource["altium"]!["component_key"] = componentKey;
            else if (componentKey is { Length: 0 })
                AddReviewed(reviewed, address, "DIMENSION_OWNER_UNKEYED", "Dimension belongs to a component without any key; observe-only.");
            resources.Add(dimensionResource);
        }
        // Free board text, fill and region (C04): same identity rules as dimensions, one UnionIndex namespace per family.
        // A provider-written one is managed; every other one is observed until a desired state names it managed (the
        // writer then updates it in place and gives it the provider UnionIndex). The net is readback only.
        foreach (var family in FreePrimitiveFamilies)
        {
            var freeRows = Items(snapshot, "free_primitives").Where(row => row["family"]?.GetValue<string>() == family).ToArray();
            var freeAddresses = FreePrimitiveAddresses(family, freeRows, freePrior[family]);
            foreach (var freeIndex in Enumerable.Range(0, freeRows.Length).OrderBy(index => CanonicalSeed(freeRows[index]), StringComparer.Ordinal))
            {
                var row = freeRows[freeIndex];
                var (address, providerOwned, occurrence) = freeAddresses[freeIndex];
                if (occurrence > 1)
                    AddReviewed(reviewed, address, "FREE_PRIMITIVE_DUPLICATE_DISAMBIGUATED",
                        $"Native {family} repeats an earlier {family}'s identity; occurrence {occurrence} got its own stable address.");
                var freeResource = Resource(address, family, providerOwned ? "managed" : "observe", new JsonObject
                {
                    ["layer_name"] = row["layer_name"]?.DeepClone(),
                    ["locked"] = row["locked"]?.DeepClone(),
                    ["geometry"] = row["geometry"]?.DeepClone()
                }, "IPCB_" + char.ToUpperInvariant(family[0]) + family[1..], new JsonObject
                {
                    ["identity"] = providerOwned ? "provider-owned durable UnionIndex correlated from prior state" : "native UniqueID correlated from prior observation; semantic mint fallback",
                    ["ownership_index"] = row["ownership_index"]?.GetValue<int>() ?? 0,
                    ["native_unique_id"] = providerOwned ? null : row["unique_id"]?.GetValue<string>() ?? "",
                    ["net_name"] = row["net_name"]?.DeepClone()
                });
                resources.Add(freeResource);
            }
        }
        foreach (var route in Items(snapshot, "routes").OrderBy(item => item["net_name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
        {
            var netName = route["net_name"]?.GetValue<string>() ?? "";
            var netAddress = netAddresses.GetValueOrDefault(netName);
            if (netAddress is null)
            {
                AddBlocker(blockers, "ROUTE_NET_UNRESOLVED", Mint("pcb/route/unresolved-", netName), "Route geometry cannot bind to a stable net address.", "identity", route);
                continue;
            }
            var connectionAddress = "pcb/connection/" + netAddress["pcb/net/".Length..];
            var routeAddress = "pcb/route/" + netAddress["pcb/net/".Length..];
            var endpoints = netEndpoints.GetValueOrDefault(netAddress) ?? [];
            if (endpoints.Length < 2)
                AddReviewed(reviewed, connectionAddress, "ROUTE_CONNECTION_ENDPOINTS_INCOMPLETE_OBSERVED",
                    "Routed net has fewer than two correlatable endpoints; its unpromoted route geometry remains observed without asserting a connection resource.");
            else
            {
                resources.Add(Resource(connectionAddress, "connection", "observe", new JsonObject
                {
                    ["endpoint_a"] = endpoints[0],
                    ["endpoint_b"] = endpoints[^1],
                    ["branch_id"] = "native-net-route",
                    ["route_geometry"] = null
                }, "IPCB_Net route topology", new JsonObject { ["net_address"] = netAddress, ["endpoint_count"] = endpoints.Length }));
                if (endpoints.Length > 2)
                    AddReviewed(reviewed, connectionAddress, "BRANCHED_CONNECTION_OBSERVED", $"Native routed net has {endpoints.Length} endpoints; complete endpoint membership is authoritative on the net resource while branch/FromTo topology remains observe-only.");
            }
            var routeSegments = new JsonArray();
            foreach (var sourceSegment in Items(route, "segments"))
            {
                var segment = sourceSegment.DeepClone().AsObject();
                segment.Remove("net_name");
                segment["net_address"] = netAddress;
                routeSegments.Add(segment);
            }
            resources.Add(new JsonObject
            {
                ["schema"] = "org.etch.pcb-route-geometry",
                ["version"] = DesignMerkle.Version,
                ["address"] = routeAddress,
                ["connection_address"] = connectionAddress,
                ["ownership"] = "observe",
                ["segments"] = routeSegments,
                ["derived_tuning"] = null,
                ["altium"] = new JsonObject { ["topology"] = "native observed by net; branch/FromTo ownership unresolved" }
            });
            AddReviewed(reviewed, routeAddress, "ROUTE_GEOMETRY_OBSERVED", "Native route geometry is queryable but never written or adopted.");
        }

        foreach (var item in snapshot["reviewed_observe_only"]?.AsArray().OfType<JsonObject>() ?? [])
            reviewed.Add(item.DeepClone());
        foreach (var item in snapshot["loss_blockers"]?.AsArray().OfType<JsonObject>() ?? [])
            blockers.Add(item.DeepClone());
        var collections = new JsonObject();
        foreach (var group in resources.GroupBy(resource => Collection(resource), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
            collections[group.Key] = new JsonArray(group.OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).Select(resource => (JsonNode?)resource).ToArray());
        var loss = new JsonObject
        {
            ["schema"] = "org.etch.design-loss-report",
            ["version"] = DesignMerkle.Version,
            ["complete"] = blockers.Count == 0,
            ["blockers"] = blockers,
            ["reviewed_observe_only"] = reviewed
        };
        var input = new JsonObject
        {
            ["document_kind"] = "pcbdoc",
            ["document_id"] = snapshot["document_id"]?.DeepClone(),
            ["native"] = new JsonObject { ["path"] = snapshot["path"]?.DeepClone(), ["sha256"] = snapshot["native_sha256"]?.DeepClone(), ["provider_fingerprint"] = ProviderFingerprint },
            ["policy_hash"] = policyHash,
            ["collections"] = collections,
            ["loss_report"] = loss,
            ["assets"] = new JsonObject { ["schema"] = "org.etch.asset-index", ["version"] = DesignMerkle.Version, ["assets"] = new JsonArray() }
        };
        var current = resources.ToDictionary(resource => resource["address"]!.GetValue<string>(), resource => DesignMerkle.QualifiedHash(resource), StringComparer.Ordinal);
        var priorHashes = prior.ToDictionary(pair => pair.Key, pair => DesignMerkle.QualifiedHash(pair.Value), StringComparer.Ordinal);
        var dirty = current.Where(pair => priorHashes.GetValueOrDefault(pair.Key) != pair.Value).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
        var reused = current.Where(pair => priorHashes.GetValueOrDefault(pair.Key) == pair.Value).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
        var removed = priorHashes.Keys.Except(current.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new Projection(input, dirty, reused, removed);
    }

    private static Dictionary<string, string> IndexPrior(IEnumerable<JsonObject> resources, string type, Func<JsonObject, string?> key)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in resources.Where(resource => resource["resource_type"]?.GetValue<string>() == type))
        {
            var value = key(resource);
            if (string.IsNullOrWhiteSpace(value))
                continue;
            var address = resource["address"]!.GetValue<string>();
            if (!result.TryAdd(value, address))
                result.Remove(value);
        }
        return result;
    }

    private static string[] DesiredMembers(IEnumerable<JsonObject> resources, string classAddress) =>
        resources.First(resource => resource["address"]?.GetValue<string>() == classAddress)["spec"]?["member_addresses"]?.AsArray()
            .Select(value => value!.GetValue<string>()).ToArray() ?? [];

    private static bool ReferencesRoom(string? scope, string name) =>
        !string.IsNullOrWhiteSpace(scope) && scope.IndexOf("InRoom('" + name + "')", StringComparison.OrdinalIgnoreCase) >= 0;

    private static IEnumerable<JsonObject> Items(JsonObject parent, string name) => (parent[name] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>();

    private static JsonObject Resource(string address, string type, string ownership, JsonObject spec, string objectKind, JsonObject properties) => new()
    {
        ["schema"] = "org.etch.pcb-resource",
        ["version"] = DesignMerkle.Version,
        ["address"] = address,
        ["resource_type"] = type,
        ["ownership"] = ownership,
        ["spec"] = spec,
        ["altium"] = new JsonObject { ["object_kind"] = objectKind, ["round_trip_required"] = true, ["properties"] = properties }
    };
    private static string Collection(JsonObject resource)
    {
        if (resource["schema"]?.GetValue<string>() == "org.etch.pcb-route-geometry")
            return "routes";
        var type = resource["resource_type"]?.GetValue<string>() ?? "native";
        return type == "class" ? "classes" : type == "polygon-manager" ? "polygons" : type + "s";
    }
    /// <summary>
    /// The one seed rule for every row-hash mint and canonical row order (keepout k-, dimension d-, polygon fallback,
    /// DistinctAddresses occurrence mints): compact JSON in insertion key order (keys NOT sorted), strings escaped by the
    /// System.Text.Json default encoder: printable ASCII kept except " & ' + < > \ and backtick; \n \r \t \b \f and \\ as short
    /// escapes; everything else (quote, DEL, other controls, all non-ASCII, non-BMP as a surrogate pair) as an uppercase
    /// \uXXXX escape. Pinned so a default change cannot move live addresses. Python twin: pcb_mirror._canonical_seed.
    /// </summary>
    public static string CanonicalSeed(JsonNode row)
    {
        using var stream = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream, SeedWriterOptions))
            WriteSeed(writer, row);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
    private static readonly System.Text.Json.JsonWriterOptions SeedWriterOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default };
    /// <summary>
    /// Writes a seed like row.ToJsonString(SeedOptions), except that a parsed (JsonElement-backed) number whose raw text has
    /// '.', 'e' or 'E' is written as the double it holds, so snapshot text such as 1e-05 or 2.0 seeds as 1E-05 or 2, exactly like
    /// a live in-memory double. Integer text and typed in-memory values are untouched, so live addresses do not move.
    /// Python twin: pcb_mirror._seed_number.
    /// </summary>
    private static void WriteSeed(System.Text.Json.Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                return;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var pair in obj)
                {
                    writer.WritePropertyName(pair.Key);
                    WriteSeed(writer, pair.Value);
                }
                writer.WriteEndObject();
                return;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array)
                    WriteSeed(writer, item);
                writer.WriteEndArray();
                return;
            case JsonValue value when value.TryGetValue<System.Text.Json.JsonElement>(out var element)
                && element.ValueKind == System.Text.Json.JsonValueKind.Number && element.GetRawText().AsSpan().IndexOfAny('.', 'e', 'E') >= 0
                && element.TryGetDouble(out var number) && double.IsFinite(number):
                writer.WriteNumberValue(number);
                return;
            default:
                node.WriteTo(writer, SeedOptions);
                return;
        }
    }
    private static readonly System.Text.Json.JsonSerializerOptions SeedOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
    /// <summary>Source correlation key; a board-only component (no schematic link at all) is keyed by its native board
    /// UniqueID, else its designator (SL1KEY1). Empty = no key can be made (loss). Twin: pcb_mirror._component_key.</summary>
    private static string ComponentKey(JsonObject component)
    {
        string Text(string name) => component[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        var key = Text("correlation_key");
        if (key.Length > 0 || Text("source_unique_id").Length > 0 || Text("source_hierarchical_path").Length > 0 || Text("source_designator").Length > 0)
            return key;
        return BoardOnlyKey(Text("unique_id"), Text("designator"));
    }

    /// <summary>Correlation-key prefix of a component whose only schematic link is its source designator (no source
    /// UniqueID, no hierarchy): designators are never keys (H165), so the mirror reports it as reviewed (OWN-2).</summary>
    public const string DesignatorOnlyKeyPrefix = "designator:";

    /// <summary>Key of a component with no schematic link: its native board UniqueID, else its designator, else "" (no key).
    /// Shared with the host (PcbMirrorActions.ComponentKey), so rows a board-only component owns (keepouts, dimensions,
    /// pads, footprint copper) carry the component's own key (SL1KEY2). Twin: pcb_mirror._component_key.</summary>
    public static string BoardOnlyKey(string? uniqueId, string? designator)
        => !string.IsNullOrEmpty(uniqueId) ? "board-only:uid:" + uniqueId
            : !string.IsNullOrEmpty(designator) ? "board-only:designator:" + designator : "";

    /// <summary>Names a component that has no schematic link, board UniqueID or designator. Twin: pcb_mirror._unkeyed_component_review.</summary>
    private static string UnkeyedComponentReview(JsonObject component)
    {
        var at = component["at_nm"] as JsonArray;
        long Coord(int index) => at is { Count: > 1 } && at[index] is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
        string Text(string name) => component[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        return $"Component without schematic link, board UniqueID or designator (at x={Coord(0)} y={Coord(1)} nm, side {Text("side")}, comment '{Text("comment")}') is observe-only, with the pads, keepouts and dimensions it owns.";
    }

    private static string Mint(string prefix, string seed) => prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(seed))).ToLowerInvariant()[..20];
    public static int KeepoutOwnershipIndex(string address)
    {
        const string derived = "pcb/keepout/u-";
        if (address.StartsWith(derived, StringComparison.Ordinal) && int.TryParse(address[derived.Length..], System.Globalization.NumberStyles.HexNumber, null, out var encoded)
            && IsKeepoutOwnershipIndex(encoded))
            return encoded;
        var item = BitConverter.ToUInt16(SHA256.HashData(Encoding.UTF8.GetBytes("pcb-keepout-item:" + address)));
        if (item == 0)
            item = 1;
        return unchecked((int)0x6B4F0000) | item;
    }
    /// <summary>Prior keepout identities: the provider UnionIndex each prior address owns (unambiguous ones only) and native UniqueIDs.</summary>
    public static (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) KeepoutPrior(IEnumerable<JsonObject> prior)
    {
        var keepouts = prior.Where(resource => resource["resource_type"]?.GetValue<string>() == "keepout" && resource["address"] is JsonValue).ToArray();
        var ownership = keepouts.GroupBy(resource => KeepoutOwnershipIndex(resource["address"]!.GetValue<string>()))
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single()["address"]!.GetValue<string>());
        return (ownership, IndexPrior(keepouts, "keepout", resource => resource["altium"]?["properties"]?["native_unique_id"]?.GetValue<string>()));
    }

    /// <summary>
    /// The mirror address of a native keepout snapshot row. A provider UnionIndex keeps the prior address that owns it (so a
    /// keepout written for a pulled k- address reads back under that address), else names its u- address; then the prior
    /// native UniqueID; then a semantic mint of the row. ProviderOwned is true for the UnionIndex cases.
    /// </summary>
    public static (string Address, bool ProviderOwned) KeepoutAddress(JsonObject keepout, (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) prior)
    {
        var uniqueId = keepout["unique_id"]?.GetValue<string>() ?? "";
        var ownershipIndex = keepout["ownership_index"]?.GetValue<int>() ?? 0;
        var managed = prior.Ownership.GetValueOrDefault(ownershipIndex)
            ?? (IsKeepoutOwnershipIndex(ownershipIndex) ? "pcb/keepout/u-" + ownershipIndex.ToString("x8") : null);
        if (managed is not null)
            return (managed, true);
        return ((uniqueId.Length > 0 ? prior.UniqueId.GetValueOrDefault(uniqueId) : null) ?? Mint("pcb/keepout/k-", CanonicalSeed(keepout)), false);
    }
    /// <summary>
    /// The mirror addresses of a set of native keepout rows (index-aligned with <paramref name="rows"/>). Provider-owned rows
    /// are visited first, then the rest, each in canonical order; a row whose <see cref="KeepoutAddress"/> is already taken (identical rows without a UniqueID, or a
    /// shared prior identity) gets a deterministic occurrence disambiguator and is never provider-owned. Identical rows are
    /// interchangeable, so a re-pull of an unchanged board, in any input order, gives the same addresses. The pull projection
    /// and the keepout writer both use this, so the plan and the apply agree.
    /// </summary>
    public static (string Address, bool ProviderOwned, int Occurrence)[] KeepoutAddresses(IReadOnlyList<JsonObject> rows,
        (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) prior) =>
        DistinctAddresses(rows, row => KeepoutAddress(row, prior), "pcb/keepout/k-");
    /// <summary>The mirror addresses of a set of native dimension rows (same joint rule as <see cref="KeepoutAddresses"/>).</summary>
    public static (string Address, bool ProviderOwned, int Occurrence)[] DimensionAddresses(IReadOnlyList<JsonObject> rows,
        (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) prior) =>
        DistinctAddresses(rows, row => DimensionAddress(row, prior), "pcb/dimension/d-");
    /// <summary>
    /// The shared address rule for primitive families whose address can be a row hash (no native UniqueID to tell copies
    /// apart): index-aligned with <paramref name="rows"/>, provider-owned rows first, then the rest, each group visited in
    /// canonical (compact JSON, ordinal) order; the first row keeps its <paramref name="address"/>, every later row that repeats a taken address gets
    /// <paramref name="mintPrefix"/> + hash(row JSON + "\n#" + occurrence) and is never provider-owned. Identical rows are
    /// interchangeable, so a re-pull in any input order gives the same addresses. Python twin: pcb_mirror._distinct_addresses.
    /// </summary>
    public static (string Address, bool ProviderOwned, int Occurrence)[] DistinctAddresses(IReadOnlyList<JsonObject> rows,
        Func<JsonObject, (string Address, bool ProviderOwned)> address, string mintPrefix)
    {
        var result = new (string Address, bool ProviderOwned, int Occurrence)[rows.Count];
        var used = new HashSet<string>(StringComparer.Ordinal);
        var claimed = rows.Select(address).ToArray();
        // Provider-owned rows claim their recorded address first, so an unowned identical twin never takes it.
        foreach (var index in Enumerable.Range(0, rows.Count).OrderBy(index => claimed[index].ProviderOwned ? 0 : 1)
                     .ThenBy(index => CanonicalSeed(rows[index]), StringComparer.Ordinal))
        {
            var (rowAddress, providerOwned) = claimed[index];
            var occurrence = 1;
            if (!used.Add(rowAddress))
            {
                var seed = CanonicalSeed(rows[index]);
                do
                    rowAddress = Mint(mintPrefix, seed + "\n#" + ++occurrence);
                while (!used.Add(rowAddress));
                providerOwned = false;
            }
            result[index] = (rowAddress, providerOwned, occurrence);
        }
        return result;
    }
    public static int DimensionOwnershipIndex(string address)
    {
        const string derived = "pcb/dimension/u-";
        if (address.StartsWith(derived, StringComparison.Ordinal) && int.TryParse(address[derived.Length..], System.Globalization.NumberStyles.HexNumber, null, out var encoded)
            && IsDimensionOwnershipIndex(encoded))
            return encoded;
        var item = BitConverter.ToUInt16(SHA256.HashData(Encoding.UTF8.GetBytes("pcb-dimension-item:" + address)));
        if (item == 0)
            item = 1;
        return unchecked((int)0x644D0000) | item;
    }
    /// <summary>Prior dimension identities: the provider UnionIndex each prior address owns (unambiguous ones only) and native UniqueIDs.</summary>
    public static (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) DimensionPrior(IEnumerable<JsonObject> prior)
    {
        var dimensions = prior.Where(resource => resource["resource_type"]?.GetValue<string>() == "dimension" && resource["address"] is JsonValue).ToArray();
        var ownership = dimensions.GroupBy(resource => DimensionOwnershipIndex(resource["address"]!.GetValue<string>()))
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single()["address"]!.GetValue<string>());
        return (ownership, IndexPrior(dimensions, "dimension", resource => resource["altium"]?["properties"]?["native_unique_id"]?.GetValue<string>()));
    }
    /// <summary>The mirror address of a native dimension snapshot row (same identity rules as <see cref="KeepoutAddress"/>).</summary>
    public static (string Address, bool ProviderOwned) DimensionAddress(JsonObject dimension, (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) prior)
    {
        var uniqueId = dimension["unique_id"]?.GetValue<string>() ?? "";
        var ownershipIndex = dimension["ownership_index"]?.GetValue<int>() ?? 0;
        var managed = prior.Ownership.GetValueOrDefault(ownershipIndex)
            ?? (IsDimensionOwnershipIndex(ownershipIndex) ? "pcb/dimension/u-" + ownershipIndex.ToString("x8") : null);
        if (managed is not null)
            return (managed, true);
        return ((uniqueId.Length > 0 ? prior.UniqueId.GetValueOrDefault(uniqueId) : null) ?? Mint("pcb/dimension/d-", CanonicalSeed(dimension)), false);
    }
    /// <summary>Free board primitive families (C04) and their provider UnionIndex namespaces ("TX", "FL", "RG"). Python twin:
    /// pcb_mirror.FREE_PRIMITIVE_NAMESPACES.</summary>
    public static readonly string[] FreePrimitiveFamilies = ["text", "fill", "region"];
    private static int FreePrimitiveNamespace(string family) => family switch
    {
        "text" => 0x54580000,
        "fill" => 0x464C0000,
        "region" => 0x52470000,
        _ => throw new InvalidDataException("Not a free primitive family: " + family)
    };
    private static string FreePrimitiveMint(string family) => "pcb/" + family + "/" + family[0] + "-";
    public static bool IsFreePrimitiveOwnershipIndex(string family, int value) => (value & 0x7fff0000) == FreePrimitiveNamespace(family);
    public static int FreePrimitiveOwnershipIndex(string family, string address)
    {
        var derived = "pcb/" + family + "/u-";
        if (address.StartsWith(derived, StringComparison.Ordinal) && int.TryParse(address[derived.Length..], System.Globalization.NumberStyles.HexNumber, null, out var encoded)
            && IsFreePrimitiveOwnershipIndex(family, encoded))
            return encoded;
        var item = BitConverter.ToUInt16(SHA256.HashData(Encoding.UTF8.GetBytes("pcb-" + family + "-item:" + address)));
        if (item == 0)
            item = 1;
        return FreePrimitiveNamespace(family) | item;
    }
    /// <summary>Prior identities of one free primitive family: the provider UnionIndex each prior address owns (unambiguous ones only) and native UniqueIDs.</summary>
    public static (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) FreePrimitivePrior(string family, IEnumerable<JsonObject> prior)
    {
        var rows = prior.Where(resource => resource["resource_type"]?.GetValue<string>() == family && resource["address"] is JsonValue).ToArray();
        var ownership = rows.GroupBy(resource => FreePrimitiveOwnershipIndex(family, resource["address"]!.GetValue<string>()))
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single()["address"]!.GetValue<string>());
        return (ownership, IndexPrior(rows, family, resource => resource["altium"]?["properties"]?["native_unique_id"]?.GetValue<string>()));
    }
    /// <summary>The mirror address of a free primitive snapshot row (same identity rules as <see cref="DimensionAddress"/>).</summary>
    public static (string Address, bool ProviderOwned) FreePrimitiveAddress(string family, JsonObject row, (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) prior)
    {
        var uniqueId = row["unique_id"]?.GetValue<string>() ?? "";
        var ownershipIndex = row["ownership_index"]?.GetValue<int>() ?? 0;
        var managed = prior.Ownership.GetValueOrDefault(ownershipIndex)
            ?? (IsFreePrimitiveOwnershipIndex(family, ownershipIndex) ? "pcb/" + family + "/u-" + ownershipIndex.ToString("x8") : null);
        if (managed is not null)
            return (managed, true);
        return ((uniqueId.Length > 0 ? prior.UniqueId.GetValueOrDefault(uniqueId) : null) ?? Mint(FreePrimitiveMint(family), CanonicalSeed(row)), false);
    }
    /// <summary>The mirror addresses of one family's free primitive rows (joint rule of <see cref="DistinctAddresses"/>); the
    /// projector and the host writer both use this, so the plan and the apply agree.</summary>
    public static (string Address, bool ProviderOwned, int Occurrence)[] FreePrimitiveAddresses(string family, IReadOnlyList<JsonObject> rows,
        (Dictionary<int, string> Ownership, Dictionary<string, string> UniqueId) prior) =>
        DistinctAddresses(rows, row => FreePrimitiveAddress(family, row, prior), FreePrimitiveMint(family));
    public static bool IsDimensionOwnershipIndex(int value) => (value & 0x7fff0000) == unchecked((int)0x644D0000);
    public static bool IsKeepoutOwnershipIndex(int value) => (value & 0x7fff0000) == unchecked((int)0x6B4F0000);
    private static string Escape(string value) => Uri.EscapeDataString(value.Normalize(NormalizationForm.FormC)).Replace("%", "~", StringComparison.Ordinal).ToLowerInvariant();
    private static string EndpointKey(IEnumerable<string> values) => string.Join("\n", values.Order(StringComparer.Ordinal));
    private static void AddBlocker(JsonArray blockers, string code, string address, string message, string capability, JsonNode native) => blockers.Add(new JsonObject
    {
        ["id"] = Mint("loss-", code + ":" + address),
        ["code"] = code,
        ["address"] = address,
        ["message"] = message,
        ["capability"] = capability,
        ["native"] = native.DeepClone()
    });
    private static void AddReviewed(JsonArray reviewed, string address, string code, string review) => reviewed.Add(new JsonObject { ["address"] = address, ["code"] = code, ["review"] = review });
    private static void RequireHash(string? value, string label)
    {
        if (value is null || value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid " + label + ".");
    }
}

internal static class LayerUsersExtensions
{
    /// <summary>Adds layer_users (H215) only when some layer has users, so boards without any keep their hashes.</summary>
    internal static JsonObject WithLayerUsers(this JsonObject properties, JsonObject layerUsers)
    {
        if (layerUsers.Count > 0)
            properties["layer_users"] = layerUsers;
        return properties;
    }

    /// <summary>Adds layer_removal (STACK-APPLY8) only when some plane has split planes, so other boards keep their hashes.</summary>
    internal static JsonObject WithLayerRemoval(this JsonObject properties, JsonObject layerRemoval)
    {
        if (layerRemoval.Count > 0)
            properties["layer_removal"] = layerRemoval;
        return properties;
    }
}
