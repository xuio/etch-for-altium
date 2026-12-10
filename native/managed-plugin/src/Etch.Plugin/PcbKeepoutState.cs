using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Typed native keepout projection and mutation. Effects remain Altium/DRC-owned.</summary>
internal static class PcbKeepoutState
{
    private const string Prefix = "etch:pcb/keepout/";
    private static readonly HashSet<int> Families =
    [
        (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject"),
        (int)AltiumEnum.Value<PCB.TObjectId>("eFillObject"), (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject")
    ];

    internal static bool IsKeepout(PCB.IPCB_Primitive value)
        => Families.Contains(value.Internal_GetState_ObjectID())
           && (value.GetState_IsKeepout() || value.Internal_GetState_Layer() == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_KeepOutLayer"));

    internal static JsonObject Snapshot(PCB.IPCB_Board board, PCB.IPCB_Primitive value)
    {
        var detail = JsonSerializer.SerializeToNode(RoomActions.PrimitiveDetail(board, value), JsonOptions.Default)!.AsObject();
        var family = AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) switch
        {
            "eTrackObject" => "track",
            "eArcObject" => "arc",
            "eFillObject" => "fill",
            "eRegionObject" => "region",
            _ => throw new ApiException(409, "KEEPOUT_FAMILY_UNSUPPORTED", value.Internal_GetState_ObjectID().ToString())
        };
        var layerId = value.Internal_GetState_Layer();
        var onKeepoutLayer = layerId == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_KeepOutLayer");
        var flagged = value.GetState_IsKeepout();
        // AD normalizes IsKeepout=true for Keep-Out-layer primitives. The layer
        // is authoritative there; the flag only carries meaning off that layer.
        var sourceMode = onKeepoutLayer ? "keepout-layer" : "is-keepout";
        var geometry = detail["geometry"]!.DeepClone().AsObject();
        geometry.Remove("keepout");
        return new JsonObject
        {
            ["unique_id"] = value.GetState_UniqueId() ?? "",
            ["family"] = family,
            ["ownership_index"] = value.GetState_UnionIndex(),
            ["source_mode"] = sourceMode,
            ["keepout_class"] = family == "region" ? "placement" : "routing",
            ["layer_id"] = layerId,
            ["layer_kind"] = AltiumKinds.Layer(layerId),
            ["layer_name"] = detail["layer"]?.DeepClone(),
            ["locked"] = !value.GetState_Moveable(),
            ["geometry"] = geometry
        };
    }

    internal static void Validate(JsonObject[] resources)
    {
        foreach (var resource in resources)
        {
            var address = Required(resource, "address");
            if (!address.StartsWith("pcb/keepout/", StringComparison.Ordinal))
                throw new ApiException(422, "KEEPOUT_ADDRESS_INVALID", address);
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "KEEPOUT_SPEC_INVALID", address);
            var family = Required(spec, "family");
            if (family is not ("track" or "arc" or "fill" or "region"))
                throw new ApiException(422, "KEEPOUT_FAMILY_INVALID", family);
            var source = Required(spec, "source_mode");
            if (source is not ("keepout-layer" or "is-keepout" or "keepout-layer+flag"))
                throw new ApiException(422, "KEEPOUT_SOURCE_MODE_INVALID", source);
            var keepoutClass = Required(spec, "keepout_class");
            if (keepoutClass != (family == "region" ? "placement" : "routing"))
                throw new ApiException(422, "KEEPOUT_CLASS_INVALID", keepoutClass);
            // The layer is named (layer_name, the Altium UI name). layer_id is optional and deprecated: a number from
            // another Altium build may be stale, so it is checked for type only and never used.
            if (spec["layer_id"] is not null)
                _ = RequiredInt(spec, "layer_id");
            _ = Required(spec, "layer_name");
            _ = spec["locked"]?.GetValue<bool>() ?? throw new ApiException(422, "KEEPOUT_LOCKED_INVALID", address);
            var geometry = spec["geometry"] as JsonObject ?? throw new ApiException(422, "KEEPOUT_GEOMETRY_INVALID", address);
            var props = Properties(spec, geometry);
            _ = JsonSerializer.SerializeToElement(props, JsonOptions.Default);
        }
    }

    internal static void Apply(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources, IReadOnlySet<string> deleteAddresses,
        IEnumerable<JsonObject> observed, Action setter, IReadOnlySet<string>? adoptAddresses = null)
    {
        adoptAddresses ??= new HashSet<string>(StringComparer.Ordinal);
        var desired = resources.Where(resource => !adoptAddresses.Contains(Required(resource, "address"))).ToDictionary(resource => Prefix + Required(resource, "address")["pcb/keepout/".Length..], StringComparer.Ordinal);
        var managed = resources.Select(resource => Required(resource, "address")).ToHashSet(StringComparer.Ordinal);
        // Each native board keepout gets the address the plan saw (the observed pull's identity rules). A managed one is
        // rewritten and a planned delete is removed; every other keepout (observed only) stays exactly as it is.
        // A footprint's own keepouts belong to their component (observed, never managed here): leave them in place.
        var prior = PcbMirrorCodec.KeepoutPrior(observed);
        // Addresses are assigned jointly (PcbMirrorCodec.KeepoutAddresses), so identical keepouts keep their distinct pulled addresses.
        var boardKeepouts = PcbRuleActions.Objects(board).Where(value => IsKeepout(value) && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null).ToArray();
        var boardAddresses = PcbMirrorCodec.KeepoutAddresses(boardKeepouts.Select(value => Snapshot(board, value)).ToArray(), prior);
        var existing = boardKeepouts.Where((value, index) => boardAddresses[index].Address is var address
                && ((managed.Contains(address) && !adoptAddresses.Contains(address)) || deleteAddresses.Contains(address))).ToArray();
        // An adopt op (C04-ADOPT) stores ownership only: the etch UnionIndex on the existing keepout, no geometry write.
        // A non-zero UnionIndex outside the keepout namespace is a user union or another etch feature's key: refuse first.
        var adopted = boardKeepouts.Select((value, index) => (value, address: boardAddresses[index].Address))
            .Where(pair => adoptAddresses.Contains(pair.address)).ToArray();
        foreach (var (value, address) in adopted)
        {
            var current = value.GetState_UnionIndex();
            if (current != 0 && !PcbMirrorCodec.IsKeepoutOwnershipIndex(current))
                throw new ApiException(409, "ADOPT_UNION_FOREIGN", address, new { address, union_index = current });
            value.BeginModify();
            try { value.SetState_UnionIndex(PcbMirrorCodec.KeepoutOwnershipIndex(address)); }
            finally { value.EndModify(); }
            setter();
        }
        foreach (var stale in existing)
        {
            board.RemovePCBObject(stale);
            setter();
        }
        foreach (var (uniqueId, resource) in desired.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var spec = resource["spec"]!.AsObject();
            var geometry = spec["geometry"]!.AsObject();
            var props = Properties(spec, geometry);
            var address = Required(resource, "address");
            var created = RoomActions.CreateGeometry(server, board, Required(spec, "family"), Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                JsonSerializer.SerializeToElement(props, JsonOptions.Default), new Dictionary<string, PCB.IPCB_Net>(StringComparer.OrdinalIgnoreCase));
            created.SetState_UnionIndex(PcbMirrorCodec.KeepoutOwnershipIndex(address));
            var mode = Required(spec, "source_mode");
            created.SetState_IsKeepout(mode is "is-keepout" or "keepout-layer+flag");
            board.AddPCBObject(created);
            setter();
        }
    }

    private static JsonObject Properties(JsonObject spec, JsonObject geometry)
    {
        var props = geometry.DeepClone().AsObject();
        props["layer"] = spec["layer_name"]?.DeepClone();
        props["locked"] = spec["locked"]?.DeepClone();
        if (Required(spec, "family") == "region")
        {
            var contours = geometry["contours"]?.AsArray() ?? throw new ApiException(422, "KEEPOUT_REGION_CONTOURS_REQUIRED", "");
            var outer = contours.OfType<JsonObject>().SingleOrDefault(row => row["hole"]?.GetValue<bool>() == false)
                ?? throw new ApiException(422, "KEEPOUT_REGION_OUTER_REQUIRED", "");
            props.Remove("contours");
            props["points_nm"] = outer["points_nm"]?.DeepClone();
            props["holes_nm"] = new JsonArray(contours.OfType<JsonObject>().Where(row => row["hole"]?.GetValue<bool>() == true)
                .Select(row => row["points_nm"]?.DeepClone()).ToArray());
        }
        return props;
    }

    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is string result && result.Length > 0
        ? result : throw new ApiException(422, "KEEPOUT_FIELD_REQUIRED", name);
    private static int RequiredInt(JsonObject value, string name) => value[name]?.GetValue<int>() is int result
        ? result : throw new ApiException(422, "KEEPOUT_INTEGER_REQUIRED", name);
}
