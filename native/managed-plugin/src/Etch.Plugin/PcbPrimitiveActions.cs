using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Free PCB primitives and assembly designators through the public object API.
/// <c>pcb.primitives.inspect</c> lists free (not component, polygon, dimension or coordinate owned) text, fills, regions
/// and coordinates, and on request (kinds=["dimension"]) the board's dimensions (measured value, references, style). <c>pcb.primitives.apply</c> places keyed text, fills and regions (the key owns the object through the native
/// UnionIndex, prefix "primitives") and removes keyed or listed ones (coordinates too); a re-run with the same geometry
/// changes nothing. Coordinates are built with their child tracks/text (SetState_XSizeYSize) and then moved (MoveToXY):
/// a bare coordinate with only the location setters is dropped on save, or reopens at [0, 0] (live 12-08/12-09).
/// Geometry is written by <see cref="RoomActions.CreateGeometry"/> and read back by <see cref="RoomActions.GeometryMatches"/>.
/// <c>pcb.assembly_designators.apply</c> adds one component-owned ".Designator" string per component on the
/// mechanical layer of kind Assembly Top/Bottom (or named layers), centred on the component and sized to it.
/// All writers: hash guard, backup, save/close/reopen readback, restore on mismatch.
/// </summary>
internal static class PcbPrimitiveActions
{
    internal const string InspectAction = "pcb.primitives.inspect";
    internal const string ApplyAction = "pcb.primitives.apply";
    internal const string AssemblyAction = "pcb.assembly_designators.apply";
    const string Prefix = "primitives";
    const string Authority = "IPCB_ServerInterface.PCBObjectFactory + IPCB_Board.AddPCBObject/RemovePCBObject, typed IPCB_Text/IPCB_Fill/IPCB_Region/IPCB_Coordinate setters, UnionIndex ownership, safe-save and close/reopen readback";
    const string AssemblyAuthority = "IPCB_MechanicalLayerHelper.GetState_Kind (Assembly Top/Bottom), PCBObjectFactory(eTextObject) + IPCB_GroupHelper.AddPCBObject on the component, IPCB_PrimitiveHelper.BoundingRectangle centring, safe-save and close/reopen readback";
    const string DesignatorString = ".Designator";
    static readonly string[] Kinds = ["text", "fill", "region", "coordinate"];
    // Inspect also lists board dimensions and keepouts on request (kinds=["dimension"], ["keepout"]); the default list stays the four placeable kinds.
    static readonly string[] InspectKinds = [.. Kinds, "dimension", "keepout"];

    sealed record PlaceSpec(string Key, string Kind, string Family, int Index, string Layer, JsonElement Props, bool Keepout);

