using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Free board text, fill and region (C04) as design.pcb resources. Free = not a keepout and not owned by a component,
/// polygon, dimension or coordinate (the pcb.primitives.inspect rule). Read with <see cref="RoomActions.PrimitiveDetail"/>;
/// written with the pcb.primitives setters (<see cref="RoomActions.ConfigureGeometry"/>): an existing object is updated in
/// place (UniqueID, font, mirror, justification and net kept), a new address is created, a planned delete is removed.
/// A written object gets its address's provider UnionIndex, so it reads back managed under the same address.
/// </summary>
internal static class PcbFreePrimitiveState
{
    internal static string? Family(PCB.IPCB_Primitive value) => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) switch
    {
        "eTextObject" => "text",
        "eFillObject" => "fill",
        "eRegionObject" => "region",
        _ => null
    };

    internal static bool IsFree(PCB.IPCB_Primitive value) => Family(value) is not null && !PcbKeepoutState.IsKeepout(value)
        && !value.GetState_InComponent() && !value.GetState_InPolygon() && !value.GetState_InDimension() && !value.GetState_InCoordinate();

    internal static JsonObject Snapshot(PCB.IPCB_Board board, PCB.IPCB_Primitive value)
    {
        var detail = JsonSerializer.SerializeToNode(RoomActions.PrimitiveDetail(board, value), JsonOptions.Default)!.AsObject();
        var geometry = detail["geometry"]!.DeepClone().AsObject();
        geometry.Remove("keepout");
        return new JsonObject
        {
            ["unique_id"] = value.GetState_UniqueId() ?? "",
            ["ownership_index"] = value.GetState_UnionIndex(),
            ["family"] = Family(value),
            ["layer_name"] = detail["layer"]?.DeepClone(),
            ["locked"] = !value.GetState_Moveable(),
            ["net_name"] = detail["net_name"]?.DeepClone(),
            ["geometry"] = geometry
        };
    }

    internal static bool IsAddress(string address) => PcbMirrorCodec.FreePrimitiveFamilies.Any(family => address.StartsWith("pcb/" + family + "/", StringComparison.Ordinal));

    internal static void Validate(JsonObject[] resources)
    {
        foreach (var resource in resources)
        {
            var address = Required(resource, "address");
            var family = Required(resource, "resource_type");
            if (!PcbMirrorCodec.FreePrimitiveFamilies.Contains(family) || !address.StartsWith("pcb/" + family + "/", StringComparison.Ordinal))
                throw new ApiException(422, "FREE_PRIMITIVE_ADDRESS_INVALID", address, new { address, resource_type = family });
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "FREE_PRIMITIVE_SPEC_INVALID", address);
            _ = Required(spec, "layer_name");
            _ = spec["locked"]?.GetValue<bool>() ?? throw new ApiException(422, "FREE_PRIMITIVE_LOCKED_INVALID", address);
            var geometry = spec["geometry"] as JsonObject ?? throw new ApiException(422, "FREE_PRIMITIVE_GEOMETRY_INVALID", address);
            string[] needed = family switch
            {
                "text" => ["at_nm", "text", "text_height_nm", "stroke_width_nm", "rotation_udeg"],
                "fill" => ["at_nm", "width_nm", "height_nm", "rotation_udeg"],
                _ => ["contours"]
            };
            var missing = needed.Where(name => geometry[name] is null).ToArray();
            if (missing.Length > 0)
                throw new ApiException(422, "FREE_PRIMITIVE_GEOMETRY_INVALID", address, new { address, missing });
            _ = JsonSerializer.SerializeToElement(Properties(family, spec, geometry), JsonOptions.Default);
        }
    }

    internal static void Apply(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources, IReadOnlySet<string> deleteAddresses,
        IEnumerable<JsonObject> observed, Action setter, IReadOnlySet<string>? adoptAddresses = null)
    {
        var observedRows = observed.ToArray();
        var nets = new Dictionary<string, PCB.IPCB_Net>(StringComparer.OrdinalIgnoreCase);
        var free = PcbRuleActions.Objects(board).Where(IsFree).ToArray();
        foreach (var family in PcbMirrorCodec.FreePrimitiveFamilies)
        {
            // Each native object gets the address the plan saw (the observed pull's identity rules).
            var objects = free.Where(value => Family(value) == family).ToArray();
            var addresses = PcbMirrorCodec.FreePrimitiveAddresses(family, objects.Select(value => Snapshot(board, value)).ToArray(),
                PcbMirrorCodec.FreePrimitivePrior(family, observedRows));
            var byAddress = new Dictionary<string, PCB.IPCB_Primitive>(StringComparer.Ordinal);
            for (var index = 0; index < objects.Length; index++)
                byAddress[addresses[index].Address] = objects[index];
            foreach (var address in deleteAddresses.Where(address => address.StartsWith("pcb/" + family + "/", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                if (!byAddress.TryGetValue(address, out var stale))
                    continue;
                board.RemovePCBObject(stale);
                setter();
            }
            foreach (var resource in resources.Where(resource => Required(resource, "resource_type") == family)
                         .OrderBy(resource => Required(resource, "address"), StringComparer.Ordinal))
            {
                var address = Required(resource, "address");
                var spec = resource["spec"]!.AsObject();
                var props = JsonSerializer.SerializeToElement(Properties(family, spec, spec["geometry"]!.AsObject()), JsonOptions.Default);
                var ownershipIndex = PcbMirrorCodec.FreePrimitiveOwnershipIndex(family, address);
                if (byAddress.TryGetValue(address, out var existing))
                {
                    // A non-zero UnionIndex outside this family's namespace is a user union or another etch feature's key:
                    // rewriting it would break that grouping, so refuse before any setter (the transaction rolls back).
                    var current = existing.GetState_UnionIndex();
                    if (current != 0 && !PcbMirrorCodec.IsFreePrimitiveOwnershipIndex(family, current))
                        throw new ApiException(409, "FREE_PRIMITIVE_UNION_FOREIGN", address, new { address, union_index = current });
                    existing.BeginModify();
                    try
                    {
                        // An adopt op (ADOPT-NOOP) stores ownership only: the UnionIndex, no geometry write.
                        if (adoptAddresses is null || !adoptAddresses.Contains(address))
                            RoomActions.ConfigureGeometry(server, board, existing, family, existing.GetState_UniqueId() ?? "", props, nets);
                        existing.SetState_UnionIndex(ownershipIndex);
                    }
                    finally { existing.EndModify(); }
                }
                else
                {
                    var created = RoomActions.CreateGeometry(server, board, family, Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), props, nets);
                    created.SetState_UnionIndex(ownershipIndex);
                    board.AddPCBObject(created);
                }
                setter();
            }
        }
    }

    private static JsonObject Properties(string family, JsonObject spec, JsonObject geometry)
    {
        var props = geometry.DeepClone().AsObject();
        // Pull writes name: null for an unnamed region/fill; null means "no name", and RoomActions only accepts a string.
        if (props.ContainsKey("name") && props["name"] is null)
            props.Remove("name");
        props["layer"] = spec["layer_name"]?.DeepClone();
        props["locked"] = spec["locked"]?.DeepClone();
        if (family == "region")
        {
            var contours = geometry["contours"]?.AsArray() ?? throw new ApiException(422, "FREE_PRIMITIVE_REGION_CONTOURS_REQUIRED", "");
            var outer = contours.OfType<JsonObject>().Where(row => row["hole"]?.GetValue<bool>() == false).ToArray();
            if (outer.Length != 1)
                throw new ApiException(422, "FREE_PRIMITIVE_REGION_OUTER_REQUIRED", "", new { outer_contours = outer.Length });
            props.Remove("contours");
            props["points_nm"] = outer[0]["points_nm"]?.DeepClone();
            props["holes_nm"] = new JsonArray(contours.OfType<JsonObject>().Where(row => row["hole"]?.GetValue<bool>() == true)
                .Select(row => row["points_nm"]?.DeepClone()).ToArray());
        }
        return props;
    }

    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is string result && result.Length > 0
        ? result : throw new ApiException(422, "FREE_PRIMITIVE_FIELD_REQUIRED", name);
}
