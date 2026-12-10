using System.IO;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>pcb.jumpers.apply: sets pad JumperIDs on one placed component (and optionally its kind to Jumper) through
/// the typed PCB API. Hash guard (if_hash), backup, PreProcess, BeginModify/setter/EndModify, PostProcess, save, close,
/// reopen, readback with the inspect grouping, byte-exact restore of the backup on any failure.</summary>
internal static class PcbJumperApplyActions
{
    internal const string Action = "pcb.jumpers.apply";
    internal const string RolledBackCode = "PCB_JUMPERS_APPLY_ROLLED_BACK";
    internal const int MaxJumperId = 32767;
    const string Authority = "IPCB_Component component kind setter and IPCB_Pad.SetState_JumperID inside PCBServer PreProcess/PostProcess with BeginModify/EndModify; safe save, close, reopen and typed readback";

    internal sealed record Assignment(string Pad, int JumperId);

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, Action + " params", "path", "designator", "assignments", "set_kind", "if_hash", "out_dir", "fault_after");
        var designator = PcbTopologyActions.Required(parameters, "designator");
        var ifHash = Normalize(PcbTopologyActions.Required(parameters, "if_hash"));
        var setKind = JsonFields.String(parameters, "set_kind");
        if (setKind is not null && setKind != "jumper")
            throw new ApiException(400, "PCB_JUMPERS_SET_KIND_INVALID", "set_kind accepts only \"jumper\".", new { set_kind = setKind });
        var fault = JsonFields.String(parameters, "fault_after");
        if (fault is not null && fault != "save")
            throw new ApiException(400, "PCB_JUMPERS_FAULT_INVALID", "fault_after accepts only \"save\" (rollback canary).", new { fault_after = fault });
        var assignments = Assignments(parameters);
        var outDir = JsonFields.String(parameters, "out_dir") is { } dir ? ServerConfig.Load().RequireAllowedPath(dir) : null;

        var context = PcbTopologyActions.Open(client, parameters, mutation: true);
        var hashBefore = PcbTopologyActions.Hash(context.Path);
        if (hashBefore != ifHash)
            throw new ApiException(409, "PCB_JUMPERS_APPLY_STALE", context.Path, new { expected = ifHash, actual = hashBefore });
        var component = Find(context.Board, designator);
        var pads = Pads(component, designator);
        var missing = assignments.Where(item => pads.Count(pad => pad.GetState_Name() == item.Pad) != 1).Select(item => item.Pad).ToArray();
        if (missing.Length > 0)
            throw new ApiException(404, "PCB_JUMPERS_PAD_NOT_FOUND", "A named pad does not exist exactly once on the component; nothing was written.",
                new { designator, pads = missing, component_pads = pads.Select(pad => pad.GetState_Name() ?? "").Order(StringComparer.Ordinal).Take(40).ToArray() });
        var kindBefore = ComponentKinds.Token(component);
        var changeKind = setKind == "jumper" && kindBefore != "jumper";
        if (setKind is null && kindBefore != "jumper")
            throw new ApiException(409, "PCB_JUMPER_COMPONENT_KIND", "The component is not of kind Jumper; pass set_kind \"jumper\" to change it.", new { designator, kind = kindBefore });
        if (changeKind && (pads.Count != assignments.Length || pads.Select(pad => pad.GetState_Name() ?? "").Distinct(StringComparer.Ordinal).Count() != pads.Count))
            throw new ApiException(409, "PCB_JUMPERS_SET_KIND_PADS_MISMATCH", "set_kind needs the assignments to name every pad of the component exactly once.",
                new { designator, pad_count = pads.Count, assignment_count = assignments.Length });
        var rowsBefore = PcbJumperActions.Group(Records(designator, pads));
        var unchanged = !changeKind && assignments.All(item => pads.Single(pad => pad.GetState_Name() == item.Pad).GetState_JumperID() == item.JumperId);
        if (unchanged)
            return Finish(outDir, new { status = "unchanged", path = context.Path, designator, kind = kindBefore, sha256 = "sha256:" + hashBefore, jumpers = rowsBefore, authority = Authority });

        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                if (changeKind)
                {
                    ((PCB.IPCB_Primitive)component).BeginModify();
                    SetJumperKind(component);
                    ((PCB.IPCB_Primitive)component).EndModify();
                }
                foreach (var item in assignments)
                {
                    var pad = pads.Single(value => value.GetState_Name() == item.Pad);
                    ((PCB.IPCB_Primitive)pad).BeginModify();
                    pad.SetState_JumperID(item.JumperId);
                    ((PCB.IPCB_Primitive)pad).EndModify();
                }
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            if (fault == "save")
                throw new ApiException(500, "INJECTED_FAULT", "Deliberate pcb.jumpers.apply rollback fault after save/reopen.");

            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = Find(reopened, designator);
            var padsAfter = Pads(after, designator);
            var kindAfter = ComponentKinds.Token(after);
            var mismatched = assignments.Select(item => new { pad = item.Pad, expected = item.JumperId, actual = padsAfter.Where(pad => pad.GetState_Name() == item.Pad).Select(pad => (int?)pad.GetState_JumperID()).FirstOrDefault() })
                .Where(row => row.actual != row.expected).ToArray();
            var expectedKind = changeKind ? "jumper" : kindBefore;
            if (mismatched.Length > 0 || kindAfter != expectedKind)
                throw new ApiException(422, "PCB_JUMPERS_READBACK_MISMATCH", "After save/reopen a pad JumperID or the component kind differs.",
                    new { designator, mismatched, kind_expected = expectedKind, kind_actual = kindAfter });
            return Finish(outDir, new
            {
                status = "applied",
                path = context.Path,
                designator,
                kind_before = kindBefore,
                kind_after = kindAfter,
                jumpers_before = rowsBefore,
                jumpers_after = PcbJumperActions.Group(Records(designator, padsAfter)),
                input_sha256 = "sha256:" + hashBefore,
                output_sha256 = "sha256:" + PcbTopologyActions.Hash(context.Path),
                backup,
                authority = Authority
            });
        }
        catch (Exception error)
        {
            ApiException rolled;
            try { PcbTopologyActions.Rollback(client, context.Path, backup, error, RolledBackCode); throw; }
            catch (ApiException value) when (value.Code == RolledBackCode) { rolled = value; }
            var restored = PcbTopologyActions.Hash(context.Path);
            throw new ApiException(422, RolledBackCode, rolled.Message, new
            {
                rollback = rolled.Details,
                input_sha256 = "sha256:" + hashBefore,
                restored_sha256 = "sha256:" + restored,
                byte_exact = restored == hashBefore
            }, error);
        }
    }

    /// <summary>Sets the placed component's kind to Jumper (SDK member from the interop metadata).</summary>
    static void SetJumperKind(PCB.IPCB_Component component)
        // RT_PCB view, as ComponentKinds.Apply(IPCB_LibComponent): the SDK-interface setter is not on the surface manifest.
        => ComponentKinds.Apply(component, "jumper");

    static string Normalize(string hash)
    {
        var value = hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? hash[7..] : hash;
        return value.ToLowerInvariant();
    }

    internal static Assignment[] Assignments(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("assignments", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            throw new ApiException(400, "PCB_JUMPERS_ASSIGNMENTS_INVALID", "assignments must be a non-empty array of {pad, jumper_id}.");
        var result = new List<Assignment>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "PCB_JUMPERS_ASSIGNMENTS_INVALID", "each assignment is an object {pad, jumper_id}.");
            JsonFields.Only(item, "assignments[] fields", "pad", "jumper_id");
            var pad = PcbTopologyActions.Required(item, "pad");
            var id = JsonFields.Int(item, "jumper_id");
            if (id < 0 || id > MaxJumperId)
                throw new ApiException(400, "PCB_JUMPERS_ASSIGNMENTS_INVALID", $"jumper_id must be 0..{MaxJumperId} (0 clears).", new { pad, jumper_id = id });
            result.Add(new Assignment(pad, id));
        }
        var repeated = result.GroupBy(item => item.Pad, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        if (repeated.Length > 0)
            throw new ApiException(400, "PCB_JUMPERS_ASSIGNMENTS_INVALID", "each pad may appear once.", new { repeated });
        return result.ToArray();
    }

    static PCB.IPCB_Component Find(PCB.IPCB_Board board, string designator)
    {
        var matches = PcbTopologyActions.Objects(board)
            .Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>()
            .Where(component => string.Equals(PcbMirrorActions.Component(component)["designator"]?.GetValue<string>(), designator, StringComparison.Ordinal)).ToArray();
        if (matches.Length != 1)
            throw new ApiException(404, "PCB_JUMPERS_COMPONENT_NOT_FOUND", "The designator does not name exactly one placed component; nothing was written.", new { designator, matches = matches.Length });
        return matches[0];
    }

    static List<PCB.IPCB_Pad> Pads(PCB.IPCB_Component component, string designator)
    {
        var padId = (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject");
        var group = (PCB.IPCB_Group)component;
        var pads = new List<PCB.IPCB_Pad>();
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "PCB_PRIMITIVE_ITERATOR_UNAVAILABLE", designator);
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null;
                 primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (primitive.Internal_GetState_ObjectID() == padId)
                    pads.Add((PCB.IPCB_Pad)primitive);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return pads;
    }

    static IEnumerable<PcbJumperActions.JumperPad> Records(string designator, IEnumerable<PCB.IPCB_Pad> pads)
        => pads.Select(pad => new PcbJumperActions.JumperPad(designator, pad.GetState_Name() ?? "", pad.GetState_JumperID(), pad.GetState_Net()?.GetState_Name()))
            .Where(pad => pad.JumperId != 0).ToArray();

    static object Finish(string? outDir, object receipt)
    {
        if (outDir is null)
            return receipt;
        Directory.CreateDirectory(outDir);
        var file = Path.Combine(outDir, "pcb.jumpers.apply.receipt.json");
        File.WriteAllText(file, JsonSerializer.Serialize(receipt, JsonOptions.Default));
        return new { receipt, receipt_path = file };
    }
}
