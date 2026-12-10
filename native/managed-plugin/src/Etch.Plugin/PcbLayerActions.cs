using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DXP;
namespace Etch.Plugin;

/// Mechanical layers (enable, name, kind) and component layer pairs as desired state:
/// inspect = pull, apply dry_run = plan, apply = write. Object API only; hash guard, backup,
/// save/close/reopen readback, restore on mismatch. Layer sets (view configuration) are
/// managed through design.pcb (layer-set resources).
internal static class PcbLayerActions
{
    internal const string InspectAction = "pcb.mechanical_layers.inspect";
    internal const string ApplyAction = "pcb.mechanical_layers.apply";
    const string Authority = "IPCB_BoardHelper.MechanicalLayerIterator + IPCB_MechanicalLayer.SetState_MechLayerEnabled, IPCB_LayerObject.SetState_LayerName, IPCB_MechanicalLayerHelper.SetState_Kind; IPCB_BoardHelper.GetState_MechanicalPairs + IPCB_MechanicalLayerPairsHelper.AddPair/RemovePair/SetState_LayerPairKind; safe-save and close/reopen readback";

    /// <summary>Route of a Mechanical n (> 16) the board has never had: created by apply (create_layer), no native object yet.</summary>
    const string CreateRoute = "MasterLayerStack2.AddMechanicalLayer";
    /// <summary>Hard cap on mechanical layers one apply creates (each one AddMechanicalLayer call, ascending ids).</summary>
    const int MaxCreatedLayers = 16;

