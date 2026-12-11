using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// One-pass, read-only PcbDoc object/property census used to define the IR-v2
/// mirror before any board-state writer is promoted.
/// </summary>
internal static class PcbCensusActions
{
    private static readonly HashSet<string> KnownFamilies = new(StringComparer.Ordinal)
    {
        "track", "arc", "via", "testpoint", "pad", "fill", "text", "region", "keepout",
        "polygon", "dimension", "component", "component-body", "net", "class", "rule",
        "differential-pair", "from-to", "connection", "violation"
    };

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JobProgress.Phase("Reading every PCB object");
        JsonFields.Only(parameters, "design.pcb.census params", "path", "artifact_path", "sample_limit", "property_sample_limit");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        // BATCH-FIX11 F1: a PrjPcb opened with kind PCB loaded the project and raised the physical-annotation Warning.
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_PCBDOC_EXTENSION", path);
        var sampleLimit = JsonFields.Int(parameters, "sample_limit", 24);
        var propertySampleLimit = JsonFields.Int(parameters, "property_sample_limit", 1);
        if (sampleLimit is < 1 or > 1000)
            throw new ApiException(400, "SAMPLE_LIMIT_INVALID", "sample_limit must be 1..1000.");
        if (propertySampleLimit is < 0 or > 8)
            throw new ApiException(400, "PROPERTY_SAMPLE_LIMIT_INVALID", "property_sample_limit must be 0..8.");

