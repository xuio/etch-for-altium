using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class PcbGridActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.grids.inspect params", "path", "artifact_path");
        var context = Open(client, parameters);
        return InspectionArtifacts.Complete(parameters, Snapshot(context.Path, context.Board));
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.grids.apply params", "path", "expected_sha256", "units", "snap_grid_nm", "visible_grid_nm", "track_grid_nm", "via_grid_nm", "component_grid_nm", "custom_grids", "remove_custom_grids");
        var context = Open(client, parameters);
        DesignPcbStateActions.RequireWritablePcbDoc(client, context.Path);
        if (context.Document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified PcbDoc.");
        var expected = Required(parameters, "expected_sha256");
        var before = Hash(context.Path);
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbDoc changed after planning.", new
            {
                expected,
                actual = before
            });
        var backup = Backup(context.Path);
        var boardEx = (PCB.IPCB_BoardEx)(object)context.Board;
        var manager = PCB.IPCB_BoardExHelper.GetState_GridManager(boardEx) ?? throw new ApiException(422, "PCB_GRID_MANAGER_UNAVAILABLE", context.Path);
        var applied = new List<object>();
        var phase = "units";
        try
        {
            var units = (JsonFields.String(parameters, "units") ?? "mm").ToLowerInvariant();
            if (units is not ("mm" or "mil"))
                throw new ApiException(400, "PCB_UNITS_INVALID", "units must be mm or mil.");
            context.Board.SetState_DisplayUnit(units == "mm" ? (int)AltiumEnum.Value<PCB.TUnit>("eMetric") : (int)AltiumEnum.Value<PCB.TUnit>("eImperial"));
            applied.Add(new
            {
                op = "set-units",
                units
            });
            phase = "standard-grids";
            SetBoardGrid(parameters, "snap_grid_nm", value => context.Board.SetState_SnapGridSize(value), applied);
            SetBoardGrid(parameters, "visible_grid_nm", value => context.Board.SetState_VisibleGridSize(value), applied);
            SetBoardGrid(parameters, "track_grid_nm", value => context.Board.SetState_TrackGridSize(value), applied);
            SetBoardGrid(parameters, "via_grid_nm", value => context.Board.SetState_ViaGridSize(value), applied);
            SetBoardGrid(parameters, "component_grid_nm", value => context.Board.SetState_ComponentGridSize(value), applied);
            var removals = parameters.TryGetProperty("remove_custom_grids", out _) ? JsonFields.Strings(parameters, "remove_custom_grids") : [];
            manager.BeginUpdate();
            try
            {
                phase = "remove-custom-grids";
                foreach (var grid in Enumerate(manager).Where(grid => removals.Contains(grid.GetProperty_NameW(), StringComparer.OrdinalIgnoreCase)).ToArray())
                {
                    var name = grid.GetProperty_NameW();
                    manager.DeleteGrid(grid);
                    applied.Add(new
                    {
                        op = "remove-grid",
                        name
                    });
                }
                if (parameters.TryGetProperty("custom_grids", out var grids))
                {
                    if (grids.ValueKind != JsonValueKind.Array)
                        throw new ApiException(400, "CUSTOM_GRIDS_INVALID", "custom_grids must be an array.");
                    foreach (var spec in grids.EnumerateArray())
                    {
                        phase = "add-custom-grid:" + (JsonFields.String(spec, "name") ?? "?");
                        applied.Add(AddGrid(manager, spec));
                    }
                }
                phase = "resolve-priorities";
                manager.ResolveGridPriorities();
            }
            finally { manager.EndUpdate(); }
            phase = "save";
            context.Board.SetState_DocumentHasChanged();
            context.Document.SetModified(true);
            PcbPreSave.Clear(context.Document);
            { context.Document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            phase = "readback";
            var readback = Snapshot(context.Path, context.Board);
            return new
            {
                status = "succeeded",
                path = context.Path,
                backup,
                before_sha256 = before,
                after_sha256 = Hash(context.Path),
                applied,
                readback,
                authority = "AD26 typed IPCB_Board/IPCB_GridManager mutation and native save/readback"
            };
        }
        catch (Exception error) { try { IClientHelper.CloseDocument(client, context.Document); File.Copy(backup, context.Path, true); _ = IClientHelper.OpenDocument(client, "PCB", context.Path); } catch (Exception rollback) { throw new ApiException(500, "PCB_GRID_ROLLBACK_FAILED", "PCB grid mutation and rollback failed.", new { phase, error = error.Message, rollback = rollback.Message, backup }); } throw error is ApiException ? error : new ApiException(422, "PCB_GRID_APPLY_ROLLED_BACK", "PCB grid mutation failed; backup restored and reopened.", new { phase, error = error.Message, exception = error.GetType().FullName, backup }); }
    }

    private static object AddGrid(PCB.IPCB_GridManager manager, JsonElement spec)
    {
        JsonFields.Only(spec, "custom grid", "type", "name", "origin_nm", "enabled", "component_grid", "priority", "step_x_nm", "step_y_nm", "rotation_deg", "radial_step_nm", "angular_step_deg", "min_radius_nm", "max_radius_nm", "start_angle_deg", "end_angle_deg");
        var type = Required(spec, "type").ToLowerInvariant();
        var name = Required(spec, "name");
        if (Enumerate(manager).Any(grid => grid.GetProperty_NameW().Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(409, "PCB_GRID_EXISTS", name);
        PCB.IPCB_PlacementGrid grid = type switch
        {
            "cartesian" => PCB.IPCB_GridManagerHelper.AddCartesianGrid(manager),
            "radial" or "polar" => PCB.IPCB_GridManagerHelper.AddPolarGrid(manager),
            _ => throw new ApiException(400, "PCB_GRID_TYPE_INVALID", type)
        };
        grid.SetProperty_NameW(name);
        grid.SetProperty_Enabled(JsonFields.Bool(spec, "enabled", true));
        grid.SetProperty_ComponentGrid(JsonFields.Bool(spec, "component_grid", false));
        grid.SetProperty_DisplayUnit((int)AltiumEnum.Value<PCB.TUnit>("eMetric"));
        grid.SetProperty_Priority((uint)Math.Max(0, JsonFields.Int(spec, "priority", 0)));
        var origin = Point(spec, "origin_nm");
        PCB.IPCB_PlacementGridHelper.SetProperty_Origin(grid, new PCB.CoordPoint { X = NativeUnits.NanometersToCoord(origin[0]), Y = NativeUnits.NanometersToCoord(origin[1]) });
        if (type == "cartesian")
        {
            var cartesian = (PCB.IPCB_CartesianGrid)grid;
            cartesian.SetProperty_GridStepX(NativeUnits.NanometersToCoord(Positive(spec, "step_x_nm")));
            cartesian.SetProperty_GridStepY(NativeUnits.NanometersToCoord(Positive(spec, "step_y_nm")));
            cartesian.SetProperty_Rotation(Number(spec, "rotation_deg", 0));
        }
        else
        {
            var polar = (PCB.IPCB_PolarGrid)grid;
            polar.SetProperty_RadialStep(NativeUnits.NanometersToCoord(Positive(spec, "radial_step_nm")));
            polar.SetProperty_AngularStep(Number(spec, "angular_step_deg", 15));
            polar.SetProperty_MinRadius(NativeUnits.NanometersToCoord(NonNegative(spec, "min_radius_nm", 0)));
            polar.SetProperty_MaxRadius(NativeUnits.NanometersToCoord(Positive(spec, "max_radius_nm")));
            polar.SetProperty_StartAngle(Number(spec, "start_angle_deg", 0));
            polar.SetProperty_EndAngle(Number(spec, "end_angle_deg", 360));
        }
        return new
        {
            op = "add-grid",
            type,
            name
        };
    }
    private static object Snapshot(string path, PCB.IPCB_Board board)
    {
        var manager = PCB.IPCB_BoardExHelper.GetState_GridManager((PCB.IPCB_BoardEx)(object)board) ?? throw new ApiException(422, "PCB_GRID_MANAGER_UNAVAILABLE", path);
        var grids = Enumerate(manager).Select(grid => Grid(grid)).ToArray();
        return new
        {
            status = "succeeded",
            path,
            sha256 = Hash(path),
            units = board.Internal_GetState_DisplayUnit() == (int)AltiumEnum.Value<PCB.TUnit>("eMetric") ? "mm" : "mil",
            snap_grid_nm = Nm(board.GetState_SnapGridSize()),
            visible_grid_nm = Nm(board.GetState_VisibleGridSize()),
            track_grid_nm = Nm(board.GetState_TrackGridSize()),
            via_grid_nm = Nm(board.GetState_ViaGridSize()),
            component_grid_nm = Nm(board.GetState_ComponentGridSize()),
            custom_grid_count = grids.Length,
            custom_grids = grids,
            authority = "AD26 typed IPCB_Board/IPCB_GridManager readback"
        };
    }
    private static object Grid(PCB.IPCB_PlacementGrid grid)
    {
        var origin = PCB.IPCB_PlacementGridHelper.GetProperty_Origin(grid);
        var baseState = new
        {
            name = grid.GetProperty_NameW(),
            enabled = grid.GetProperty_Enabled(),
            component_grid = grid.GetProperty_ComponentGrid(),
            priority = grid.GetProperty_Priority(),
            is_default = grid.GetProperty_IsDefault(),
            origin_nm = new[] { Nm(origin.X), Nm(origin.Y) },
            units = PCB.IPCB_PlacementGridHelper.GetProperty_DisplayUnit(grid).ToString()
        };
        try
        {
            var p = (PCB.IPCB_PolarGrid)(object)grid;
            return new
            {
                type = "radial",
                common = baseState,
                radial_step_nm = Nm(p.GetProperty_RadialStep()),
                angular_step_deg = p.GetProperty_AngularStep(),
                min_radius_nm = Nm(p.GetProperty_MinRadius()),
                max_radius_nm = Nm(p.GetProperty_MaxRadius()),
                start_angle_deg = p.GetProperty_StartAngle(),
                end_angle_deg = p.GetProperty_EndAngle()
            };
        }
        catch (System.Runtime.InteropServices.COMException) { }
        try
        {
            var c = (PCB.IPCB_CartesianGrid)(object)grid;
            return new
            {
                type = "cartesian",
                common = baseState,
                step_x_nm = Nm(c.GetProperty_GridStepX()),
                step_y_nm = Nm(c.GetProperty_GridStepY()),
                rotation_deg = c.GetProperty_Rotation()
            };
        }
        catch (System.Runtime.InteropServices.COMException) { }
        return new
        {
            type = "generic",
            common = baseState
        };
    }
    private static PCB.IPCB_PlacementGrid[] Enumerate(PCB.IPCB_GridManager manager)
    {
        var iterator = PCB.IPCB_GridManagerHelper.CreatePlacementGridIterator(manager);
        iterator.SetFilter_IncludeGrids(true);
        iterator.SetFilter_IncludeStaticGuides(false);
        iterator.SetFilter_IncludeDynamicGuides(false);
        var values = new List<PCB.IPCB_PlacementGrid>();
        for (var value = PCB.IPCB_PlacementGridIteratorHelper.First(iterator); value is not null; value = PCB.IPCB_PlacementGridIteratorHelper.Next(iterator))
            values.Add(value);
        return values.ToArray();
    }
    private static (string Path, IServerDocument Document, PCB.IPCB_Board Board) Open(IClient client, JsonElement parameters)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        return (path, document, board);
    }
    private static void SetBoardGrid(JsonElement p, string name, Action<double> setter, List<object> applied)
    {
        if (!p.TryGetProperty(name, out var value))
            return;
        var nm = value.GetInt64();
        if (nm <= 0)
            throw new ApiException(400, "PCB_GRID_SIZE_INVALID", name);
        setter(NativeUnits.NanometersToCoord(nm));
        applied.Add(new
        {
            op = "set-grid",
            name,
            value_nm = nm
        });
    }
    private static long[] Point(JsonElement p, string name)
    {
        if (!p.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2)
            throw new ApiException(400, "PCB_GRID_ORIGIN_INVALID", name);
        return value.EnumerateArray().Select(item => item.GetInt64()).ToArray();
    }
    private static long Positive(JsonElement p, string name)
    {
        var value = p.GetProperty(name).GetInt64();
        if (value <= 0)
            throw new ApiException(400, "PCB_GRID_SIZE_INVALID", name);
        return value;
    }
    private static long NonNegative(JsonElement p, string name, long fallback) => p.TryGetProperty(name, out var value) ? value.GetInt64() : fallback; private static double Number(JsonElement p, string name, double fallback) => p.TryGetProperty(name, out var value) ? value.GetDouble() : fallback; private static long Nm(double value) => NativeUnits.CoordToNanometers(checked((int)Math.Round(value))); private static string Required(JsonElement p, string name) => JsonFields.String(p, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var result = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, result, false); Etch.ProviderData.RestartRollbackCore.Track(path, result); }
        return result;
    }
}