    sealed record Layer(PCB.IPCB_MechanicalLayer? Native, uint Id, string Identity, string Name, string Kind, bool Enabled)
    {
        public string Route { get; init; } = "MechanicalLayerIterator";
        public bool Create => Route == CreateRoute;
    }
    sealed record Pair(uint Top, uint Bottom, string TopName, string BottomName, string Kind);
    sealed record LayerSpec(string Layer, string? Name, string? Kind, bool? Enabled);
    sealed record PairSpec(string Top, string Bottom, string? Kind);

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, InspectAction + " params", "path", "all");
        var context = PcbTopologyActions.Open(client, parameters);
        var guard = ReadOnlyDocumentGuard.Begin(context.Document, context.Path, InspectAction, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var all = JsonFields.Bool(parameters, "all", false);
        var layers = Layers(context.Board);
        var pairs = Pairs(context.Board, layers);
        return guard.Seal(new
        {
            status = "ok",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            counts = new { mechanical = layers.Length, enabled = layers.Count(l => l.Enabled), pairs = pairs.Length },
            layers = layers.Where(l => all || l.Enabled || l.Kind != "mlUndefined" || l.Name != l.Identity).Select(Row).ToArray(),
            pairs = pairs.Select(PairRow).ToArray(),
            layer_sets = "design.pcb.pull (layer-set resources)",
            authority = Authority
        });
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, ApplyAction + " params", "path", "expected_sha256", "layers", "pairs", "remove_pairs", "dry_run");
        var dryRun = JsonFields.Bool(parameters, "dry_run", false);
        var layerSpecs = LayerSpecs(parameters);
        var pairSpecs = PairSpecs(parameters, "pairs", true);
        var removeSpecs = PairSpecs(parameters, "remove_pairs", false);
        if (layerSpecs.Length + pairSpecs.Length + removeSpecs.Length == 0)
            throw new ApiException(400, "MECHANICAL_LAYERS_NOTHING_REQUESTED", "Give layers, pairs or remove_pairs.");
        var context = PcbTopologyActions.Open(client, parameters, !dryRun);
        var inputSha = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, inputSha);
        var requested = Requested(layerSpecs, pairSpecs, removeSpecs);
        var layers = Layers(context.Board, requested);
        var changes = Plan(context.Board, layers, layerSpecs, pairSpecs, removeSpecs);
        var summary = changes.GroupBy(c => (string)c["action"]!).ToDictionary(g => g.Key, g => g.Count());
        if (dryRun || changes.Count == 0)
            return new { status = changes.Count == 0 ? "unchanged" : "planned", path = context.Path, sha256 = inputSha, change_count = changes.Count, summary, changes, authority = Authority };
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try { Write(context.Board, layers, layerSpecs, pairSpecs, removeSpecs); }
            finally { context.Server.PostProcess(); }
            // A layer enabled in this call is listed by the mechanical iterator only after PostProcess; its kind set on the
            // stack object does not stick (live, AD26), so a second layers-only pass writes what is still different.
            var fresh = Layers(context.Board, requested);
            if (Plan(context.Board, fresh, layerSpecs, [], []).Count > 0)
            {
                context.Server.PreProcess();
                try { Write(context.Board, fresh, layerSpecs, [], []); }
                finally { context.Server.PostProcess(); }
            }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var again = Plan(reopened, Layers(reopened, requested), layerSpecs, pairSpecs, removeSpecs);
            if (again.Count > 0)
                throw new ApiException(422, "MECHANICAL_LAYERS_READBACK_MISMATCH", "After save/reopen the board still differs from the desired layer state.", new { remaining = again.Take(20).ToArray(), count = again.Count });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = inputSha,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                summary,
                changes,
                readback = "save/reopen re-plan empty",
                authority = Authority
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_MECHANICAL_LAYERS_ROLLED_BACK"); throw; }
    }

    static List<JsonObject> Plan(PCB.IPCB_Board board, Layer[] layers, LayerSpec[] layerSpecs, PairSpec[] pairSpecs, PairSpec[] removeSpecs)
    {
        var changes = new List<JsonObject>();
        foreach (var spec in layerSpecs)
        {
            var layer = Find(layers, spec.Layer);
            var diff = new JsonObject();
            if (layer.Create)
            {
                if (spec.Enabled is true)
                {
                    diff["enabled"] = Change(false, true);
                    if (spec.Name is string newName && newName != layer.Name) diff["name"] = Change(null, newName);
                    if (spec.Kind is string newKind && newKind != layer.Kind) diff["kind"] = Change(layer.Kind, newKind);
                    changes.Add(new JsonObject { ["action"] = "create_layer", ["layer"] = layer.Identity, ["route"] = CreateRoute, ["diff"] = diff });
                    continue;
                }
                throw EnabledRequired(layer);
            }
            if (spec.Enabled is bool enabled && enabled != layer.Enabled) diff["enabled"] = Change(layer.Enabled, enabled);
            if (spec.Name is string name && name != layer.Name) diff["name"] = Change(layer.Name, name);
            if (spec.Kind is string kind && kind != layer.Kind) diff["kind"] = Change(layer.Kind, kind);
            if (diff.Count > 0)
                {
                var change = new JsonObject { ["action"] = "update_layer", ["layer"] = layer.Identity, ["diff"] = diff };
                if (layer.Route != "MechanicalLayerIterator") change["route"] = layer.Route;
                changes.Add(change);
            }
        }
        // A layer to create that is only named in a pair (no layers entry with enabled true) is refused like a disabled one.
        if (layers.FirstOrDefault(l => l.Create && !changes.Any(c => (string)c["action"]! == "create_layer" && (string)c["layer"]! == l.Identity)) is { } uncreated)
            throw EnabledRequired(uncreated);
        var pairs = Pairs(board, layers);
        foreach (var spec in removeSpecs)
        {
            var (top, bottom) = (Find(layers, spec.Top), Find(layers, spec.Bottom));
            if (FindPair(pairs, top.Id, bottom.Id) is not null)
                changes.Add(new JsonObject { ["action"] = "remove_pair", ["top"] = top.Identity, ["bottom"] = bottom.Identity });
        }
        foreach (var spec in pairSpecs)
        {
            var (top, bottom) = (Find(layers, spec.Top), Find(layers, spec.Bottom));
            if (top.Id == bottom.Id)
                throw new ApiException(422, "MECHANICAL_PAIR_SAME_LAYER", top.Identity);
            var existing = FindPair(pairs, top.Id, bottom.Id);
            if (existing is null)
                changes.Add(new JsonObject { ["action"] = "add_pair", ["top"] = top.Identity, ["bottom"] = bottom.Identity, ["kind"] = spec.Kind ?? "mlpUndefined" });
            else if (spec.Kind is string kind && kind != existing.Kind)
                changes.Add(new JsonObject { ["action"] = "set_pair_kind", ["top"] = top.Identity, ["bottom"] = bottom.Identity, ["kind"] = Change(existing.Kind, kind) });
            else
            {
                var otherTop = pairs.Where(p => p != existing && (p.Top == top.Id || p.Bottom == top.Id || p.Top == bottom.Id || p.Bottom == bottom.Id)).Select(PairRow).ToArray();
                if (otherTop.Length > 0)
                    throw new ApiException(409, "MECHANICAL_PAIR_LAYER_IN_OTHER_PAIR", top.Identity + " / " + bottom.Identity, new { pairs = otherTop });
            }
        }
        foreach (var add in changes.Where(c => (string)c["action"]! == "add_pair"))
        {
            var top = Find(layers, (string)add["top"]!);
            var bottom = Find(layers, (string)add["bottom"]!);
            var removed = changes.Where(c => (string)c["action"]! == "remove_pair").Select(c => (Find(layers, (string)c["top"]!).Id, Find(layers, (string)c["bottom"]!).Id)).ToArray();
            var clash = pairs.Where(p => !removed.Any(r => SamePair(p, r.Item1, r.Item2)) && (p.Top == top.Id || p.Bottom == top.Id || p.Top == bottom.Id || p.Bottom == bottom.Id)).Select(PairRow).ToArray();
            if (clash.Length > 0)
                throw new ApiException(409, "MECHANICAL_PAIR_LAYER_IN_OTHER_PAIR", top.Identity + " / " + bottom.Identity, new { pairs = clash, hint = "remove the other pair first (remove_pairs)" });
        }
        RefuseUnpairedSidedKinds(layers, changes, pairs);
        RefuseDuplicateKinds(layers, changes);
        return changes;
    }

    static ApiException EnabledRequired(Layer layer) =>
        new(409, "MECHANICAL_LAYER_NOT_CREATABLE", layer.Identity, new { reason = "enabled_required", layer = layer.Identity, route = CreateRoute, hint = "the board has never had this layer: give it in layers with enabled true to create it (create_layer)" });

    static bool IsLayerChange(JsonObject c) => (string)c["action"]! is "update_layer" or "create_layer";

    /// <summary>AD26 keeps a layer kind other than mlUndefined on one mechanical layer only: a second layer given the
    /// same kind comes back mlUndefined after save/reopen (live: two layers mlAssemblyNotes). Refused at plan time for a
    /// kind change whose kind another layer holds after this spec.</summary>
    static void RefuseDuplicateKinds(Layer[] layers, List<JsonObject> changes)
    {
        string? Changed(Layer layer) => changes.FirstOrDefault(c => IsLayerChange(c) && (string)c["layer"]! == layer.Identity)?["diff"]?["kind"]?["to"]?.GetValue<string>();
        var final = layers.Select(l => (Layer: l, Kind: Changed(l) ?? l.Kind, Changed: Changed(l) is not null)).ToArray();
        foreach (var row in final.Where(r => r.Changed && r.Kind != "mlUndefined"))
        {
            var holders = final.Where(r => r.Kind == row.Kind && r.Layer.Id != row.Layer.Id).Select(r => r.Layer.Identity).ToArray();
            if (holders.Length > 0)
                throw new ApiException(409, "MECHANICAL_LAYER_KIND_DUPLICATE", row.Layer.Identity + " " + row.Kind, new { layer = row.Layer.Identity, kind = row.Kind, held_by = holders, hint = "a layer kind other than mlUndefined lives on one mechanical layer only: change the other layer's kind in the same spec or pick another kind" });
        }
    }

    /// <summary>A Top/Bottom kind (mlAssemblyTop, ml3DBodyBottom, ...) persists only on a layer in a component layer pair:
    /// AD26 drops it on save/reopen otherwise. Refused at plan time unless the layer is paired after this spec
    /// (existing pair not removed here, or a pair this spec adds).</summary>
    static void RefuseUnpairedSidedKinds(Layer[] layers, List<JsonObject> changes, Pair[] pairs)
    {
        string Action(JsonObject c) => (string)c["action"]!;
        var removed = changes.Where(c => Action(c) == "remove_pair").Select(c => (Find(layers, (string)c["top"]!).Id, Find(layers, (string)c["bottom"]!).Id)).ToArray();
        var added = changes.Where(c => Action(c) == "add_pair").SelectMany(c => new[] { Find(layers, (string)c["top"]!).Id, Find(layers, (string)c["bottom"]!).Id }).ToHashSet();
        bool Paired(uint id) => added.Contains(id) || pairs.Any(p => (p.Top == id || p.Bottom == id) && !removed.Any(r => SamePair(p, r.Item1, r.Item2)));
        foreach (var change in changes.Where(IsLayerChange))
        {
            if (change["diff"]?["kind"]?["to"]?.GetValue<string>() is not string kind || !IsSidedKind(kind))
                continue;
            var layer = Find(layers, (string)change["layer"]!);
            if (!Paired(layer.Id))
                throw new ApiException(409, "MECHANICAL_LAYER_KIND_NEEDS_PAIR", layer.Identity + " " + kind, new { layer = layer.Identity, kind, hint = "a Top/Bottom layer kind needs the layer in a component layer pair: add the pair in the same spec (pairs) or use a kind without a side" });
        }
        // remove_pairs must not leave a layer with a sided kind (kept or set here) outside every pair: AD26 would
        // drop the kind on save/reopen (readback mismatch + rollback). Refused at plan time instead.
        foreach (var id in removed.SelectMany(r => new[] { r.Item1, r.Item2 }).Distinct())
        {
            var layer = layers.First(l => l.Id == id);
            var update = changes.FirstOrDefault(c => IsLayerChange(c) && (string)c["layer"]! == layer.Identity);
            var kind = update?["diff"]?["kind"]?["to"]?.GetValue<string>() ?? layer.Kind;
            if (IsSidedKind(kind) && !Paired(id))
                throw new ApiException(409, "MECHANICAL_LAYER_KIND_NEEDS_PAIR", layer.Identity + " " + kind, new { layer = layer.Identity, kind, cause = "remove_pair", hint = "removing this pair leaves a Top/Bottom layer kind unpaired: also set a kind without a side on the layer (layers) or pair it again in the same spec" });
        }
    }

    internal static bool IsSidedKind(string kind) => kind.EndsWith("Top", StringComparison.Ordinal) || kind.EndsWith("Bottom", StringComparison.Ordinal);

    static void Write(PCB.IPCB_Board board, Layer[] layers, LayerSpec[] layerSpecs, PairSpec[] pairSpecs, PairSpec[] removeSpecs)
    {
        // Layers the board has never had are created first, in ascending id order (Altium assigns the next free id).
        var created = new Dictionary<string, PCB.IPCB_MechanicalLayer>(StringComparer.Ordinal);
        foreach (var layer in layers.Where(l => l.Create).OrderBy(l => l.Id))
            created[layer.Identity] = Create(board, layer);
        foreach (var spec in layerSpecs)
        {
            var layer = Find(layers, spec.Layer);
            var target = layer.Create ? created[layer.Identity] : layer.Native!;
            if (spec.Enabled is bool enabled && (layer.Create || enabled != layer.Enabled))
            {
                target.SetState_MechLayerEnabled(enabled);
                // A newly enabled layer is now listed by the mechanical iterator; name and kind go to that object.
                if (enabled && layer.Route != "MechanicalLayerIterator")
                    target = Layers(board).FirstOrDefault(l => l.Identity == layer.Identity)?.Native ?? target;
            }
            if (spec.Name is string name && (layer.Create || name != layer.Name))
                ((PCB.IPCB_LayerObject)target).SetState_LayerName(name);
            if (spec.Kind is string kind && (layer.Create || kind != layer.Kind))
                PCB.IPCB_MechanicalLayerHelper.SetState_Kind(target, LayerKind(kind));
        }
        var native = PCB.IPCB_BoardHelper.GetState_MechanicalPairs(board) ?? throw new ApiException(422, "MECHANICAL_PAIRS_UNAVAILABLE", "board");
        foreach (var spec in removeSpecs)
        {
            var (top, bottom) = (Find(layers, spec.Top), Find(layers, spec.Bottom));
            if (PCB.IPCB_MechanicalLayerPairsHelper.PairDefined(native, Base(top.Id), Base(bottom.Id)))
                PCB.IPCB_MechanicalLayerPairsHelper.RemovePair(native, Base(top.Id), Base(bottom.Id));
        }
        foreach (var spec in pairSpecs)
        {
            var (top, bottom) = (Find(layers, spec.Top), Find(layers, spec.Bottom));
            if (!PCB.IPCB_MechanicalLayerPairsHelper.PairDefined(native, Base(top.Id), Base(bottom.Id)))
                PCB.IPCB_MechanicalLayerPairsHelper.AddPair(native, Base(top.Id), Base(bottom.Id));
            if (spec.Kind is null)
                continue;
            var index = Enumerable.Range(0, native.Count()).FirstOrDefault(i => SamePair(Read(native, i), top.Id, bottom.Id), -1);
            if (index < 0)
                throw new ApiException(422, "MECHANICAL_PAIR_ADD_FAILED", top.Identity + " / " + bottom.Identity);
            PCB.IPCB_MechanicalLayerPairsHelper.SetState_LayerPairKind(native, index, PairKind(spec.Kind));
        }
    }

    /// <summary>Creates a Mechanical n the board has never had through the typed master stack
    /// (IPCB_MasterLayerStack2Helper.AddMechanicalLayer on GetState_MasterStack). Altium picks the id; anything but
    /// Mechanical n is refused (the caller rolls the file back byte-exact).</summary>
    static PCB.IPCB_MechanicalLayer Create(PCB.IPCB_Board board, Layer layer)
    {
        var n = layer.Id & 0xFFFF;
        var expected = 0x01020000u | n;
        PCB.IPCB_MasterLayerStack2? master = null;
        var stack = PCB.IPCB_BoardHelper.GetState_MasterStack(board);
        // Kind check by a real member call on the typed interface (AltiumCast), not a .NET type test.
        if (stack is null || !AltiumCast.TryTyped(() => { master = (PCB.IPCB_MasterLayerStack2)stack; _ = master.GetImpedanceProfileCount(); }) || master is null)
            throw new ApiException(409, "MECHANICAL_LAYER_NOT_CREATABLE", layer.Identity, new { reason = "route_unavailable", layer = layer.Identity, route = CreateRoute, hint = "the board's master layer stack has no IPCB_MasterLayerStack2 interface" });
        PCB.IPCB_MechanicalLayer? added;
        try { added = PCB.IPCB_MasterLayerStack2Helper.AddMechanicalLayer(master); }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
        {
            throw new ApiException(409, "MECHANICAL_LAYER_NOT_CREATABLE", layer.Identity, new { reason = "route_failed", layer = layer.Identity, route = CreateRoute, error = error.GetType().Name + " " + error.Message });
        }
        var id = added is null ? 0u : PCB.IPCB_LayerObjectHelper.V7_LayerID((PCB.IPCB_LayerObject)added).ID;
        if (added is null || id != expected)
            throw new ApiException(409, "MECHANICAL_LAYER_NOT_CREATABLE", layer.Identity, new { reason = "unexpected_id", layer = layer.Identity, route = CreateRoute, created = added is null ? null : Identity(id, 0), hint = "Altium assigned another mechanical id; the file is rolled back" });
        return added;
    }

    static Layer[] Layers(PCB.IPCB_Board board)
    {
        var rows = new List<Layer>();
        var iterator = PCB.IPCB_BoardHelper.MechanicalLayerIterator(board);
        for (var ok = iterator.First(); ok; ok = iterator.Next())
        {
            var layer = PCB.IPCB_LayerObjectIteratorHelper.LayerObject(iterator);
            if (layer is null)
                continue;
            var mechanical = (PCB.IPCB_MechanicalLayer)layer;
            var v7 = PCB.IPCB_LayerObjectHelper.V7_LayerID(layer);
            rows.Add(new Layer(mechanical, v7.ID, Identity(v7.ID, v7.N), layer.GetState_LayerName() ?? "",
                AltiumEnum.NameOf(PCB.IPCB_MechanicalLayerHelper.GetState_Kind(mechanical)) ?? "mlUndefined", mechanical.GetState_MechLayerEnabled()));
        }
        return [.. rows];
    }

    static string[] Requested(LayerSpec[] layers, PairSpec[] pairs, PairSpec[] removes) =>
        [.. layers.Select(l => l.Layer).Concat(pairs.Concat(removes).SelectMany(p => new[] { p.Top, p.Bottom }))];

    /// <summary>The mechanical iterator lists enabled layers only; a requested "Mechanical n" (1..1024) that is not listed is
    /// resolved through IPCB_LayerStack_V7.LayerObject_V7(0x0102nnnn) so it can be enabled, named and paired.</summary>
    static Layer[] Layers(PCB.IPCB_Board board, string[] requested)
    {
        var rows = Layers(board).ToList();
        var missing = new List<(uint N, string Text, object Evidence)>();
        foreach (var text in requested)
        {
            var match = Regex.Match(text.Trim(), @"^Mechanical\s*(\d{1,4})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!match.Success || !uint.TryParse(match.Groups[1].Value, out var n) || n is < 1 or > 1024)
                continue;
            var identity = "Mechanical " + n;
            if (rows.Any(r => r.Identity == identity) || rows.Any(r => r.Name.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase)) || missing.Any(m => m.N == n))
                continue;
            PCB.IPCB_MechanicalLayer? mechanical; string route; List<string> attempts;
            try { (mechanical, route, attempts) = Resolve(board, n); }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException) && error is not ApiException)
            {
                throw new ApiException(422, "MECHANICAL_LAYER_UNREADABLE", text, new { step = "resolve", error = error.GetType().Name + " " + error.Message });
            }
            if (mechanical is null)
                throw new ApiException(409, "MECHANICAL_LAYER_NOT_FOUND", text, new { hint = "no object route returned a mechanical layer object for this layer", attempts });
            var step = "cast";
            try
            {
                var layer = (PCB.IPCB_LayerObject)mechanical;
                step = "V7_LayerID";
                var id = PCB.IPCB_LayerObjectHelper.V7_LayerID(layer).ID;
                step = "GetState_LayerName";
                var name = layer.GetState_LayerName() ?? "";
                step = "GetState_Kind";
                // A layer that was never enabled has no kind yet: its stack object refuses the kind interface (E_NOINTERFACE).
                string kind;
                try { kind = AltiumEnum.NameOf(PCB.IPCB_MechanicalLayerHelper.GetState_Kind(mechanical)) ?? "mlUndefined"; }
                catch (COMException) { kind = "mlUndefined"; }
                step = "GetState_MechLayerEnabled";
                rows.Add(new Layer(mechanical, id, identity, name, kind, mechanical.GetState_MechLayerEnabled()) { Route = route });
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
            {
                // AD26: LayerObject_V7 hands back a plain layer object for a Mechanical n (> 16) the board has never had; it
                // refuses the mechanical interface, and no object route creates the layer (Layer Stack Manager only).
                if (error is COMException && step is "GetState_Kind" or "GetState_MechLayerEnabled" && n > 16)
                {
                    missing.Add((n, text, new { route, step, error = error.Message, attempts }));
                    continue;
                }
                if (error is COMException && step is "GetState_Kind" or "GetState_MechLayerEnabled")
                    throw new ApiException(409, "MECHANICAL_LAYER_NOT_CREATABLE", text, new { route, step, error = error.Message, hint = "add the mechanical layer in the Layer Stack Manager first, or use a legacy Mechanical 1..16 layer", attempts });
                throw new ApiException(422, "MECHANICAL_LAYER_UNREADABLE", text, new { route, step, error = error.GetType().Name + " " + error.Message, attempts });
            }
        }
        // A Mechanical n (> 16) the board has never had becomes a create row (create_layer) when it is the next free
        // mechanical id: AddMechanicalLayer assigns ids itself, so a gap would create another layer.
        var queued = new List<uint>();
        foreach (var (n, text, evidence) in missing.OrderBy(m => m.N))
        {
            if (queued.Count >= MaxCreatedLayers)
                throw new ApiException(409, "MECHANICAL_LAYER_NOT_CREATABLE", text, new { reason = "too_many", limit = MaxCreatedLayers });
            var next = NextFree(board, rows, queued);
            if (n != next)
                throw new ApiException(409, "MECHANICAL_LAYER_NOT_CREATABLE", text, new { reason = "not_next_free", next_free = next is 0 ? null : "Mechanical " + next, evidence, hint = "Altium creates mechanical layers at the next free id: create the lower ones first (same call allowed) or use an existing layer" });
            queued.Add(n);
            rows.Add(new Layer(null, 0x01020000u | n, "Mechanical " + n, "Mechanical " + n, "mlUndefined", false) { Route = CreateRoute });
        }
        return [.. rows];
    }

    /// <summary>Lowest Mechanical n (17..1024) that is neither listed, queued for creation nor an existing (disabled) layer
    /// on the stack; 0 when none is free.</summary>
    static uint NextFree(PCB.IPCB_Board board, List<Layer> rows, List<uint> queued)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board);
        for (var m = 17u; m <= 1024; m++)
        {
            if (queued.Contains(m) || rows.Any(r => r.Identity == "Mechanical " + m))
                continue;
            if (stack is null || !Exists(stack, m))
                return m;
        }
        return 0;
    }

    /// <summary>A Mechanical m the board has (enabled or not) answers the mechanical interface; a never-created one refuses it.</summary>
    static bool Exists(PCB.IPCB_LayerStack_V7 stack, uint m)
    {
        try
        {
            var found = PCB.IPCB_LayerStack_V7Helper.GetState_LayerObject_V7(stack, Base(0x01020000u | m));
            return found is not null && AltiumCast.TryTyped(() => _ = ((PCB.IPCB_MechanicalLayer)found).GetState_MechLayerEnabled());
        }
        catch (COMException) { return false; }
    }

    /// <summary>Object routes for a mechanical layer the enabled-only iterator does not list, tried in order; each failure is
    /// recorded so a refusal names what was tried.</summary>
    static (PCB.IPCB_MechanicalLayer? Layer, string Route, List<string> Attempts) Resolve(PCB.IPCB_Board board, uint n)
    {
        var attempts = new List<string>();
        PCB.IPCB_LayerStack_V7? stack = null;
        try { stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board); }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException)) { attempts.Add("LayerStack_V7: " + error.GetType().Name + " " + error.Message); }
        PCB.IPCB_MechanicalLayer? Try(string route, Func<object?> get)
        {
            try
            {
                var found = get();
                // Kind check by Altium's own layer id (0x0102nnnn = Mechanical n), not a .NET type test (AltiumCast).
                PCB.IPCB_MechanicalLayer? mechanical = null;
                string? identity = null;
                if (found is not null && AltiumCast.TryTyped(() =>
                    {
                        mechanical = (PCB.IPCB_MechanicalLayer)found;
                        var id = PCB.IPCB_LayerObjectHelper.V7_LayerID((PCB.IPCB_LayerObject)mechanical);
                        identity = Identity(id.ID, id.N);
                    }) && identity == "Mechanical " + n)
                    return mechanical;
                attempts.Add(route + ": " + (found is null ? "null" : "not Mechanical " + n));
            }
            catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
            {
                attempts.Add(route + ": " + error.GetType().Name + " " + error.Message);
            }
            return null;
        }
        if (n <= 16 && stack is not null && Try("LayerStack_V7.LayerObject(V6)", () => PCB.IPCB_LayerStack_V7Helper.GetState_LayerObject(stack, (PCB.TV6_Layer)((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical1") + (int)n - 1))) is { } legacy)
            return (legacy, "LayerStack_V7.LayerObject(V6)", attempts);
        try
        {
            var iterator = PCB.IPCB_BoardHelper.LayerIterator(board);
            for (var ok = iterator.First(); ok; ok = iterator.Next())
                if (Try("LayerIterator", () => PCB.IPCB_LayerObjectIteratorHelper.LayerObject(iterator)) is { } listed)
                    return (listed, "LayerIterator", attempts);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException)) { attempts.Add("LayerIterator: " + error.GetType().Name + " " + error.Message); }
        attempts.RemoveAll(a => a.StartsWith("LayerIterator:", StringComparison.Ordinal) && a.EndsWith("not Mechanical " + n, StringComparison.Ordinal));
        if (stack is not null && Try("LayerStack_V7.LayerObject_V7", () => PCB.IPCB_LayerStack_V7Helper.GetState_LayerObject_V7(stack, Base(0x01020000u | n))) is { } v7)
            return (v7, "LayerStack_V7.LayerObject_V7", attempts);
        if (stack is not null && Try("LayerStack_V7.Internal_GetState_LayerObject(int)", () => stack.Internal_GetState_LayerObject(unchecked((int)(0x01020000u | n)))) is { } raw)
            return (raw, "LayerStack_V7.Internal_GetState_LayerObject(int)", attempts);
        return (null, "", attempts);
    }

    /// <summary>Native identity "Mechanical n". V7 ids are 0x0102nnnn for Mechanical n (1..1024, see RoomActions.LayerKindFromV7Id);
    /// V7_LayerBase.N is the legacy V6 number for Mechanical 1..16 (57..72), so it is only a fallback.</summary>
    internal static string Identity(uint id, int legacy)
    {
        if (((id >> 16) & 0xFFFF) == 0x0102 && (id & 0xFFFF) is >= 1 and <= 1024)
            return "Mechanical " + (id & 0xFFFF);
        return "Mechanical " + (legacy is >= 57 and <= 72 ? legacy - 56 : legacy);
    }

    static Pair[] Pairs(PCB.IPCB_Board board, Layer[] layers)
    {
        var native = PCB.IPCB_BoardHelper.GetState_MechanicalPairs(board) ?? throw new ApiException(422, "MECHANICAL_PAIRS_UNAVAILABLE", "board");
        var byId = layers.ToDictionary(l => l.Id);
        return Enumerable.Range(0, native.Count()).Select(i =>
        {
            var (top, bottom, kind) = Read(native, i);
            return new Pair(top, bottom, byId.TryGetValue(top, out var t) ? t.Identity : top.ToString(), byId.TryGetValue(bottom, out var b) ? b.Identity : bottom.ToString(), kind);
        }).ToArray();
    }

    static (uint Top, uint Bottom, string Kind) Read(PCB.IPCB_MechanicalLayerPairs native, int index)
    {
        var pair = PCB.IPCB_MechanicalLayerPairsHelper.GetState_LayerPair(native, index);
        var kind = AltiumEnum.NameOf(PCB.IPCB_MechanicalLayerPairsHelper.GetState_LayerPairKind(native, index)) ?? "mlpUndefined";
        return (new PCB.V7_LayerBase(pair.Layer1).ID, new PCB.V7_LayerBase(pair.Layer2).ID, kind);
    }

    static bool SamePair((uint Top, uint Bottom, string Kind) pair, uint a, uint b) => (pair.Top == a && pair.Bottom == b) || (pair.Top == b && pair.Bottom == a);
    static bool SamePair(Pair pair, uint a, uint b) => (pair.Top == a && pair.Bottom == b) || (pair.Top == b && pair.Bottom == a);
    static Pair? FindPair(Pair[] pairs, uint a, uint b) => pairs.FirstOrDefault(p => SamePair(p, a, b));
    static PCB.V7_LayerBase Base(uint id) => new() { ID = id };

    static Layer Find(Layer[] layers, string requested) =>
        layers.FirstOrDefault(l => l.Identity.Equals(requested, StringComparison.OrdinalIgnoreCase))
        ?? layers.FirstOrDefault(l => l.Name.Equals(requested, StringComparison.OrdinalIgnoreCase))
        ?? throw new ApiException(409, "MECHANICAL_LAYER_NOT_FOUND", requested, new { hint = "use the native identity 'Mechanical N' or the current layer name", count = layers.Length });

    static object Row(Layer l) => new { layer = l.Identity, name = l.Name, enabled = l.Enabled, kind = l.Kind };
    static object PairRow(Pair p) => new { top = p.TopName, bottom = p.BottomName, kind = p.Kind };
    static JsonObject Change(JsonNode? from, JsonNode? to) => new() { ["from"] = from, ["to"] = to };

    static LayerSpec[] LayerSpecs(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("layers", out var array) || array.ValueKind == JsonValueKind.Null)
            return [];
        if (array.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "MECHANICAL_LAYERS_INVALID", "layers must be an array");
        var rows = new List<LayerSpec>();
        foreach (var item in array.EnumerateArray())
        {
            JsonFields.Only(item, "layers[]", "layer", "name", "kind", "enabled");
            var layer = PcbTopologyActions.Required(item, "layer");
            var name = JsonFields.String(item, "name");
            if (name is not null && name.Trim().Length == 0)
                throw new ApiException(400, "MECHANICAL_LAYER_NAME_EMPTY", layer);
            var kind = JsonFields.String(item, "kind");
            if (kind is not null)
                CheckEnum(LayerKinds, kind, "MECHANICAL_LAYER_KIND_INVALID");
            bool? enabled = item.TryGetProperty("enabled", out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : null;
            rows.Add(new LayerSpec(layer, name, kind, enabled));
        }
        if (rows.GroupBy(r => r.Layer, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            throw new ApiException(400, "MECHANICAL_LAYER_DUPLICATE", duplicate.Key);
        return [.. rows];
    }

    static PairSpec[] PairSpecs(JsonElement parameters, string field, bool allowKind)
    {
        if (!parameters.TryGetProperty(field, out var array) || array.ValueKind == JsonValueKind.Null)
            return [];
        if (array.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "MECHANICAL_PAIRS_INVALID", field + " must be an array");
        var rows = new List<PairSpec>();
        foreach (var item in array.EnumerateArray())
        {
            if (allowKind) JsonFields.Only(item, field + "[]", "top", "bottom", "kind");
            else JsonFields.Only(item, field + "[]", "top", "bottom");
            var kind = allowKind ? JsonFields.String(item, "kind") : null;
            if (kind is not null)
                CheckEnum(PairKinds, kind, "MECHANICAL_PAIR_KIND_INVALID");
            rows.Add(new PairSpec(PcbTopologyActions.Required(item, "top"), PcbTopologyActions.Required(item, "bottom"), kind));
        }
        return [.. rows];
    }

    static void CheckEnum(string[] names, string name, string code)
    {
        if (!names.Contains(name, StringComparer.Ordinal))
            throw new ApiException(400, code, name, new { allowed = names });
    }

    // Constant names only (the surface check binds every enum name at build time).
    static readonly string[] LayerKinds = ["mlUndefined", "mlAssemblyTop", "mlAssemblyBottom", "mlAssemblyNotes", "mlBoard", "mlCoatingTop", "mlCoatingBottom", "mlComponentCenterTop", "mlComponentCenterBottom", "mlComponentOutlineTop", "mlComponentOutlineBottom", "mlCourtyardTop", "mlCourtyardBottom", "mlDesignatorTop", "mlDesignatorBottom", "mlDimensions", "mlDimensionsTop", "mlDimensionsBottom", "mlFabNotes", "mlGluePointsTop", "mlGluePointsBottom", "mlGoldPlatingTop", "mlGoldPlatingBottom", "mlValueTop", "mlValueBottom", "mlVCut", "ml3DBodyTop", "ml3DBodyBottom", "mlRouteToolPath"];
    static readonly string[] PairKinds = ["mlpUndefined", "mlpAssembly", "mlpCoating", "mlpComponentCenter", "mlpComponentOutline", "mlpCourtyard", "mlpDesignator", "mlpDimensions", "mlpGluePoints", "mlpGoldPlating", "mlpValue", "mlp3DBody", "mlpOverlay", "mlpSolder", "mlpPaste", "mlpTenting", "mlpCovering", "mlpPlugging", "mlpDiePads", "mlpWirebonding"];
    static PCB.TMechanicalLayerKind LayerKind(string name) => name switch
    {
        "mlUndefined" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlUndefined"),
        "mlAssemblyTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlAssemblyTop"),
        "mlAssemblyBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlAssemblyBottom"),
        "mlAssemblyNotes" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlAssemblyNotes"),
        "mlBoard" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlBoard"),
        "mlCoatingTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlCoatingTop"),
        "mlCoatingBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlCoatingBottom"),
        "mlComponentCenterTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlComponentCenterTop"),
        "mlComponentCenterBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlComponentCenterBottom"),
        "mlComponentOutlineTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlComponentOutlineTop"),
        "mlComponentOutlineBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlComponentOutlineBottom"),
        "mlCourtyardTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlCourtyardTop"),
        "mlCourtyardBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlCourtyardBottom"),
        "mlDesignatorTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlDesignatorTop"),
        "mlDesignatorBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlDesignatorBottom"),
        "mlDimensions" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlDimensions"),
        "mlDimensionsTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlDimensionsTop"),
        "mlDimensionsBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlDimensionsBottom"),
        "mlFabNotes" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlFabNotes"),
        "mlGluePointsTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlGluePointsTop"),
        "mlGluePointsBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlGluePointsBottom"),
        "mlGoldPlatingTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlGoldPlatingTop"),
        "mlGoldPlatingBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlGoldPlatingBottom"),
        "mlValueTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlValueTop"),
        "mlValueBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlValueBottom"),
        "mlVCut" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlVCut"),
        "ml3DBodyTop" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("ml3DBodyTop"),
        "ml3DBodyBottom" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("ml3DBodyBottom"),
        "mlRouteToolPath" => AltiumEnum.Value<PCB.TMechanicalLayerKind>("mlRouteToolPath"),
        _ => throw new ApiException(400, "MECHANICAL_KIND_INVALID", name)
    };
    static PCB.TMechanicalLayerPairKind PairKind(string name) => name switch
    {
        "mlpUndefined" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpUndefined"),
        "mlpAssembly" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpAssembly"),
        "mlpCoating" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpCoating"),
        "mlpComponentCenter" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpComponentCenter"),
        "mlpComponentOutline" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpComponentOutline"),
        "mlpCourtyard" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpCourtyard"),
        "mlpDesignator" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpDesignator"),
        "mlpDimensions" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpDimensions"),
        "mlpGluePoints" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpGluePoints"),
        "mlpGoldPlating" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpGoldPlating"),
        "mlpValue" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpValue"),
        "mlp3DBody" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlp3DBody"),
        "mlpOverlay" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpOverlay"),
        "mlpSolder" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpSolder"),
        "mlpPaste" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpPaste"),
        "mlpTenting" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpTenting"),
        "mlpCovering" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpCovering"),
        "mlpPlugging" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpPlugging"),
        "mlpDiePads" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpDiePads"),
        "mlpWirebonding" => AltiumEnum.Value<PCB.TMechanicalLayerPairKind>("mlpWirebonding"),
        _ => throw new ApiException(400, "MECHANICAL_KIND_INVALID", name)
    };
}
