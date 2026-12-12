using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

// Hierarchy on top of schematic.block.*: a read-only plan with per-symbol diff, a sheet symbol derived from a child
// sheet's ports, and a new child sheet created from a sheet symbol's entries. Public object API only.
internal static partial class ReusableBlockActions
{
    internal sealed record BlockState(string stable_id, string kind, string state, string? code, List<object>? differences);

    internal static BlockState[] PlanStates(IClient client, string path, InstanceSpec[] specs, string[] deleted, bool allowUpdate, out bool opened)
    {
        opened = IClientHelper.GetDocumentByPath(client, path) is null;
        if ((OpenedModifiedDocuments.Open(client, "SCH", path)) is null)
            throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var roots = RootObjects(schematic);
        SCH.ISch_BasicContainer? Find(string id) => roots.FirstOrDefault(value => (value.GetState_UniqueId() ?? "").Equals(id, StringComparison.OrdinalIgnoreCase));
        var states = new List<BlockState>();
        foreach (var stableId in deleted)
        {
            var existing = Find(stableId);
            var state = SheetHierarchyPlan.DeleteState(existing is not null, AltiumCast.IsSch(existing, "eSheetSymbol", "eReuseSheetSymbol"));
            states.Add(new(stableId, "delete", state, state == "conflict" ? "BLOCK_DELETE_KIND_MISMATCH" : null, null));
        }
        foreach (var spec in specs)
        {
            var existing = Find(spec.StableId);
            var symbol = AltiumCast.Sch<SCH.ISch_SheetSymbol>(existing, "eSheetSymbol", "eReuseSheetSymbol");
            var differences = symbol is null ? null : SheetHierarchyPlan.Differences(spec, SheetSymbolDetail(symbol));
            var state = SheetHierarchyPlan.InstanceState(existing is not null, symbol is not null, differences?.Count ?? 0, allowUpdate);
            states.Add(new(spec.StableId, "instance", state, state != "conflict" ? null : symbol is null ? "BLOCK_INSTANCE_KIND_MISMATCH" : "BLOCK_INSTANCE_EXISTS", differences));
        }
        return [.. states];
    }

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.block.plan params", "path", "instances", "allow_update", "delete_stable_ids");
        var path = RequirePath(parameters, "path", ".SchDoc");
        var specs = parameters.TryGetProperty("instances", out var instances) && instances.ValueKind == JsonValueKind.Array ? instances.EnumerateArray().Select(ParseInstance).ToArray() : [];
        var deleted = parameters.TryGetProperty("delete_stable_ids", out var ids) && ids.ValueKind == JsonValueKind.Array ? ids.EnumerateArray().Select(value => value.GetString() ?? "").ToArray() : [];
        if (specs.Length == 0 && deleted.Length == 0)
            throw new ApiException(400, "INSTANCES_REQUIRED", "schematic.block.plan requires an instance or delete_stable_ids.");
        var sha = HashFile(path);
        var document = OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "schematic.block.plan", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var states = PlanStates(client, path, specs, deleted, JsonFields.Bool(parameters, "allow_update", false), out _);
        return guard.Seal(new
        {
            path,
            sha256 = sha,
            expected_sha256 = sha,
            converged = states.All(value => value.state == "unchanged"),
            counts = states.GroupBy(value => value.state).ToDictionary(group => group.Key, group => group.Count()),
            states,
            authority = "AD26 ISch_SheetSymbol/ISch_SheetEntry readback compared with the desired instances; read-only"
        });
    }

    /// <summary>Create sheet symbol from sheet: a block instance whose entries are the child sheet's ports.</summary>
    internal static object FromSheet(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.block.from_sheet params", "child_path", "stable_id", "at_nm", "name", "mode");
        var childPath = RequirePath(parameters, "child_path", ".SchDoc");
        var stableId = RequiredString(parameters, "stable_id");
        var at = Point(parameters, "at_nm");
        var mode = JsonFields.String(parameters, "mode") ?? "explicit-instance";
        if (mode is not ("repeated-channel" or "explicit-instance" or "reusable-sheet"))
            throw new ApiException(400, "INVALID_BLOCK_MODE", mode);
        var sheets = new JobSheets(client);
        (string Name, int IoType)[] ports;
        string sha;
        try { ports = ReadPorts(sheets, childPath, "schematic.block.from_sheet", out sha); }
        finally { sheets.CloseAll(); }
        var name = JsonFields.String(parameters, "name") ?? Path.GetFileNameWithoutExtension(childPath);
        var spec = SheetHierarchyPlan.SymbolFromPorts(stableId, mode, name, Path.GetFileName(childPath), at, ports);
        return new
        {
            child_path = childPath,
            child_sha256 = sha,
            port_count = ports.Length,
            instance = InstanceJson(spec),
            next = "schematic.block.plan / schematic.block.apply with this instance on the parent SchDoc",
            authority = "AD26 ISch_Port readback of the child sheet; read-only"
        };
    }

    /// <summary>Every SchDoc this call opens (parent, existing child, readback child) is closed again before it
    /// returns. Opening a sheet of a project the call loaded hidden can leave it flagged modified without any edit
    /// (live 2026-12-08 on an example project: the top sheet and an existing child); that flag is cleared WITHOUT saving only under the fail-closed
    /// opened-modified rule (disk bytes and in-memory fingerprint unchanged since this call's open), else the sheet stays
    /// open and modified for the job lifecycle to refuse. Sheets open before the call are never touched.</summary>
    internal static object SheetFromSymbol(IClient client, JsonElement parameters, bool apply)
    {
        var sheets = new JobSheets(client);
        object result;
        try { result = SheetFromSymbolCore(client, sheets, parameters, apply); }
        finally { sheets.CloseAll(); }
        var node = JsonSerializer.SerializeToNode(result, JsonOptions.Default)!.AsObject();
        node["job_opened_sheets"] = JsonSerializer.SerializeToNode(sheets.Report, JsonOptions.Default);
        return node;
    }

    private static object SheetFromSymbolCore(IClient client, JobSheets sheets, JsonElement parameters, bool apply)
    {
        JsonFields.Only(parameters, "schematic.block.sheet_from_symbol params", "project_path", "path", "stable_id", "expected_sha256");
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        var path = RequirePath(parameters, "path", ".SchDoc");
        var stableId = RequiredString(parameters, "stable_id");
        var parentHash = HashFile(path);
        if (apply && !FileSha256.Matches(RequiredString(parameters, "expected_sha256"), parentHash))
            throw new ApiException(409, "NATIVE_STATE_STALE", "SchDoc changed after planning.", new { expected = JsonFields.String(parameters, "expected_sha256"), actual = parentHash });
        // Read before this call opens anything: opening a hidden sheet can set the modified flag without an edit.
        var parentModified = IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true;
        sheets.Open(path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var symbol = AltiumCast.Sch<SCH.ISch_SheetSymbol>(RootObjects(schematic).FirstOrDefault(value => (value.GetState_UniqueId() ?? "").Equals(stableId, StringComparison.OrdinalIgnoreCase)), "eSheetSymbol", "eReuseSheetSymbol")
            ?? throw new ApiException(404, "SHEET_SYMBOL_NOT_FOUND", stableId);
        var detail = SheetSymbolDetail(symbol);
        if (string.IsNullOrWhiteSpace(detail.file_name) || Path.GetExtension(detail.file_name) is var ext && !ext.Equals(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "SHEET_SYMBOL_FILE_NAME_INVALID", detail.file_name);
        var childPath = ServerConfig.Load().RequireAllowedPath(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, detail.file_name)));
        var ports = SheetHierarchyPlan.PortsFromEntries(detail.entries);
        var priorChild = PcbRuleActions.PriorDocumentState.Capture(client, childPath, "SCH");   // CLOSEAUDIT3: before ReadPorts opens it
        var inProject = project.DM_IndexOfSourceDocument(childPath) >= 0;
        List<object>? differences = File.Exists(childPath) ? SheetHierarchyPlan.PortDifferences(ports, ReadPorts(sheets, childPath, "schematic.block.sheet_from_symbol", out _)) : null;
        var state = differences is null ? "create" : differences.Count > 0 ? "conflict" : inProject ? "unchanged" : "add_to_project";
        var plan = new
        {
            project_path = projectPath,
            path,
            stable_id = stableId,
            child_path = childPath,
            state,
            expected_sha256 = parentHash,
            ports = ports.Select(port => new { name = port.Name, io_type = port.IoType, io = SheetHierarchyPlan.IoTypeNames.ElementAtOrDefault(port.IoType), at_nm = port.AtNm }).ToArray(),
            differences
        };
        if (!apply || state == "unchanged")
            return apply ? new { status = "unchanged", plan } : plan;
        if (state == "conflict")
            throw new ApiException(409, "CHILD_SHEET_EXISTS_DIFFERENT", childPath, plan);
        // The apply saves the project file and restores it from the backup on failure; unsaved project or parent-sheet
        // edits would be written without asking, or lost when the restored project is closed.
        var projectModified = IProjectHelper.DM_ServerDocument(project)?.GetModified() == true;
        if (projectModified || parentModified)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Save or close the project and the parent SchDoc before sheet_from_symbol.apply.", new
            {
                project_path = projectPath,
                project_modified = projectModified,
                path,
                parent_modified = parentModified
            });
        var projectBackup = Backup(projectPath);
        try
        {
            if (state == "create")
            {
                ProjectScaffoldActions.CreateNativeDocument(client, "SCH", "SCH", childPath);
                var child = IClientHelper.OpenDocument(client, "SCH", childPath) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", childPath);
                var childSchematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, childPath) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", childPath);
                foreach (var spec in ports)
                {
                    var port = AltiumCast.Sch<SCH.ISch_Port>(SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("ePort"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")), "ePort")
                        ?? throw new ApiException(422, "PORT_CREATE_FAILED", spec.Name);
                    port.SetState_Name(spec.Name);
                    port.SetState_IOType(spec.IoType);
                    ((SCH.ISch_GraphicalObject)port).SetState_Location(new DXP.Point { X = NativeUnits.NanometersToCoord(spec.AtNm[0]), Y = NativeUnits.NanometersToCoord(spec.AtNm[1]) });
                    childSchematic.RegisterSchObjectInContainer(port);
                }
                child.SetModified(true);
                PcbPreSave.Clear(child);
                { child.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
                ClosePath(client, childPath);
            }
            if (!inProject)
            {
                project.DM_AddSourceDocument(childPath);
                var projectDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
                projectDocument.SetModified(true);
                PcbPreSave.Clear(projectDocument);
                { projectDocument.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            var readback = SheetHierarchyPlan.PortDifferences(ports, ReadPorts(sheets, childPath, "schematic.block.sheet_from_symbol readback", out var childHash));
            if (readback.Count > 0)
                throw new ApiException(422, "CHILD_SHEET_READBACK_MISMATCH", childPath, readback);
            if (project.DM_IndexOfSourceDocument(childPath) < 0)
                throw new ApiException(422, "CHILD_SHEET_NOT_IN_PROJECT", childPath);
            return new
            {
                status = "applied",
                plan,
                child_sha256 = childHash,
                parent_sha256 = HashFile(path),
                project_backup = projectBackup,
                authority = "AD26 OpenNewDocument + save-as, typed ISch_Port factory, DM_AddSourceDocument, close/reopen port readback"
            };
        }
        catch (Exception applyError)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                ClosePath(client, childPath);
                if (!inProject && project.DM_IndexOfSourceDocument(childPath) >= 0)
                    project.DM_RemoveSourceDocument(childPath);
                // state "create" means no child file existed when this call planned; a create that failed halfway
                // (after the save-as wrote the file, before it returned) must not leave a partial SchDoc behind.
                if (state == "create" && File.Exists(childPath))
                    File.Delete(childPath);
                File.Copy(projectBackup, projectPath, true);
                reloaded &= priorChild.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorChild.Settle(client);
                rollbackVerified &= priorChild.RollbackVerified(client, reloaded);
            }
            catch (Exception rollbackError) { throw new ApiException(500, "ROLLBACK_FAILED", "sheet_from_symbol failed and rollback could not be completed.", new { projectBackup, apply_error = applyError.Message, rollback_error = rollbackError.Message }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, projectBackup);   // ROLLBACKSITES2
            throw new ApiException(422, "SHEET_FROM_SYMBOL_ROLLED_BACK", "sheet_from_symbol failed; the new sheet was removed and the project file restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, error = applyError.Message, code = (applyError as ApiException)?.Code, details = (applyError as ApiException)?.Details });
        }
    }

    private static (string Name, int IoType)[] ReadPorts(JobSheets sheets, string path, string action, out string sha)
    {
        sha = HashFile(path);
        var document = sheets.Open(path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, action, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var ports = RootObjects(schematic).Select(value => AltiumCast.Sch<SCH.ISch_Port>(value, "ePort")).OfType<SCH.ISch_Port>()
            .Select(port => (port.GetState_Name() ?? "", (int)SCH.ISch_PortHelper.GetState_IOType(port))).Where(port => port.Item1.Length > 0).ToArray();
        guard.Seal(new { });
        return ports;
    }

    /// <summary>schematic.block.sync.plan/apply: synchronize one sheet symbol's entries with the ports of its existing
    /// child sheet (renames, I/O types, missing ports/entries; never deletes). Both files are hash-bound, backed up and
    /// restored on failure; the apply re-reads both after close/reopen and must re-plan as unchanged. Every sheet the
    /// call opened is closed again (same rule as sheet_from_symbol).</summary>
    internal static object Sync(IClient client, JsonElement parameters, bool apply)
    {
        var sheets = new JobSheets(client);
        object result;
        try { result = SyncCore(client, sheets, parameters, apply); }
        finally { sheets.CloseAll(); }
        var node = JsonSerializer.SerializeToNode(result, JsonOptions.Default)!.AsObject();
        node["job_opened_sheets"] = JsonSerializer.SerializeToNode(sheets.Report, JsonOptions.Default);
        return node;
    }

    private sealed record SyncRead(SCH.ISch_Document Parent, SCH.ISch_SheetSymbol Symbol, SheetSymbolReadback Detail, string ChildPath, SCH.ISch_Document Child, SCH.ISch_Port[] Ports, PortReadback[] PortRows);

    private static SyncRead ReadSync(IClient client, JobSheets sheets, string path, string stableId, Action<string>? beforeChildOpen = null)
    {
        sheets.Open(path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var parent = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var symbol = AltiumCast.Sch<SCH.ISch_SheetSymbol>(RootObjects(parent).FirstOrDefault(value => (value.GetState_UniqueId() ?? "").Equals(stableId, StringComparison.OrdinalIgnoreCase)), "eSheetSymbol", "eReuseSheetSymbol")
            ?? throw new ApiException(404, "SHEET_SYMBOL_NOT_FOUND", stableId);
        var detail = SheetSymbolDetail(symbol);
        if (string.IsNullOrWhiteSpace(detail.file_name) || !Path.GetExtension(detail.file_name).Equals(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "SHEET_SYMBOL_FILE_NAME_INVALID", detail.file_name);
        var childPath = ServerConfig.Load().RequireAllowedPath(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, detail.file_name)));
        if (!File.Exists(childPath))
            throw new ApiException(404, "CHILD_SHEET_NOT_FOUND", childPath, new { next = "schematic.block.sheet_from_symbol.plan creates the child sheet" });
        beforeChildOpen?.Invoke(childPath);
        sheets.Open(childPath);
        var child = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, childPath) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", childPath);
        var ports = RootObjects(child).Select(value => AltiumCast.Sch<SCH.ISch_Port>(value, "ePort")).OfType<SCH.ISch_Port>().Where(port => !string.IsNullOrEmpty(port.GetState_Name())).ToArray();
        var rows = ports.Select(port =>
        {
            var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)port);
            return new PortReadback(port.GetState_Name(), (int)SCH.ISch_PortHelper.GetState_IOType(port), NativeUnits.CoordToNanometers(at.X), NativeUnits.CoordToNanometers(at.Y));
        }).ToArray();
        return new(parent, symbol, detail, childPath, child, ports, rows);
    }

    private static SyncRename[] SyncRenames(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("renames", out var value) || value.ValueKind == JsonValueKind.Null)
            return [];
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_SYNC_RENAMES", "renames must be an array of {entry, port, keep}.");
        return [.. value.EnumerateArray().Select(item =>
        {
            JsonFields.Only(item, "schematic.block.sync rename", "entry", "port", "keep");
            return new SyncRename(RequiredString(item, "entry"), RequiredString(item, "port"), JsonFields.String(item, "keep") ?? "entry");
        })];
    }

    private static object SyncCore(IClient client, JobSheets sheets, JsonElement parameters, bool apply)
    {
        JsonFields.Only(parameters, "schematic.block.sync params", "path", "stable_id", "direction", "io_from", "renames", "expected_sha256", "expected_child_sha256");
        var path = RequirePath(parameters, "path", ".SchDoc");
        var stableId = RequiredString(parameters, "stable_id");
        var direction = JsonFields.String(parameters, "direction") ?? "both";
        var ioFrom = JsonFields.String(parameters, "io_from");
        var renames = SyncRenames(parameters);
        var parentHash = HashFile(path);
        // Read before this call opens anything: opening a hidden sheet can set the modified flag without an edit.
        var parentModified = IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true;
        var priorParent = PcbRuleActions.PriorDocumentState.Capture(client, path, "SCH");   // CLOSEAUDIT3: both sheets, before the job opens them
        PcbRuleActions.PriorDocumentState? priorChild = null;
        var childModified = false;
        var read = ReadSync(client, sheets, path, stableId, childPath =>
        {
            childModified = IClientHelper.GetDocumentByPath(client, childPath)?.GetModified() == true;
            priorChild = PcbRuleActions.PriorDocumentState.Capture(client, childPath, "SCH");
        });
        var childHash = HashFile(read.ChildPath);
        var result = SheetHierarchyPlan.SyncPlan(read.Detail, read.PortRows, direction, ioFrom, renames);
        var plan = new
        {
            path,
            stable_id = stableId,
            child_path = read.ChildPath,
            result.state,
            result.direction,
            result.io_from,
            result.operations,
            result.conflicts,
            result.unmatched_entries,
            result.unmatched_ports,
            result.new_height_nm,
            expected_sha256 = parentHash,
            expected_child_sha256 = childHash
        };
        if (apply)
        {
            if (!FileSha256.Matches(RequiredString(parameters, "expected_sha256"), parentHash))
                throw new ApiException(409, "NATIVE_STATE_STALE", "Parent SchDoc changed after planning.", new { expected = JsonFields.String(parameters, "expected_sha256"), actual = parentHash });
            if (!FileSha256.Matches(RequiredString(parameters, "expected_child_sha256"), childHash))
                throw new ApiException(409, "NATIVE_STATE_STALE", "Child SchDoc changed after planning.", new { expected = JsonFields.String(parameters, "expected_child_sha256"), actual = childHash });
        }
        if (!apply || result.state == "unchanged")
            return apply ? new { status = "unchanged", plan } : plan;
        if (result.state == "conflict")
            throw new ApiException(409, "BLOCK_SYNC_CONFLICT", "Resolve the listed conflicts (io_from, renames) and plan again.", plan);
        if (parentModified || childModified)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Save or close the parent and child SchDoc before schematic.block.sync.apply.", new { path, parent_modified = parentModified, child_path = read.ChildPath, child_modified = childModified });
        var childOps = result.operations.Where(op => op.op is "add_port" or "rename_port" or "set_port_io").ToArray();
        var parentOps = result.operations.Where(op => op.op is "add_entry" or "rename_entry" or "set_entry_io").ToArray();
        var parentBackup = parentOps.Length > 0 || result.new_height_nm is not null ? Backup(path) : null;
        var childBackup = childOps.Length > 0 ? Backup(read.ChildPath) : null;
        try
        {
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            if (childBackup is not null)
            {
                foreach (var op in childOps)
                {
                    if (op.op == "add_port")
                    {
                        var port = AltiumCast.Sch<SCH.ISch_Port>(SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("ePort"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")), "ePort")
                            ?? throw new ApiException(422, "PORT_CREATE_FAILED", op.name);
                        port.SetState_Name(op.name);
                        port.SetState_IOType(op.io_type!.Value);
                        ((SCH.ISch_GraphicalObject)port).SetState_Location(new DXP.Point { X = NativeUnits.NanometersToCoord(op.at_nm![0]), Y = NativeUnits.NanometersToCoord(op.at_nm[1]) });
                        read.Child.RegisterSchObjectInContainer(port);
                        continue;
                    }
                    var existing = read.Ports.FirstOrDefault(port => port.GetState_Name().Equals(op.name, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(422, "PORT_NOT_FOUND", op.name);
                    if (op.op == "rename_port")
                        existing.SetState_Name(op.to!);
                    else
                        existing.SetState_IOType(op.io_type!.Value);
                }
                var childDocument = IClientHelper.GetDocumentByPath(client, read.ChildPath) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", read.ChildPath);
                childDocument.SetModified(true);
                PcbPreSave.Clear(childDocument);
                { childDocument.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            if (parentBackup is not null)
            {
                var entries = ChildObjects(read.Symbol).Where(child => AltiumEnum.NameOf((SCH.TObjectId)child.Internal_GetState_ObjectId()) == "eSheetEntry").Cast<SCH.ISch_SheetEntry>().ToArray();
                if (result.new_height_nm is { } height)
                {
                    var delta = height - read.Detail.height_nm;
                    ((SCH.ISch_RectangularGroup)read.Symbol).SetState_YSize(NativeUnits.NanometersToCoord(height));
                    // The file-name label sits below the bottom edge: move it down with the edge.
                    foreach (var label in ChildObjects(read.Symbol).Where(child => AltiumEnum.NameOf((SCH.TObjectId)child.Internal_GetState_ObjectId()) == "eSheetFileName"))
                    {
                        var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)label);
                        ((SCH.ISch_GraphicalObject)label).SetState_Location(new DXP.Point { X = at.X, Y = at.Y - NativeUnits.NanometersToCoord(delta) });
                    }
                }
                foreach (var op in parentOps)
                {
                    if (op.op == "add_entry")
                    {
                        var entry = AltiumCast.Sch<SCH.ISch_SheetEntry>(SCH.ISch_ServerInterfaceHelper.SchObjectFactory(server, AltiumEnum.Value<SCH.TObjectId>("eSheetEntry"), AltiumEnum.Value<SCH.TObjectCreationMode>("eCreate_Default")), "eSheetEntry")
                            ?? throw new ApiException(422, "SHEET_ENTRY_CREATE_FAILED", op.name);
                        entry.SetState_UniqueId(stableId + ":entry:" + op.name);
                        entry.SetState_Name(op.name);
                        entry.SetState_Side(op.side == "right" ? 1 : 0);
                        read.Symbol.AddSchObject(entry);
                        entry.SetState_DistanceFromTop(NativeUnits.NanometersToCoord(read.Detail.y_nm - op.at_nm![1]));
                        entry.SetState_IOType(op.io_type!.Value);
                        continue;
                    }
                    var existing = entries.FirstOrDefault(entry => entry.GetState_Name().Equals(op.name, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(422, "SHEET_ENTRY_NOT_FOUND", op.name);
                    if (op.op == "rename_entry")
                        existing.SetState_Name(op.to!);
                    else
                        existing.SetState_IOType(op.io_type!.Value);
                }
                var parentDocument = IClientHelper.GetDocumentByPath(client, path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
                parentDocument.SetModified(true);
                PcbPreSave.Clear(parentDocument);
                { parentDocument.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            }
            ClosePath(client, read.ChildPath);
            ClosePath(client, path);
            var reread = ReadSync(client, sheets, path, stableId);
            var replan = SheetHierarchyPlan.SyncPlan(reread.Detail, reread.PortRows, direction, ioFrom, renames);
            if (replan.state != "unchanged")
                throw new ApiException(422, "BLOCK_SYNC_READBACK_MISMATCH", "Re-plan after close/reopen is not unchanged.", replan);
            return new
            {
                status = "applied",
                plan,
                parent_sha256 = HashFile(path),
                child_sha256 = HashFile(read.ChildPath),
                parent_backup = parentBackup,
                child_backup = childBackup,
                readback = new { replan.state, entry_count = reread.Detail.entries.Length, port_count = reread.PortRows.Length },
                authority = "AD26 ISch_SheetSymbol/ISch_SheetEntry/ISch_Port typed setters and factory, close/reopen re-plan"
            };
        }
        catch (Exception applyError)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                ClosePath(client, read.ChildPath);
                ClosePath(client, path);
                if (childBackup is not null)
                    File.Copy(childBackup, read.ChildPath, true);
                if (parentBackup is not null)
                    File.Copy(parentBackup, path, true);
                reloaded &= priorChild?.ReloadRestored(client) ?? true;   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorChild?.Settle(client);
                rollbackVerified &= priorChild?.RollbackVerified(client, reloaded) ?? true;
                reloaded &= priorParent.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorParent.Settle(client);
                rollbackVerified &= priorParent.RollbackVerified(client, reloaded);
            }
            catch (Exception rollbackError) { throw new ApiException(500, "ROLLBACK_FAILED", "sync failed and rollback could not be completed.", new { parentBackup, childBackup, apply_error = applyError.Message, rollback_error = rollbackError.Message }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, new[] { parentBackup, childBackup });   // ROLLBACKSITES2
            throw new ApiException(422, "BLOCK_SYNC_ROLLED_BACK", "sync failed; both sheets were restored from their backups.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, error = applyError.Message, code = (applyError as ApiException)?.Code, details = (applyError as ApiException)?.Details });
        }
    }

    private static object InstanceJson(InstanceSpec spec) => new
    {
        stable_id = spec.StableId,
        mode = spec.Mode,
        name = spec.Name,
        file_name = spec.FileName,
        at_nm = spec.AtNm,
        size_nm = spec.SizeNm,
        entries = spec.Entries.Select(entry => new { stable_id = entry.StableId, name = entry.Name, side = entry.Side, io_type = entry.IoType, at_nm = entry.AtNm }).ToArray()
    };

    /// <summary>SchDocs one call opened itself, with the disk hash taken before the open and the read-only in-memory
    /// fingerprint taken right after it. CloseAll closes them; a modified one is first cleared without saving, and only
    /// when DocumentLifecycleCore.OpenedModifiedRefusal allows it (every tracked sheet is a read-only input of the call:
    /// a sheet the call writes is saved and closed first, and its readback open records the saved bytes).</summary>
    private sealed class JobSheets(IClient client)
    {
        private readonly List<(string Path, string? Hash, string? Fingerprint)> opened = [];
        internal List<object> Report { get; } = [];

        internal IServerDocument Open(string path)
        {
            if (IClientHelper.GetDocumentByPath(client, path) is { } existing)
                return existing;
            var hash = DocumentLifecycleCore.TryFileSha256(path);
            var document = IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
            opened.Add((Path.GetFullPath(path), hash, OpenedModifiedDocuments.InMemoryFingerprint(path)));
            return document;
        }

        internal void CloseAll()
        {
            foreach (var (path, hash, fingerprint) in opened)
            {
                if (IClientHelper.GetDocumentByPath(client, path) is not { } document)
                    continue;
                var modified = document.GetModified();
                if (modified)
                {
                    var refusal = DocumentLifecycleCore.OpenedModifiedRefusal(false, false, hash, DocumentLifecycleCore.TryFileSha256(path), fingerprint, OpenedModifiedDocuments.InMemoryFingerprint(path));
                    if (refusal is null)
                        document.SetModified(false);
                    if (refusal is not null || document.GetModified())
                    {
                        Report.Add(new { path = Path.GetFileName(path), action = "kept-modified", reason = refusal ?? "flag-not-cleared" });
                        continue;
                    }
                }
                try { ClosePath(client, path); }
                catch (ApiException) { Report.Add(new { path = Path.GetFileName(path), action = "close-failed", reason = (string?)null }); continue; }
                Report.Add(new { path = Path.GetFileName(path), action = modified ? "load-transient-cleared-closed" : "closed", reason = (string?)null });
            }
            opened.Clear();
        }
    }
}
