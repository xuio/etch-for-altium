using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Typed native dimension projection and mutation (design.pcb desired state, resource type "dimension").</summary>
internal static class PcbDimensionState
{
    private static readonly int DimensionObject = (int)AltiumEnum.Value<PCB.TObjectId>("eDimensionObject");
    private static readonly Dictionary<string, string> KindNames = new(StringComparer.Ordinal)
    {
        ["eLinearDimension"] = "linear", ["eAngularDimension"] = "angular", ["eRadialDimension"] = "radial",
        ["eLeaderDimension"] = "leader", ["eDatumDimension"] = "datum", ["eBaselineDimension"] = "baseline",
        ["eCenterDimension"] = "center", ["eLinearDiameterDimension"] = "linear-diameter", ["eRadialDiameterDimension"] = "radial-diameter"
    };
    private static readonly HashSet<string> Kinds = [.. KindNames.Values];
    // Geometry fields the writer (RoomActions.ConfigureDimension) accepts besides layer/locked/kind.
    private static readonly string[] GeometryFields =
    [
        "references_nm", "text_at_nm", "line_width_nm", "text_height_nm", "text_width_nm", "text_line_width_nm", "text_gap_nm", "precision",
        "prefix", "suffix", "arrow_size_nm", "arrow_line_width_nm", "arrow_length_nm", "extension_offset_nm", "extension_line_width_nm",
        "extension_pick_gap_nm", "unit", "style", "text_position", "arrow_position", "radius_nm", "sector"
    ];
    // Angular-only geometry: the arc radius around the vertex and the quadrant (sector) the angle is measured in.
    private static readonly string[] AngularFields = ["radius_nm", "sector"];

    internal static bool IsDimension(PCB.IPCB_Primitive value) => value.Internal_GetState_ObjectID() == DimensionObject;

