using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Multi-channel design (Altium's "Repeat" sheet symbols) as inspect + a hash-bound plan/apply pair, through typed public
/// SDK calls only. The channel count is the <c>Repeat(name,first,last)</c> designator of a sheet symbol (ISch_SheetName
/// text); channel and room naming are the project's Multi-Channel options (IWSM_Project.SetChannelRoomNamingStyle /
/// SetChannelDesignatorFormat / SetChannelRoomLevelSeperator; read back through EDP.IProject). The compiled channels
/// are read from the project's physical documents (IDocument.DM_PhysicalDocument: channel index/prefix, physical
/// designators per channel). Rooms and component classes per channel reach the PCB through the existing ECO route
/// (pcb.eco.plan/apply), not here.
/// </summary>
internal static class ChannelActions
{
    private const string PlanSchema = "org.etch.schematic-channels-plan";
    private const string InspectSchema = "org.etch.schematic-channels";
    private const string Version = "1.0.0";

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.channels.inspect params", "project_path", "artifact_path");
        var projectPath = ProjectPath(parameters);
        var project = WorkspaceActions.ResolveProject(parameters);
        var compile = Stage("compile", () => Compile(client, project, projectPath, false));
        var result = Stage("compiled-readback", () => Compiled(project, projectPath));
        result["compile"] = compile;
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.channels.plan params", "project_path", "desired", "artifact_path");
        var projectPath = ProjectPath(parameters);
        var desired = Desired(parameters);
        var sheets = ObservedSheets(client, projectPath, desired);
        var project = WorkspaceActions.ResolveProject(parameters);
        var plan = BuildPlan(client, project, projectPath, desired, sheets);
        return InspectionArtifacts.Complete(parameters, new
        {
            plan,
            plan_hash = plan["content_hash"]!.GetValue<string>(),
            operation_count = plan["operations"]!.AsArray().Count,
            blocker_count = plan["blockers"]!.AsArray().Count,
            authority = "typed ISch_SheetSymbol/ISch_SheetName designator read and EDP.IProject channel options compared against the desired channel state"
        });
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.channels.apply params", "project_path", "desired", "expected_plan_hash");
        var projectPath = ProjectPath(parameters);
        var desired = Desired(parameters);
        var expected = JsonFields.String(parameters, "expected_plan_hash") is { Length: > 0 } value ? value : throw new ApiException(400, "FIELD_REQUIRED", "expected_plan_hash");
        // Documents of the project the user (or an earlier etch open) has open, taken before this action opens any.
        var openBefore = Directory.EnumerateFiles(Path.GetDirectoryName(projectPath)!)
            .Where(path => path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            .Where(path => IClientHelper.GetDocumentByPath(client, path) is not null).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var sheets = ObservedSheets(client, projectPath, desired);
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectDocument = IProjectHelper.DM_ServerDocument(project);
        if (projectDocument is not null && projectDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to change channels of a project with unsaved changes.", new { path = projectPath });
        var plan = BuildPlan(client, project, projectPath, desired, sheets);
        var planHash = plan["content_hash"]!.GetValue<string>();
        if (!FixedHash(expected, planHash))
            throw new ApiException(409, "CHANNELS_PLAN_STALE", "The channels plan no longer matches the project.", new { expected, actual = planHash });
        if (plan["blockers"]!.AsArray().Count != 0)
            throw new ApiException(409, "CHANNELS_PLAN_BLOCKED", "A blocked channels plan cannot be applied.", plan["blockers"]!.DeepClone());
        var operations = plan["operations"]!.AsArray().OfType<JsonObject>().ToArray();
        if (operations.Length == 0)
            return new { status = "no-op", project_path = projectPath, plan_hash = planHash, applied_count = 0 };
        var documents = operations.Where(op => op["kind"]!.GetValue<string>() == "sheet-symbol-repeat").Select(op => op["path"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var priorDocs = documents.Select(path => PcbRuleActions.PriorDocumentState.Capture(client, path, "SCH")).ToArray();   // CLOSEAUDIT3: one per sheet, before the job opens any
        foreach (var path in documents)
            if (IClientHelper.GetDocumentByPath(client, path) is { } open && open.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to change an open modified SchDoc.", new { path });
        // A Repeat change reloads the project before the compile, which closes its open documents: refuse before any
        // write instead of closing documents someone has open (live: an etch open left the sheets and the PcbDoc open).
        if (documents.Length != 0 && openBefore.Length != 0)
            throw new ApiException(409, "CHANNELS_PROJECT_DOCUMENTS_OPEN", "Close the project's open documents first: changing a Repeat reloads the project.", new { documents = openBefore });
        var touched = documents.Append(projectPath).ToArray();
        var hashes = touched.ToDictionary(path => path, Hash, StringComparer.OrdinalIgnoreCase);
        AutomationModule.LeaseDocumentPaths(touched);
        var backups = touched.ToDictionary(path => path, ReusableBlockActions.Backup, StringComparer.OrdinalIgnoreCase);
        var phase = "sheet-symbols";
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            foreach (var path in documents)
            {
                phase = "sheet-symbols:" + Path.GetFileName(path);
                var document = OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
                var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
                var names = SheetNames(schematic);
                foreach (var op in operations.Where(op => op["kind"]!.GetValue<string>() == "sheet-symbol-repeat" && op["path"]!.GetValue<string>().Equals(path, StringComparison.OrdinalIgnoreCase)))
                {
                    var name = names.TryGetValue(op["stable_id"]!.GetValue<string>(), out var found) ? found : throw new ApiException(404, "CHANNEL_SHEET_SYMBOL_NOT_FOUND", op["stable_id"]!.GetValue<string>());
                    var after = op["after"]!.GetValue<string>();
                    name.SetState_Text(after);
                    name.SetState_OverrideDisplayString(after);
                }
                schematic.GraphicallyInvalidate();
                document.SetModified(true);
                PcbPreSave.Clear(document);
                if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                    throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
            }
            var naming = operations.Where(op => op["kind"]!.GetValue<string>() is "project-channel-option" or "document-class-generation").ToArray();
            if (naming.Length != 0)
            {
                phase = "project-options";
                if (project is not WS_Interfaces.IWSM_Project wsm)
                    throw new ApiException(503, "PROJECT_OPTIONS_NATIVE_INTERFACE_UNAVAILABLE", "Loaded project does not expose IWSM_Project.");
                wsm.BeginUpdate();
                try
                {
                    foreach (var op in naming)
                    {
                        if (op["kind"]!.GetValue<string>() == "document-class-generation")
                        {
                            var options = DocumentClassOptions(wsm, project, Path.Combine(Path.GetDirectoryName(projectPath)!, op["document"]!.GetValue<string>()))
                                ?? throw new ApiException(404, "CHANNEL_ROOMS_DOCUMENT_NOT_IN_PROJECT", op["document"]!.GetValue<string>());
                            var rooms = op["after"]!.GetValue<bool>();
                            if (rooms)
                                options.SetCompClassAutoEnabled(true);
                            options.SetCompClassAutoRoomEnabled(rooms);
                            continue;
                        }
                        var after = op["after"]!.GetValue<string>();
                        switch (op["field"]!.GetValue<string>())
                        {
                            case "room_naming_style": wsm.SetChannelRoomNamingStyle((RT_Workspace.TChannelRoomNamingStyle)ChannelPlanCore.StyleValue(after)); break;
                            case "designator_format": wsm.SetChannelDesignatorFormat(after); break;
                            case "room_level_separator": wsm.SetChannelRoomLevelSeperator(after); break;
                        }
                    }
                    ((RT_Workspace.IProject)(object)project).DM_SetModified();
                }
                finally { wsm.EndUpdate(); }
                wsm.Save();
            }
            phase = "readback";
            var second = BuildPlan(client, project, projectPath, desired, ObservedSheets(client, projectPath, desired));
            if (second["operations"]!.AsArray().Count != 0)
                throw new ApiException(422, "CHANNELS_SECOND_PLAN_NOT_EMPTY", "The project did not converge to the desired channels.", second["operations"]!.DeepClone());
            // The compiler keeps the channel expansion of an open sheet (live: Repeat(DIG,1,2) -> (DIG,1,3) saved, still
            // 2 channels compiled). Close the saved sheets so the compile loads them from disk; this also keeps them
            // from being reopened inside the loaded project, where the open alone marks them modified.
            phase = "close-sheets";
            foreach (var path in documents)
                ReusableBlockActions.ClosePath(client, path);
            // The loaded project keeps the old expansion even after the sheets close (live: still 2 channels); reload
            // the project from the saved files before compiling. Option-only changes keep the loaded project.
            phase = "reload-project";
            if (documents.Length != 0)
            {
                ((IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available."))).DM_CloseProject(projectPath);
                project = WorkspaceActions.ResolveProject(parameters);
            }
            phase = "compile";
            var compile = Compile(client, project, projectPath, true);
            var compiled = Compiled(project, projectPath);
            var mismatch = ChannelCountMismatch(operations, compiled);
            if (mismatch.Count != 0)
                throw new ApiException(422, "CHANNELS_COMPILED_COUNT_MISMATCH", "The compiled project does not expand the repeated sheets to the planned channel count.", mismatch);
            return new
            {
                status = "applied",
                project_path = projectPath,
                plan_hash = planHash,
                applied_count = operations.Length,
                hashes_before = hashes,
                hashes_after = touched.ToDictionary(path => path, Hash, StringComparer.OrdinalIgnoreCase),
                backups,
                compile,
                second_plan_empty = true,
                channels = compiled,
                authority = "typed ISch_SheetName text + safe-save; IWSM_Project channel option setters + Save; DM_Compile; empty second plan; compiled physical-document readback"
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                foreach (var path in documents)
                    ReusableBlockActions.ClosePath(client, path);
                foreach (var (path, backup) in backups)
                {
                    File.Copy(backup, path, true);
                    if (!Hash(path).Equals(hashes[path], StringComparison.OrdinalIgnoreCase))
                        throw new IOException("restored hash mismatch: " + Path.GetFileName(path));
                }
                // The in-memory project still holds the options set above: drop it (clean, so no save prompt) so the
                // next action loads it from the restored file.
                if (IProjectHelper.DM_ServerDocument(project) is { } prj && prj.GetModified())
                    prj.SetModified(false);
                if (DXP.GlobalVars.DXPWorkSpace is { } workspace)
                    ((IWorkspace)(object)workspace).DM_CloseProject(projectPath);
                foreach (var priorDoc in priorDocs)   // CLOSEAUDIT3: reopen/re-show what the operator had open
                {
                    reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                    priorDoc.Settle(client);
                    rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
                }
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Channels apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backups }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backups.Values);   // ROLLBACKSITES2
            throw new ApiException(422, "CHANNELS_APPLY_ROLLED_BACK", "Channels apply failed; the original files were restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backups });
        }
    }

    // ---------------------------------------------------------------- plan

    private static JsonObject BuildPlan(IClient client, IProject project, string projectPath, JsonObject desired, JsonArray sheets)
    {
        var observed = new JsonObject { { "channels", sheets.DeepClone() }, { "naming", Naming(project) }, { "rooms", Rooms(project, projectPath, desired) } };
        var (operations, blockers) = ChannelPlanCore.Diff(desired, observed);
        // The core works on file names; the host resolves them back to the project's document paths.
        var paths = observed["channels"]!.AsArray().OfType<JsonObject>().ToDictionary(row => row["document"]!.GetValue<string>() + "|" + row["stable_id"]!.GetValue<string>(), row => row["path"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var op in operations.OfType<JsonObject>().Where(op => op["kind"]!.GetValue<string>() == "sheet-symbol-repeat"))
            op["path"] = paths[op["document"]!.GetValue<string>() + "|" + op["stable_id"]!.GetValue<string>()];
        var plan = new JsonObject
        {
            { "schema", PlanSchema }, { "version", Version }, { "project_path", projectPath }, { "project_sha256", Hash(projectPath) },
            { "documents", new JsonArray(observed["channels"]!.AsArray().OfType<JsonObject>().Select(row => row["path"]!.GetValue<string>()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Select(path => (JsonNode?)new JsonObject { { "path", path }, { "sha256", Hash(path) } }).ToArray()) },
            { "desired", desired.DeepClone() }, { "observed", observed }, { "operations", operations }, { "blockers", blockers },
            { "summary", new JsonObject { { "empty", operations.Count == 0 }, { "operation_count", operations.Count }, { "blocker_count", blockers.Count } } }
        };
        plan["content_hash"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.ToJsonString()))).ToLowerInvariant();
        return plan;
    }

    /// <summary>Sheet symbols of the documents the desired state names (read natively from the SchDoc) and the
    /// project's channel naming options.</summary>
    /// <remarks>The sheets are opened BEFORE the project is loaded: a SchDoc of a loaded multi-channel project comes up
    /// modified from the open alone (live 2026-12-07: Top and the repeated child, file unchanged), while the same SchDoc
    /// opened as a free document does not. The documents are resolved in the project folder.</remarks>
    private static JsonArray ObservedSheets(IClient client, string projectPath, JsonObject desired)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var folder = Path.GetDirectoryName(projectPath)!;
        var named = (desired["channels"] as JsonArray ?? []).OfType<JsonObject>().Select(row => row["document"]?.GetValue<string>() ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var rows = new JsonArray();
        foreach (var leaf in named)
        {
            var path = Path.Combine(folder, ChannelPlanCore.LeafName(leaf));
            if (!path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                continue; // the core reports CHANNEL_SHEET_SYMBOL_NOT_FOUND
            path = ServerConfig.Load().RequireAllowedPath(path);
            AutomationModule.LeaseDocumentPaths([path]);
            var document = OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
            foreach (var (stableId, name) in SheetNames(schematic).OrderBy(pair => pair.Key, StringComparer.Ordinal))
                rows.Add(new JsonObject { { "document", ChannelPlanCore.LeafName(path) }, { "path", path }, { "stable_id", stableId }, { "designator", name.GetState_Text() ?? "" } });
        }
        return rows;
    }

    private static Dictionary<string, SCH.ISch_SheetName> SheetNames(SCH.ISch_Document schematic)
    {
        var names = new Dictionary<string, SCH.ISch_SheetName>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in ReusableBlockActions.RootObjects(schematic))
        {
            if (AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()) is not "eSheetSymbol")
                continue;
            var name = SCH.ISch_SheetSymbolHelper.GetState_SchSheetName((SCH.ISch_SheetSymbol)value);
            if (name is not null)
                names[value.GetState_UniqueId() ?? ""] = name;
        }
        return names;
    }

    /// <summary>Per-document class generation of the sheets desired.rooms names: true when the sheet generates its
    /// component classes (one per channel) with rooms. A document the project does not contain is left out (blocker).</summary>
    private static JsonObject Rooms(IProject project, string projectPath, JsonObject desired)
    {
        var result = new JsonObject();
        if (desired["rooms"] is not JsonObject rooms || rooms.Count == 0)
            return result;
        if (project is not WS_Interfaces.IWSM_Project wsm)
            throw new ApiException(503, "PROJECT_OPTIONS_NATIVE_INTERFACE_UNAVAILABLE", "Loaded project does not expose IWSM_Project.");
        var folder = Path.GetDirectoryName(projectPath)!;
        foreach (var (document, _) in rooms)
        {
            var leaf = ChannelPlanCore.LeafName(document);
            if (DocumentClassOptions(wsm, project, Path.Combine(folder, leaf)) is { } options)
                result[leaf] = options.GetCompClassAutoEnabled() && options.GetCompClassAutoRoomEnabled();
        }
        return result;
    }

    private static RT_Workspace.IDocumentClassGenerationOptions? DocumentClassOptions(WS_Interfaces.IWSM_Project wsm, IProject project, string path)
    {
        var inProject = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .Any(document => document is not null && string.Equals(Path.GetFullPath(document.DM_FullPath()), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
        return inProject ? wsm.DM_DocumentClassGenerationOptions(path) : null;
    }

    private static JsonObject Naming(IProject project) => new()
    {
        { "room_naming_style", ChannelPlanCore.StyleName(Convert.ToInt32(IProjectHelper.DM_ChannelRoomNamingStyle(project))) ?? Convert.ToInt32(IProjectHelper.DM_ChannelRoomNamingStyle(project)).ToString() },
        { "designator_format", project.DM_ChannelDesignatorFormat() ?? "" },
        { "room_level_separator", project.DM_ChannelRoomLevelSeperator() ?? "" }
    };

    // ---------------------------------------------------------------- compile and compiled readback

    /// <summary>DM_Compile with a census of what the compile changes in memory. The project's SchDocs are opened first
    /// (the compile loads them anyway), each one's primitives are snapshot (kind, unique ID, owner, text, bounds) before
    /// and after, and every document Altium marks modified during the compile is reported with the primitives that
    /// changed. <paramref name="apply"/> is false for the read-only inspect.</summary>
    private static JsonObject Compile(IClient client, IProject project, string projectPath, bool apply)
    {
        var sources = PcbEcoActions.SchematicDocumentSources(project);
        AutomationModule.LeaseDocumentPaths(sources.Select(value => value.Path).Append(projectPath).ToArray());
        var hashes = sources.ToDictionary(value => value.Path, value => DocumentLifecycleCore.TryFileSha256(value.Path), StringComparer.OrdinalIgnoreCase);
        var before = ModifiedCensus(client, project, projectPath);
        // Only sheets already open are snapshot; the compile itself loads the others without opening them in the client.
        var snapshots = sources.Where(value => IClientHelper.GetDocumentByPath(client, value.Path) is not null).ToDictionary(value => value.Path, value => Snapshot(value.Path), StringComparer.OrdinalIgnoreCase);
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project compilation failed.", new { violation_count = project.DM_ViolationCount() });
        var after = ModifiedCensus(client, project, projectPath);
        var flipped = after.Where(pair => pair.Value && !(before.TryGetValue(pair.Key, out var was) && was)).Select(pair => pair.Key).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var rows = new JsonArray();
        foreach (var path in flipped)
        {
            var changes = snapshots.TryGetValue(path, out var old) ? SnapshotDiff(old, Snapshot(path)) : new JsonArray();
            var unchangedOnDisk = hashes.TryGetValue(path, out var hash) && hash is not null && hash == DocumentLifecycleCore.TryFileSha256(path);
            rows.Add(new JsonObject { { "document", ChannelPlanCore.LeafName(path) }, { "file_unchanged", unchangedOnDisk }, { "changed_primitive_count", changes.Count }, { "changed_primitives", new JsonArray(changes.Take(40).Select(value => value?.DeepClone()).ToArray()) } });
        }
        var unbounded = snapshots.Values.SelectMany(map => map.Where(pair => pair.Value.EndsWith("|no-bounds", StringComparison.Ordinal)).Select(pair => pair.Key.Split('|')[0])).Distinct().Order(StringComparer.Ordinal);
        var openedModified = sources.Where(value => before.TryGetValue(value.Path, out var was) && was).Select(value => (JsonNode?)ChannelPlanCore.LeafName(value.Path)).ToArray();
        return new JsonObject { { "violation_count", project.DM_ViolationCount() }, { "modified_by_open", new JsonArray(openedModified) }, { "modified_by_compile", rows }, { "primitive_kinds_without_bounds", new JsonArray(unbounded.Select(kind => (JsonNode?)kind).ToArray()) } };
    }

    /// <summary>Primitive key (object kind, unique ID, owner unique ID, index among equal keys) -> text and bounds.</summary>
    private static Dictionary<string, string> Snapshot(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (SCH.GlobalVars.SchServer is not { } server || SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) is not { } schematic)
            return map;
        void Add(SCH.ISch_BasicContainer value, string owner)
        {
            var kind = AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId());
            var key = kind + "|" + (value.GetState_UniqueId() ?? "") + "|" + owner;
            var n = 0;
            while (map.ContainsKey(key + "#" + n)) n++;
            string text;
            try { text = value.GetState_Text() ?? ""; } catch (System.Runtime.InteropServices.COMException) { text = ""; }
            var bounds = "";
            try
            {
                if (value is SCH.ISch_GraphicalObject graphical && SCH.ISch_GraphicalObjectHelper.BoundingRectangle(graphical) is { } box)
                    bounds = box.X1 + "," + box.Y1 + "," + box.X2 + "," + box.Y2;
            }
            catch (System.Runtime.InteropServices.COMException) { bounds = "no-bounds"; }
            map[key + "#" + n] = text + "|" + bounds;
        }
        foreach (var root in ReusableBlockActions.RootObjects(schematic))
        {
            Add(root, "");
            if (AltiumEnum.NameOf((SCH.TObjectId)root.Internal_GetState_ObjectId()) is "eSchComponent" or "eSheetSymbol" or "eSheetEntry" or "eHarnessConnector")
                foreach (var child in ReusableBlockActions.ChildObjects(root))
                    Add(child, root.GetState_UniqueId() ?? "");
        }
        return map;
    }

    private static JsonArray SnapshotDiff(Dictionary<string, string> before, Dictionary<string, string> after) =>
        new(before.Keys.Union(after.Keys).Where(key => !before.TryGetValue(key, out var a) || !after.TryGetValue(key, out var b) || a != b).Order(StringComparer.Ordinal)
            .Select(key => (JsonNode?)new JsonObject { { "key", key }, { "before", before.GetValueOrDefault(key) }, { "after", after.GetValueOrDefault(key) } }).ToArray());

    private static Dictionary<string, bool> ModifiedCensus(IClient client, IProject project, string projectPath)
    {
        var census = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (IProjectHelper.DM_ServerDocument(project) is { } prj)
            census[projectPath] = prj.GetModified();
        foreach (var (path, _) in PcbEcoActions.SchematicDocumentSources(project))
            if (IClientHelper.GetDocumentByPath(client, path) is { } open)
                census[path] = open.GetModified();
        return census;
    }

    private static JsonObject Compiled(IProject project, string projectPath)
    {
        var sheets = new JsonArray();
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var logical = IProjectHelper.DM_LogicalDocuments(project, index);
            if (logical is null || !logical.DM_DocumentKind().Equals("SCH", StringComparison.OrdinalIgnoreCase))
                continue;
            var symbols = new JsonArray();
            for (var s = 0; s < logical.DM_SheetSymbolCount(); s++)
                if (IDocumentHelper.DM_SheetSymbols(logical, s) is { } symbol)
                {
                    symbols.Add(new JsonObject { { "stable_id", symbol.DM_UniqueId() ?? "" }, { "designator", symbol.DM_LogicalDesignator() ?? "" }, { "file_name", symbol.DM_SheetSymbolFileName() ?? "" } });
                }
            var channels = new JsonArray();
            for (var p = 0; p < logical.DM_PhysicalDocumentCount(); p++)
            {
                var physical = IDocumentHelper.DM_PhysicalDocument(logical, p);
                if (physical is null)
                    continue;
                var parts = new JsonArray();
                for (var i = 0; i < physical.DM_PartCount(); i++)
                    if (IDocumentHelper.DM_Parts(physical, i) is { } part)
                        parts.Add(new JsonObject { { "designator", part.DM_FullPhysicalDesignator() ?? part.DM_PhysicalDesignator() ?? "" }, { "logical_designator", part.DM_LogicalDesignator() ?? "" }, { "channel_offset", part.DM_ChannelOffset() }, { "unique_id_path", part.DM_UniqueIdPath() ?? "" } });
                var rooms = new JsonArray();
                for (var r = 0; r < physical.DM_RoomCount(); r++)
                    if (IDocumentHelper.DM_Rooms(physical, r) is { } room)
                        rooms.Add((JsonNode?)(room.DM_RoomName() ?? ""));
                channels.Add(new JsonObject
                {
                    { "channel_index", physical.DM_ChannelIndex() }, { "channel_prefix", physical.DM_ChannelPrefix() ?? "" }, { "physical_name", physical.DM_FileName() ?? "" },
                    { "rooms", rooms }, { "parts", new JsonArray(parts.OfType<JsonObject>().OrderBy(row => row["designator"]!.GetValue<string>(), StringComparer.Ordinal).Select(row => (JsonNode?)row.DeepClone()).ToArray()) }
                });
            }
            if (symbols.Count == 0 && channels.Count <= 1)
                continue;
            sheets.Add(new JsonObject { { "document", ChannelPlanCore.LeafName(logical.DM_FullPath()) }, { "sheet_symbols", symbols }, { "physical_documents", channels } });
        }
        return new JsonObject { { "schema", InspectSchema }, { "version", Version }, { "project", ChannelPlanCore.LeafName(projectPath) }, { "naming", Naming(project) }, { "sheets", sheets } };
    }

    /// <summary>The compiler lists a repeated sheet symbol once per channel (DM_LogicalDesignator "DIG1", "DIG2", ...;
    /// same unique ID), so the compiled channel count is the number of rows with that unique ID.</summary>
    private static JsonArray ChannelCountMismatch(JsonObject[] operations, JsonObject compiled)
    {
        var mismatch = new JsonArray();
        var rows = compiled["sheets"]!.AsArray().OfType<JsonObject>().SelectMany(sheet => sheet["sheet_symbols"]!.AsArray().OfType<JsonObject>()).ToArray();
        foreach (var op in operations.Where(op => op["kind"]!.GetValue<string>() == "sheet-symbol-repeat"))
        {
            var count = rows.Count(row => row["stable_id"]!.GetValue<string>().Equals(op["stable_id"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase));
            var want = op["channel_count_after"]!.GetValue<int>();
            if (count != want)
                mismatch.Add(new JsonObject { { "stable_id", op["stable_id"]!.DeepClone() }, { "expected", want }, { "compiled", count } });
        }
        return mismatch;
    }

    // ---------------------------------------------------------------- helpers

    private static string ProjectPath(JsonElement parameters)
    {
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "project_path") is { Length: > 0 } value ? value : throw new ApiException(400, "FIELD_REQUIRED", "project_path"));
        if (!path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_EXTENSION", path);
        return File.Exists(path) ? path : throw new ApiException(404, "PROJECT_FILE_NOT_FOUND", path);
    }

    private static JsonObject Desired(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("desired", out var value) || value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "desired must be an object {channels:[{document, stable_id, name, first, last | single}], naming:{...}, rooms:{Child.SchDoc: bool}}.");
        var desired = JsonNode.Parse(value.GetRawText())!.AsObject();
        foreach (var key in desired.Select(pair => pair.Key))
            if (key is not ("channels" or "naming" or "rooms"))
                throw new ApiException(400, "UNKNOWN_FIELD", "desired." + key);
        if (desired["naming"] is JsonObject naming)
            foreach (var key in naming.Select(pair => pair.Key))
                if (key is not ("room_naming_style" or "designator_format" or "room_level_separator"))
                    throw new ApiException(400, "UNKNOWN_FIELD", "desired.naming." + key);
        return desired;
    }

    private static string Hash(string path) => FileSha256.Hex(path);

    /// <summary>Name the step when a native call fails with a bare COM error ("Interface not supported").</summary>
    private static T Stage<T>(string name, Func<T> step)
    {
        try { return step(); }
        catch (Exception error) when (error is not ApiException)
        {
            throw new ApiException(422, "CHANNELS_NATIVE_STEP_FAILED", name + ": " + error.Message, new { step = name, type = error.GetType().Name, at = error.StackTrace?.Split('\n').FirstOrDefault(line => line.Contains("ChannelActions"))?.Trim() });
        }
    }
    private static bool FixedHash(string expected, string actual) => FileSha256.Matches(expected, actual);
}
