using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>Mirror-first native PcbDoc pull into the shared IR-v2 Merkle store.</summary>
internal static class PcbMirrorActions
{
    internal static object Pull(IClient client, JsonElement parameters)
    {
        using var profPull = Prof.Span("design_pcb.pull");
        JsonFields.Only(parameters, "design.pcb.pull params", "path", "output_directory", "snapshot_path", "policy_hash", "force_refresh", "identity_seed_bundle_path", "select");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        if (File.Exists(output))
            throw new ApiException(400, "BUNDLE_OUTPUT_NOT_DIRECTORY", output);
        if (MirrorBundleTarget.Check(output, path, "pcbdoc") is { } unsafeTarget)
            throw new ApiException(409, "BUNDLE_OUTPUT_UNSAFE", "Refused output_directory: " + unsafeTarget.Hint, MirrorBundleTarget.Details(unsafeTarget));
        var policyHash = JsonFields.String(parameters, "policy_hash") ?? PcbMirrorCodec.DefaultPolicyHash;
        RequireQualifiedHash(policyHash, "policy_hash");
        var copperSelect = CopperSelect(parameters);
        var nativeHash = "sha256:" + FileHash(path);
        var manifestPath = Path.Combine(output, "manifest.json");
        JsonObject? priorCollections = null;
        if (File.Exists(manifestPath))
        {
            try
            {
                var priorManifest = JsonNode.Parse(File.ReadAllBytes(manifestPath)) as JsonObject;
                if (!JsonFields.Bool(parameters, "force_refresh", false)
                    && priorManifest?["native"]?["sha256"]?.GetValue<string>() == nativeHash
                    && priorManifest["native"]?["provider_fingerprint"]?.GetValue<string>() == PcbMirrorCodec.ProviderFingerprint
                    && priorManifest["policy_hash"]?.GetValue<string>() == policyHash)
                {
                    var verified = DesignMerkle.VerifyBundle(manifestPath, output);
                    return Scoped(new
                    {
                        status = "cache-hit",
                        path,
                        output_directory = output,
                        native_sha256 = nativeHash,
                        manifest_hash = priorManifest["content_hash"]?.GetValue<string>(),
                        verified,
                        altium_object_model_touched = false,
                        dirty_resource_count = 0,
                        authority = "native file hash + provider fingerprint + policy hash short-circuit over recursively verified observed bundle"
                    }, output, copperSelect);
                }
                priorCollections = DesignMerkle.ReadCollections(manifestPath, output);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or IOException)
            {
                throw new ApiException(409, "PRIOR_PCB_MIRROR_INVALID", "Existing PcbDoc mirror cannot be trusted or reused.", new
                {
                    output,
                    error = error.Message
                });
            }
        }
        if (JsonFields.String(parameters, "identity_seed_bundle_path") is string identitySeedRoot)
        {
            identitySeedRoot = config.RequireAllowedPath(identitySeedRoot);
            var identitySeedManifest = Path.Combine(identitySeedRoot, "manifest.json");
            _ = DesignMerkle.VerifyBundle(identitySeedManifest, identitySeedRoot);
            priorCollections = DesignMerkle.ReadCollections(identitySeedManifest, identitySeedRoot);
        }

        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Pull requires saved native PcbDoc state.", new
            {
                path
            });
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var before = FileHash(path);
        JsonObject snapshot;
        using (Prof.Span("design_pcb.pull.snapshot"))
            snapshot = Snapshot(path, board, before);
        var after = FileHash(path);
        if (before != after || document.GetModified())
            throw new ApiException(500, "READ_ONLY_PULL_MUTATED_DOCUMENT", "PcbDoc changed during read-only pull.", new
            {
                before,
                after,
                modified = document.GetModified()
            });
        if (JsonFields.String(parameters, "snapshot_path") is string snapshotPath)
        {
            snapshotPath = config.RequireAllowedPath(snapshotPath);
            if (!snapshotPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "SNAPSHOT_EXTENSION_INVALID", snapshotPath);
            DesignMerkle.WriteBomFree(snapshotPath, snapshot, true);
        }