        var beforeHash = Hash(path);
        var document = IClientHelper.GetDocumentByPath(client, path)
            ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var modifiedBefore = document.GetModified();
        // The census reads the board through the PCB server only. It no longer brings the board to the foreground:
        // showing a large board left Altium painting it after the job returned, and the next job waited for that
        // paint in the queue (5-8 s on a 29 MB board).
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path)
            ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var layerUse = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var netUse = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var routeByNet = new Dictionary<string, RouteCount>(StringComparer.OrdinalIgnoreCase);
        var samples = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        var propertySamples = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        var propertyContracts = new Dictionary<string, object>(StringComparer.Ordinal);
        var propertyAttempts = new Dictionary<string, int>(StringComparer.Ordinal);
        var uniqueIds = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var missingUniqueIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var componentDesignators = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var surpriseFamilies = new HashSet<string>(StringComparer.Ordinal);
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board)
            ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator);
                 primitive is not null;
                 primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var family = Family(primitive);
                counts[family] = counts.GetValueOrDefault(family) + 1;
                if (!KnownFamilies.Contains(family))
                    surpriseFamilies.Add(family);
                var layer = RoomActions.LayerName(board, primitive) ?? "<none>";
                var net = RoomActions.NetName(primitive) ?? "<none>";
                layerUse[layer] = layerUse.GetValueOrDefault(layer) + 1;
                netUse[net] = netUse.GetValueOrDefault(net) + 1;
                var uid = primitive.GetState_UniqueId() ?? "";
                if (uid.Length == 0)
                    missingUniqueIds[family] = missingUniqueIds.GetValueOrDefault(family) + 1;
                else
                {
                    if (!uniqueIds.TryGetValue(uid, out var owners))
                        uniqueIds[uid] = owners = [];
                    owners.Add(family);
                }

                string? component = null;
                var ownerUnreadable = false;
                try
                {
                    var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(primitive);
                    component = owner?.GetState_SourceDesignator();
                }
                // An unreadable owner is counted as unknown, never as free routing.
                catch (COMException) { ownerUnreadable = true; }
                catch (InvalidCastException) { ownerUnreadable = true; }
                if (family == "component")
                {
                    var designator = ((PCB.IPCB_Component)primitive).GetState_SourceDesignator() ?? "";
                    if (designator.Length > 0)
                        componentDesignators[designator] = componentDesignators.GetValueOrDefault(designator) + 1;
                }
                if (family is "track" or "arc" or "via")
                {
                    if (!routeByNet.TryGetValue(net, out var route))
                        routeByNet[net] = route = new RouteCount();
                    route.Add(family, component is not null, ownerUnreadable);
                }

                if (!samples.TryGetValue(family, out var rows))
                    samples[family] = rows = [];
                if (rows.Count < sampleLimit)
                    rows.Add(Sample(board, primitive, family, layer, net, component));

                var attempted = propertyAttempts.GetValueOrDefault(family);
                if (attempted < propertySampleLimit)
                {
                    var probe = ProbeProperties(primitive, family);
                    propertyAttempts[family] = attempted + 1;
                    if (!propertySamples.TryGetValue(family, out var probes))
                        propertySamples[family] = probes = [];
                    probes.Add(probe.Sample);
                    propertyContracts[family] = probe.Contract;
                }
            }
        }
        finally
        {
            var owned = iterator;
            PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned);
        }

        var afterHash = Hash(path);
        var modifiedAfter = document.GetModified();
        if (!beforeHash.Equals(afterHash, StringComparison.OrdinalIgnoreCase) || modifiedBefore != modifiedAfter)
            throw new ApiException(500, "READ_ONLY_CENSUS_MUTATED_DOCUMENT", "Native PcbDoc changed during read-only census.",
                new
                {
                    before_sha256 = beforeHash,
                    after_sha256 = afterHash,
                    modified_before = modifiedBefore,
                    modified_after = modifiedAfter
                });

        var duplicateIds = uniqueIds.Where(row => row.Value.Count > 1)
            .OrderBy(row => row.Key, StringComparer.Ordinal)
            .Select(row => new { unique_id = row.Key, owners = row.Value.Order(StringComparer.Ordinal).ToArray() }).ToArray();
        var duplicateDesignators = componentDesignators.Where(row => row.Value > 1)
            .OrderBy(row => row.Key, StringComparer.OrdinalIgnoreCase)
            .Select(row => new { designator = row.Key, count = row.Value }).ToArray();
        var blockers = surpriseFamilies.Order(StringComparer.Ordinal).Select(family => new
        {
            code = "PCB_OBJECT_FAMILY_UNMAPPED",
            family,
            disposition = "observe-only",
            message = "Native family is retained in census evidence but cannot enter lossless managed IR until explicitly mapped."
        }).ToArray();
        var result = new
        {
            schema = "org.etch.pcb-native-census",
            version = "2.0.0",
            path,
            native_sha256 = beforeHash,
            read_only_proof = new
            {
                before_sha256 = beforeHash,
                after_sha256 = afterHash,
                modified_before = modifiedBefore,
                modified_after = modifiedAfter,
                unchanged = true
            },
            object_counts = counts.OrderBy(row => row.Key, StringComparer.Ordinal).ToDictionary(),
            primitive_samples = samples.OrderBy(row => row.Key, StringComparer.Ordinal).ToDictionary(row => row.Key, row => row.Value.ToArray()),
            property_contracts = propertyContracts.OrderBy(row => row.Key, StringComparer.Ordinal).ToDictionary(),
            property_samples = propertySamples.OrderBy(row => row.Key, StringComparer.Ordinal).ToDictionary(row => row.Key, row => row.Value.ToArray()),
            identity = new
            {
                distinct_unique_ids = uniqueIds.Count,
                missing_unique_ids = missingUniqueIds.OrderBy(row => row.Key, StringComparer.Ordinal).ToDictionary(),
                duplicate_unique_ids = duplicateIds,
                duplicate_component_designators = duplicateDesignators,
                anchor_policy = "native UniqueID is observed evidence; stable IR addresses are minted at first observation and compiled endpoint membership is correlation only"
            },
            layer_inventory = Layers(board),
            layer_role_policy = new
            {
                physical_stack = "native V7 layer IDs classify top/bottom/inner copper, internal planes, and dielectrics",
                mechanical_and_documentation = "native layer names are observed candidates only; an explicit layer_profile is required and ambiguity blocks",
                silent_mechanical_remap = false
            },
            primitive_layer_use = layerUse.OrderBy(row => row.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(),
            primitive_net_use = netUse.OrderBy(row => row.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(),
            route_topology = routeByNet.OrderBy(row => row.Key, StringComparer.OrdinalIgnoreCase).Select(row => row.Value.Row(row.Key)).ToArray(),
            capability_matrix = counts.Keys.Order(StringComparer.Ordinal).Select(Capability).ToArray(),
            excluded_derived_families = counts.ContainsKey("violation") ? new[] { "violation" } : Array.Empty<string>(),
            loss_blockers = blockers,
            loss_report_empty = blockers.Length == 0,
            authority = "single serial IPCB_BoardIterator walk plus typed SDK getters; no UI inference, no writes, no route adoption"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    private static object Sample(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, string family, string layer, string net, string? component)
    {
        object? detail = null;
        try
        {
            detail = RoomActions.PrimitiveDetail(board, primitive);
        }
        catch (Exception error) when (error is COMException or InvalidCastException or NotImplementedException) { detail = new { supported_readback = false, error = error.GetType().Name }; }
        return new
        {
            family,
            object_id = primitive.Internal_GetState_ObjectID(),
            unique_id = primitive.GetState_UniqueId(),
            union_index = primitive.GetState_UnionIndex(),
            layer,
            net,
            component,
            moveable = primitive.GetState_Moveable(),
            detail
        };
    }

    private static ProbeResult ProbeProperties(PCB.IPCB_Primitive primitive, string family)
    {
        var interfaceType = InterfaceType(primitive.Internal_GetState_ObjectID());
        var readable = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        var rejected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (interfaceType is null)
            return new ProbeResult(new
            {
                interface_name = (string?)null,
                readable = Array.Empty<string>(),
                rejected = new[] { "no typed interface mapping" }
            }, new
            {
            });
        var methods = interfaceType.GetInterfaces().Append(interfaceType).SelectMany(type => type.GetMethods()).Where(method => method.GetParameters().Length == 0 &&
            (method.Name.StartsWith("GetState_", StringComparison.Ordinal) || method.Name.StartsWith("Internal_GetState_", StringComparison.Ordinal) || method.Name.StartsWith("Is", StringComparison.Ordinal)))
            .GroupBy(method => method.Name, StringComparer.Ordinal).Select(group => group.First()).OrderBy(method => method.Name, StringComparer.Ordinal).ToArray();
        foreach (var method in methods)
        {
            try
            {
                readable[method.Name] = Scalar(method.Invoke(primitive, null));
            }
            catch (Exception error) { rejected[method.Name] = (error.InnerException ?? error).GetType().Name; }
        }
        var contract = new
        {
            interface_name = interfaceType.FullName,
            readable = readable.Keys.ToArray(),
            rejected = rejected.Select(row => new { property = row.Key, error = row.Value }).ToArray(),
            family
        };
        return new ProbeResult(contract, readable);
    }

    private static object? Scalar(object? value)
    {
        if (value is null)
            return null;
        var type = value.GetType();
        if (value is string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
            return value;
        if (type.IsEnum)
            return value.ToString();
        if (value is DateTime or DateTimeOffset or Guid)
            return value.ToString();
        if (Marshal.IsComObject(value) || type.IsInterface)
            return new
            {
                native_reference_type = type.FullName ?? type.Name
            };
        return new
        {
            native_value_type = type.FullName ?? type.Name,
            display = value.ToString()
        };
    }

    private static Type? InterfaceType(int objectId) => AltiumEnum.NameOf((PCB.TObjectId)objectId) switch
    {
        "eTrackObject" => typeof(PCB.IPCB_Track),
        "eArcObject" => typeof(PCB.IPCB_Arc),
        "eViaObject" => typeof(PCB.IPCB_Via),
        "ePadObject" => typeof(PCB.IPCB_Pad),
        "eFillObject" => typeof(PCB.IPCB_Fill),
        "eTextObject" => typeof(PCB.IPCB_Text),
        "eRegionObject" => typeof(PCB.IPCB_Region),
        "ePolyObject" => typeof(PCB.IPCB_Polygon),
        "eDimensionObject" => typeof(PCB.IPCB_Dimension),
        "eComponentObject" => typeof(PCB.IPCB_Component),
        "eComponentBodyObject" => typeof(PCB.IPCB_ComponentBody),
        "eNetObject" => typeof(PCB.IPCB_Net),
        "eClassObject" => typeof(PCB.IPCB_ObjectClass),
        "eRuleObject" => typeof(PCB.IPCB_Rule),
        "eDifferentialPairObject" => typeof(PCB.IPCB_DifferentialPair),
        _ => typeof(PCB.IPCB_Primitive)
    };

    private static string Family(PCB.IPCB_Primitive primitive) => AltiumEnum.NameOf((PCB.TObjectId)primitive.Internal_GetState_ObjectID()) switch
    {
        "ePadObject" => "pad",
        "eComponentObject" => "component",
        "eComponentBodyObject" => "component-body",
        "eNetObject" => "net",
        "eClassObject" => "class",
        "eRuleObject" => "rule",
        "eDifferentialPairObject" => "differential-pair",
        "eFromToObject" => "from-to",
        "eViolationObject" => "violation",
        "eConnectionObject" => "connection",
        _ => RoomActions.Family(primitive)
    };

    private static object Capability(string family)
    {
        var route = family is "track" or "arc" or "via";
        var placement = family == "component";
        var derived = family is "connection" or "violation";
        var futureManaged = family is "rule" or "class" or "polygon" or "region" or "keepout" or "differential-pair" or "from-to";
        return new
        {
            family,
            observe = "native-census",
            write = route ? "forbidden-route-geometry" : placement ? "forbidden-component-xy" : derived ? "derived-check-surface-only" : futureManaged ? "future-family-ratchet" : "observe-only-until-lossless-schema",
            adoption = route || derived ? "forbidden" : "not-promoted"
        };
    }

    private static object[] Layers(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board);
        if (stack is null)
            return [];
        var rows = new List<object>();
        var ordinal = 0;
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            ordinal++;
            var layerObject = layer as PCB.IPCB_LayerObject;
            var electrical = layer as PCB.IPCB_ElectricalLayer;
            var dielectric = PCB.IPCB_LayerObject_V7Helper.Dielectric(layer);
            var id = PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
            var role = PhysicalRole(id, electrical is not null, dielectric is not null);
            rows.Add(new
            {
                ordinal,
                name = layerObject?.GetState_LayerName(),
                native_id = (int)id,
                native_id_name = id.ToString(),
                native_type = layer.GetType().FullName,
                copper_thickness_internal = electrical?.GetState_CopperThickness(),
                dielectric = dielectric is null ? null : new
                {
                    material = dielectric.GetState_DielectricMaterial(),
                    height_internal = dielectric.GetState_DielectricHeight(),
                    kind = (int)PCB.IPCB_DielectricLayerHelper.GetState_DielectricType(dielectric)
                },
                semantic_role = role,
                mapping_status = role is null ? "unassigned; explicit layer_profile required" : "unambiguous native physical role"
            });
        }
        return rows.ToArray();
    }

    private static string? PhysicalRole(PCB.TV6_Layer id, bool electrical, bool dielectric)
    {
        if (dielectric)
            return "dielectric";
        if (!electrical)
            return null;
        if (id == AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"))
            return "top-copper";
        if (id == AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"))
            return "bottom-copper";
        if (id >= AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16"))
            return "internal-plane";
        return id.ToString().Contains("MidLayer", StringComparison.Ordinal) ? "inner-copper" : "copper";
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static string Required(JsonElement parameters, string name) => JsonFields.String(parameters, name) ?? throw new ApiException(400, "MISSING_FIELD", name);
    private sealed record ProbeResult(object Contract, object Sample);
    private sealed class RouteCount
    {
        private int Tracks;
        private int Arcs;
        private int Vias;
        private int ComponentOwned;
        private int OwnerUnreadable;
        internal void Add(string family, bool owned, bool ownerUnreadable)
        {
            if (family == "track")
                Tracks++;
            else if (family == "arc")
                Arcs++;
            else
                Vias++;
            if (ownerUnreadable)
                OwnerUnreadable++;
            else if (owned)
                ComponentOwned++;
        }
        internal object Row(string net) => new { net, tracks = Tracks, arcs = Arcs, vias = Vias, component_owned = ComponentOwned, owner_unreadable = OwnerUnreadable, free = Tracks + Arcs + Vias - ComponentOwned - OwnerUnreadable, ownership = "observed-only; not adopted" };
    }
}
