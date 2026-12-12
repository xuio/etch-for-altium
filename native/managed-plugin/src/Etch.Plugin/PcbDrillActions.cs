using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>Native drill-pair and backdrill desired state with save/reopen proof.</summary>
internal static class PcbDrillActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.drill_pairs.inspect params", "path", "artifact_path");
        var context = Open(client, parameters, false);
        var pairs = Read(context.Board);
        return InspectionArtifacts.Complete(parameters, new
        {
            path = context.Path,
            sha256 = Hash(context.Path),
            count = pairs.Length,
            pairs,
            authority = "AD26 typed IPCB_Board/IPCB_DrillLayerPair plus native pair type, inversion and substack readback"
        });
    }

    internal static object DraftsmanTopology(IClient client, string path)
    {
        var context = Open(client, JsonSerializer.SerializeToElement(new
        {
            path
        }, JsonOptions.Default), false);
        var pairs = Read(context.Board);
        return new
        {
            source_pcb_path = context.Path,
            source_pcb_sha256 = "sha256:" + Hash(context.Path),
            pair_count = pairs.Length,
            pairs = pairs.Select(value => new { index = value.Index, start_layer = value.StartLayer, start_layer_id = value.StartLayerId, start_layer_address = value.StartLayerAddress, stop_layer = value.StopLayer, stop_layer_id = value.StopLayerId, stop_layer_address = value.StopLayerAddress, kind = value.Kind, is_backdrill = value.IsBackdrill, plot_drill_drawing = value.PlotDrillDrawing, plot_drill_guide = value.PlotDrillGuide, inverted = value.Inverted, substack_ids = value.SubstackIds }).ToArray(),
            authority = "typed native drill-pair topology correlated to stable PcbDoc layer-stack identities"
        };
    }

    internal sealed record DraftsmanPair(string StartLayer, string StopLayer, string Kind, bool Inverted, string[] SubstackIds);
    internal static DraftsmanPair ResolveDraftsmanPair(IClient client, string path, JsonElement spec)
    {
        JsonFields.Only(spec, "Draftsman drill layer-pair selection", "kind", "start_layer_address", "stop_layer_address", "inverted", "substack_ids");
        var kind = Required(spec, "kind");
        var start = Required(spec, "start_layer_address");
        var stop = Required(spec, "stop_layer_address");
        var inverted = JsonFields.Bool(spec, "inverted", false);
        var substacks = Strings(spec, "substack_ids").Order(StringComparer.Ordinal).ToArray();
        var context = Open(client, JsonSerializer.SerializeToElement(new
        {
            path
        }, JsonOptions.Default), false);
        var matches = Read(context.Board).Where(value => value.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase) && value.StartLayerAddress == start && value.StopLayerAddress == stop && value.Inverted == inverted && value.SubstackIds.Order(StringComparer.Ordinal).SequenceEqual(substacks, StringComparer.Ordinal)).ToArray();
        if (matches.Length != 1)
            throw new ApiException(422, "DRAFTSMAN_DRILL_PAIR_UNRESOLVED", "Stable Draftsman layer-pair selection did not resolve bijectively against the source PCB.", new
            {
                source_pcb_path = path,
                kind,
                start_layer_address = start,
                stop_layer_address = stop,
                inverted,
                substack_ids = substacks,
                native_match_count = matches.Length
            });
        var pair = matches[0];
        return new(pair.StartLayer, pair.StopLayer, pair.Kind, pair.Inverted, pair.SubstackIds);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.drill_pairs.apply params", "path", "expected_sha256", "mode", "allow_replace", "pairs");
        var context = Open(client, parameters, true);
        GuardHash(context.Path, Required(parameters, "expected_sha256"));
        var mode = (JsonFields.String(parameters, "mode") ?? "merge").ToLowerInvariant();
        if (mode is not ("merge" or "replace"))
            throw new ApiException(400, "DRILL_PAIR_MODE_INVALID", mode);
        if (mode == "replace" && !JsonFields.Bool(parameters, "allow_replace", false))
            throw new ApiException(409, "DRILL_PAIR_REPLACE_NOT_ALLOWED", "replace requires allow_replace=true.");
        var specs = Array(parameters, "pairs");
        var requestedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in specs)
        {
            ValidateSpec(spec);
            if (!requestedKeys.Add(Key(spec, context.Board)))
                throw new ApiException(400, "DUPLICATE_DRILL_PAIR", Key(spec));
        }
        var initialPlatformKeys = Pairs(context.Board).Where(pair => PlatformRequired(context.Board, pair)).Select(Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (mode == "replace")
        {
            // AD26 re-creates the pair of every used via span on save: dropping one can never persist, so refuse before the backup.
            var inUse = Etch.ProviderData.DrillPairRemovalCore.UsedRemovals(
                Read(context.Board).Zip(Pairs(context.Board), (detail, pair) => new Etch.ProviderData.DrillPairRemovalCore.Pair(detail.StartLayer, detail.StopLayer, detail.Kind, PlatformRequired(context.Board, pair))),
                specs.Select(spec => (RoomActions.StackLayerName(context.Board, Required(spec, "start_layer")), RoomActions.StackLayerName(context.Board, Required(spec, "stop_layer")), Required(spec, "kind"))),
                PcbHoleActions.UsedSpanCounts(context.Board));
            if (inUse.Length > 0)
                throw new ApiException(409, "DRILL_PAIR_IN_USE", "replace would drop drill pairs that vias still use; AD26 re-creates them on save. Keep them in pairs or move the vias first (pcb.via_types.apply assign).", new
                {
                    pairs = inUse.Select(item => new { start_layer = item.StartLayer, stop_layer = item.StopLayer, kind = item.Kind, via_count = item.ViaCount }).ToArray()
                });
        }
        var backup = Backup(context.Path);
        var changes = new List<object>();
        try
        {
            context.Server.PreProcess();
            try
            {
                if (mode == "replace")
                {
                    var board2 = (PCBInterfaces.IPCB_Board2)(object)context.Board;
                    var manager = Manager(context.Board);
                    var existing = Pairs(context.Board);
                    for (var index = existing.Length - 1; index >= 0; index--)
                    {
                        var old = (RT_PCB.IPCB_DrillLayerPair)(object)existing[index];
                        if (PlatformRequired(context.Board, existing[index]))
                        {
                            changes.Add(new
                            {
                                op = "preserve-platform",
                                index,
                                key = Key(existing[index])
                            });
                            continue;
                        }
                        changes.Add(new
                        {
                            op = "delete",
                            index,
                            start_layer = LayerName(old.GetState_StartLayer()),
                            stop_layer = LayerName(old.GetState_StopLayer()),
                            kind = Kind(old.GetState_DrillLayerPairType())
                        });
                        manager.Delete(index);
                        board2.DestroyDrillLayerPair(old);
                    }
                }
                foreach (var spec in specs)
                {
                    var key = Key(spec, context.Board);
                    var matches = Pairs(context.Board).Where(pair => Key(pair).Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length > 1)
                        throw new ApiException(409, "DRILL_PAIR_AMBIGUOUS", key);
                    var pair = matches.SingleOrDefault();
                    if (pair is null)
                    {
                        var created = Create(context.Board, spec);
                        Configure(created, spec);
                        Manager(context.Board).Add(created);
                        changes.Add(new
                        {
                            op = "create",
                            key
                        });
                    }
                    else if (Matches(pair, spec))
                    {
                        changes.Add(new
                        {
                            op = "noop",
                            key
                        });
                    }
                    else
                    {
                        Configure(pair, spec);
                        changes.Add(new
                        {
                            op = "update",
                            key
                        });
                    }
                }
            }
            finally { context.Server.PostProcess(); }
            SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var actual = Read(reopened);
            var differences = new List<object>();
            foreach (var spec in specs)
            {
                var key = Key(spec, reopened);
                var matches = Pairs(reopened).Where(pair => Key(pair).Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1 || !Matches(matches[0], spec))
                    differences.Add(new
                    {
                        code = "drill-pair-readback-mismatch",
                        key,
                        native_count = matches.Length
                    });
            }
            var expectedCount = specs.Length + (mode == "replace" ? initialPlatformKeys.Except(requestedKeys, StringComparer.OrdinalIgnoreCase).Count() : 0);
            if (mode == "replace" && actual.Length != expectedCount)
                differences.Add(new
                {
                    code = "drill-pair-count-mismatch",
                    expected = expectedCount,
                    actual = actual.Length
                });
            if (differences.Count > 0)
                throw new ApiException(422, "DRILL_PAIR_READBACK_MISMATCH", "Drill-pair state did not survive safe-save/close/reopen.", new
                {
                    differences,
                    actual
                });
            return new
            {
                status = "applied",
                path = context.Path,
                mode,
                backup,
                output_sha256 = Hash(context.Path),
                changes,
                count = actual.Length,
                pairs = actual,
                authority = "AD26 typed AddLayerPair/IPCB_DrillLayerPair plus native manager delete, exact safe-save/close/reopen postconditions"
            };
        }
        catch (Exception error) { Rollback(client, context.Path, backup, error); throw; }
    }

    private sealed record Context(string Path, IServerDocument Document, PCB.IPCB_ServerInterface Server, PCB.IPCB_Board Board);
    internal sealed record Detail(int Index, string StartLayer, int StartLayerId, string StartLayerAddress, string StopLayer, int StopLayerId, string StopLayerAddress, string Kind, bool IsBackdrill, bool PlotDrillDrawing, bool PlotDrillGuide, bool Inverted, string[] SubstackIds);
    private static Context Open(IClient client, JsonElement parameters, bool mutation)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        if (mutation) DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        if (mutation && document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        return new(path, document, server, board);
    }
    internal static PCB.IPCB_DrillLayerPair[] Pairs(PCB.IPCB_Board board) => Enumerable.Range(0, board.GetState_DrillLayerPairsCount()).Select(index => PCB.IPCB_BoardHelper.GetState_LayerPair(board, index)).Where(value => value is not null).ToArray()!;
    internal static RT_PCB.IPCB_DrillLayerPairManager Manager(PCB.IPCB_Board board) => ((RT_PCB.IPCB_BoardEx2)(object)board).GetState_DrillLayerPairManager() ?? throw new ApiException(422, "DRILL_PAIR_MANAGER_UNAVAILABLE", "");
    /// <summary>The drill pairs in exactly the shape pcb.drill_pairs.apply takes.</summary>
    internal static object[] Specs(PCB.IPCB_Board board) => Read(board).Select(pair => (object)new
    {
        start_layer = pair.StartLayer,
        stop_layer = pair.StopLayer,
        kind = pair.Kind,
        inverted = pair.Inverted,
        substack_ids = pair.SubstackIds
    }).ToArray();
    internal static Detail[] Read(PCB.IPCB_Board board) => Pairs(board).Select((pair, index) => { var raw = (RT_PCB.IPCB_DrillLayerPair)(object)pair; var start = raw.GetState_StartLayer(); var stop = raw.GetState_StopLayer(); var startId = LayerId(start); var stopId = LayerId(stop); return new Detail(index, LayerName(start), startId, LayerAddress(startId), LayerName(stop), stopId, LayerAddress(stopId), Kind(raw.GetState_DrillLayerPairType()), raw.GetState_IsBackdrill(), raw.GetState_PlotDrillDrawing(), raw.GetState_PlotDrillGuide(), raw.GetState_Inverted(), Enumerable.Range(0, raw.Stacks_Count()).Select(raw.Stacks_Item).Order(StringComparer.Ordinal).ToArray()); }).ToArray();
    internal static RT_PCB.IPCB_DrillLayerPair Create(PCB.IPCB_Board board, JsonElement spec)
    {
        var start = Layer(board, Required(spec, "start_layer"));
        var stop = Layer(board, Required(spec, "stop_layer"));
        return ((PCBInterfaces.IPCB_Board2)(object)board).CreateDrillLayerPair(RawLayer(start), RawLayer(stop)) ?? throw new ApiException(422, "DRILL_PAIR_CREATE_FAILED", Key(spec));
    }
    private static void Configure(PCB.IPCB_DrillLayerPair pair, JsonElement spec) => Configure((RT_PCB.IPCB_DrillLayerPair)(object)pair, spec);
    internal static void Configure(RT_PCB.IPCB_DrillLayerPair raw, JsonElement spec)
    {
        raw.SetState_DrillLayerPairType(Type(Required(spec, "kind")));
        raw.SetState_IsBackdrill(Required(spec, "kind").Equals("backdrill", StringComparison.OrdinalIgnoreCase));
        raw.SetState_Inverted(JsonFields.Bool(spec, "inverted", false));
        raw.Stacks_Clear();
        foreach (var id in Strings(spec, "substack_ids"))
            raw.Stacks_Add(id);
        raw.OrderLayers();
    }
    private static bool Matches(PCB.IPCB_DrillLayerPair pair, JsonElement spec)
    {
        var raw = (RT_PCB.IPCB_DrillLayerPair)(object)pair;
        return Kind(raw.GetState_DrillLayerPairType()).Equals(Required(spec, "kind"), StringComparison.OrdinalIgnoreCase) && raw.GetState_IsBackdrill() == Required(spec, "kind").Equals("backdrill", StringComparison.OrdinalIgnoreCase) && raw.GetState_Inverted() == JsonFields.Bool(spec, "inverted", false) && Enumerable.Range(0, raw.Stacks_Count()).Select(raw.Stacks_Item).Order(StringComparer.Ordinal).SequenceEqual(Strings(spec, "substack_ids").Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }
    private static string Key(PCB.IPCB_DrillLayerPair pair)
    {
        var raw = (RT_PCB.IPCB_DrillLayerPair)(object)pair;
        return $"{LayerName(raw.GetState_StartLayer())}|{LayerName(raw.GetState_StopLayer())}|{Kind(raw.GetState_DrillLayerPairType())}|{string.Join(",", Enumerable.Range(0, raw.Stacks_Count()).Select(raw.Stacks_Item).Order(StringComparer.Ordinal))}";
    }
    private static string Key(JsonElement spec) => $"{Required(spec, "start_layer")}|{Required(spec, "stop_layer")}|{Required(spec, "kind").ToLowerInvariant()}|{string.Join(",", Strings(spec, "substack_ids").Order(StringComparer.Ordinal))}";
    /// <summary>The board's spec key: layer names resolved through the stack (board name, then V6 name by layer id), so
    /// "Top Layer" on a user-renamed stack keys like the board's own top-layer name.</summary>
    private static string Key(JsonElement spec, PCB.IPCB_Board board) => $"{RoomActions.StackLayerName(board, Required(spec, "start_layer"))}|{RoomActions.StackLayerName(board, Required(spec, "stop_layer"))}|{Key(spec).Split('|', 3)[2]}";
    /// <summary>The platform top-to-bottom pair, found by layer id (the board may rename its outer layers).</summary>
    private static bool PlatformRequired(PCB.IPCB_Board board, PCB.IPCB_DrillLayerPair pair)
    {
        var raw = (RT_PCB.IPCB_DrillLayerPair)(object)pair;
        return raw.GetState_DrillLayerPairType() == AltiumEnum.Value<RT_PCB.TDrillLayerPairType>("Regular") && LayerName(raw.GetState_StartLayer()).Equals(RoomActions.StackLayerName(board, "Top Layer"), StringComparison.OrdinalIgnoreCase) && LayerName(raw.GetState_StopLayer()).Equals(RoomActions.StackLayerName(board, "Bottom Layer"), StringComparison.OrdinalIgnoreCase);
    }
    private static void ValidateSpec(JsonElement spec)
    {
        JsonFields.Only(spec, "drill pair", "start_layer", "stop_layer", "kind", "inverted", "substack_ids");
        _ = Type(Required(spec, "kind"));
        if (Required(spec, "start_layer").Equals(Required(spec, "stop_layer"), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "DRILL_PAIR_LAYER_SPAN_INVALID", Key(spec));
        if (Strings(spec, "substack_ids").Length == 0)
            throw new ApiException(400, "DRILL_PAIR_SUBSTACK_REQUIRED", "Every durable AD26 drill pair must belong to at least one native layer-stack substack: pass substack_ids (pcb.drill_pairs.inspect lists the ids the existing pairs use).", new { pair = Key(spec), required = "substack_ids" });
    }
    private static RT_PCB.TDrillLayerPairType Type(string value) => value.ToLowerInvariant() switch { "regular" => AltiumEnum.Value<RT_PCB.TDrillLayerPairType>("Regular"), "microvia" => AltiumEnum.Value<RT_PCB.TDrillLayerPairType>("MicroViaDrill"), "backdrill" => AltiumEnum.Value<RT_PCB.TDrillLayerPairType>("Backdrill"), "counterhole" => AltiumEnum.Value<RT_PCB.TDrillLayerPairType>("CounterHole"), _ => throw new ApiException(400, "DRILL_PAIR_KIND_INVALID", value) };
    private static string Kind(RT_PCB.TDrillLayerPairType value) => AltiumEnum.NameOf(value) switch { "Regular" => "regular", "MicroViaDrill" => "microvia", "Backdrill" => "backdrill", "CounterHole" => "counterhole", _ => $"unknown-{(int)value}" };
    internal static PCB.V7_LayerBase Layer(PCB.IPCB_Board board, string requested) => RoomActions.StackLayer(board, requested).Layer;
    private static Basic.TV7_Layer RawLayer(PCB.V7_LayerBase value) => new() { ID = unchecked((uint)(int)value.GetID()) };
    private static string LayerName(RT_PCB.IPCB_LayerObject? value) => value?.GetState_LayerName() ?? "";
    private static int LayerId(RT_PCB.IPCB_LayerObject? value) => value is PCB.IPCB_LayerObject layer ? unchecked((int)PCB.IPCB_LayerObjectHelper.V7_LayerID(layer).GetID()) : -1;
    private static string LayerAddress(int id) => id < 0 ? "pcb/layer-stack/physical/layer/unresolved" : "pcb/layer-stack/physical/layer/" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static JsonElement[] Array(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "ARRAY_REQUIRED", name);
        return value.EnumerateArray().Select(item => item.Clone()).ToArray();
    }
    private static string[] Strings(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value))
            return [];
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "ARRAY_REQUIRED", name);
        return value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "STRING_REQUIRED", name)).ToArray();
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void GuardHash(string path, string expected)
    {
        var actual = Hash(path);
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual
            });
    }
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static void SaveReopen(IClient client, Context context)
    {
        context.Document.SetModified(true);
        PcbPreSave.Clear(context.Document);
        { context.Document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        Close(client, context.Path);
        if (IClientHelper.OpenDocument(client, "PCB", context.Path) is null)
            throw new ApiException(422, "PCBDOC_REOPEN_FAILED", context.Path);
    }
    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }
    private static void Rollback(IClient client, string path, string backup, Exception error)
    {
        try
        {
            Close(client, path);
            File.Copy(backup, path, true);
        }
        catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Drill-pair rollback failed.", new { error = error.ToString(), rollback = rollback.ToString(), backup }); }
        throw new ApiException(422, "DRILL_PAIR_APPLY_ROLLED_BACK", "Drill-pair mutation failed; original restored.", new
        {
            error = error.ToString(),
            native_code = (error as ApiException)?.Code,
            native_details = (error as ApiException)?.Details,
            backup
        });
    }
}
