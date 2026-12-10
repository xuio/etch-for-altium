using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>X03 embedded components (read-only): per signal layer the stack ComponentPlacement (None/BodyUp/BodyDown),
/// regions of kind Cavity (board-level and footprint-owned: height, layer, owner, IsEmbeddedComponentCavity) and the
/// components placed on inner signal layers. Object API only: IPCB_SignalLayer.GetState_ComponentPlacement,
/// IPCB_Region kind + GetState_CavityHeight, IPCB_Primitive2.GetState_IsEmbeddedComponentCavity.</summary>
internal static class PcbEmbeddedComponentActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.embedded_components.inspect params", "path");
        var context = PcbTopologyActions.Open(client, parameters);
        // Read-only guard: a detected change (bytes or modified flag) fails the call; the flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(context.Document, context.Path, "pcb.embedded_components.inspect", static (message, details) => new ApiException(500, "EMBEDDED_COMPONENTS_INSPECT_MUTATED_FILE", message, details));
        var board = context.Board;
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var signal = new List<(int Id, string Name, string Placement)>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            if (layer is PCB.IPCB_SignalLayer signalLayer && layer is PCB.IPCB_LayerObject named)
                signal.Add(((int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer), named.GetState_LayerName() ?? "", PCB.IPCB_SignalLayerHelper.GetState_ComponentPlacement(signalLayer).ToString()));
        var inner = new HashSet<string>(signal.Skip(1).Take(Math.Max(0, signal.Count - 2)).Select(value => value.Name), StringComparer.OrdinalIgnoreCase);
        var objects = ConnectivityActions.Objects(board);
        var componentKind = (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject");
        var regionKind = (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject");
        var components = objects.Where(value => value.Internal_GetState_ObjectID() == componentKind).Cast<PCB.IPCB_Component>().ToArray();
        var cavities = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var component in components)
            foreach (var child in Children(component).Where(value => value.Internal_GetState_ObjectID() == regionKind))
                AddCavity(board, (PCB.IPCB_Region)child, Designator(component), component.GetState_SourceDesignator(), cavities);
        foreach (var value in objects.Where(value => value.Internal_GetState_ObjectID() == regionKind))
            AddCavity(board, (PCB.IPCB_Region)value, null, null, cavities);
        var embedded = components
            .Select(component => (Designator: Designator(component), Source: component.GetState_SourceDesignator() ?? "", Layer: RoomActions.LayerName(board, component) ?? ""))
            .Where(value => inner.Contains(value.Layer))
            .OrderBy(value => value.Designator, StringComparer.OrdinalIgnoreCase)
            .ThenBy(value => value.Layer, StringComparer.OrdinalIgnoreCase)
            .Select(value => new { designator = value.Designator, source_designator = value.Source, layer = value.Layer })
            .ToArray();
        return guard.Seal(new
        {
            schema = "org.etch.pcb-embedded-components",
            version = "1.1.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            signal_layers = signal.Select(value => new { layer_id = value.Id, name = value.Name, component_placement = value.Placement, inner = inner.Contains(value.Name) }).ToArray(),
            cavity_count = cavities.Count,
            cavities = cavities.Values.ToArray(),
            embedded_component_count = embedded.Length,
            embedded_components = embedded,
            authority = "AD26 IPCB_SignalLayerHelper.GetState_ComponentPlacement, IPCB_Region kind eRegionKind_Cavity + GetState_CavityHeight, IPCB_Primitive2.GetState_IsEmbeddedComponentCavity, component layer"
        });
    }

    static string Designator(PCB.IPCB_Component component) =>
        PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";

    static void AddCavity(PCB.IPCB_Board board, PCB.IPCB_Region region, string? owner, string? ownerSource, Dictionary<string, object> cavities)
    {
        if ((int)region.Internal_GetState_Kind() != (int)AltiumEnum.Value<PCB.TRegionKind>("eRegionKind_Cavity"))
            return;
        var id = region.GetState_UniqueId() ?? "";
        if (cavities.ContainsKey(id))
            return;
        cavities[id] = new
        {
            unique_id = id,
            owner_designator = owner,
            owner_source_designator = ownerSource,
            layer = RoomActions.LayerName(board, region),
            cavity_height_mm = NativeUnits.CoordToMillimeters(region.GetState_CavityHeight()),
            is_embedded_component_cavity = ((PCB.IPCB_Primitive2)region).GetState_IsEmbeddedComponentCavity()
        };
    }

    static List<PCB.IPCB_Primitive> Children(PCB.IPCB_Component component)
    {
        var group = (PCB.IPCB_Group)component;
        var values = new List<PCB.IPCB_Primitive>();
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "COMPONENT_ITERATOR_UNAVAILABLE", component.GetState_SourceDesignator() ?? "");
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                values.Add(value);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return values;
    }
}
