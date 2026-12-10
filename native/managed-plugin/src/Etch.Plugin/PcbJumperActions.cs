using System.IO;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>Read-only net-jumper census: jumper components, pads with a JumperID, the nets each jumper joins, subnets per net.</summary>
internal static class PcbJumperActions
{
    internal const string MutatedCode = "PCB_JUMPERS_INSPECT_MUTATED_FILE";

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.jumpers.inspect params", "path", "artifact_path");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "FIELD_REQUIRED", "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.jumpers.inspect", static (message, details) => new ApiException(500, "PCB_JUMPERS_INSPECT_MUTATED_FILE", message, details));
        {
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var objects = PcbRuleActions.Objects(board);
            var padId = (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject");
            var jumperComponents = new List<object>();
            var jumperPads = new List<JumperPad>();
            foreach (var component in objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>())
            {
                var kind = ComponentKinds.Token(component);
                var designator = PcbMirrorActions.Component(component)["designator"]?.GetValue<string>() ?? "";
                var group = (PCB.IPCB_Group)component;
                var pads = new List<JumperPad>();
                var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_PRIMITIVE_ITERATOR_UNAVAILABLE", designator);
                try
                {
                    iterator.SetState_FilterAll();
                    for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null;
                         primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    {
                        if (primitive.Internal_GetState_ObjectID() != padId)
                            continue;
                        var pad = (PCB.IPCB_Pad)primitive;
                        pads.Add(new JumperPad(designator, pad.GetState_Name() ?? "", pad.GetState_JumperID(), pad.GetState_Net()?.GetState_Name()));
                    }
                }
                finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
                jumperPads.AddRange(pads.Where(pad => pad.JumperId != 0));
                if (kind == "jumper")
                    jumperComponents.Add(new
                    {
                        designator,
                        kind,
                        pad_count = pads.Count,
                        pads_with_jumper_id = pads.Count(pad => pad.JumperId != 0)
                    });
            }
            var nets = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>()
                .Select(net => new { name = net.GetState_Name() ?? "", jumpers_visible = net.GetState_JumpersVisible(), subnet_group_primitive_count = SubnetCount(net) })
                .OrderBy(net => net.name, StringComparer.Ordinal).ToArray();
            var jumpers = Group(jumperPads);
            return InspectionArtifacts.Complete(parameters, guard.Seal(new
            {
                path,
                native_sha256 = "sha256:" + guard.HashBefore,
                jumper_component_count = jumperComponents.Count,
                jumper_components = jumperComponents,
                jumper_count = jumpers.Length,
                jumpers,
                nets,
                subnet_jumpers = "not inspected: Altium exposes the subnet-jumper flag only on IPCB_Track_SaveLoadParameters, not on placed tracks",
                view_focus_required = false,
                authority = "typed IPCB_Component kind and IPCB_Pad JumperID through the component group iterator; IPCB_Net JumpersVisible and GetSubnets"
            }));
        }
    }

    internal sealed record JumperPad(string Designator, string Pad, int JumperId, string? Net);

    /// <summary>One row per (designator, JumperID): its pads and the distinct nets it joins (bridges = more than one net).</summary>
    internal static object[] Group(IEnumerable<JumperPad> pads) => pads
        .GroupBy(pad => (pad.Designator, pad.JumperId))
        .OrderBy(group => group.Key.Designator, StringComparer.Ordinal).ThenBy(group => group.Key.JumperId)
        .Select(group =>
        {
            var nets = group.Select(pad => pad.Net).Where(net => !string.IsNullOrEmpty(net)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return (object)new
            {
                designator = group.Key.Designator,
                jumper_id = group.Key.JumperId,
                pads = group.Select(pad => pad.Pad).Order(StringComparer.Ordinal).ToArray(),
                nets,
                unconnected_pads = group.Count(pad => string.IsNullOrEmpty(pad.Net)),
                bridges_nets = nets.Length > 1
            };
        }).ToArray();

    /// <summary>Primitive count of the native subnet group, or null when Altium has not computed subnets for the net.</summary>
    private static int? SubnetCount(PCB.IPCB_Net net)
    {
        // GetSubnets lives on the RT_PCB view of the net (Altium.Edp.Interfaces); the group goes back through the PCB helper.
        if (((RT_PCB.IPCB_Net)(object)net).GetSubnets() is not { } native)
            return null;
        var subnets = (PCB.IPCB_Group)(object)native;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(subnets);
        if (iterator is null)
            return null;
        try
        {
            iterator.SetState_FilterAll();
            var count = 0;
            for (var item = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); item is not null; item = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                count++;
            return count;
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(subnets, ref owned); }
    }
}
