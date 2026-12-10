using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;
namespace Etch.Plugin;

/// Wire bonds (chip on board): inspect = typed read of every IPCB_Wirebond (start/end primitives, template, 3D length,
/// layer); apply = add a bond between a die pad and a bond-finger pad through IPCB_Board2Ex.CreateWirebond(template),
/// or remove bonds by unique id. Object API only, no dialog expected (no dialog policy, so the global monitor fails
/// any window closed); hash guard, backup, save/close/reopen readback, byte-exact rollback on mismatch.
internal static class PcbWirebondActions
{
    internal const string InspectAction = "pcb.wirebonds.inspect";
    internal const string ApplyAction = "pcb.wirebonds.apply";
    const string Authority = "IPCB_Board2Ex.GetWirebondTemplatesManager/CreateWirebond + IPCB_Wirebond (X1..Y2, template, Length3D, GetPrimitivesAtStart/End), IPCB_Board.AddPCBObject/RemovePCBObject; safe-save and close/reopen readback";

    sealed record PadRef(string? Designator, string? Pad, string? UniqueId)
    {
        public override string ToString() => UniqueId ?? $"{Designator}-{Pad}";
    }
    sealed record AddSpec(PadRef DiePad, PadRef Finger, string? Template);

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, InspectAction + " params", "path");
        var context = PcbTopologyActions.Open(client, parameters);
        var guard = ReadOnlyDocumentGuard.Begin(context.Document, context.Path, InspectAction, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var sha = PcbTopologyActions.Hash(context.Path);
        var bonds = Bonds(context.Board);
        var layers = WirebondingLayers(context.Board);
        var templates = Templates(context.Board);
        return guard.Seal(new
        {
            status = "ok",
            path = context.Path,
            sha256 = sha,
            counts = new { wirebonds = bonds.Count, templates = templates.Count, wirebonding_layers = layers.Count },
            wirebonding_layers = layers.Select(l => new { name = l.Name, kind = l.Kind }).ToArray(),
            templates = templates.Select(t => new { id = t.GetState_StateId(), name = t.GetState_Name() }).ToArray(),
            templates_source = "existing_bonds",
            wirebonds = bonds.Select(b => Row(context.Board, b, context.Path, sha)).ToArray(),
            authority = Authority
        });
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, ApplyAction + " params", "path", "expected_sha256", "add", "remove", "dry_run");
        var dryRun = JsonFields.Bool(parameters, "dry_run", false);
        var adds = AddSpecs(parameters);
        var removes = JsonFields.Strings(parameters, "remove");
        if (adds.Length + removes.Length == 0)
            throw new ApiException(400, "WIREBONDS_NOTHING_REQUESTED", "Give add or remove.");
        var context = PcbTopologyActions.Open(client, parameters, !dryRun);
        var inputSha = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, inputSha);
        var changes = Plan(context.Board, adds, removes, out var resolved);
        if (dryRun)
            return new { status = "planned", path = context.Path, sha256 = inputSha, change_count = changes.Count, changes, authority = Authority };
        var before = Bonds(context.Board).Count;
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try { Write(context.Board, resolved); }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = Bonds(reopened);
            var missing = resolved.Adds.Where(a => !after.Any(b => Joins(b, a.Start, a.End))).Select(a => $"{a.Spec.DiePad}->{a.Spec.Finger}").ToArray();
            var stillThere = removes.Where(id => after.Any(b => Uid(b) == id)).ToArray();
            var expected = before + resolved.Adds.Count - resolved.Removes.Count;
            if (missing.Length > 0 || stillThere.Length > 0 || after.Count != expected)
                throw new ApiException(422, "WIREBONDS_READBACK_MISMATCH", "After save/reopen the board does not hold the requested wire bonds.", new { missing, still_there = stillThere, count = after.Count, expected });
            var sha = PcbTopologyActions.Hash(context.Path);
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = inputSha,
                output_sha256 = sha,
                change_count = changes.Count,
                changes,
                readback = new { wirebonds = after.Count, rows = after.Select(b => Row(reopened, b, context.Path, sha)).ToArray() },
                authority = Authority
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_WIREBONDS_ROLLED_BACK"); throw; }
    }

    sealed record ResolvedAdd(AddSpec Spec, PCB.IPCB_Pad Start, PCB.IPCB_Pad End, RT_PCB.IPCB_WirebondTemplate Template);
    sealed record Resolved(List<ResolvedAdd> Adds, List<PCB.IPCB_Primitive> Removes);

    static List<JsonObject> Plan(PCB.IPCB_Board board, AddSpec[] adds, string[] removes, out Resolved resolved)
    {
        resolved = new([], []);
        var changes = new List<JsonObject>();
        var bonds = Bonds(board);
        foreach (var id in removes)
        {
            var bond = bonds.FirstOrDefault(b => Uid(b) == id) ?? throw new ApiException(404, "WIREBONDS_NOT_FOUND", id);
            resolved.Removes.Add(bond);
            changes.Add(new JsonObject { ["action"] = "remove", ["unique_id"] = id });
        }
        if (adds.Length == 0)
            return changes;
        if (WirebondingLayers(board).Count == 0)
            throw new ApiException(422, "WIREBONDS_NO_WIREBONDING_LAYER", "The board has no enabled mechanical layer of kind Wire Bonding Top or Bottom (pcb.mechanical_layers.apply sets one).");
        var templates = Templates(board);
        var pads = ObjectRecords.PcbObjects(board).Where(p => p.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")).Cast<PCB.IPCB_Pad>().ToList();
        foreach (var spec in adds)
        {
            var die = Find(pads, spec.DiePad) ?? throw new ApiException(404, "WIREBONDS_DIE_PAD_NOT_FOUND", spec.DiePad.ToString());
            var finger = Find(pads, spec.Finger) ?? throw new ApiException(422, "WIREBONDS_NO_BOND_FINGER", $"No pad {spec.Finger} to use as bond finger.");
            if (ReferenceEquals(die, finger) || die.GetState_UniqueId() == finger.GetState_UniqueId())
                throw new ApiException(422, "WIREBONDS_NO_BOND_FINGER", "Die pad and bond finger are the same pad.");
            var template = spec.Template is null
                ? (templates.Count > 0 ? templates[0] : throw new ApiException(422, "WIREBONDS_NO_TEMPLATE", "No template given and no wire bond on the board uses one; pass add[].template (a template id)."))
                : templates.FirstOrDefault(t => t.GetState_StateId() == spec.Template || string.Equals(t.GetState_Name(), spec.Template, StringComparison.OrdinalIgnoreCase))
                  ?? TemplateById(board, spec.Template)
                  ?? throw new ApiException(404, "WIREBONDS_TEMPLATE_NOT_FOUND", spec.Template);
            resolved.Adds.Add(new(spec, die, finger, template));
            changes.Add(new JsonObject
            {
                ["action"] = "add",
                ["die_pad"] = spec.DiePad.ToString(),
                ["finger"] = spec.Finger.ToString(),
                ["template"] = template.GetState_Name(),
                ["start_mm"] = new JsonArray(Mm(die.GetState_XLocation()), Mm(die.GetState_YLocation())),
                ["end_mm"] = new JsonArray(Mm(finger.GetState_XLocation()), Mm(finger.GetState_YLocation()))
            });
        }
        return changes;
    }

    static void Write(PCB.IPCB_Board board, Resolved resolved)
    {
        foreach (var bond in resolved.Removes)
            board.RemovePCBObject(bond);
        var board2 = (PCBInterfaces.IPCB_Board2Ex)(object)board;
        foreach (var add in resolved.Adds)
        {
            var bond = board2.CreateWirebond(add.Template) ?? throw new ApiException(422, "WIREBONDS_CREATE_FAILED", "IPCB_Board2Ex.CreateWirebond returned no object.");
            bond.SetState_X1(add.Start.GetState_XLocation());
            bond.SetState_Y1(add.Start.GetState_YLocation());
            bond.SetState_X2(add.End.GetState_XLocation());
            bond.SetState_Y2(add.End.GetState_YLocation());
            board.AddPCBObject((PCB.IPCB_Primitive)(object)bond);
        }
    }

    static List<PCB.IPCB_Primitive> Bonds(PCB.IPCB_Board board) =>
        [.. ObjectRecords.PcbObjects(board).Where(p => p.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject") && (object)p is RT_PCB.IPCB_Wirebond)];

    // Known templates = those the board's bonds use, plus lookup by id. The net8 reference set (Altium 26.10) has no
    // usable enumeration: the templates iterator and ISafeInterfaceList carry only DoNotUse_* placeholders there.
    static List<RT_PCB.IPCB_WirebondTemplate> Templates(PCB.IPCB_Board board)
    {
        var rows = new List<RT_PCB.IPCB_WirebondTemplate>();
        foreach (var bond in Bonds(board))
            if (((RT_PCB.IPCB_Wirebond)(object)bond).GetState_WirebondTemplate() is { } template && !rows.Any(t => t.GetState_StateId() == template.GetState_StateId()))
                rows.Add(template);
        return rows;
    }

    static RT_PCB.IPCB_WirebondTemplate? TemplateById(PCB.IPCB_Board board, string id) =>
        ((PCBInterfaces.IPCB_Board2Ex)(object)board).GetWirebondTemplatesManager()?.GetTemplateByID(id);

    sealed record MechLayer(string Name, string Kind);

    static List<MechLayer> WirebondingLayers(PCB.IPCB_Board board)
    {
        var rows = new List<MechLayer>();
        var iterator = PCB.IPCB_BoardHelper.MechanicalLayerIterator(board);
        for (var ok = iterator.First(); ok; ok = iterator.Next())
        {
            if (PCB.IPCB_LayerObjectIteratorHelper.LayerObject(iterator) is not { } layer)
                continue;
            var mechanical = (PCB.IPCB_MechanicalLayer)layer;
            var kind = AltiumEnum.NameOf(PCB.IPCB_MechanicalLayerHelper.GetState_Kind(mechanical)) ?? "";
            if (mechanical.GetState_MechLayerEnabled() && kind is "mlWirebondingTop" or "mlWirebondingBottom")
                rows.Add(new(layer.GetState_LayerName() ?? "", kind));
        }
        return rows;
    }

    static object Row(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive, string path, string sha)
    {
        var bond = (RT_PCB.IPCB_Wirebond)(object)primitive;
        var sdk = (PCB.IPCB_Wirebond)(object)primitive;
        var template = bond.GetState_WirebondTemplate();
        return new
        {
            record = ObjectRecords.Pcb(board, primitive, path, sha),
            start_mm = new[] { Mm(bond.GetState_X1()), Mm(bond.GetState_Y1()) },
            end_mm = new[] { Mm(bond.GetState_X2()), Mm(bond.GetState_Y2()) },
            length_3d_mm = Mm(bond.GetState_Length3D()),
            template = template is null ? null : new { id = template.GetState_StateId(), name = template.GetState_Name() },
            at_start = Ends(PCB.IPCB_WirebondHelper.GetPrimitivesAtStart(sdk)),
            at_end = Ends(PCB.IPCB_WirebondHelper.GetPrimitivesAtEnd(sdk))
        };
    }

    static object[] Ends(PCB.IPCB_PrimitiveList? list)
    {
        if (list is null)
            return [];
        var rows = new List<object>();
        for (var i = 0; i < list.GetCount(); i++)
        {
            if (PCB.IPCB_PrimitiveListHelper.Get(list, i) is not { } value)
                continue;
            var isPad = value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject");
            var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(value);
            rows.Add(new
            {
                kind = AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()),
                unique_id = value.GetState_UniqueId(),
                designator = owner is null ? null : PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text(),
                pad = isPad ? ((PCB.IPCB_Pad)value).GetState_Name() : null
            });
        }
        return [.. rows];
    }

    static bool Joins(PCB.IPCB_Primitive primitive, PCB.IPCB_Pad start, PCB.IPCB_Pad end)
    {
        var bond = (RT_PCB.IPCB_Wirebond)(object)primitive;
        return bond.GetState_X1() == start.GetState_XLocation() && bond.GetState_Y1() == start.GetState_YLocation()
            && bond.GetState_X2() == end.GetState_XLocation() && bond.GetState_Y2() == end.GetState_YLocation();
    }

    static string Uid(PCB.IPCB_Primitive primitive) => primitive.GetState_UniqueId() ?? "";

    static PCB.IPCB_Pad? Find(List<PCB.IPCB_Pad> pads, PadRef reference)
    {
        if (reference.UniqueId is { } id)
            return pads.FirstOrDefault(p => p.GetState_UniqueId() == id);
        return pads.FirstOrDefault(p => p.GetState_Name() == reference.Pad
            && PCB.IPCB_PrimitiveHelper.GetState_Component(p) is { } owner
            && string.Equals(PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text(), reference.Designator, StringComparison.OrdinalIgnoreCase));
    }

    static AddSpec[] AddSpecs(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("add", out var array))
            return [];
        if (array.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "WIREBONDS_ADD_INVALID", "add must be an array of {die_pad, finger, template?}.");
        var rows = new List<AddSpec>();
        foreach (var item in array.EnumerateArray())
        {
            JsonFields.Only(item, "add[] item", "die_pad", "finger", "template");
            rows.Add(new(Ref(item, "die_pad"), Ref(item, "finger"), JsonFields.String(item, "template")));
        }
        return [.. rows];
    }

    /// <summary>A pad reference: "U1-3" (designator-pad) or {"unique_id": "..."} (free pads such as bond fingers).</summary>
    static PadRef Ref(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value))
            throw JsonFields.Missing(name);
        if (value.ValueKind == JsonValueKind.Object)
        {
            JsonFields.Only(value, name, "unique_id");
            return new(null, null, PcbTopologyActions.Required(value, "unique_id"));
        }
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        var dash = text.LastIndexOf('-');
        if (dash <= 0 || dash == text.Length - 1)
            throw new ApiException(400, "WIREBONDS_PAD_REF_INVALID", $"{name} must be \"<designator>-<pad>\" or {{\"unique_id\": ...}}.");
        return new(text[..dash], text[(dash + 1)..], null);
    }

    static double Mm(int coord) => Math.Round(NativeUnits.CoordToMillimeters(coord), 4);
}