        var profProject = Prof.Span("design_pcb.pull.project");
        var projected = PcbMirrorCodec.Project(snapshot, priorCollections, policyHash);
        profProject.Dispose();
        var stage = output + ".stage-" + Guid.NewGuid().ToString("N");
        var backup = output + ".previous-" + Guid.NewGuid().ToString("N");
        try
        {
            var profBuild = Prof.Span("design_pcb.pull.build_bundle");
            var built = DesignMerkle.BuildBundle(projected.BundleInput, stage);
            profBuild.Dispose();
            var profVerify = Prof.Span("design_pcb.pull.verify_bundle");
            var verified = DesignMerkle.VerifyBundle(Path.Combine(stage, "manifest.json"), stage);
            profVerify.Dispose();
            if (Directory.Exists(output))
                Directory.Move(output, backup);
            Directory.Move(stage, output);
            if (Directory.Exists(backup))
                Directory.Delete(backup, true);
            var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(output, "manifest.json"))) as JsonObject
                ?? throw new InvalidDataException("Published PcbDoc manifest is invalid.");
            return Scoped(new
            {
                status = "pulled",
                path,
                output_directory = output,
                native_sha256 = "sha256:" + before,
                manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                provider_fingerprint = PcbMirrorCodec.ProviderFingerprint,
                dirty_resource_count = projected.DirtyAddresses.Length,
                dirty_addresses = projected.DirtyAddresses,
                reused_resource_count = projected.ReusedAddresses.Length,
                reused_addresses = projected.ReusedAddresses,
                removed_resource_count = projected.RemovedAddresses.Length,
                removed_addresses = projected.RemovedAddresses,
                loss_complete = projected.BundleInput["loss_report"]?["complete"]?.GetValue<bool>(),
                loss_blocker_count = projected.BundleInput["loss_report"]?["blockers"]?.AsArray().Count,
                object_count = built["object_count"]?.GetValue<int>(),
                verified,
                altium_object_model_touched = true,
                read_only_unchanged = true,
                authority = "single serial native board iterator plus shared .NET identity projection and recursively verified IR-v2 Merkle publication"
            }, output, copperSelect);
        }
        catch
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, true);
            if (!Directory.Exists(output) && Directory.Exists(backup))
                Directory.Move(backup, output);
            throw;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex CopperAddress = new(@"^pcb\.copper\.net\[(""(?:[^""\\]|\\.)*"")\]$");

    // Scoped copper pull (preview): null = not requested; an empty set = the whole pcb.copper scope.
    internal static HashSet<string>? CopperSelect(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("select", out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        var items = JsonFields.Strings(parameters, "select");
        if (items.Length == 0)
            throw new ApiException(400, "SELECT_EMPTY", "select needs at least one address: pcb.copper or pcb.copper.net[\"<net>\"].");
        // Altium net names are case-insensitive: "gnd" selects the net GND (replies carry the canonical name).
        var nets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var text = item.Trim();
            if (text == "pcb.copper")
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var match = CopperAddress.Match(text);
            string? name = null;
            if (match.Success)
            {
                try { name = JsonNode.Parse(match.Groups[1].Value)?.GetValue<string>(); }
                catch (JsonException) { name = null; }
            }
            if (string.IsNullOrEmpty(name))
                throw new ApiException(400, "SELECT_ADDRESS_INVALID", "Not a copper address: " + item, new { address = item });
            nets.Add(name);
        }
        return nets;
    }

    // Adds the selected nets' observed route rows (read back from the verified bundle) to a pull result.
    private static object Scoped(object result, string output, HashSet<string>? select)
    {
        if (select is null)
            return result;
        var node = JsonSerializer.SerializeToNode(result, JsonOptions.Default) as JsonObject
            ?? throw new InvalidDataException("Pull result is not an object.");
        var collections = DesignMerkle.ReadCollections(Path.Combine(output, "manifest.json"), output);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var net in collections["nets"]?.AsArray() ?? new JsonArray())
        {
            if (net?["address"]?.GetValue<string>() is string netAddress && net["spec"]?["net_name"]?.GetValue<string>() is string netName)
                names[netAddress] = netName;
        }
        foreach (var wanted in select)
        {
            var matches = names.Values.Where(name => string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            if (matches.Length > 1)
                throw new ApiException(400, "SELECT_AMBIGUOUS", "Net names differ only by case: " + string.Join(", ", matches), new { net = wanted, matches });
        }
        var rows = new JsonArray();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var route in collections["routes"]?.AsArray() ?? new JsonArray())
        {
            var routeAddress = route?["address"]?.GetValue<string>() ?? "";
            var suffix = routeAddress.StartsWith("pcb/route/", StringComparison.Ordinal) ? routeAddress["pcb/route/".Length..] : routeAddress;
            if (!names.TryGetValue("pcb/net/" + suffix, out var name) || (select.Count > 0 && !select.Contains(name)))
                continue;
            found.Add(name);
            rows.Add(new JsonObject { ["net"] = name, ["segments"] = route!["segments"]?.DeepClone() });
        }
        node["copper_scope"] = "pcb.copper";
        node["copper_routes"] = rows;
        node["copper_components"] = CopperComponents(collections, select);
        node["copper_missing"] = new JsonArray(select.Where(name => !found.Contains(name)).OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => (JsonNode?)JsonValue.Create(name)).ToArray());
        return node;
    }

    // MOVEPADS3 (H255): placement + pad nets of every part that owns a pad on a selected net (all nets for the whole
    // pcb.copper scope), from the verified bundle: plan-copper compares them with the copper state to derive moved
    // parts. Pad names come from the endpoint address (escaped, lower case): plan-copper matches pads case-insensitively.
    internal static JsonArray CopperComponents(JsonObject collections, HashSet<string> select)
    {
        var parts = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var component in collections["components"]?.AsArray() ?? new JsonArray())
        {
            if (component?["address"]?.GetValue<string>() is string componentAddress && component["spec"] is JsonObject spec)
                parts[componentAddress] = spec;
        }
        var pads = new Dictionary<string, List<(string Pad, string Net)>>(StringComparer.Ordinal);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var net in collections["nets"]?.AsArray() ?? new JsonArray())
        {
            var netName = net?["spec"]?["net_name"]?.GetValue<string>() ?? "";
            foreach (var endpoint in net?["spec"]?["endpoint_addresses"]?.AsArray() ?? new JsonArray())
            {
                var text = endpoint?.GetValue<string>() ?? "";
                var cut = text.LastIndexOf("/pad/", StringComparison.Ordinal);
                if (cut <= 0 || !parts.ContainsKey(text[..cut]))
                    continue;
                var owner = text[..cut];
                if (!pads.TryGetValue(owner, out var list))
                    pads[owner] = list = [];
                list.Add((Uri.UnescapeDataString(text[(cut + "/pad/".Length)..].Replace("~", "%", StringComparison.Ordinal)), netName));
                if (select.Count == 0 || select.Contains(netName))
                    wanted.Add(owner);
            }
        }
        var rows = new List<JsonObject>();
        foreach (var owner in wanted)
        {
            var spec = parts[owner];
            var part = spec["designator"]?.GetValue<string>() ?? "";
            if (part.Length == 0)
                continue;
            rows.Add(new JsonObject
            {
                ["part"] = part,
                ["at_nm"] = spec["at_nm"]?.DeepClone(),
                ["rotation_udeg"] = spec["rotation_udeg"]?.DeepClone(),
                ["side"] = spec["side"]?.DeepClone(),
                ["pads"] = new JsonArray(pads[owner].OrderBy(item => item.Pad, StringComparer.Ordinal).ThenBy(item => item.Net, StringComparer.Ordinal)
                    .Select(item => (JsonNode?)new JsonObject { ["pad"] = item.Pad, ["net"] = item.Net }).ToArray())
            });
        }
        return new JsonArray(rows.OrderBy(row => row["part"]!.GetValue<string>(), StringComparer.Ordinal).Select(row => (JsonNode?)row).ToArray());
    }

    private static JsonObject Snapshot(string path, PCB.IPCB_Board board, string nativeHash)
    {
        var components = new List<JsonObject>();
        var nets = new List<JsonObject>();
        var classes = new List<JsonObject>();
        var rules = new List<JsonObject>();
        var differentialPairs = new List<JsonObject>();
        var fromTos = new List<JsonObject>();
        var rooms = new List<JsonObject>();
        var viaProfiles = ViaProfiles(board);
        var impedanceProfiles = ImpedanceProfiles(board);
        var polygons = new List<JsonObject>();
        var keepouts = new List<JsonObject>();
        var dimensions = new List<JsonObject>();
        var freePrimitives = new List<JsonObject>();
        var endpoints = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        var routes = new Dictionary<string, List<JsonObject>>(StringComparer.OrdinalIgnoreCase);
        var observedOnly = new Dictionary<string, int>(StringComparer.Ordinal);
        var blockers = new JsonArray();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var objectId = (PCB.TObjectId)primitive.Internal_GetState_ObjectID();
                if (PcbKeepoutState.IsKeepout(primitive))
                {
                    var keepout = PcbKeepoutState.Snapshot(board, primitive);
                    // A footprint's own keepout moves with its component: tag it like footprint copper so a placement
                    // apply can tell it from a board keepout.
                    if (PCB.IPCB_PrimitiveHelper.GetState_Component(primitive) is { } keepoutOwner)
                        keepout["component_key"] = ComponentKey(keepoutOwner);
                    keepouts.Add(keepout);
                    continue;
                }
                // Free board text/fill/region (C04) are design.pcb resources; owned ones stay counted below.
                if (PcbFreePrimitiveState.IsFree(primitive))
                {
                    freePrimitives.Add(PcbFreePrimitiveState.Snapshot(board, primitive));
                    continue;
                }
                switch (AltiumEnum.NameOf(objectId))
                {
                    case "eComponentObject":
                        components.Add(Component((PCB.IPCB_Component)primitive));
                        break;
                    case "eNetObject":
                        var net = (PCB.IPCB_Net)primitive;
                        nets.Add(new JsonObject { ["name"] = net.GetState_Name() ?? "", ["unique_id"] = net.GetState_UniqueId() ?? "" });
                        break;
                    case "ePadObject":
                        var pad = (PCB.IPCB_Pad)primitive;
                        var padNet = RoomActions.NetName(primitive);
                        var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(primitive);
                        if (padNet is not null && owner is not null)
                        {
                            if (!endpoints.TryGetValue(padNet, out var rows))
                                endpoints[padNet] = rows = [];
                            rows.Add(new JsonObject { ["component_key"] = ComponentKey(owner), ["pad"] = pad.GetState_Name() ?? "" });
                        }
                        observedOnly["pad"] = observedOnly.GetValueOrDefault("pad") + 1;
                        break;
                    case "eTrackObject":
                    case "eArcObject":
                    case "eViaObject":
                        var routeNet = RoomActions.NetName(primitive);
                        if (routeNet is null)
                        {
                            observedOnly[RoomActions.Family(primitive)] = observedOnly.GetValueOrDefault(RoomActions.Family(primitive)) + 1;
                            break;
                        }
                        if (!routes.TryGetValue(routeNet, out var segments))
                            routes[routeNet] = segments = [];
                        segments.Add(RouteSegment(board, primitive, routeNet));
                        break;
                    case "eClassObject":
                        classes.Add(Class((PCB.IPCB_ObjectClass)primitive));
                        break;
                    case "eRuleObject":
                        var rule = (PCB.IPCB_Rule)primitive;
                        if (PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
                            rooms.Add(Room((PCB.IPCB_ConfinementConstraint)rule));
                        else
                            rules.Add(Rule(rule, board));
                        break;
                    case "ePolyObject":
                        polygons.Add(Polygon(board, (PCB.IPCB_Polygon)primitive));
                        break;
                    case "eViolationObject":
                        observedOnly["violation"] = observedOnly.GetValueOrDefault("violation") + 1;
                        break;
                    // Altium materializes ratsnest connection records from the compiled
                    // net topology.  They are derived display/navigation state: the
                    // managed authority is the net endpoint membership above, never an
                    // independently writable connection primitive.
                    case "eConnectionObject":
                        observedOnly["connection"] = observedOnly.GetValueOrDefault("connection") + 1;
                        break;
                    case "eComponentBodyObject":
                        observedOnly["component-body"] = observedOnly.GetValueOrDefault("component-body") + 1;
                        break;
                    case "eTextObject":
                        observedOnly["text"] = observedOnly.GetValueOrDefault("text") + 1;
                        break;
                    case "eFillObject":
                        observedOnly["fill"] = observedOnly.GetValueOrDefault("fill") + 1;
                        break;
                    case "eRegionObject":
                        observedOnly["region"] = observedOnly.GetValueOrDefault("region") + 1;
                        break;
                    case "eDimensionObject":
                        var dimension = PcbDimensionState.Snapshot(board, primitive);
                        if (PCB.IPCB_PrimitiveHelper.GetState_Component(primitive) is { } dimensionOwner)
                            dimension["component_key"] = ComponentKey(dimensionOwner);
                        dimensions.Add(dimension);
                        break;
                    case "eDifferentialPairObject":
                        differentialPairs.Add(DifferentialPair((PCB.IPCB_DifferentialPair)primitive));
                        break;
                    case "eFromToObject":
                        fromTos.Add(FromTo((PCB.IPCB_FromTo)primitive));
                        break;
                    // AD materializes an internal-plane layer as one or more split-plane
                    // records even when the user only assigned the layer's net. The
                    // authoritative M7 state is the layer-stack plane_net_address; the
                    // derived segmentation stays visible but observe-only until polygon
                    // intent is promoted in M12.
                    case "eSplitPlaneObject":
                        observedOnly["split-plane"] = observedOnly.GetValueOrDefault("split-plane") + 1;
                        break;
                    default:
                        var family = objectId.ToString();
                        blockers.Add(new JsonObject
                        {
                            ["id"] = "native-family-" + ((int)objectId).ToString(),
                            ["code"] = "PCB_OBJECT_FAMILY_UNMAPPED",
                            ["address"] = "pcb/native/" + ((int)objectId).ToString(),
                            ["message"] = "Native PcbDoc object family is not mapped by the mirror codec.",
                            ["capability"] = "observe",
                            ["native"] = new JsonObject { ["object_id"] = (int)objectId, ["object_kind"] = AltiumKinds.PcbObject((int)objectId), ["family"] = family }
                        });
                        break;
                }
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        foreach (var net in nets)
        {
            var name = net["name"]!.GetValue<string>();
            net["endpoints"] = new JsonArray((endpoints.GetValueOrDefault(name) ?? []).OrderBy(item => item.ToJsonString(), StringComparer.Ordinal).Select(item => (JsonNode?)item).ToArray());
        }
        var routeRows = new JsonArray();
        foreach (var (netName, values) in routes.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = values.OrderBy(value => value.ToJsonString(), StringComparer.Ordinal).ToArray();
            var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var segment in ordered)
            {
                var seed = segment.ToJsonString();
                var occurrence = occurrences.GetValueOrDefault(seed);
                occurrences[seed] = occurrence + 1;
                segment["id"] = "s-" + ShortHash(seed + "#" + occurrence.ToString());
            }
            routeRows.Add(new JsonObject { ["net_name"] = netName, ["segments"] = new JsonArray(ordered.Select(value => (JsonNode?)value).ToArray()) });
        }
        var reviewed = new JsonArray(observedOnly.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (JsonNode?)new JsonObject
        {
            ["address"] = "pcb/observed-family/" + pair.Key,
            ["code"] = "NATIVE_FAMILY_REVIEWED_OBSERVE_ONLY",
            ["review"] = pair.Key == "violation" ? $"{pair.Value} derived native DRC markers are retained by check surfaces." : $"{pair.Value} native {pair.Key} objects are inventoried but not yet projected as managed semantic resources."
        }).ToArray());
        var documentResources = PcbDocumentResources.Snapshot(board);
        return new JsonObject
        {
            ["schema"] = PcbMirrorCodec.SnapshotSchema,
            ["version"] = DesignMerkle.Version,
            ["document_id"] = "pcbdoc:" + Path.GetFileName(path).Normalize(NormalizationForm.FormC),
            ["document_name"] = Path.GetFileName(path),
            ["path"] = path,
            ["native_sha256"] = "sha256:" + nativeHash,
            ["layers"] = Layers(board),
            ["outline"] = Outline(board),
            ["document_state"] = documentResources["document"]?.DeepClone(),
            ["user_grids"] = documentResources["user_grids"]?.DeepClone(),
            ["guides"] = documentResources["guides"]?.DeepClone(),
            ["layer_sets"] = documentResources["layer_sets"]?.DeepClone(),
            ["components"] = new JsonArray(components.OrderBy(item => item["correlation_key"]?.GetValue<string>(), StringComparer.Ordinal).Select(item => (JsonNode?)item).ToArray()),
            ["nets"] = new JsonArray(nets.OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase).Select(item => (JsonNode?)item).ToArray()),
            ["classes"] = new JsonArray(classes.OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase).Select(item => (JsonNode?)item).ToArray()),
            ["differential_pairs"] = new JsonArray(differentialPairs.OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase).Select(item => (JsonNode?)item).ToArray()),
            ["from_tos"] = new JsonArray(fromTos.OrderBy(item => item["unique_id"]?.GetValue<string>(), StringComparer.Ordinal).Select(item => (JsonNode?)item).ToArray()),
            ["via_profiles"] = viaProfiles,
            ["impedance_profiles"] = impedanceProfiles,
            ["rules"] = new JsonArray(rules.OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase).Select(item => (JsonNode?)item).ToArray()),
            ["rooms"] = new JsonArray(rooms.OrderBy(item => item["name"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase).Select(item => (JsonNode?)item).ToArray()),
            ["polygons"] = new JsonArray(polygons.OrderBy(item => item["semantic_key"]?.GetValue<string>(), StringComparer.Ordinal).Select(item => (JsonNode?)item).ToArray()),
            ["dimensions"] = new JsonArray(dimensions.OrderBy(item => item.ToJsonString(), StringComparer.Ordinal).Select(item => (JsonNode?)item).ToArray()),
            ["keepouts"] = new JsonArray(keepouts.OrderBy(item => item.ToJsonString(), StringComparer.Ordinal).Select(item => (JsonNode?)item).ToArray()),
            ["free_primitives"] = new JsonArray(freePrimitives.OrderBy(item => item.ToJsonString(), StringComparer.Ordinal).Select(item => (JsonNode?)item).ToArray()),
            ["routes"] = routeRows,
            ["reviewed_observe_only"] = reviewed,
            ["loss_blockers"] = blockers,
            ["authority"] = "single serial IPCB_BoardIterator snapshot; typed native geometry; no setters/save/focus"
        };
    }

    private static JsonArray ViaProfiles(PCB.IPCB_Board board)
    {
        var result = new JsonArray();
        var library = PCB.IPCB_BoardHelper.GetState_PadViaLibrary(board);
        if (library is null)
            return result;
        for (var index = 0; index < library.GetState_Count(); index++)
        {
            var template = PCB.IPCB_PadViaLibraryHelper.GetState_Template(library, index);
            if (AltiumCast.ViaTemplate(template) is not { } via)
                continue;
            var stack = new JsonArray();
            for (var stackIndex = 0; stackIndex < via.StackDataCount(); stackIndex++)
            {
                var data = PCB.IPCB_ViaTemplateHelper.GetState_StackData(via, stackIndex);
                if (data is null)
                    continue;
                var layer = PCB.IPCB_ViaTemplateStackDataHelper.GetState_Layer(data);
                stack.Add(new JsonObject
                {
                    ["layer_id"] = layer.GetID(),
                    ["layer_kind"] = AltiumKinds.Layer(Convert.ToInt64(layer.GetID())),
                    ["layer_name"] = board.LayerName(layer),
                    ["diameter_nm"] = NativeUnits.CoordToNanometers(data.GetState_Diameter())
                });
            }
            var structure = PCB.IPCB_ViaTemplateHelper.GetState_ViaStructure(via);
            result.Add(new JsonObject
            {
                ["name"] = template.GetState_TemplateName() ?? "",
                ["description"] = template.GetState_TemplateDescription() ?? "",
                ["template_id"] = template.GetState_TemplateID() ?? "",
                ["internal"] = template.GetState_Internal(),
                ["hole_nm"] = NativeUnits.CoordToNanometers(via.GetState_HoleSize()),
                ["mode"] = (int)PCB.IPCB_ViaTemplateHelper.GetState_Mode(via),
                ["tenting_top"] = via.GetState_IsTenting_Top(),
                ["tenting_bottom"] = via.GetState_IsTenting_Bottom(),
                ["manual_solder_mask"] = via.GetState_ManualSolderMask(),
                ["separate_mask_expansions"] = via.GetState_UseSeparateExpansions(),
                ["solder_mask_top_nm"] = NativeUnits.CoordToNanometers(via.GetState_SolderMaskExpansion()),
                ["solder_mask_bottom_nm"] = NativeUnits.CoordToNanometers(via.GetState_SolderMaskBottomExpansion()),
                ["solder_mask_from_hole_edge"] = via.GetState_SolderMaskHoleEdge(),
                ["stack"] = stack,
                ["via_structure_serialized"] = structure?.Serialize()
            });
        }
        return result;
    }

    private static JsonArray ImpedanceProfiles(PCB.IPCB_Board board)
    {
        var result = new JsonArray();
        if (PCB.IPCB_BoardHelper.GetState_MasterStack(board) is not PCB.IPCB_MasterLayerStack2 master)
            return result;
        for (var index = 0; index < master.GetImpedanceProfileCount(); index++)
        {
            var profile = PCB.IPCB_MasterLayerStack2Helper.GetImpedanceProfileByIndex(master, index);
            if (profile is null)
                continue;
            var traces = new JsonArray();
            var calculated = new JsonArray();
            for (var traceIndex = 0; traceIndex < profile.GetTraceImpedanceCount(); traceIndex++)
            {
                var trace = PCB.IPCB_ImpedanceProfileHelper.GetTraceImpedanceByIndex(profile, traceIndex);
                if (trace is null || !trace.GetState_IsEnabled())
                    continue;
                var layer = PCB.IPCB_TraceImpedanceHelper.GetState_Layer(trace);
                var top = PCB.IPCB_TraceImpedanceHelper.GetState_RefTopLayer(trace);
                var bottom = PCB.IPCB_TraceImpedanceHelper.GetState_RefBottomLayer(trace);
                traces.Add(new JsonObject
                {
                    ["signal_layer_id"] = layer.GetID(),
                    ["signal_layer_name"] = board.LayerName(layer),
                    ["reference_top_layer_id"] = top.GetID(),
                    ["reference_top_layer_name"] = board.LayerName(top),
                    ["reference_bottom_layer_id"] = bottom.GetID(),
                    ["reference_bottom_layer_name"] = board.LayerName(bottom),
                    ["trace_width_nm"] = NativeUnits.CoordToNanometers(trace.GetState_TraceWidth()),
                    ["trace_min_width_nm"] = NativeUnits.CoordToNanometers(trace.GetState_TraceMinWidth()),
                    ["trace_max_width_nm"] = NativeUnits.CoordToNanometers(trace.GetState_TraceMaxWidth()),
                    ["diff_pair_gap_nm"] = NativeUnits.CoordToNanometers(trace.GetState_DiffPairGap()),
                    ["diff_pair_min_gap_nm"] = NativeUnits.CoordToNanometers(trace.GetState_DiffPairMinGap()),
                    ["diff_pair_max_gap_nm"] = NativeUnits.CoordToNanometers(trace.GetState_DiffPairMaxGap()),
                    ["etch_factor_ppm"] = (long)Math.Round(trace.GetState_EtchFactor() * 1_000_000d),
                    ["use_solder_mask"] = trace.GetState_UseSolderMask()
                });
                calculated.Add(new JsonObject { ["signal_layer_id"] = layer.GetID(), ["calculated_milliohms"] = (long)Math.Round(trace.GetState_CalculatedImpedance() * 1000d), ["impedance_error_ppm"] = (long)Math.Round(trace.GetState_ImpedanceError() * 1_000_000d) });
            }
            result.Add(new JsonObject
            {
                ["name"] = profile.GetState_Name() ?? "",
                ["display_name"] = profile.GetState_DisplayName() ?? "",
                ["kind"] = profile.GetState_IsDiffPair() ? "differential" : "single-ended",
                ["target_milliohms"] = (long)Math.Round(profile.GetState_Impedance() * 1000d),
                ["tolerance_ppm"] = (long)Math.Round(profile.GetState_ImpedanceTolerance() * 10_000d),
                ["coplanar"] = profile.GetState_IsCoplanar(),
                ["traces"] = traces,
                ["calculated"] = calculated
            });
        }
        return result;
    }

    internal static JsonObject Component(PCB.IPCB_Component value)
    {
        var group = (PCB.IPCB_Group)value;
        var primitive = (PCB.IPCB_Primitive)value;
        // AD26 may serialize a bottom-side component as Bottom Layer while
        // normalizing FlippedOnLayer back to false. The native layer is the
        // authoritative side discriminator in that representation.
        var layer = PCB.IPCB_PrimitiveHelper.GetState_Layer(primitive);
        var bottom = value.GetState_FlippedOnLayer() || layer == AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");
        string? Optional(Func<string?> read)
        {
            try
            {
                return read();
            }
            catch { return null; }
        }
        var designator = PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text() ?? value.GetState_SourceDesignator() ?? "";
        var comment = PCB.IPCB_ComponentHelper.GetState_Comment(value)?.GetState_Text() ?? "";
        var sourceLibrary = Optional(value.GetState_SourceComponentLibrary);
        var sourceReference = Optional(value.GetState_SourceLibReference);
        return new JsonObject
        {
            ["correlation_key"] = ComponentKey(value),
            ["designator"] = designator,
            ["comment"] = comment,
            ["source_designator"] = value.GetState_SourceDesignator() ?? "",
            ["source_unique_id"] = value.GetState_SourceUniqueId() ?? "",
            ["source_hierarchical_path"] = value.GetState_SourceHierarchicalPath() ?? "",
            ["source_library"] = sourceLibrary,
            ["source_reference"] = sourceReference,
            ["library_address"] = string.IsNullOrWhiteSpace(sourceReference) ? "observe:unknown" : "library/component/" + Escape(sourceReference),
            ["side"] = bottom ? "bottom" : "top",
            ["at_nm"] = new JsonArray(NativeUnits.CoordToNanometers(group.GetState_XLocation()), NativeUnits.CoordToNanometers(group.GetState_YLocation())),
            ["rotation_udeg"] = NormalizeRotation(value.GetState_Rotation()),
            ["locked"] = !((PCB.IPCB_Primitive)value).GetState_Moveable(),
            ["primitive_lock"] = group.GetState_PrimitiveLock(),
            ["unique_id"] = value.GetState_UniqueId() ?? ""
        };
    }

    private static long NormalizeRotation(double degrees)
    {
        var value = (long)Math.Round(degrees * 1_000_000d) % 360_000_000L;
        return value < 0 ? value + 360_000_000L : value;
    }

    internal static string ComponentKey(PCB.IPCB_Component value)
    {
        var uid = value.GetState_SourceUniqueId() ?? "";
        var hierarchy = value.GetState_SourceHierarchicalPath() ?? "";
        var source = value.GetState_SourceDesignator() ?? "";
        if (uid.Length > 0)
            return "source-uid:" + uid;
        if (hierarchy.Length > 0 && source.Length > 0)
            return "hierarchy:" + hierarchy + "|designator:" + source;
        // Designator-only link: keyed for this pull, but the codec reports it as reviewed, not identity (OWN-2, H165).
        if (source.Length > 0)
            return PcbMirrorCodec.DesignatorOnlyKeyPrefix + source;
        // No schematic link at all (logo, fiducial, mounting hole): the codec's board-only key, so every row this
        // component owns (keepouts, dimensions, pads, footprint copper) and placement apply use the same key (SL1KEY2).
        return hierarchy.Length > 0 ? "" : PcbMirrorCodec.BoardOnlyKey(
            value.GetState_UniqueId(), PCB.IPCB_ComponentHelper.GetState_Name(value)?.GetState_Text());
    }

    internal static JsonObject RouteSegment(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, string netName)
    {
        var layer = RoomActions.LayerName(board, primitive) ?? "Multi-Layer";
        var common = new JsonObject { ["kind"] = RoomActions.Family(primitive), ["layer"] = layer, ["net_name"] = netName, ["union_id"] = primitive.GetState_UnionIndex() == 0 ? null : primitive.GetState_UnionIndex().ToString() };
        switch (AltiumEnum.NameOf((PCB.TObjectId)primitive.Internal_GetState_ObjectID()))
        {
            case "eTrackObject":
                var track = (PCB.IPCB_Track)primitive;
                common["start_nm"] = new JsonArray(NativeUnits.CoordToNanometers(track.GetState_X1()), NativeUnits.CoordToNanometers(track.GetState_Y1()));
                common["end_nm"] = new JsonArray(NativeUnits.CoordToNanometers(track.GetState_X2()), NativeUnits.CoordToNanometers(track.GetState_Y2()));
                common["width_nm"] = NativeUnits.CoordToNanometers(track.GetState_Width());
                break;
            case "eArcObject":
                var arc = (PCB.IPCB_Arc)primitive;
                common["center_nm"] = new JsonArray(NativeUnits.CoordToNanometers(arc.GetState_CenterX()), NativeUnits.CoordToNanometers(arc.GetState_CenterY()));
                common["radius_nm"] = NativeUnits.CoordToNanometers(arc.GetState_Radius());
                common["start_angle_udeg"] = (long)Math.Round(arc.GetState_StartAngle() * 1_000_000);
                common["end_angle_udeg"] = (long)Math.Round(arc.GetState_EndAngle() * 1_000_000);
                common["width_nm"] = NativeUnits.CoordToNanometers(arc.GetState_LineWidth());
                break;
            case "eViaObject":
                var via = (PCB.IPCB_Via)primitive;
                common["at_nm"] = new JsonArray(NativeUnits.CoordToNanometers(via.GetState_XLocation()), NativeUnits.CoordToNanometers(via.GetState_YLocation()));
                common["diameter_nm"] = NativeUnits.CoordToNanometers(via.GetState_Size());
                common["hole_diameter_nm"] = NativeUnits.CoordToNanometers(via.GetState_HoleSize());
                common["start_layer"] = LayerName(board, PCB.IPCB_ViaHelper.GetState_LowLayer(via));
                common["stop_layer"] = LayerName(board, PCB.IPCB_ViaHelper.GetState_HighLayer(via));
                // TENT-1: native solder-mask tenting per side; only a tented side is written, so untented vias keep
                // their record (and every copper hash built from it) byte-identical.
                if (via.GetState_IsTenting_Top())
                    common["tent_top"] = true;
                if (via.GetState_IsTenting_Bottom())
                    common["tent_bottom"] = true;
                break;
        }
        // A footprint's own copper (e.g. a net-tie joint) moves with its component: tag it so a placement apply can
        // tell it from board routing. Board routing carries no tag, so its geometry hashes as before.
        if (PCB.IPCB_PrimitiveHelper.GetState_Component(primitive) is { } owner)
            common["altium"] = new JsonObject { ["component_key"] = ComponentKey(owner) };
        return common;
    }

    private static JsonObject Class(PCB.IPCB_ObjectClass value)
    {
        var kind = (int)PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value);
        var count = ((PCB.IPCB_ObjectClass2)value).GetState_MembersCount();
        var name = value.GetState_Name() ?? "";
        return new JsonObject
        {
            ["name"] = name,
            ["native_unique_id"] = value.GetState_UniqueId() ?? "",
            ["class_kind"] = kind == (int)AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Net") ? "net" : kind == (int)AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component") ? "component" : kind == (int)AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_DifferentialPair") ? "differential-pair" : kind == (int)AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_FromTo") ? "from-to" : "native-" + kind,
            ["native_member_kind"] = kind,
            ["members"] = new JsonArray(Enumerable.Range(0, count).Select(index => (JsonNode?)value.GetState_MemberName(index)).ToArray()),
            ["generated"] = count == 0 && name.StartsWith("All ", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static JsonObject DifferentialPair(PCB.IPCB_DifferentialPair value)
    {
        var positive = PCB.IPCB_DifferentialPairHelper.GetState_PositiveNet(value);
        var negative = PCB.IPCB_DifferentialPairHelper.GetState_NegativeNet(value);
        return new JsonObject
        {
            ["name"] = value.GetState_Name() ?? "",
            ["positive_net_name"] = positive?.GetState_Name() ?? "",
            ["negative_net_name"] = negative?.GetState_Name() ?? "",
            ["unique_id"] = value.GetState_UniqueId() ?? ""
        };
    }

    private static JsonObject FromTo(PCB.IPCB_FromTo value)
    {
        static JsonObject Endpoint(PCB.IPCB_Pad? pad, string nativeName)
        {
            var owner = pad is null ? null : PCB.IPCB_PrimitiveHelper.GetState_Component(pad);
            return new JsonObject
            {
                ["native_name"] = nativeName,
                ["component_key"] = owner is null ? "" : ComponentKey(owner),
                ["pad"] = pad?.GetState_Name() ?? ""
            };
        }
        return new JsonObject
        {
            ["unique_id"] = value.GetState_UniqueId() ?? "",
            ["net_name"] = value.GetState_NetName() ?? "",
            ["from"] = Endpoint(PCB.IPCB_FromToHelper.GetFromPad(value), value.GetState_FromPad() ?? ""),
            ["to"] = Endpoint(PCB.IPCB_FromToHelper.GetToPad(value), value.GetState_ToPad() ?? ""),
            ["routed_length_nm"] = NativeUnits.CoordToNanometers(value.GetState_RoutedLength())
        };
    }

    private static JsonObject Rule(PCB.IPCB_Rule value, PCB.IPCB_Board board)
    {
        var constraints = JsonSerializer.SerializeToNode(PcbRuleActions.Properties(value, board), JsonOptions.Default) as JsonObject ?? new JsonObject();
        var nativeKind = PCB.IPCB_RuleHelper.GetState_RuleKind(value);
        var kindName = PcbRuleActions.KindName(nativeKind);
        if (kindName is not null)
        {
            var durable = PcbRuleActions.PropertyFields(kindName).ToHashSet(StringComparer.Ordinal);
            foreach (var key in constraints.Select(pair => pair.Key).Where(key => !durable.Contains(key)).ToArray())
                constraints.Remove(key);
        }
        return new JsonObject
        {
            ["name"] = value.GetState_Name() ?? "",
            ["rule_kind"] = nativeKind.ToString(),
            ["native_kind"] = (int)nativeKind,
            ["priority"] = value.Priority(),
            ["enabled"] = value.GetState_DRCEnabled(),
            ["scope1"] = value.GetState_Scope1Expression() ?? "",
            ["scope2"] = value.GetState_Scope2Expression() ?? "",
            ["constraints"] = constraints
        };
    }

    private static JsonObject Room(PCB.IPCB_ConfinementConstraint value)
    {
        var nativeSegments = new JsonArray();
        var vertices = new List<long[]>();
        var points = new JsonArray(Enumerable.Range(0, value.GetState_PointCount()).Select(index =>
        {
            var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(value, index);
            var vertex = new[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy) };
            vertices.Add(vertex);
            nativeSegments.Add(new JsonObject
            {
                ["index"] = index,
                ["kind"] = (int)segment.Kind,
                ["vertex_nm"] = new JsonArray(vertex[0], vertex[1]),
                ["center_nm"] = new JsonArray(NativeUnits.CoordToNanometers(segment.Cx), NativeUnits.CoordToNanometers(segment.Cy)),
                ["radius_nm"] = NativeUnits.CoordToNanometers(segment.Radius),
                ["angle1_udeg"] = (long)Math.Round(segment.Angle1 * 1_000_000d),
                ["angle2_udeg"] = (long)Math.Round(segment.Angle2 * 1_000_000d)
            });
            return (JsonNode?)new JsonArray(vertex[0], vertex[1]);
        }).ToArray());
        var scope = value.GetState_Scope1Expression() ?? "";
        const string prefix = "InComponentClass('";
        const string suffix = "')";
        var className = scope.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && scope.EndsWith(suffix, StringComparison.Ordinal)
            ? scope[prefix.Length..^suffix.Length] : "";
        var layer = PCB.IPCB_ConfinementConstraintHelper.GetState_ConstraintLayer(value);
        var xs = vertices.Select(point => point[0]).Distinct().Order().ToArray();
        var ys = vertices.Select(point => point[1]).Distinct().Order().ToArray();
        var rectangle = vertices.Count == 4 && xs.Length == 2 && ys.Length == 2
            && vertices.Zip(vertices.Skip(1).Append(vertices[0])).All(edge => edge.First[0] == edge.Second[0] || edge.First[1] == edge.Second[1]);
        return new JsonObject
        {
            ["name"] = value.GetState_Name() ?? "",
            ["native_unique_id"] = value.GetState_UniqueId() ?? "",
            ["component_class_name"] = className,
            ["native_kind"] = (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"),
            ["scope1"] = scope,
            ["scope2"] = value.GetState_Scope2Expression() ?? "",
            ["enabled"] = value.GetState_DRCEnabled(),
            ["priority"] = value.Priority(),
            ["confinement_style"] = (int)PCB.IPCB_ConfinementConstraintHelper.GetState_Kind(value),
            ["constraint_layer_id"] = (int)layer,
            ["constraint_layer_name"] = layer.ToString(),
            ["lock_components"] = value.GetState_LockComponents(),
            ["boundary_nm"] = points,
            ["shape_kind"] = rectangle ? "rectangle" : "polygon",
            ["rectangle_nm"] = rectangle ? new JsonArray(xs[0], ys[0], xs[1], ys[1]) : null,
            ["native_storage"] = new JsonObject
            {
                ["x_internal"] = value.GetState_XLocation(),
                ["y_internal"] = value.GetState_YLocation(),
                ["point_count"] = value.GetState_PointCount(),
                ["segments"] = nativeSegments
            }
        };
    }

    private static JsonObject Polygon(PCB.IPCB_Board board, PCB.IPCB_Polygon value)
    {
        var boundary = new JsonArray(Enumerable.Range(0, value.GetState_PointCount()).Select(index =>
        {
            var segment = PCB.IPCB_PolygonHelper.GetState_Segments(value, index);
            var line = segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine");
            return (JsonNode?)new JsonObject
            {
                ["kind"] = line ? "line" : "arc",
                ["vertex_nm"] = new JsonArray(NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy)),
                ["center_nm"] = line ? null : new JsonArray(NativeUnits.CoordToNanometers(segment.Cx), NativeUnits.CoordToNanometers(segment.Cy)),
                ["radius_nm"] = line ? null : NativeUnits.CoordToNanometers(segment.Radius),
                ["start_angle_udeg"] = line ? null : (long)Math.Round(segment.Angle1 * 1_000_000d),
                ["end_angle_udeg"] = line ? null : (long)Math.Round(segment.Angle2 * 1_000_000d)
            };
        }).ToArray());
        var netName = PcbPolygonNative.NetName(value);
        var key = (value.GetState_Name() ?? "") + "|" + (RoomActions.LayerName(board, value) ?? "") + "|" + netName + "|" + boundary.ToJsonString();
        return new JsonObject
        {
            ["semantic_key"] = ShortHash(key),
            ["name"] = value.GetState_Name() ?? "",
            ["unique_id"] = value.GetState_UniqueId() ?? "",
            ["layer_name"] = RoomActions.LayerName(board, value),
            ["layer_id"] = (int)PCB.IPCB_PrimitiveHelper.GetState_Layer(value),
            ["layer_kind"] = AltiumKinds.Layer((int)PCB.IPCB_PrimitiveHelper.GetState_Layer(value)),
            ["net_name"] = netName,
            ["boundary"] = boundary,
            ["enabled"] = value.GetState_Enabled(),
            ["locked"] = value.GetState_PrimitiveLock(),
            ["shelved"] = PcbPolygonNative.IsShelved(value),
            ["pour_settings"] = new JsonObject
            {
                ["polygon_type"] = (int)PCB.IPCB_PolygonHelper.GetState_PolygonType(value),
                ["pour_over"] = (int)PCB.IPCB_PolygonHelper.GetState_PourOver(value),
                ["hatch_style"] = (int)PCB.IPCB_PolygonHelper.GetState_PolyHatchStyle(value),
                ["track_width_nm"] = NativeUnits.CoordToNanometers(value.GetState_TrackSize()),
                ["grid_nm"] = NativeUnits.CoordToNanometers(value.GetState_Grid()),
                ["min_track_nm"] = NativeUnits.CoordToNanometers(value.GetState_MinTrack()),
                ["border_width_nm"] = NativeUnits.CoordToNanometers(value.GetState_BorderWidth()),
                ["arc_approximation_nm"] = NativeUnits.CoordToNanometers(value.GetState_ArcApproximation()),
                ["neck_width_threshold_nm"] = NativeUnits.CoordToNanometers(value.GetState_NeckWidthThreshold()),
                ["island_area_threshold_nm2"] = (long)Math.Round(value.GetState_IslandAreaThreshold() * 6.4516d),
                ["remove_dead"] = value.GetState_RemoveDead(),
                ["use_octagons"] = value.GetState_UseOctagons(),
                ["avoid_obstacles"] = value.GetState_AvoidObsticles(),
                ["expand_outline"] = value.GetState_ExpandOutline(),
                ["remove_islands_by_area"] = value.GetState_RemoveIslandsByArea(),
                ["remove_narrow_necks"] = value.GetState_RemoveNarrowNecks(),
                ["clip_acute_corners"] = value.GetState_ClipAcuteCorners(),
                ["mitre_corners"] = value.GetState_MitreCorners(),
                ["draw_removed_necks"] = value.GetState_DrawRemovedNecks(),
                ["draw_removed_islands"] = value.GetState_DrawRemovedIslands(),
                ["draw_dead_copper"] = value.GetState_DrawDeadCopper(),
                ["ignore_violations"] = value.GetState_IgnoreViolations(),
                ["pour_index"] = value.GetState_PourIndex(),
                ["auto_generate_name"] = value.GetState_AutoGenerateName(),
                ["arc_pour_mode"] = value.GetState_ArcPourMode()
            },
            ["derived_result"] = new JsonObject
            {
                ["poured"] = value.GetState_Poured(),
                ["copper_invalid"] = value.GetState_CopperPourInvalid(),
                ["area_nm2"] = (long)Math.Round(value.GetState_AreaSize() * 6.4516d),
                ["in_repour"] = value.GetState_InRepour()
            }
        };
    }

    private static JsonArray Layers(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var rows = new JsonArray();
        var index = 0;
        Dictionary<string, string[]>? census = null;
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var legacy = layer as PCB.IPCB_LayerObject;
            var electrical = layer as PCB.IPCB_ElectricalLayer;
            var dielectric = PCB.IPCB_LayerObject_V7Helper.Dielectric(layer);
            var layerId = PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
            var isPlane = layerId >= AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && layerId <= AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");
            var dielectricSpec = dielectric is null ? null : new JsonObject
            {
                ["material"] = dielectric.GetState_DielectricMaterial() ?? "",
                ["height_nm"] = NativeUnits.CoordToNanometers(dielectric.GetState_DielectricHeight()),
                ["dielectric_constant_ppm"] = (long)Math.Round(dielectric.GetState_DielectricConstant() * 1_000_000d),
                ["loss_tangent_ppb"] = (long)Math.Round(dielectric.GetState_DielectricLossTangent() * 1_000_000_000d),
                ["type"] = (int)PCB.IPCB_DielectricLayerHelper.GetState_DielectricType(dielectric),
                ["is_stiffener"] = dielectric.GetState_IsStiffener()
            };
            rows.Add(new JsonObject
            {
                ["index"] = index++,
                ["layer_id"] = (int)layerId,
                ["layer_kind"] = AltiumKinds.Layer((int)layerId),
                ["name"] = legacy?.GetState_LayerName() ?? "",
                ["role"] = isPlane ? "internal-plane" : electrical is not null ? "signal" : "other",
                ["copper_thickness_nm"] = electrical is null ? null : NativeUnits.CoordToNanometers(electrical.GetState_CopperThickness()),
                ["dielectric"] = dielectricSpec,
                ["plane_net_name"] = isPlane && legacy is not null ? EffectivePlaneNet(board, legacy) : null
            });
            // H215: the objects that keep a removable copper layer in use, so design.pcb.plan (offline) blocks its
            // removal with LAYER_IN_USE like apply does. Only when there are any: boards without users keep their hashes.
            if ((isPlane || electrical is not null) && (int)layerId != PcbStackTopology.Top && (int)layerId != PcbStackTopology.Bottom
                && (census ??= PcbStackTopology.Users(board)).TryGetValue(legacy?.GetState_LayerName() ?? "", out var users) && users.Length > 0)
                rows[^1]!["users"] = new JsonArray(users.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            // STACK-APPLY8 (ruling main 14:01): what removing this plane drops (its split planes, and the vias/pads that
            // reach it by net only), so the offline plan lists the deletion and warns LAYER_REMOVE_DROPS_PLANE_CONNECTIONS.
            if (isPlane && legacy is not null && PcbStackTopology.Removal(board, legacy.GetState_LayerName()) is { } removal)
                rows[^1]!["removal"] = new JsonObject
                {
                    ["split_planes"] = new JsonArray(removal.SplitPlaneNets.Select(net => (JsonNode?)new JsonObject { ["net"] = net }).ToArray()),
                    ["plane_connections"] = new JsonArray(removal.Connections.Select(row => (JsonNode?)new JsonObject { ["net"] = row.Net, ["vias"] = row.Vias, ["pads"] = row.Pads }).ToArray())
                };
        }
        return rows;
    }

    // The plane net as the copper carries it: the layer net, or "" while a derived split-plane region the layer net
    // should reach is on no net or another one (a board written before PLANE-NET1). The plan then re-applies the
    // plane net and the stack writer repairs the regions; a board in order reads its layer net unchanged.
    private static string EffectivePlaneNet(PCB.IPCB_Board board, PCB.IPCB_LayerObject legacy)
    {
        var layerNet = board.GetState_InternalPlaneNetName(PCB.IPCB_LayerObjectHelper.V7_LayerID(legacy)) ?? "";
        var regions = PcbTopologyActions.PlaneRegions(board, legacy.GetState_LayerName());
        return regions.Any(value => PcbTopologyActions.RegionFollowsLayer(RoomActions.NetName(value), regions.Length, layerNet, layerNet)) ? "" : layerNet;
    }

    internal static JsonArray Outline(PCB.IPCB_Board board)
    {
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board) ?? throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", "");
        var rows = new JsonArray();
        var count = outline.GetState_PointCount();
        for (var index = 0; index < count; index++)
        {
            var segment = PCB.IPCB_PolygonHelper.GetState_Segments(outline, index);
            rows.Add(new JsonObject { ["kind"] = segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine") ? "line" : "arc", ["vertex_nm"] = new JsonArray(NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy)), ["center_nm"] = segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine") ? null : new JsonArray(NativeUnits.CoordToNanometers(segment.Cx), NativeUnits.CoordToNanometers(segment.Cy)), ["radius_nm"] = segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine") ? null : NativeUnits.CoordToNanometers(segment.Radius), ["start_angle_udeg"] = segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine") ? null : (long)Math.Round(segment.Angle1 * 1_000_000), ["end_angle_udeg"] = segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine") ? null : (long)Math.Round(segment.Angle2 * 1_000_000) });
        }
        return rows;
    }

    private static string? LayerName(PCB.IPCB_Board board, PCB.V7_LayerBase? layer) => layer is null ? null : board.LayerName(layer);
    private static string ShortHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..20];
    private static string Escape(string value) => Uri.EscapeDataString(value.Normalize(NormalizationForm.FormC)).Replace("%", "~", StringComparison.Ordinal).ToLowerInvariant();
    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Required(JsonElement parameters, string name) => JsonFields.String(parameters, name) ?? throw new ApiException(400, "MISSING_FIELD", name);
    private static void RequireQualifiedHash(string value, string name)
    {
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(char.IsAsciiHexDigit))
            throw new ApiException(400, "INVALID_HASH", name);
    }
}