    // ---------------------------------------------------------------- inspect
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, InspectAction + " params", "path", "layer", "kinds", "owned_only", "full", "reference_probe", "probe_indices", "probe_tolerance_nm");
        var context = PcbTopologyActions.Open(client, parameters);
        var guard = ReadOnlyDocumentGuard.Begin(context.Document, context.Path, InspectAction, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var layer = JsonFields.String(parameters, "layer");
        var kinds = StringList(parameters, "kinds") ?? Kinds;
        foreach (var kind in kinds)
            if (!InspectKinds.Contains(kind))
                throw new ApiException(400, "PRIMITIVE_KIND_INVALID", kind, new { allowed = InspectKinds });
        var ownedOnly = JsonFields.Bool(parameters, "owned_only", false);
        var full = JsonFields.Bool(parameters, "full", false);
        var probe = ProbeOptions(parameters, kinds);
        var rows = new List<object>();
        Dictionary<int, ProviderData.PrimitiveKeyLedger.Entry> ledger;
        try { ledger = ReadLedger(ProviderData.PrimitiveKeyLedger.PathFor(context.Path)); }
        catch (ApiException) { ledger = []; }
        // Layer filter: the board's own name or the native identity ("Mechanical 1" also finds a layer the board renamed).
        RoomActions.LayerTarget? layerTarget = null;
        if (layer is not null)
            try { layerTarget = RoomActions.ResolveLayer(context.Board, layer); }
            catch (ApiException) { layerTarget = null; }
        foreach (var value in Free(context.Board))
        {
            var kind = Kind(value)!;
            if (!kinds.Contains(kind))
                continue;
            var name = RoomActions.LayerName(context.Board, value);
            if (layer is not null && !RenderLayerResolver.SameLayerName(layer, name) && !(layerTarget is { } target && RoomActions.OnLayer(value, target)))
                continue;
            var owned = Owned(value);
            if (ownedOnly && !owned)
                continue;
            rows.Add(full ? WithStableId(RoomActions.PrimitiveDetail(context.Board, value), value) : Compact(context.Board, value, kind, name, owned ? ledger.GetValueOrDefault(value.GetState_UnionIndex())?.Key ?? "" : null));
        }
        // Board dimensions (opt-in kind "dimension"; footprint-owned ones are skipped). Read only: dimensions are written through the
        // design.pcb desired state (resource type "dimension"), whose provider UnionIndex namespace marks them owned here too.
        List<(PCB.IPCB_Primitive, string, int, int, int, int)>? probeCandidates = null;
        if (kinds.Contains("dimension"))
            foreach (var value in PcbTopologyActions.Objects(context.Board).Where(value => PcbDimensionState.IsDimension(value) && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null))
            {
                var name = RoomActions.LayerName(context.Board, value);
                if (layer is not null && !RenderLayerResolver.SameLayerName(layer, name) && !(layerTarget is { } target && RoomActions.OnLayer(value, target)))
                    continue;
                var owned = ProviderData.PcbMirrorCodec.IsDimensionOwnershipIndex(value.GetState_UnionIndex());
                if (ownedOnly && !owned)
                    continue;
                rows.Add(WithStableId(full ? PcbDimensionState.Snapshot(context.Board, value) : PcbDimensionState.Compact(value, name, owned), value));
                // C03 reference-binding diagnostic (opt-in, read only; the guard below refuses a hash change).
                if (probe is { } options)
                    ((JsonObject)rows[^1])["reference_probe"] = PcbDimensionState.ReferenceProbe((PCB.IPCB_Dimension)value, probeCandidates ??= ProbeCandidates(context.Board), options.Indices, options.ToleranceNm);
            }
        // Board keepouts (opt-in kind "keepout": tracks, arcs, fills, regions; footprint-owned ones are skipped). Read only: keepouts are
        // written through design.pcb (resource type "keepout"); the stable_id lets pcb.unions.create name a keepout track or arc.
        if (kinds.Contains("keepout"))
            foreach (var value in PcbTopologyActions.Objects(context.Board).Where(value => PcbKeepoutState.IsKeepout(value) && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null))
            {
                var name = RoomActions.LayerName(context.Board, value);
                if (layer is not null && !RenderLayerResolver.SameLayerName(layer, name) && !(layerTarget is { } target && RoomActions.OnLayer(value, target)))
                    continue;
                var owned = ProviderData.PcbMirrorCodec.IsKeepoutOwnershipIndex(value.GetState_UnionIndex());
                if (ownedOnly && !owned)
                    continue;
                rows.Add(WithStableId(full ? PcbKeepoutState.Snapshot(context.Board, value) : new JsonObject { ["id"] = RoomActions.StableId(value), ["kind"] = "keepout", ["family"] = PcbKeepoutState.Snapshot(context.Board, value)["family"]?.DeepClone(), ["layer"] = name, ["owned"] = owned }, value));
            }
        return guard.Seal(new
        {
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            board_origin_nm = RoomActions.BoardOriginNm(context.Board),
            count = rows.Count,
            primitives = rows,
            authority = Authority
        });
    }

    /// <summary>Every inspect row carries <c>stable_id</c>: the same <see cref="RoomActions.StableId"/> that
    /// <c>pcb.unions.create</c> (<c>stable_ids</c>) and the topology actions match on. Additive, read-only.</summary>
    internal static JsonObject WithStableId(object row, PCB.IPCB_Primitive value)
    {
        var node = row as JsonObject ?? JsonSerializer.SerializeToNode(row, JsonOptions.Default)!.AsObject();
        node["stable_id"] = RoomActions.StableId(value);
        return node;
    }

    static object Compact(PCB.IPCB_Board board, PCB.IPCB_Primitive value, string kind, string? layer, string? ownedKey)
    {
        var id = RoomActions.StableId(value);
        var row = new JsonObject { ["id"] = id, ["stable_id"] = id, ["kind"] = kind, ["layer"] = layer };
        if (RoomActions.NetName(value) is string net)
            row["net"] = net;
        if (ownedKey is not null)
        {
            row["owned"] = true;
            if (ownedKey.Length > 0)
                row["key"] = ownedKey;
        }
        if (value.GetState_IsKeepout())
            row["keepout"] = true;
        var detail = JsonSerializer.SerializeToNode(RoomActions.PrimitiveDetail(board, value), JsonOptions.Default)?["geometry"] as JsonObject;
        switch (kind)
        {
            case "text":
                row["text"] = detail?["text"]?.DeepClone();
                row["at_nm"] = detail?["at_nm"]?.DeepClone();
                row["height_nm"] = detail?["text_height_nm"]?.DeepClone();
                break;
            case "fill":
                row["at_nm"] = detail?["at_nm"]?.DeepClone();
                row["size_nm"] = new JsonArray(detail?["width_nm"]?.DeepClone(), detail?["height_nm"]?.DeepClone());
                break;
            case "coordinate":
                row["at_nm"] = detail?["at_nm"]?.DeepClone();
                break;
            case "region":
                var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
                row["bbox_nm"] = new JsonArray(NativeUnits.CoordToNanometers(box.X1), NativeUnits.CoordToNanometers(box.Y1), NativeUnits.CoordToNanometers(box.X2), NativeUnits.CoordToNanometers(box.Y2));
                row["region_kind"] = detail?["region_kind"]?.DeepClone();
                break;
        }
        if (kind is "text" or "fill" && detail?["rotation_udeg"] is JsonNode rotation && rotation.GetValue<long>() != 0)
            row["rotation_deg"] = rotation.GetValue<long>() / 1_000_000.0;
        return row;
    }

    // ---------------------------------------------------------------- apply
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, ApplyAction + " params", "path", "expected_sha256", "place", "remove", "dry_run");
        var dryRun = JsonFields.Bool(parameters, "dry_run", false);
        var context = PcbTopologyActions.Open(client, parameters, !dryRun);
        var inputSha = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, inputSha);
        var specs = ParsePlace(parameters);
        var removals = StringList(parameters, "remove") ?? [];
        if (specs.Count == 0 && removals.Length == 0)
            throw new ApiException(400, "PRIMITIVES_REQUEST_EMPTY", "Pass place and/or remove.");
        var free = Free(context.Board);
        var byIndex = free.Where(Owned).GroupBy(value => value.GetState_UnionIndex()).ToDictionary(group => group.Key, group => group.ToArray());
        var ledgerPath = ProviderData.PrimitiveKeyLedger.PathFor(context.Path);
        var ledger = ReadLedger(ledgerPath);
        var changes = new List<JsonObject>();
        var toRemove = new List<PCB.IPCB_Primitive>();
        var toCreate = new List<PlaceSpec>();
        var removedIndexes = new HashSet<int>();
        var removedKeys = new List<string>();
        foreach (var spec in specs)
        {
            byIndex.TryGetValue(spec.Index, out var existing);
            existing ??= [];
            RequireProven(ledger, spec.Index, spec.Key, existing);
            if (existing.Length == 1 && Same(context.Board, existing[0], spec))
            {
                changes.Add(new JsonObject { ["key"] = spec.Key, ["action"] = "unchanged", ["id"] = RoomActions.StableId(existing[0]) });
                continue;
            }
            toRemove.AddRange(existing);
            toCreate.Add(spec);
            changes.Add(new JsonObject { ["key"] = spec.Key, ["action"] = existing.Length == 0 ? "create" : "replace", ["kind"] = spec.Kind, ["layer"] = spec.Layer });
        }
        var placedKeys = specs.Select(spec => spec.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var target in removals)
        {
            if (placedKeys.Contains(target))
                throw new ApiException(400, "PRIMITIVE_PLACE_REMOVE_CONFLICT", target);
            var targetIndex = PcbTopologyActions.OwnershipIndex(Prefix, target);
            var owned = byIndex.GetValueOrDefault(targetIndex) ?? [];
            var byKey = owned.Length > 0 && ProviderData.PrimitiveKeyLedger.Check(ledger, targetIndex, target, owned.Length) == "proven";
            var matches = byKey ? owned : free.Where(value => RoomActions.StableId(value) == target).ToArray();
            // A free-text id may name copper another etch feature owns (teardrops, rooms, keepouts, MCAD); that
            // feature's own apply removes it, never this one.
            var foreign = byKey ? [] : matches.Where(OwnedByOtherEtchFeature).Select(value => value.GetState_UnionIndex()).Distinct().ToArray();
            if (foreign.Length > 0)
                throw new ApiException(409, "PRIMITIVE_OWNED_BY_OTHER_FEATURE", "The object belongs to another etch feature; remove it through that feature.", new { remove = target, union_indexes = foreign });
            if (matches.Length == 0 && owned.Length > 0)
                RequireProven(ledger, targetIndex, target, owned);
            if (matches.Length == 0)
            {
                changes.Add(new JsonObject { ["remove"] = target, ["action"] = "absent" });
                continue;
            }
            if (byKey)
                removedKeys.Add(target);
            removedIndexes.UnionWith(matches.Where(Owned).Select(value => value.GetState_UnionIndex()));
            toRemove.AddRange(matches);
            changes.Add(new JsonObject { ["remove"] = target, ["action"] = "remove", ["count"] = matches.Length });
        }
        var mutating = toRemove.Count > 0 || toCreate.Count > 0;
        if (dryRun || !mutating)
            return new { status = dryRun ? "planned" : "unchanged", path = context.Path, sha256 = inputSha, changes, authority = Authority };
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            var nets = PcbTopologyActions.Nets(context.Board);
            var reanalyzeGeometry = new List<JsonObject>(); // REANALYZE1D H1: the guard reports into the reply
            context.Server.PreProcess();
            try
            {
                foreach (var value in toRemove.Distinct())
                    context.Board.RemovePCBObject(value);
                foreach (var spec in toCreate)
                {
                    var created = RoomActions.CreateGeometry(context.Server, context.Board, spec.Family, UniqueId(spec.Key), spec.Props, nets);
                    if (spec.Keepout && spec.Family == "fill")
                        created.SetState_IsKeepout(true);
                    context.Board.AddPCBObject(created);
                    created.SetState_UnionIndex(spec.Index);
                }
                // Net-bound copper changes connectivity: materialise the connection objects now so the saved file reopens unmodified.
                PcbConnectionLines.ValidateNetsForSave(context.Board, [], reanalyzeGeometry);
            }
            finally { context.Server.PostProcess(); }
            // Same-kind count in memory before save: tells "never added" from "lost on save" in a readback mismatch.
            var preSave = toCreate.Select(spec => spec.Kind).Distinct().ToDictionary(kind => kind, kind => PcbTopologyActions.Objects(context.Board).Count(value => Kind(value) == kind));
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = Free(reopened);
            var afterByIndex = after.Where(Owned).GroupBy(value => value.GetState_UnionIndex()).ToDictionary(group => group.Key, group => group.ToArray());
            var mismatched = new List<object>();
            foreach (var spec in specs)
            {
                var found = afterByIndex.GetValueOrDefault(spec.Index) ?? [];
                if (found.Length != 1 || !Same(reopened, found[0], spec))
                    mismatched.Add(new
                    {
                        key = spec.Key,
                        native_count = found.Length,
                        pre_save_same_kind = preSave.GetValueOrDefault(spec.Kind, -1),
                        same_kind_on_layer = after.Count(value => Kind(value) == spec.Kind && RoomActions.OnLayer(value, RoomActions.ResolveLayer(reopened, spec.Layer))),
                        found = found.Take(2).Select(value => new { layer = RoomActions.LayerName(reopened, value), detail = RoomActions.PrimitiveDetail(reopened, value) }).ToArray(),
                        // Unfiltered walk: same kind anywhere on the board, with the flags the free filter reads.
                        raw = PcbTopologyActions.Objects(reopened).Where(value => Kind(value) == spec.Kind).Take(4).Select(value => new
                        {
                            layer = RoomActions.LayerName(reopened, value),
                            union_index = value.GetState_UnionIndex(),
                            in_component = value.GetState_InComponent(),
                            in_coordinate = value.GetState_InCoordinate(),
                            detail = RoomActions.PrimitiveDetail(reopened, value)
                        }).ToArray()
                    });
                else
                    changes.First(change => (string?)change["key"] == spec.Key)["id"] = RoomActions.StableId(found[0]);
            }
            var removedIds = toRemove.Where(value => value.GetState_UnionIndex() == 0 || !Owned(value)).Select(RoomActions.StableId).ToHashSet();
            var survivors = after.Where(value => removedIds.Contains(RoomActions.StableId(value))).Select(RoomActions.StableId).ToArray();
            foreach (var target in removedKeys)
                if ((afterByIndex.GetValueOrDefault(PcbTopologyActions.OwnershipIndex(Prefix, target)) ?? []).Length > 0)
                    mismatched.Add(new { remove = target, reason = "still present" });
            if (mismatched.Count > 0 || survivors.Length > 0)
                throw new ApiException(422, "PRIMITIVES_READBACK_MISMATCH", "After save/reopen a placed primitive differs or a removed one remains.", new { mismatched, survivors });
            WriteLedger(ledgerPath, ProviderData.PrimitiveKeyLedger.Update(ledger, toCreate.Select(spec => (spec.Index, spec.Key, spec.Kind)), removedIndexes));
            return new
            {
                reanalyze_geometry = PcbConnectionLines.GeometryJson(reanalyzeGeometry),
                warnings = PcbConnectionLines.Warnings(reanalyzeGeometry),
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = inputSha,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                changes,
                authority = Authority
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_PRIMITIVES_APPLY_ROLLED_BACK"); throw; }
    }

    /// <summary>No silent replacement: an owned object at the key's 16-bit ownership index is only touched when the key
    /// ledger names exactly this key.</summary>
    static void RequireProven(Dictionary<int, ProviderData.PrimitiveKeyLedger.Entry> ledger, int index, string key, PCB.IPCB_Primitive[] existing)
    {
        switch (ProviderData.PrimitiveKeyLedger.Check(ledger, index, key, existing.Length))
        {
            case "collision":
                throw new ApiException(409, "PRIMITIVE_KEY_COLLISION", key, new { other_key = ledger[index].Key, ids = existing.Select(RoomActions.StableId).ToArray(), hint = "Another key owns this key's native ownership index; use another key." });
            case "unproven":
                throw new ApiException(409, "PRIMITIVE_KEY_UNPROVEN", key, new { ids = existing.Select(RoomActions.StableId).ToArray(), hint = "An etch-owned primitive holds this key's ownership index but the key ledger does not name this key; remove it by id (pcb.primitives.inspect) or use another key." });
        }
    }

    static Dictionary<int, ProviderData.PrimitiveKeyLedger.Entry> ReadLedger(string path)
    {
        try { return ProviderData.PrimitiveKeyLedger.Parse(File.Exists(path) ? File.ReadAllText(path) : null); }
        catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException or FormatException)
        { throw new ApiException(409, "PRIMITIVE_KEY_LEDGER_INVALID", path, new { error = error.Message }); }
    }

    static void WriteLedger(string path, Dictionary<int, ProviderData.PrimitiveKeyLedger.Entry> ledger)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, ProviderData.PrimitiveKeyLedger.Serialize(ledger));
        File.Move(temp, path, true);
    }

    static bool Same(PCB.IPCB_Board board, PCB.IPCB_Primitive value, PlaceSpec spec)
        => Kind(value) == spec.Kind
           && RoomActions.OnLayer(value, RoomActions.ResolveLayer(board, spec.Layer))
           && string.Equals(RoomActions.NetName(value), JsonFields.String(spec.Props, "net_name"), StringComparison.OrdinalIgnoreCase)
           && value.GetState_IsKeepout() == spec.Keepout
           && RoomActions.GeometryMatches(board, value, spec.Props);

    static List<PlaceSpec> ParsePlace(JsonElement parameters)
    {
        var result = new List<PlaceSpec>();
        if (!parameters.TryGetProperty("place", out var place) || place.ValueKind == JsonValueKind.Null)
            return result;
        if (place.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "FIELD_INVALID", "place must be an array.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var indexes = new Dictionary<int, string>();
        foreach (var item in place.EnumerateArray())
        {
            var key = PcbTopologyActions.Required(item, "key");
            if (!keys.Add(key))
                throw new ApiException(400, "PRIMITIVE_KEY_DUPLICATE", key);
            var kind = PcbTopologyActions.Required(item, "kind");
            var layer = PcbTopologyActions.Required(item, "layer");
            var keepout = JsonFields.Bool(item, "keepout", false);
            var props = new JsonObject { ["layer"] = layer };
            if (JsonFields.String(item, "net") is string net)
                props["net_name"] = net;
            if (JsonFields.Bool(item, "locked", false))
                props["locked"] = true;
            switch (kind)
            {
                case "text":
                    JsonFields.Only(item, "text item", "key", "kind", "layer", "net", "locked", "text", "at_nm", "height_nm", "stroke_nm", "rotation_deg");
                    var height = Integer(item, "height_nm", 1_000_000);
                    props["text"] = PcbTopologyActions.Required(item, "text");
                    props["at_nm"] = PointNode(item, "at_nm");
                    props["text_height_nm"] = height;
                    props["stroke_width_nm"] = Integer(item, "stroke_nm", Math.Max(height / 10, 50_000));
                    props["rotation_udeg"] = Rotation(item);
                    break;
                case "fill":
                    JsonFields.Only(item, "fill item", "key", "kind", "layer", "net", "locked", "keepout", "at_nm", "size_nm", "rotation_deg");
                    var size = PointNode(item, "size_nm");
                    props["at_nm"] = PointNode(item, "at_nm");
                    props["width_nm"] = size[0]!.DeepClone();
                    props["height_nm"] = size[1]!.DeepClone();
                    props["rotation_udeg"] = Rotation(item);
                    break;
                case "region":
                    JsonFields.Only(item, "region item", "key", "kind", "layer", "net", "locked", "keepout", "points_nm", "holes_nm", "name");
                    props["points_nm"] = JsonNode.Parse(item.GetProperty("points_nm").GetRawText());
                    if (item.TryGetProperty("holes_nm", out var holes))
                        props["holes_nm"] = JsonNode.Parse(holes.GetRawText());
                    if (JsonFields.String(item, "name") is string name)
                        props["name"] = name;
                    break;
                case "coordinate":
                    JsonFields.Only(item, "coordinate item", "key", "kind", "layer", "locked", "at_nm", "size_nm", "text_height_nm");
                    props["at_nm"] = PointNode(item, "at_nm");
                    if (item.TryGetProperty("size_nm", out _))
                        props["size_nm"] = Integer(item, "size_nm", 0);
                    if (item.TryGetProperty("text_height_nm", out _))
                        props["text_height_nm"] = Integer(item, "text_height_nm", 0);
                    break;
                default:
                    throw new ApiException(400, "PRIMITIVE_KIND_INVALID", kind, new { allowed = Kinds });
            }
            var index = PcbTopologyActions.OwnershipIndex(Prefix, key);
            if (indexes.TryGetValue(index, out var other))
                throw new ApiException(400, "PRIMITIVE_KEY_COLLISION", key, new { other, hint = "Two keys map to the same native ownership index; rename one." });
            indexes[index] = key;
            var family = kind == "region" && keepout ? "keepout" : kind;
            result.Add(new PlaceSpec(key, kind, family, index, layer, JsonSerializer.SerializeToElement(props), keepout));
        }
        return result;
    }

    // ---------------------------------------------------------------- assembly designators
    internal static object AssemblyApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, AssemblyAction + " params", "path", "expected_sha256", "designators", "layer_top", "layer_bottom", "refit", "dry_run");
        var dryRun = JsonFields.Bool(parameters, "dry_run", false);
        var refit = JsonFields.Bool(parameters, "refit", false);
        var context = PcbTopologyActions.Open(client, parameters, !dryRun);
        var inputSha = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, inputSha);
        var board = context.Board;
        var components = PcbTopologyActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>().ToArray();
        var wanted = StringList(parameters, "designators");
        if (wanted is not null)
        {
            var known = components.Select(Designator).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missing = wanted.Where(name => !known.Contains(name)).ToArray();
            if (missing.Length > 0)
                throw new ApiException(404, "COMPONENT_NOT_FOUND", string.Join(", ", missing.Take(20)), new { missing });
            var set = wanted.ToHashSet(StringComparer.OrdinalIgnoreCase);
            components = components.Where(component => set.Contains(Designator(component))).ToArray();
        }
        var mechanical = MechanicalLayers(board);
        var top = ResolveAssemblyLayer(mechanical, JsonFields.String(parameters, "layer_top"), "mlAssemblyTop");
        var bottom = ResolveAssemblyLayer(mechanical, JsonFields.String(parameters, "layer_bottom"), "mlAssemblyBottom");
        var bottomLayer = AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");
        var work = new List<(PCB.IPCB_Component Component, Mech Layer, bool Bottom, PCB.IPCB_Text? Existing, Fit Fit)>();
        var rows = new List<JsonObject>();
        foreach (var component in components.OrderBy(Designator, StringComparer.OrdinalIgnoreCase))
        {
            var isBottom = PCB.IPCB_PrimitiveHelper.GetState_Layer((PCB.IPCB_Primitive)component) == bottomLayer;
            var layer = (isBottom ? bottom : top) ?? throw new ApiException(409, "ASSEMBLY_LAYER_NOT_FOUND",
                $"No mechanical layer of kind Assembly {(isBottom ? "Bottom" : "Top")}; pass layer_{(isBottom ? "bottom" : "top")}.",
                new { mechanical_layers = mechanical.Where(m => m.Enabled).Select(m => new { name = m.Name, kind = m.Kind }).ToArray() });
            var existing = AssemblyTexts(component, layer).ToArray();
            var fit = FitFor(component, Designator(component));
            var action = existing.Length == 0 ? "create" : refit && !Fits(existing[0], fit) ? "refit" : "unchanged";
            if (existing.Length > 1)
                action = refit ? "refit" : "unchanged";
            rows.Add(new JsonObject { ["designator"] = Designator(component), ["layer"] = layer.Name, ["action"] = action });
            if (action != "unchanged")
                work.Add((component, layer, isBottom, existing.FirstOrDefault(), fit));
        }
        var summary = rows.GroupBy(row => (string)row["action"]!).ToDictionary(group => group.Key, group => group.Count());
        var compactRows = rows.Where(row => (string)row["action"]! != "unchanged").Take(200).ToArray();
        object layers = new { top = top?.Name, bottom = bottom?.Name };
        if (dryRun || work.Count == 0)
            return new { status = dryRun ? "planned" : "unchanged", path = context.Path, sha256 = inputSha, layers, summary, changes = compactRows, authority = AssemblyAuthority };
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            var placed = new List<(PCB.IPCB_Text Text, Fit Fit)>();
            context.Server.PreProcess();
            try
            {
                foreach (var (component, layer, isBottom, existing, fit) in work)
                {
                    foreach (var extra in AssemblyTexts(component, layer).Skip(existing is null ? 0 : 1).ToArray())
                    {
                        PCB.IPCB_GroupHelper.RemovePCBObject((PCB.IPCB_Group)component, extra);
                        board.RemovePCBObject(extra);
                    }
                    var text = existing;
                    if (text is null)
                    {
                        text = (PCB.IPCB_Text)(PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(context.Server, AltiumEnum.Value<PCB.TObjectId>("eTextObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default"))
                            ?? throw new ApiException(422, "ASSEMBLY_TEXT_CREATE_FAILED", Designator(component)));
                        PCB.IPCB_PrimitiveHelper.SetState_V7Layer(text, layer.Id);
                        text.SetState_UnderlyingString(DesignatorString);
                        PCB.IPCB_GroupHelper.AddPCBObject((PCB.IPCB_Group)component, text);
                        board.AddPCBObject(text);
                    }
                    else
                        ((PCB.IPCB_Primitive)text).BeginModify();
                    Place(text, fit, isBottom);
                    if (existing is not null)
                        ((PCB.IPCB_Primitive)text).EndModify();
                    placed.Add((text, fit));
                }
            }
            finally { context.Server.PostProcess(); }
            var centring = placed.Select(item => Centre(item.Text, item.Fit)).GroupBy(passes => passes).ToDictionary(group => group.Key.ToString(), group => group.Count());
            // Save/reopen destroys every object of the old board: read the names now, never touch `component` after it.
            var names = work.Select(item => Designator(item.Component)).ToArray();
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var byName = PcbTopologyActions.Objects(reopened).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>()
                .GroupBy(Designator, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var reopenedLayers = MechanicalLayers(reopened);
            var mismatched = new List<object>();
            foreach (var ((_, layer, _, _, fit), name) in work.Zip(names))
            {
                var again = byName.GetValueOrDefault(name);
                var mech = reopenedLayers.FirstOrDefault(m => m.Name == layer.Name);
                var texts = again is null || mech is null ? [] : AssemblyTexts(again, mech).ToArray();
                if (texts.Length != 1 || !Fits(texts[0], fit))
                    mismatched.Add(new
                    {
                        designator = name,
                        native_count = texts.Length,
                        expected = new { center_nm = new[] { fit.CenterX, fit.CenterY }, height_nm = fit.HeightNm, rotation = fit.Rotation },
                        actual = texts.Take(2).Select(Measured).ToArray()
                    });
            }
            if (mismatched.Count > 0)
                throw new ApiException(422, "ASSEMBLY_DESIGNATORS_READBACK_MISMATCH", "After save/reopen an assembly designator is missing, doubled or off-centre.", new { mismatched = mismatched.Take(20).ToArray(), count = mismatched.Count });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = inputSha,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                layers,
                summary,
                changes = compactRows,
                centring_passes = centring,
                authority = AssemblyAuthority
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_ASSEMBLY_DESIGNATORS_ROLLED_BACK"); throw; }
    }

    internal sealed record Mech(PCB.V7_LayerBase Id, string Name, string Kind, bool Enabled);
    internal readonly record struct Fit(long CenterX, long CenterY, long HeightNm, long StrokeNm, double Rotation);

    internal static Mech[] MechanicalLayers(PCB.IPCB_Board board)
    {
        var rows = new List<Mech>();
        var iterator = PCB.IPCB_BoardHelper.MechanicalLayerIterator(board);
        for (var ok = iterator.First(); ok; ok = iterator.Next())
        {
            var layer = PCB.IPCB_LayerObjectIteratorHelper.LayerObject(iterator);
            // MechanicalLayerIterator yields mechanical layers only; a COM type test would always succeed.
            if (layer is null)
                continue;
            var mechanical = (PCB.IPCB_MechanicalLayer)layer;
            rows.Add(new Mech(PCB.IPCB_LayerObjectHelper.V7_LayerID(layer), layer.GetState_LayerName() ?? "", AltiumEnum.NameOf(PCB.IPCB_MechanicalLayerHelper.GetState_Kind(mechanical)) ?? "", mechanical.GetState_MechLayerEnabled()));
        }
        return [.. rows];
    }

    internal static Mech? FindMechanicalLayer(PCB.IPCB_Board board, string requested)
    {
        var layers = MechanicalLayers(board);
        foreach (var layer in layers)
            if (layer.Name.Equals(requested, StringComparison.OrdinalIgnoreCase))
                return layer;
        foreach (var layer in layers)
            if (RenderLayerResolver.SameLayerName(requested, layer.Name))
                return layer;
        return null;
    }

    static Mech? ResolveAssemblyLayer(Mech[] layers, string? requested, string kind)
    {
        if (requested is not null)
            return layers.Where(layer => layer.Name.Equals(requested, StringComparison.OrdinalIgnoreCase)).Cast<Mech?>().FirstOrDefault()
                ?? layers.Where(layer => RenderLayerResolver.SameLayerName(requested, layer.Name)).Cast<Mech?>().FirstOrDefault()
                ?? throw new ApiException(409, "TARGET_LAYER_NOT_FOUND", requested, new { mechanical_layers = layers.Where(m => m.Enabled).Select(m => new { name = m.Name, kind = m.Kind }).ToArray() });
        var matches = layers.Where(layer => layer.Kind == kind && layer.Enabled).ToArray();
        return matches.Length switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new ApiException(409, "ASSEMBLY_LAYER_AMBIGUOUS", kind, new { layers = matches.Select(m => m.Name).ToArray() })
        };
    }

    static IEnumerable<PCB.IPCB_Text> AssemblyTexts(PCB.IPCB_Component component, Mech layer)
    {
        var target = layer.Id.ID;
        foreach (var child in Children(component))
            if (child.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eTextObject")
                && PCB.IPCB_PrimitiveHelper.GetState_V7Layer(child).ID == target
                && string.Equals(((PCB.IPCB_Text)child).GetState_UnderlyingString(), DesignatorString, StringComparison.OrdinalIgnoreCase))
                yield return (PCB.IPCB_Text)child;
    }

    static List<PCB.IPCB_Primitive> Children(PCB.IPCB_Component component)
    {
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "COMPONENT_ITERATOR_UNAVAILABLE", Designator(component));
        var rows = new List<PCB.IPCB_Primitive>();
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                rows.Add(value);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return rows;
    }

    /// <summary>Text size and centre from the component's body extent (every child but text strings), the string along
    /// the longer side, height = min(half the short side, what fits the long side for the designator), 0.2-1.0 mm.</summary>
    static Fit FitFor(PCB.IPCB_Component component, string designator)
    {
        long x1 = long.MaxValue, y1 = long.MaxValue, x2 = long.MinValue, y2 = long.MinValue;
        foreach (var child in Children(component))
        {
            if (child.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eTextObject"))
                continue;
            var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(child);
            x1 = Math.Min(x1, box.X1); y1 = Math.Min(y1, box.Y1); x2 = Math.Max(x2, box.X2); y2 = Math.Max(y2, box.Y2);
        }
        if (x1 > x2)
        {
            var anchor = (PCB.IPCB_Group)component;
            x1 = x2 = anchor.GetState_XLocation();
            y1 = y2 = anchor.GetState_YLocation();
        }
        var widthNm = NativeUnits.CoordToNanometers((int)(x2 - x1));
        var heightNm = NativeUnits.CoordToNanometers((int)(y2 - y1));
        var vertical = heightNm > widthNm;
        var longSide = Math.Max(widthNm, heightNm);
        var shortSide = Math.Min(widthNm, heightNm);
        var text = ProviderData.AssemblyDesignatorFit.Height(longSide, shortSide, designator.Length);
        return new Fit(NativeUnits.CoordToNanometers((int)(x1 + (x2 - x1) / 2)), NativeUnits.CoordToNanometers((int)(y1 + (y2 - y1) / 2)), text, ProviderData.AssemblyDesignatorFit.Stroke(text), vertical ? 90 : 0);
    }

    static void Place(PCB.IPCB_Text text, Fit fit, bool bottom)
    {
        var rect = (PCB.IPCB_RectangularPrimitive)text;
        text.SetState_Size(NativeUnits.NanometersToCoord(fit.HeightNm));
        text.SetState_Width(NativeUnits.NanometersToCoord(fit.StrokeNm));
        text.SetState_Mirror(bottom);
        rect.SetState_Rotation(fit.Rotation);
        rect.SetState_XLocation(NativeUnits.NanometersToCoord(fit.CenterX));
        rect.SetState_YLocation(NativeUnits.NanometersToCoord(fit.CenterY));
        // No centring here: the bounding box is stale right after the setters (measured 12-08: the shift doubled the position).
    }

    // Centre the drawn string (the designator, not ".Designator") on the body after PostProcess, when the box is fresh.
    // Returns the number of passes used (0 = already centred); stops after 3 passes and leaves the mismatch to readback.
    static int Centre(PCB.IPCB_Text text, Fit fit)
    {
        var rect = (PCB.IPCB_RectangularPrimitive)text;
        for (var pass = 0; pass < 3; pass++)
        {
            if (Fits(text, fit))
                return pass;
            var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(text);
            var dx = NativeUnits.NanometersToCoord(fit.CenterX) - (box.X1 + (box.X2 - box.X1) / 2);
            var dy = NativeUnits.NanometersToCoord(fit.CenterY) - (box.Y1 + (box.Y2 - box.Y1) / 2);
            ((PCB.IPCB_Primitive)text).BeginModify();
            rect.SetState_XLocation(rect.GetState_XLocation() + dx);
            rect.SetState_YLocation(rect.GetState_YLocation() + dy);
            ((PCB.IPCB_Primitive)text).EndModify();
            ((PCB.IPCB_Primitive)text).GraphicallyInvalidate();
        }
        return Fits(text, fit) ? 3 : -1;
    }

    static object Measured(PCB.IPCB_Text text)
    {
        var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(text);
        var rect = (PCB.IPCB_RectangularPrimitive)text;
        return new
        {
            center_nm = new[] { NativeUnits.CoordToNanometers(box.X1 + (box.X2 - box.X1) / 2), NativeUnits.CoordToNanometers(box.Y1 + (box.Y2 - box.Y1) / 2) },
            box_nm = new[] { NativeUnits.CoordToNanometers(box.X1), NativeUnits.CoordToNanometers(box.Y1), NativeUnits.CoordToNanometers(box.X2), NativeUnits.CoordToNanometers(box.Y2) },
            at_nm = new[] { NativeUnits.CoordToNanometers(rect.GetState_XLocation()), NativeUnits.CoordToNanometers(rect.GetState_YLocation()) },
            height_nm = NativeUnits.CoordToNanometers(text.GetState_Size()),
            rotation = rect.GetState_Rotation(),
            shown = text.GetState_ConvertedString()
        };
    }

    static bool Fits(PCB.IPCB_Text text, Fit fit)
    {
        var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(text);
        var cx = NativeUnits.CoordToNanometers(box.X1 + (box.X2 - box.X1) / 2);
        var cy = NativeUnits.CoordToNanometers(box.Y1 + (box.Y2 - box.Y1) / 2);
        var rotation = ((PCB.IPCB_RectangularPrimitive)text).GetState_Rotation();
        return ProviderData.AssemblyDesignatorFit.Matches(fit.CenterX, fit.CenterY, fit.HeightNm, fit.Rotation, cx, cy, NativeUnits.CoordToNanometers(text.GetState_Size()), rotation);
    }

    // ---------------------------------------------------------------- shared
    static IEnumerable<PCB.IPCB_Primitive> FreeCandidates(PCB.IPCB_Board board) => PcbTopologyActions.Objects(board).Where(value => Kind(value) is not null
        && !value.GetState_InComponent() && !value.GetState_InPolygon() && !value.GetState_InDimension()
        // A coordinate is itself a group: only its child track/text report InCoordinate, so the filter must not drop the group.
        && (Kind(value) == "coordinate" || !value.GetState_InCoordinate()));
    /// <summary>reference_probe options: opt-in bool, needs kinds to include "dimension"; probe_indices (default -1..3, at most 8
    /// ints in -1..15) and probe_tolerance_nm (default 10000, 0..1000000) only with reference_probe.</summary>
    internal static (int[] Indices, long ToleranceNm)? ProbeOptions(JsonElement parameters, IReadOnlyCollection<string> kinds)
    {
        var enabled = JsonFields.Bool(parameters, "reference_probe", false);
        var hasIndices = parameters.TryGetProperty("probe_indices", out var rawIndices);
        var hasTolerance = parameters.TryGetProperty("probe_tolerance_nm", out var rawTolerance);
        if (!enabled)
            return hasIndices || hasTolerance ? throw new ApiException(400, "REFERENCE_PROBE_OPTION_WITHOUT_PROBE", "probe_indices/probe_tolerance_nm need reference_probe=true.") : null;
        if (!kinds.Contains("dimension"))
            throw new ApiException(400, "REFERENCE_PROBE_NEEDS_DIMENSION_KIND", "reference_probe needs kinds to include \"dimension\".");
        int[] indices = PcbDimensionState.DefaultProbeIndices;
        if (hasIndices)
        {
            if (rawIndices.ValueKind != JsonValueKind.Array || rawIndices.GetArrayLength() is 0 or > 8
                || rawIndices.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var k) || k < -1 || k > 15))
                throw new ApiException(400, "REFERENCE_PROBE_INDICES_INVALID", "probe_indices must be 1..8 integers in -1..15.");
            indices = [.. rawIndices.EnumerateArray().Select(item => item.GetInt32()).Distinct()];
        }
        long tolerance = 10_000;
        if (hasTolerance && (rawTolerance.ValueKind != JsonValueKind.Number || !rawTolerance.TryGetInt64(out tolerance) || tolerance < 0 || tolerance > 1_000_000))
            throw new ApiException(400, "REFERENCE_PROBE_TOLERANCE_INVALID", "probe_tolerance_nm must be an integer in 0..1000000.");
        return (indices, tolerance);
    }

    /// <summary>Arcs, tracks, pads and vias (free or footprint-owned) with their native bounding rectangle, read once per inspect.</summary>
    static List<(PCB.IPCB_Primitive, string, int, int, int, int)> ProbeCandidates(PCB.IPCB_Board board)
    {
        var result = new List<(PCB.IPCB_Primitive, string, int, int, int, int)>();
        foreach (var value in PcbTopologyActions.Objects(board))
        {
            var family = AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) ?? "";
            if (!PcbDimensionState.ProbeFamilies.Contains(family))
                continue;
            var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
            result.Add((value, family[1..^6].ToLowerInvariant(), Math.Min(box.X1, box.X2), Math.Min(box.Y1, box.Y2), Math.Max(box.X1, box.X2), Math.Max(box.Y1, box.Y2)));
        }
        return result;
    }

    static PCB.IPCB_Primitive[] Free(PCB.IPCB_Board board) => [.. FreeCandidates(board)];
    static string? Kind(PCB.IPCB_Primitive value) => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) switch
    {
        "eTextObject" => "text",
        "eFillObject" => "fill",
        "eRegionObject" => "region",
        "eCoordinateObject" => "coordinate",
        _ => null
    };
    static bool Owned(PCB.IPCB_Primitive value) => PcbTopologyActions.IsOwnedBy(value, Prefix);
    /// <summary>The union index lies in an etch ownership band (topology, room, keepout or MCAD tag: bits 29/30) and is
    /// not this action's own namespace (current or legacy).</summary>
    internal static bool OwnedByOtherEtchFeature(PCB.IPCB_Primitive value) => OtherEtchBand(value.GetState_UnionIndex());
    internal static bool OtherEtchBand(int index)
    {
        var space = index & unchecked((int)0x7FFF0000);
        return (index & (EtchOwnership.TopologyBand | EtchOwnership.RoomBand)) != 0
            && space != PcbTopologyActions.OwnershipNamespace(Prefix) && space != PcbTopologyActions.LegacyOwnershipNamespace(Prefix);
    }
    static string Designator(PCB.IPCB_Component component) => PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";
    static string UniqueId(string key)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("pcb-primitive:" + key));
        return new string(bytes.Take(8).Select(b => (char)('A' + b % 26)).ToArray());
    }
    static string[]? StringList(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString())))
            throw new ApiException(400, "FIELD_INVALID", name + " must be an array of non-empty strings.");
        return value.EnumerateArray().Select(item => item.GetString()!).ToArray();
    }
    static JsonArray PointNode(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2 || value.EnumerateArray().Any(v => !v.TryGetInt64(out _)))
            throw new ApiException(400, "FIELD_INVALID", name + " must be [x, y] integers (nm).");
        return new JsonArray(value[0].GetInt64(), value[1].GetInt64());
    }
    static long Integer(JsonElement item, string name, long fallback)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return fallback;
        return value.TryGetInt64(out var number) && number > 0 ? number : throw new ApiException(400, "FIELD_INVALID", name + " must be a positive integer (nm).");
    }
    static long Rotation(JsonElement item)
    {
        if (!item.TryGetProperty("rotation_deg", out var value) || value.ValueKind == JsonValueKind.Null)
            return 0;
        return value.TryGetDouble(out var degrees) ? (long)Math.Round(degrees * 1_000_000) : throw new ApiException(400, "FIELD_INVALID", "rotation_deg must be a number.");
    }
}