    internal static JsonObject Snapshot(PCB.IPCB_Board board, PCB.IPCB_Primitive value)
    {
        var dimension = (PCB.IPCB_Dimension)value;
        var detail = JsonSerializer.SerializeToNode(RoomActions.PrimitiveDetail(board, value), JsonOptions.Default)!.AsObject();
        var kindName = AltiumEnum.NameOf(PCB.IPCB_DimensionHelper.GetState_DimensionKind(dimension));
        var references = new JsonArray(Enumerable.Range(0, dimension.GetState_References_Count()).Select(index =>
        {
            var reference = PCB.IPCB_DimensionHelper.GetState_References(dimension, index);
            return (JsonNode?)new JsonArray(NativeUnits.CoordToNanometers(reference.Point.X), NativeUnits.CoordToNanometers(reference.Point.Y));
        }).ToArray());
        var geometry = new JsonObject
        {
            ["references_nm"] = references,
            ["text_at_nm"] = new JsonArray(NativeUnits.CoordToNanometers(dimension.GetState_TextX()), NativeUnits.CoordToNanometers(dimension.GetState_TextY())),
            ["line_width_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_LineWidth()),
            ["text_height_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_TextHeight()),
            ["text_width_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_TextWidth()),
            ["text_line_width_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_TextLineWidth()),
            ["text_gap_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_TextGap()),
            ["precision"] = dimension.GetState_TextPrecision(),
            ["prefix"] = dimension.GetState_TextPrefix() ?? "",
            ["suffix"] = dimension.GetState_TextSuffix() ?? "",
            ["arrow_size_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_ArrowSize()),
            ["arrow_line_width_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_ArrowLineWidth()),
            ["arrow_length_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_ArrowLength()),
            ["extension_offset_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_ExtensionOffset()),
            ["extension_line_width_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_ExtensionLineWidth()),
            ["extension_pick_gap_nm"] = NativeUnits.CoordToNanometers(dimension.GetState_ExtensionPickGap()),
            ["unit"] = (int)PCB.IPCB_DimensionHelper.GetState_TextDimensionUnit(dimension),
            ["style"] = (int)PCB.IPCB_DimensionHelper.GetState_Style(dimension),
            ["text_position"] = (int)PCB.IPCB_DimensionHelper.GetState_TextPosition(dimension),
            ["arrow_position"] = (int)PCB.IPCB_DimensionHelper.GetState_ArrowPosition(dimension)
        };
        if (kindName == "eAngularDimension")
        {
            var angular = (PCB.IPCB_AngularDimension)value;
            geometry["radius_nm"] = NativeUnits.CoordToNanometers(angular.GetState_Radius());
            geometry["sector"] = (int)angular.GetState_Sector();
        }
        return new JsonObject
        {
            ["unique_id"] = value.GetState_UniqueId() ?? "",
            ["ownership_index"] = value.GetState_UnionIndex(),
            ["kind"] = KindNames.TryGetValue(kindName ?? "", out var kind) ? kind : kindName,
            ["layer_name"] = detail["layer"]?.DeepClone(),
            ["locked"] = !value.GetState_Moveable(),
            ["geometry"] = geometry
        };
    }

    /// <summary>Compact inspect row: kind, layer, references, the measured value as Altium displays it, unit and style names.</summary>
    internal static JsonObject Compact(PCB.IPCB_Primitive value, string? layer, bool owned)
    {
        var dimension = (PCB.IPCB_Dimension)value;
        var kindName = AltiumEnum.NameOf(PCB.IPCB_DimensionHelper.GetState_DimensionKind(dimension)) ?? "";
        var count = dimension.GetState_References_Count();
        var references = new JsonArray();
        // Raw SDimensionReference.Anchor per reference (parallel to references_nm), read only: its meaning (primitive
        // binding index or slot) is not documented, so it is reported as the native int and never written back.
        var anchors = new JsonArray();
        for (var index = 0; index < count; index++)
        {
            var reference = PCB.IPCB_DimensionHelper.GetState_References(dimension, index);
            references.Add(new JsonArray(NativeUnits.CoordToNanometers(reference.Point.X), NativeUnits.CoordToNanometers(reference.Point.Y)));
            anchors.Add(reference.Anchor);
        }
        var precision = Math.Clamp(dimension.GetState_TextPrecision(), 0, 15);
        var unit = AltiumEnum.NameOf(PCB.IPCB_DimensionHelper.GetState_TextDimensionUnit(dimension)) ?? "";
        // TUnitStyle: eNoUnits draws the bare number; every other member draws the unit (AD26 has no eUnits member).
        var unitStyle = AltiumEnum.NameOf(PCB.IPCB_DimensionHelper.GetState_Style(dimension)) ?? "";
        var withUnits = unitStyle.Length > 0 && unitStyle != "eNoUnits";
        // IPCB_Dimension.TextValue is the measured length in internal coordinates (live AD26: 10551181 for a 26.80 mm
        // dimension); the angular kind measures an angle. The compact row converts lengths to the dimension's display unit.
        var measured = dimension.GetState_TextValue();
        // Leader and center dimensions measure nothing (AD26 reads back a few nm of noise): no value.
        var angularKind = kindName == "eAngularDimension";
        var measures = kindName is not ("eLeaderDimension" or "eCenterDimension");
        long? lengthNm = angularKind || !measures ? null : NativeUnits.CoordToNanometers((int)Math.Round(measured));
        double? display = !measures ? null : angularKind ? measured : unit switch
        {
            "eMils" => lengthNm / 25_400.0,
            "eInches" => lengthNm / 25_400_000.0,
            "eMillimeters" => lengthNm / 1_000_000.0,
            "eCentimeters" => lengthNm / 10_000_000.0,
            _ => null
        };
        var symbol = unit switch { "eMils" => "mil", "eInches" => "in", "eMillimeters" => "mm", "eCentimeters" => "cm", "eDegrees" => "\u00B0", "eRadians" => "rad", _ => "" };
        var row = new JsonObject
        {
            ["id"] = RoomActions.StableId(value),
            ["kind"] = "dimension",
            ["dimension_kind"] = KindNames.TryGetValue(kindName, out var kind) ? kind : kindName,
            ["layer"] = layer,
            ["value"] = display is double shown ? Math.Round(shown, precision) + 0.0 : null,
            ["text"] = display is double text ? (dimension.GetState_TextPrefix() ?? "") + text.ToString("F" + precision, System.Globalization.CultureInfo.InvariantCulture)
                + (withUnits ? symbol : "") + (dimension.GetState_TextSuffix() ?? "") : null,
            ["unit"] = unit.StartsWith('e') ? unit[1..].ToLowerInvariant() : unit,
            ["unit_style"] = unitStyle.StartsWith('e') ? unitStyle[1..] : unitStyle,
            ["references_nm"] = references,
            ["reference_anchors"] = anchors
        };
        if (lengthNm is long nm)
            row["value_nm"] = nm;
        if (!value.GetState_Moveable())
            row["locked"] = true;
        // Owned = written by design.pcb (provider UnionIndex namespace); its address lives in the desired state, not on the board.
        if (owned)
            row["owned"] = true;
        return row;
    }

    // Reference-binding diagnostic (C03): primitive families a dimension reference can bind to in the Altium UI.
    internal static readonly string[] ProbeFamilies = ["eArcObject", "eTrackObject", "ePadObject", "eViaObject"];
    internal static readonly int[] DefaultProbeIndices = [-1, 0, 1, 2, 3];
    internal const int ProbeCandidateLimit = 8;

    /// <summary>Read-only reference-binding probe: for each reference point, the arcs/tracks/pads/vias whose bounding
    /// rectangle (inflated by <paramref name="toleranceNm"/>) contains it, smallest first (at most ProbeCandidateLimit),
    /// with the raw IPCB_DimensionHelper.References_IndexOf(dimension, primitive, k) result for each k. Public SDK calls
    /// only, no writes; the caller wraps it in the inspect ReadOnlyDocumentGuard (hash before/after).</summary>
    internal static JsonArray ReferenceProbe(PCB.IPCB_Dimension dimension, IReadOnlyList<(PCB.IPCB_Primitive Primitive, string Family, int X1, int Y1, int X2, int Y2)> candidates,
        IReadOnlyList<int> indices, long toleranceNm)
    {
        var tolerance = NativeUnits.NanometersToCoord(toleranceNm);
        var result = new JsonArray();
        for (var index = 0; index < dimension.GetState_References_Count(); index++)
        {
            var reference = PCB.IPCB_DimensionHelper.GetState_References(dimension, index);
            var (x, y) = (reference.Point.X, reference.Point.Y);
            var touching = candidates.Where(c => x >= c.X1 - tolerance && x <= c.X2 + tolerance && y >= c.Y1 - tolerance && y <= c.Y2 + tolerance)
                .OrderBy(c => (long)(c.X2 - c.X1) * (c.Y2 - c.Y1)).ToArray();
            var rows = new JsonArray();
            foreach (var candidate in touching.Take(ProbeCandidateLimit))
            {
                var indexOf = new JsonObject();
                foreach (var k in indices)
                {
                    try { indexOf[k.ToString(System.Globalization.CultureInfo.InvariantCulture)] = PCB.IPCB_DimensionHelper.References_IndexOf(dimension, candidate.Primitive, k); }
                    catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidCastException or ArgumentException)
                    { indexOf[k.ToString(System.Globalization.CultureInfo.InvariantCulture)] = "error: " + error.GetType().Name; }
                }
                rows.Add(new JsonObject
                {
                    ["id"] = RoomActions.StableId(candidate.Primitive),
                    ["family"] = candidate.Family,
                    ["bounds_nm"] = new JsonArray(NativeUnits.CoordToNanometers(candidate.X1), NativeUnits.CoordToNanometers(candidate.Y1),
                        NativeUnits.CoordToNanometers(candidate.X2), NativeUnits.CoordToNanometers(candidate.Y2)),
                    ["index_of"] = indexOf
                });
            }
            result.Add(new JsonObject
            {
                ["reference"] = index,
                ["point_nm"] = new JsonArray(NativeUnits.CoordToNanometers(x), NativeUnits.CoordToNanometers(y)),
                ["anchor"] = reference.Anchor,
                ["candidates"] = rows,
                ["candidates_total"] = touching.Length
            });
        }
        return result;
    }

    internal static void Validate(JsonObject[] resources)
    {
        foreach (var resource in resources)
        {
            var address = Required(resource, "address");
            if (!address.StartsWith("pcb/dimension/", StringComparison.Ordinal))
                throw new ApiException(422, "DIMENSION_ADDRESS_INVALID", address);
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "DIMENSION_SPEC_INVALID", address);
            var kind = Required(spec, "kind");
            if (!Kinds.Contains(kind))
                throw new ApiException(422, "DIMENSION_KIND_INVALID", "kind must be one of " + string.Join(", ", Kinds.Order(StringComparer.Ordinal)), new { address, kind });
            _ = Required(spec, "layer_name");
            _ = spec["locked"]?.GetValue<bool>() ?? throw new ApiException(422, "DIMENSION_LOCKED_INVALID", address);
            var geometry = spec["geometry"] as JsonObject ?? throw new ApiException(422, "DIMENSION_GEOMETRY_INVALID", address);
            var unknown = geometry.Select(pair => pair.Key).Where(key => !GeometryFields.Contains(key)).ToArray();
            if (unknown.Length > 0)
                throw new ApiException(422, "DIMENSION_GEOMETRY_FIELD_UNKNOWN", string.Join(", ", unknown), new { address, allowed = GeometryFields });
            var angularOnly = kind == "angular" ? [] : geometry.Select(pair => pair.Key).Where(AngularFields.Contains).ToArray();
            if (angularOnly.Length > 0)
                throw new ApiException(422, "DIMENSION_GEOMETRY_FIELD_UNKNOWN", string.Join(", ", angularOnly) + " apply to angular dimensions only.", new { address, kind });
            if (geometry["references_nm"] is not JsonArray { Count: > 0 } references
                || references.Any(point => point is not JsonArray { Count: 2 } pair || pair.Any(axis => axis is not JsonValue)))
                throw new ApiException(422, "DIMENSION_REFERENCES_REQUIRED", "geometry.references_nm must be a non-empty list of [x_nm, y_nm].", new { address });
        }
    }

    internal static void Apply(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources, IReadOnlySet<string> deleteAddresses,
        IEnumerable<JsonObject> observed, Action setter, IReadOnlySet<string>? adoptAddresses = null)
    {
        adoptAddresses ??= new HashSet<string>(StringComparer.Ordinal);
        var managed = resources.Select(resource => Required(resource, "address")).ToHashSet(StringComparer.Ordinal);
        // Each native board dimension gets the address the plan saw (the observed pull's identity rules). A managed one is
        // rewritten and a planned delete is removed; every other dimension (observed only) stays exactly as it is.
        var prior = PcbMirrorCodec.DimensionPrior(observed);
        // Addresses are assigned jointly (PcbMirrorCodec.DimensionAddresses), so identical dimensions keep their distinct pulled addresses.
        var boardDimensions = PcbRuleActions.Objects(board).Where(value => IsDimension(value) && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null).ToArray();
        var boardAddresses = PcbMirrorCodec.DimensionAddresses(boardDimensions.Select(value => Snapshot(board, value)).ToArray(), prior);
        var existing = boardDimensions.Where((value, index) => boardAddresses[index].Address is var address
                && ((managed.Contains(address) && !adoptAddresses.Contains(address)) || deleteAddresses.Contains(address))).ToArray();
        // An adopt op (C04-ADOPT) stores ownership only: the etch UnionIndex on the existing dimension, no geometry write.
        // A non-zero UnionIndex outside the dimension namespace is a user union or another etch feature's key: refuse first.
        var adopted = boardDimensions.Select((value, index) => (value, address: boardAddresses[index].Address))
            .Where(pair => adoptAddresses.Contains(pair.address)).ToArray();
        foreach (var (value, address) in adopted)
        {
            var current = value.GetState_UnionIndex();
            if (current != 0 && !PcbMirrorCodec.IsDimensionOwnershipIndex(current))
                throw new ApiException(409, "ADOPT_UNION_FOREIGN", address, new { address, union_index = current });
            value.BeginModify();
            try { value.SetState_UnionIndex(PcbMirrorCodec.DimensionOwnershipIndex(address)); }
            finally { value.EndModify(); }
            setter();
        }
        foreach (var stale in existing)
        {
            board.RemovePCBObject(stale);
            setter();
        }
        foreach (var resource in resources.Where(resource => !adoptAddresses.Contains(Required(resource, "address")))
                     .OrderBy(resource => Required(resource, "address"), StringComparer.Ordinal))
        {
            var spec = resource["spec"]!.AsObject();
            var props = spec["geometry"]!.DeepClone().AsObject();
            props["layer"] = spec["layer_name"]?.DeepClone();
            props["locked"] = spec["locked"]?.DeepClone();
            props["kind"] = spec["kind"]?.DeepClone();
            var created = RoomActions.CreateGeometry(server, board, "dimension", Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                JsonSerializer.SerializeToElement(props, JsonOptions.Default), new Dictionary<string, PCB.IPCB_Net>(StringComparer.OrdinalIgnoreCase));
            created.SetState_UnionIndex(PcbMirrorCodec.DimensionOwnershipIndex(Required(resource, "address")));
            board.AddPCBObject(created);
            setter();
        }
    }

    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is string result && result.Length > 0
        ? result : throw new ApiException(422, "DIMENSION_FIELD_REQUIRED", name);
}
