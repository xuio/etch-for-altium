using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>Exact, inspect-only navigation from a portable native sync difference to live SCH/PCB objects.</summary>
internal static class CrossProbeActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.cross_probe.inspect params", "project_path", "pcb_path", "sync_artifact_path", "difference_id", "capture_directory", "width", "height", "artifact_path");
        JsonFields.Require(parameters, "project_path", "pcb_path", "sync_artifact_path", "difference_id");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var syncPath = config.RequireAllowedPath(Required(parameters, "sync_artifact_path"));
        var differenceId = Required(parameters, "difference_id");
        if (!File.Exists(syncPath))
            throw new ApiException(404, "SYNC_ARTIFACT_NOT_FOUND", syncPath);
        var sync = JsonNode.Parse(File.ReadAllBytes(syncPath)) as JsonObject ?? throw new ApiException(400, "SYNC_ARTIFACT_INVALID", syncPath);
        SyncResultCore.Verify(sync);
        var project = WorkspaceActions.ResolveProject(parameters);
        if (!Path.GetFullPath(project.DM_ProjectFullPath()).Equals(Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "PROJECT_CONTEXT_MISMATCH", projectPath);
        project.DM_ClearViolations();
        if (!WorkspaceActions.CompileLeased(project))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", projectPath, new
            {
                violation_count = project.DM_ViolationCount()
            });
        VerifySources(sync, projectPath, pcbPath, project);
        var schematic = SchematicObjects(client, project);
        var pcb = PcbObjects(client, pcbPath, out var pcbSkipped);
        var result = CrossProbeCore.Build(sync, differenceId, schematic, pcb);
        var canonical = result["canonical"]!.AsObject();
        var captureRoot = JsonFields.String(parameters, "capture_directory");
        var captures = new JsonArray();
        if (captureRoot is not null)
        {
            captureRoot = config.RequireAllowedPath(captureRoot);
            foreach (var side in new[] { "schematic", "pcb" })
            {
                var sideResult = canonical[side]!.AsObject();
                if (sideResult["status"]?.GetValue<string>() != "resolved")
                    continue;
                var match = sideResult["matches"]!.AsArray()[0]!.AsObject();
                var source = side == "schematic" ? schematic : pcb;
                var native = source.OfType<JsonObject>().First(value => value["stable_address"]?.GetValue<string>() == match["stable_address"]?.GetValue<string>());
                var path = native["native_path"]?.GetValue<string>();
                var uniqueId = match["capture_unique_id"]?.GetValue<string>() ?? match["unique_id"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(uniqueId))
                    continue;
                var output = Path.Combine(captureRoot, side);
                var render = RenderActions.RenderDocument(client, JsonSerializer.SerializeToElement(new
                {
                    path,
                    output_directory = output,
                    views = new[] { "2d" },
                    selected_unique_ids = new[] { uniqueId },
                    width = JsonFields.Int(parameters, "width", 1600),
                    height = JsonFields.Int(parameters, "height", 1000),
                    force = true
                }, JsonOptions.Default));
                captures.Add(JsonSerializer.SerializeToNode(new
                {
                    side,
                    path,
                    unique_id = uniqueId,
                    render
                }, JsonOptions.Default));
            }
        }
        // Cross-probing is inspect-only.  Rebind the result to the same native bytes
        // after selection/rendering so a future native API regression cannot turn a
        // navigation request into an unnoticed document mutation.
        VerifySources(sync, projectPath, pcbPath, project);
        result["advisory"] = new JsonObject
        {
            ["project_path"] = projectPath,
            ["pcb_path"] = pcbPath,
            ["sync_artifact_path"] = syncPath,
            ["captures"] = captures,
            ["read_only"] = true,
            ["source_hashes_verified_after"] = true,
            ["pcb_index_skipped_objects"] = pcbSkipped,
            ["selection_authority"] = "exact native UniqueID after hash-bound semantic resolution; no coordinates, pointer addresses, descriptor tokenization, or fuzzy matching"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    private static void VerifySources(JsonObject sync, string projectPath, string pcbPath, EDP.IProject project)
    {
        var hashes = sync["canonical"]!["source_hashes"]!.AsObject();
        RequireHash(hashes, "project_sha256", projectPath);
        RequireHash(hashes, "pcb_sha256", pcbPath);
        var expected = hashes["schematic_documents_sha256"]!.AsArray().Select(value => value!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
        var actual = PcbEcoActions.SchematicDocumentHashes(project).Select(value => "sha256:" + value).Order(StringComparer.Ordinal).ToArray();
        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
            throw new ApiException(409, "CROSS_PROBE_SCHEMATIC_HASH_STALE", "Sync artifact schematic sources no longer match the compiled project.", new
            {
                expected,
                actual
            });
    }

    private static void RequireHash(JsonObject hashes, string key, string path)
    {
        var expected = hashes[key]?.GetValue<string>() ?? "";
        var actual = "sha256:" + Hash(path);
        if (expected != actual)
            throw new ApiException(409, "CROSS_PROBE_SOURCE_HASH_STALE", path, new
            {
                field = key,
                expected,
                actual
            });
    }

    private static JsonArray SchematicObjects(IClient client, EDP.IProject project)
    {
        var rows = new JsonArray();
        var sources = PcbEcoActions.SchematicDocumentSources(project);
        // The project's sheets are not *_path parameters, so the lifecycle cannot see them: lease them before
        // the first open or reconciliation fails the probe with UNEXPECTED_DOCUMENT_OPENED (live 26.12).
        AutomationModule.LeaseDocumentPaths(sources.Select(source => source.Path).ToArray());
        foreach (var source in sources)
        {
            _ = IClientHelper.GetDocumentByPath(client, source.Path) ?? IClientHelper.OpenDocument(client, "SCH", source.Path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", source.Path);
            var document = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer!, source.Path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", source.Path);
            WalkSch(document, rows, source.Path, "sha256:" + source.Hash, document.GetState_UniqueId() ?? "", null, null);
        }
        return rows;
    }

    private static void WalkSch(SCH.ISch_BasicContainer container, JsonArray rows, string path, string sheetHash, string sheetUniqueId, string? parentDesignator, string? parentUniqueId)
    {
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(container);
        if (iterator is null)
            return;
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                try
                {
                    var objectId = value.Internal_GetState_ObjectId();
                    var uniqueId = value.GetState_UniqueId() ?? "";
                    var designator = parentDesignator ?? "";
                    var terminal = "";
                    var net = "";
                    var childParent = parentDesignator;
                    var childCapture = parentUniqueId;
                    if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    {
                        designator = SCH.ISch_ComponentHelper.GetState_SchDesignator((SCH.ISch_Component)value)?.GetState_Text() ?? "";
                        childParent = designator;
                        childCapture = uniqueId;
                    }
                    else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                        terminal = ((SCH.ISch_Pin)value).GetState_Designator() ?? "";
                    else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eNetLabel"))
                        net = value.GetState_Text() ?? "";
                    else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePort"))
                        net = ((SCH.ISch_Port)value).GetState_Name() ?? "";
                    long[]? location = null;
                    try
                    {
                        var point = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)value);
                        location = [NativeUnits.CoordToNanometers(point.X), NativeUnits.CoordToNanometers(point.Y)];
                    }
                    catch { }
                    var compiledUniqueId = objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePin") && !string.IsNullOrWhiteSpace(parentUniqueId) && !string.IsNullOrWhiteSpace(terminal) ? "\\" + parentUniqueId + "-" + terminal : "";
                    rows.Add(new JsonObject { ["stable_address"] = $"sch/{sheetHash[7..16]}/{uniqueId}", ["resource_hash"] = sheetHash, ["sheet_unique_id"] = sheetUniqueId, ["unique_id"] = uniqueId, ["compiled_unique_id"] = compiledUniqueId, ["capture_unique_id"] = objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePin") ? childCapture ?? uniqueId : uniqueId, ["kind"] = ((SCH.TObjectId)objectId).ToString(), ["designator"] = designator, ["terminal"] = terminal, ["net_name"] = net, ["location_nm"] = location is null ? null : new JsonArray(location.Select(v => (JsonNode?)v).ToArray()), ["native_path"] = path });
                    if (AltiumEnum.NameOf((SCH.TObjectId)objectId) is "eSchComponent" or "eSheetSymbol" or "eReuseSheetSymbol" or "eHarnessConnector" or "eParameterSet")
                        WalkSch(value, rows, path, sheetHash, sheetUniqueId, childParent, childCapture);
                }
                catch { /* unsupported optional native interface: omit rather than guess */ }
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(container, ref owned); }
    }

    private static JsonArray PcbObjects(IClient client, string path, out int skipped)
    {
        skipped = 0;
        _ = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var hash = "sha256:" + Hash(path);
        var rows = new JsonArray();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                try
                {
                    var id = value.GetState_UniqueId() ?? "";
                    var objectId = value.Internal_GetState_ObjectID();
                    var kind = ((PCB.TObjectId)objectId).ToString();
                    var designator = "";
                    var sourceUid = "";
                    var terminal = "";
                    var net = RoomActions.NetName(value) ?? "";
                    long[]? location = null;
                    if (objectId == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                    {
                        var component = (PCB.IPCB_Component)value;
                        designator = PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";
                        sourceUid = component.GetState_SourceUniqueId() ?? "";
                        var group = (PCB.IPCB_Group)component;
                        location = [NativeUnits.CoordToNanometers(group.GetState_XLocation()), NativeUnits.CoordToNanometers(group.GetState_YLocation())];
                    }
                    else if (objectId == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    {
                        var pad = (PCB.IPCB_Pad)value;
                        terminal = pad.GetState_Name() ?? "";
                        location = [NativeUnits.CoordToNanometers(pad.GetState_XLocation()), NativeUnits.CoordToNanometers(pad.GetState_YLocation())];
                    }
                    else if (objectId == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject"))
                    {
                        var via = (PCB.IPCB_Via)value;
                        location = [NativeUnits.CoordToNanometers(via.GetState_XLocation()), NativeUnits.CoordToNanometers(via.GetState_YLocation())];
                    }
                    else if (objectId == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject"))
                        net = ((PCB.IPCB_Net)value).GetState_Name() ?? "";
                    rows.Add(new JsonObject { ["stable_address"] = $"pcb/{kind}/{id}", ["resource_hash"] = hash, ["unique_id"] = id, ["capture_unique_id"] = id, ["kind"] = kind, ["designator"] = designator, ["source_unique_id"] = sourceUid, ["terminal"] = terminal, ["net_name"] = net, ["layer"] = PCB.IPCB_PrimitiveHelper.GetState_Layer(value).ToString(), ["location_nm"] = location is null ? null : new JsonArray(location.Select(v => (JsonNode?)v).ToArray()), ["native_path"] = path });
                }
                // An unreadable object is left out of the index but counted: a "not found" next to a non-zero
                // pcb_index_skipped_objects is not proof of absence.
                catch (Exception) { skipped++; }
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return rows;
    }

    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) is { Length: > 0 } result ? result : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
