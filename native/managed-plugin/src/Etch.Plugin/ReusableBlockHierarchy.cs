using System.IO;
using System.Text.Json;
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
        if ((IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path)) is null)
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
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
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
        var ports = ReadPorts(client, childPath, "schematic.block.from_sheet", out var sha);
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

    internal static object SheetFromSymbol(IClient client, JsonElement parameters, bool apply)
    {
        JsonFields.Only(parameters, "schematic.block.sheet_from_symbol params", "project_path", "path", "stable_id", "expected_sha256");
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        var path = RequirePath(parameters, "path", ".SchDoc");
        var stableId = RequiredString(parameters, "stable_id");
        var parentHash = HashFile(path);
        if (apply && !parentHash.Equals(RequiredString(parameters, "expected_sha256"), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", "SchDoc changed after planning.", new { expected = JsonFields.String(parameters, "expected_sha256"), actual = parentHash });
        if ((IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path)) is null)
            throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var symbol = AltiumCast.Sch<SCH.ISch_SheetSymbol>(RootObjects(schematic).FirstOrDefault(value => (value.GetState_UniqueId() ?? "").Equals(stableId, StringComparison.OrdinalIgnoreCase)), "eSheetSymbol", "eReuseSheetSymbol")
            ?? throw new ApiException(404, "SHEET_SYMBOL_NOT_FOUND", stableId);
        var detail = SheetSymbolDetail(symbol);
        if (string.IsNullOrWhiteSpace(detail.file_name) || Path.GetExtension(detail.file_name) is var ext && !ext.Equals(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "SHEET_SYMBOL_FILE_NAME_INVALID", detail.file_name);
        var childPath = ServerConfig.Load().RequireAllowedPath(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, detail.file_name)));
        var ports = SheetHierarchyPlan.PortsFromEntries(detail.entries);
        var inProject = project.DM_IndexOfSourceDocument(childPath) >= 0;
        List<object>? differences = File.Exists(childPath) ? SheetHierarchyPlan.PortDifferences(ports, ReadPorts(client, childPath, "schematic.block.sheet_from_symbol", out _)) : null;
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
        var projectBackup = Backup(projectPath);
        var created = false;
        try
        {
            if (state == "create")
            {
                ProjectScaffoldActions.CreateNativeDocument(client, "SCH", "SCH", childPath);
                created = true;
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
                child.DoSafeFileSave("");
                ClosePath(client, childPath);
            }
            if (!inProject)
            {
                project.DM_AddSourceDocument(childPath);
                var projectDocument = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", projectPath);
                projectDocument.SetModified(true);
                projectDocument.DoSafeFileSave("");
            }
            var readback = SheetHierarchyPlan.PortDifferences(ports, ReadPorts(client, childPath, "schematic.block.sheet_from_symbol readback", out var childHash));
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
            try
            {
                ClosePath(client, childPath);
                if (!inProject && project.DM_IndexOfSourceDocument(childPath) >= 0)
                    project.DM_RemoveSourceDocument(childPath);
                if (created && File.Exists(childPath))
                    File.Delete(childPath);
                File.Copy(projectBackup, projectPath, true);
            }
            catch (Exception rollbackError) { throw new ApiException(500, "ROLLBACK_FAILED", "sheet_from_symbol failed and rollback could not be completed.", new { projectBackup, apply_error = applyError.Message, rollback_error = rollbackError.Message }); }
            throw new ApiException(422, "SHEET_FROM_SYMBOL_ROLLED_BACK", "sheet_from_symbol failed; the new sheet was removed and the project file restored.", new { error = applyError.Message, code = (applyError as ApiException)?.Code, details = (applyError as ApiException)?.Details });
        }
    }

    private static (string Name, int IoType)[] ReadPorts(IClient client, string path, string action, out string sha)
    {
        sha = HashFile(path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
        var guard = ReadOnlyDocumentGuard.Begin(document, path, action, static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var ports = RootObjects(schematic).Select(value => AltiumCast.Sch<SCH.ISch_Port>(value, "ePort")).OfType<SCH.ISch_Port>()
            .Select(port => (port.GetState_Name() ?? "", (int)SCH.ISch_PortHelper.GetState_IOType(port))).Where(port => port.Item1.Length > 0).ToArray();
        guard.Seal(new { });
        return ports;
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
}
