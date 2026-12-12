using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;
using Importer = RT_Importer;
using NativeExchange = RT_DotNetExpImpInterface;

namespace Etch.Plugin;

/// <summary>Native CAD exchange boundary. Manufacturing formats deliberately route through OutJob.</summary>
internal static class PcbExchangeActions
{
    private static readonly Dictionary<string, string[]> ImportCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dxf"] = ["ImportDXF", "ImportDxf", "RunImporterManagerDialog"],
        ["idf"] = ["ImportIDF", "ImportIdf", "RunImporterManagerDialog"],
        ["ipc-2581"] = ["ImportIPC2581", "ImportIPC-2581", "RunImporterManagerDialog"]
    };
    private static readonly Dictionary<string, string[]> ExportCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dxf"] = ["ExportDXF", "ExportDxf"],
        ["idf"] = ["ExportIDF", "ExportIdf"],
        ["step"] = ["ExportSTEP", "ExportStep"]
    };
    // Altium 26.12 census of every native import route (pcb.exchange.discover plus the PCB:Import entry list). Only
    // DXF has a headless parser; the rest stay guarded until a dialog-free native route is proven on the host.
    private static readonly Dictionary<string, object> NativeImportRoutes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["idf"] = new { route = "PCB:Import entry 'IDF Board' (LoadIDF filter)", headless = false, reason = "the menu entry asks for the file in a modal dialog and the ImporterManager has no IDF controller; the typed RT_Workspace.IImportDocument.FileImport exists, but on 26.12 it raises a modal Warning while it imports, so it is not headless" },
        ["ipc-2581"] = new { route = "none", headless = false, reason = "no IPC-2581 importer is installed; IPC-2581 is export-only through an OutJob" }
    };
    // Formats Altium imports as a whole new project through an ImporterManager controller (the Import Wizard).
    private static readonly Dictionary<string, string> ProjectImporterControllers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kicad"] = "KiCad", ["eagle"] = "EAGLE", ["orcad"] = "Orcad", ["pads"] = "PADS", ["allegro"] = "AllegroPCB",
        ["pcad"] = "PCAD", ["p-cad"] = "PCAD", ["cadstar"] = "CADSTAR", ["expedition"] = "Expedition", ["dxdesigner"] = "DxDesigner"
    };
    private static readonly string[] OutJobFormats = ["gerber", "gerber-x2", "nc-drill", "odb++", "ipc-2581", "pick-place", "test-point", "bom", "parasolid", "vrml", "idf"];

    internal static object Discover(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.exchange.discover params", "probe_paths");
        client.StartServer("ImporterManager");
        var module = IClientHelper.GetServerModuleByName(client, "ImporterManager") ?? throw new ApiException(503, "IMPORTER_MANAGER_UNAVAILABLE", "AD26 ImporterManager server did not start.");
        var manager = module as Importer.IImporterManager_ServerInterface ?? throw new ApiException(503, "IMPORTER_MANAGER_INTERFACE_UNAVAILABLE", module.GetType().FullName ?? module.GetType().Name);
        var probes = parameters.TryGetProperty("probe_paths", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Select(value => ServerConfig.Load().RequireAllowedPath(value.GetString() ?? "")).ToArray() : Array.Empty<string>();
        var controllers = new List<object>();
        for (var index = 0; index < manager.Get_ControllerCount(); index++)
        {
            var controller = manager.Get_Controller(index);
            if (controller is null)
                continue;
            var kinds = new List<object>();
            for (var kindIndex = 0; kindIndex < controller.Get_SupportedDocKindCount(); kindIndex++)
                kinds.Add(new
                {
                    name = controller.Get_SupportedDocKindName(kindIndex),
                    description = controller.Get_SupportedDocKindDesc(kindIndex)
                });
            controllers.Add(new
            {
                index,
                name = controller.Get_Name(),
                description = controller.Get_Description(),
                enabled = controller.IsEnabled(),
                native_type = controller.GetType().FullName,
                document_kinds = kinds.ToArray(),
                probes = probes.Select(path => new { path, can_import = File.Exists(path) && controller.CanImportFile(path), document_kind = File.Exists(path) ? controller.GetDocKindForDocument(path) : null }).ToArray(),
                headless_contract = new
                {
                    create_importer_file = true,
                    analyze = true,
                    import = true,
                    interactive_options = controller.GetType().GetMethod("DisplayDialog") is not null // public-member-reflection
                }
            });
        }
        var pcbImportEntries = DynamicPcbImportEntries(client);
        var loadDxfStarted = false;
        object? loadDxfModule = null;
        string? loadDxfError = null;
        try
        {
            loadDxfStarted = client.StartServer("LoadDXF");
            loadDxfModule = IClientHelper.GetServerModuleByName(client, "LoadDXF");
        }
        catch (Exception ex) { loadDxfError = ex.Message; }
        return new
        {
            status = "inspected",
            controller_count = controllers.Count,
            controllers = controllers.ToArray(),
            pcb_import_entries = pcbImportEntries,
            dxf_entry = pcbImportEntries.FirstOrDefault(value => IsDxfCaption(value.Caption)),
            load_dxf = new
            {
                started = loadDxfStarted,
                module_available = loadDxfModule is not null,
                native_type = loadDxfModule?.GetType().FullName,
                direct_import_interface = loadDxfModule is NativeExchange.IExportImportInterface,
                error = loadDxfError
            },
            authority = "AD26 typed IImporterManager_ServerInterface plus PCB:Import GetCommandState inventory; no dialog invoked"
        };
    }

    internal static object Import(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.import params", "path", "expected_sha256", "format", "source_path", "units", "origin", "layer_map", "command_parameters", "default_line_width_nm", "point_diameter_nm", "curve_tolerance_nm", "offset_nm", "unmapped_layer_policy", "unsupported_entity_policy");
        ValidateCommandParameters(parameters);
        var boardPath = Path(parameters, "path");
        var expected = Required(parameters, "expected_sha256");
        var before = Hash(boardPath);
        if (!FileSha256.Matches(expected, before))
            throw new ApiException(409, "NATIVE_STATE_STALE", boardPath, new
            {
                expected,
                actual = before
            });
        var format = Required(parameters, "format").ToLowerInvariant();
        if (!ImportCommands.TryGetValue(format, out var aliases))
            throw new ApiException(400, "PCB_IMPORT_FORMAT_UNSUPPORTED", format, new
            {
                supported = ImportCommands.Keys,
                project_importer = ProjectImporterControllers.TryGetValue(format, out var controller)
                    ? new { controller, route = "ImporterManager controller; it creates a new Altium project rather than editing a PcbDoc", action = ProjectImportActions.Controllers.ContainsKey(format) ? "project.import" : null, probe = "pcb.exchange.discover probe_paths" }
                    : null
            });
        var source = ServerConfig.Load().RequireAllowedPath(Required(parameters, "source_path"));
        if (!File.Exists(source))
            throw new ApiException(404, "IMPORT_SOURCE_NOT_FOUND", source);
        ValidateMapping(parameters);
        // Non-DXF formats need a registered headless command. Resolve it before the board is opened, focused or
        // backed up, so a host without one refuses without touching the document.
        var nativeCommand = format == "dxf" ? default((string Process, string Server, string Command, IReadOnlyDictionary<string, string> DefaultParameters)?) : ResolveImportCommand(client, format, aliases);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, boardPath);   // CLOSEAUDIT1: a rollback reopens/re-shows an operator-open board
        var document = IClientHelper.GetDocumentByPath(client, boardPath) ?? IClientHelper.OpenDocument(client, "PCB", boardPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", boardPath);
        DesignPcbStateActions.RequireWritablePcbDoc(client, boardPath);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", boardPath);
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        var backup = Backup(boardPath);
        try
        {
            AutomationModule.ReportActivity("pcb.native-import", $"Importing {format}");
            object? importReadback = null;
            string commandProcess;
            IReadOnlyDictionary<string, string> commandDefaults;
            if (format == "dxf")
            {
                importReadback = NativeDxfImport.Apply(client, parameters, boardPath, source, document);
                commandProcess = "Altium.Dxf.CadFactory/IPCB";
                commandDefaults = new Dictionary<string, string>();
            }
            else
            {
                var command = nativeCommand!.Value;
                var defaults = new Dictionary<string, string> { { "FileName", source }, { "ImportFile", source }, { "Units", JsonFields.String(parameters, "units") ?? "Metric" }, { "Origin", JsonFields.String(parameters, "origin") ?? "Absolute" }, { "DisableDialog", "True" } };
                foreach (var pair in command.DefaultParameters)
                    defaults[pair.Key] = pair.Value;
                var processParameters = Parameters(parameters, defaults);
                NativeProcessPolicy.Dispatch(client, command.Process, ref processParameters, IClientHelper.GetCurrentView(client));
                System.Windows.Forms.Application.DoEvents();
                document.SetModified(true);
                commandProcess = command.Process;
                commandDefaults = command.DefaultParameters;
            }
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            Close(client, boardPath);
            if (IClientHelper.OpenDocument(client, "PCB", boardPath) is null)
                throw new ApiException(422, "PCBDOC_REOPEN_FAILED", boardPath);
            var after = Hash(boardPath);
            if (after == before)
                throw new ApiException(422, "NATIVE_IMPORT_NO_CHANGE", "Altium's importer completed without changing the PcbDoc.", new
                {
                    format,
                    command = commandProcess
                });
            var pcbReadback = PcbActions.Inspect(client, JsonSerializer.SerializeToElement(new
            {
                path = boardPath
            }, JsonOptions.Default));
            return new
            {
                status = "imported",
                format,
                path = boardPath,
                source_path = source,
                backup,
                input_sha256 = before,
                output_sha256 = after,
                command = commandProcess,
                command_parameters = commandDefaults,
                import_readback = importReadback,
                pcb_readback = pcbReadback,
                units = JsonFields.String(parameters, "units") ?? "Metric",
                origin = JsonFields.String(parameters, "origin") ?? "Absolute",
                layer_map = parameters.TryGetProperty("layer_map", out var map) ? map.Clone() : default(JsonElement?),
                authority = "installed AD26 Altium.Dxf parser or native exchange process plus typed IPCB mutation, safe-save and close/reopen readback"
            };
        }
        catch (Exception error) { var reloaded = true; var rollbackVerified = true; /* CLOSEAUDIT6: ROLLBACKVERIFY pattern */ try { Close(client, boardPath); File.Copy(backup, boardPath, true); reloaded &= priorDoc.ReloadRestored(client); priorDoc.Settle(client); rollbackVerified &= priorDoc.RollbackVerified(client, reloaded); } catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "PCB import and rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); } var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT6D */ throw new ApiException(422, "PCB_IMPORT_ROLLED_BACK", "Native import failed; original PcbDoc restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup }); }
    }

    internal static object Export(IClient client, JsonElement parameters)
    {
        var format = JsonFields.String(parameters, "format")?.ToLowerInvariant() ?? throw new ApiException(400, "FIELD_REQUIRED", "format");
        if (OutJobFormats.Contains(format, StringComparer.OrdinalIgnoreCase))
        {
            JsonFields.Only(parameters, "pcb.export OutJob params", "format", "project_path", "outjob_path", "output_directory", "output_kind", "output_medium", "variant_name");
            var request = new Dictionary<string, object?> { { "project_path", Required(parameters, "project_path") }, { "path", Required(parameters, "outjob_path") }, { "output_directory", Required(parameters, "output_directory") }, { "output_kind", JsonFields.String(parameters, "output_kind") ?? "folder" }, { "output_medium", Required(parameters, "output_medium") }, { "overwrite_existing", true }, { "open_output", false } };
            // outjob.run refuses a JSON null variant_name, so forward it only when the caller gave one.
            if (JsonFields.String(parameters, "variant_name") is { } variant)
                request["variant_name"] = variant;
            return OutJobActions.Run(client, JsonSerializer.SerializeToElement(request, JsonOptions.Default));
        }
        if (format == "step" && parameters.TryGetProperty("project_path", out _))
        {
            // Altium 26.12 registers no ExportSTEP/ExportStep process; STEP is the ExportSTEP outputer of a project OutJob
            // (outjob.outputs.apply kind "step" adds one), generated through IWSM_Outputer with all pad holes.
            JsonFields.Only(parameters, "pcb.export STEP OutJob params", "format", "project_path", "outjob_path", "output_directory");
            var request = new Dictionary<string, object?> { { "project_path", Required(parameters, "project_path") }, { "outjob_path", Required(parameters, "outjob_path") }, { "output_directory", Required(parameters, "output_directory") } };
            return McadActions.ExportStep(client, JsonSerializer.SerializeToElement(request, JsonOptions.Default));
        }
        if (format == "dxf" && parameters.TryGetProperty("project_path", out _))
            return ExportDxfOutJob(client, parameters);
        JsonFields.Only(parameters, "pcb.export params", "format", "path", "output_path", "units", "origin", "layer_map", "command_parameters");
        ValidateCommandParameters(parameters);
        var boardPath = Path(parameters, "path");
        if (!ExportCommands.TryGetValue(format, out var aliases))
            throw new ApiException(400, "PCB_EXPORT_FORMAT_UNSUPPORTED", format, new
            {
                native_direct = ExportCommands.Keys,
                outjob = OutJobFormats
            });
        var output = ServerConfig.Load().RequireAllowedPath(Required(parameters, "output_path"));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(output)!);
        ValidateMapping(parameters);
        var before = File.Exists(output) ? Hash(output) : null;
        // Resolve the native command before the board is opened or focused: a host without one refuses untouched.
        (string Process, string Server, string Command, IReadOnlyDictionary<string, string> DefaultParameters) command;
        try { command = ResolveCommand(client, aliases); }
        catch (ApiException error) when (format == "dxf" && error.Code == "NATIVE_EXCHANGE_COMMAND_NOT_REGISTERED")
        {
            throw new ApiException(409, "DXF_EXPORT_NEEDS_OUTJOB", "This Altium registers no direct DXF export command; board DXF/DWG is exported by a project OutJob's 'Export AutoCAD dwg/dxf PCB' output. The board was not opened.", new
            {
                aliases,
                route = "outjob.outputs.apply outputs [{kind: \"mcad\", type: \"dxf\"}] adds the 'Export AutoCAD dwg/dxf PCB' output to a project OutJob; then pcb.export format=dxf with project_path, outjob_path, output_directory and output_medium"
            });
        }
        catch (ApiException error) when (format == "step" && error.Code == "NATIVE_EXCHANGE_COMMAND_NOT_REGISTERED")
        {
            throw new ApiException(409, "STEP_EXPORT_NEEDS_OUTJOB", "This Altium registers no STEP export command; STEP is exported through a project OutJob's ExportSTEP outputer. The board was not opened.", new
            {
                aliases,
                route = "outjob.outputs.apply outputs [{kind: \"step\"}], then pcb.export format=step with project_path, outjob_path and output_directory (or pcb.mcad.export_step)"
            });
        }
        var document = IClientHelper.GetDocumentByPath(client, boardPath) ?? IClientHelper.OpenDocument(client, "PCB", boardPath) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", boardPath);
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        var processParameters = Parameters(parameters, new Dictionary<string, string> { { "FileName", output }, { "OutputFile", output }, { "Units", JsonFields.String(parameters, "units") ?? "Metric" }, { "Origin", JsonFields.String(parameters, "origin") ?? "Absolute" }, { "DisableDialog", "True" } });
        AutomationModule.ReportActivity("pcb.native-export", $"Exporting {format}");
        NativeProcessPolicy.Dispatch(client, command.Process, ref processParameters, IClientHelper.GetCurrentView(client));
        System.Windows.Forms.Application.DoEvents();
        if (!File.Exists(output) || new FileInfo(output).Length == 0)
            throw new ApiException(422, "NATIVE_EXPORT_MISSING", output, new
            {
                command = command.Process
            });
        var after = Hash(output);
        if (before == after)
            throw new ApiException(422, "NATIVE_EXPORT_NOT_FRESH", output);
        return new
        {
            status = "exported",
            format,
            path = boardPath,
            output_path = output,
            bytes = new FileInfo(output).Length,
            sha256 = after,
            command = command.Process,
            authority = "installed AD26 native exporter process plus fresh non-empty content-addressed artifact"
        };
    }

    /// <summary>Board DXF/DWG through a project OutJob's 'Export AutoCAD dwg/dxf PCB' output (26.12 has no direct export
    /// process), then a readback of every fresh .dxf/.dwg with the installed Altium.Dxf parser: the file must open and hold
    /// a model-space entity or a layer besides the default 0. Proven live on 26.12.</summary>
    private static object ExportDxfOutJob(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.export DXF OutJob params", "format", "project_path", "outjob_path", "output_directory", "output_medium", "variant_name");
        var outputDirectory = ServerConfig.Load().RequireAllowedPath(Required(parameters, "output_directory"));
        var request = new Dictionary<string, object?> { { "project_path", Required(parameters, "project_path") }, { "path", Required(parameters, "outjob_path") }, { "output_directory", outputDirectory }, { "output_kind", "folder" }, { "output_medium", Required(parameters, "output_medium") }, { "overwrite_existing", true }, { "open_output", false } };
        if (JsonFields.String(parameters, "variant_name") is { } variant)
            request["variant_name"] = variant;
        var before = DxfFiles(outputDirectory).ToDictionary(file => file.Path, file => (file.Sha256, file.WriteTicks), StringComparer.OrdinalIgnoreCase);
        var run = OutJobActions.Run(client, JsonSerializer.SerializeToElement(request, JsonOptions.Default));
        var fresh = Etch.ProviderData.BoardSweepCore.FreshDxfFiles(before, DxfFiles(outputDirectory));
        if (fresh.Length == 0)
            throw new ApiException(422, "DXF_EXPORT_MISSING", "The OutJob ran but wrote no fresh .dxf/.dwg file; check that it holds an 'Export AutoCAD dwg/dxf PCB' output in the given container.", new { output_directory = outputDirectory, run });
        var files = fresh.Select(path => (path, content: NativeDxfImport.ReadContent(path))).Select(item => new { item.path, bytes = new FileInfo(item.path).Length, sha256 = Hash(item.path), layers = item.content.Layers, model_space_entities = item.content.ModelSpaceEntities }).ToArray();
        if (files.FirstOrDefault(file => !Etch.ProviderData.BoardSweepCore.DxfHasContent(file.layers, file.model_space_entities)) is { } empty)
            throw new ApiException(422, "DXF_EXPORT_EMPTY", "An exported DXF/DWG has no model-space entity and no layer besides the default 0.", new { empty.path, empty.layers, run });
        return new
        {
            status = "exported",
            format = "dxf",
            output_directory = outputDirectory,
            files,
            outjob = run,
            authority = "an OutJob 'Export AutoCAD dwg/dxf PCB' output run through outjob.run, plus Altium.Dxf parser readback of every fresh file (model-space entity or a layer besides 0)"
        };
    }

    private static (string Path, string Sha256, long WriteTicks)[] DxfFiles(string directory) => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(Etch.ProviderData.BoardSweepCore.IsDxfOutput)
            .Select(path => (path, Hash(path), File.GetLastWriteTimeUtc(path).Ticks)).ToArray()
        : [];

    private static (string Process, string Server, string Command, IReadOnlyDictionary<string, string> DefaultParameters) ResolveCommand(IClient client, string[] aliases)
    {
        foreach (var serverName in new[] { "PCB", "DXP", "WorkspaceManager", "IPC2581", "ImporterManager" })
        {
            var server = IClientHelper.GetServerRecordByName(client, serverName);
            if (server is null)
                continue;
            for (var i = 0; i < server.GetCommandCount(); i++)
            {
                var command = IServerRecordHelper.GetCommand(server, i);
                var id = command?.GetOriginalId();
                // AD26 registers this command, but it always opens the modal Importer Manager.
                // A headless endpoint must never invoke it and pretend that DisableDialog was honored.
                if (string.Equals(id, "RunImporterManagerDialog", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (id is not null && aliases.Contains(id, StringComparer.OrdinalIgnoreCase))
                    return (serverName + ":" + id, serverName, id, new Dictionary<string, string>());
            }
        }
        if (aliases.Contains("RunImporterManagerDialog", StringComparer.OrdinalIgnoreCase))
            throw new ApiException(409, "HEADLESS_NATIVE_IMPORT_UNAVAILABLE", "Installed AD26 exposes only the modal Importer Manager; no format-specific headless native import command is registered.", new
            {
                interactive_process = "ImporterManager:RunImporterManagerDialog",
                aliases
            });
        throw new ApiException(409, "NATIVE_EXCHANGE_COMMAND_NOT_REGISTERED", "Installed AD26 does not expose the required importer/exporter command.", new
        {
            aliases
        });
    }

    private static (string Process, string Server, string Command, IReadOnlyDictionary<string, string> DefaultParameters) ResolveImportCommand(IClient client, string format, string[] aliases)
    {
        try { return ResolveCommand(client, aliases); }
        catch (ApiException error) when (error.Code is "HEADLESS_NATIVE_IMPORT_UNAVAILABLE" or "NATIVE_EXCHANGE_COMMAND_NOT_REGISTERED")
        {
            throw new ApiException(409, "HEADLESS_NATIVE_IMPORT_UNAVAILABLE", $"Installed Altium has no headless native {format} importer; the PcbDoc was not opened or changed.", new
            {
                format,
                aliases,
                native_route = NativeImportRoutes.GetValueOrDefault(format),
                cause = error.Code
            });
        }
    }

    private sealed record DynamicImportEntry(int Index, string Caption, bool Enabled, bool Visible, string ImageFile);

    private static DynamicImportEntry[] DynamicPcbImportEntries(IClient client)
    {
        var launcher = (IProcessLauncher)client;
        var view = IClientHelper.GetCurrentView(client);
        var result = new List<DynamicImportEntry>();
        for (var index = 1; index <= 30; index++)
        {
            var parameters = "Index=" + index;
            var enabled = false;
            var check = false;
            var visible = false;
            var caption = "";
            var image = "";
            try
            {
                IProcessLauncherHelper.GetCommandState(launcher, "PCB:Import", ref parameters, view, ref enabled, ref check, ref visible, ref caption, ref image);
            }
            catch { continue; }
            if (visible && !string.IsNullOrWhiteSpace(caption))
                result.Add(new(index, caption, enabled, visible, image));
        }
        return result.ToArray();
    }

    private static bool IsDxfCaption(string caption) => caption.Contains("DXF", StringComparison.OrdinalIgnoreCase) || caption.Contains("DWG", StringComparison.OrdinalIgnoreCase) || caption.Contains("AutoCAD", StringComparison.OrdinalIgnoreCase);

    private static (string Process, string Server, string Command, IReadOnlyDictionary<string, string> DefaultParameters) ResolveDxfCommand(IClient client)
    {
        var entries = DynamicPcbImportEntries(client);
        var entry = entries.FirstOrDefault(value => IsDxfCaption(value.Caption));
        if (entry is null)
            throw new ApiException(409, "NATIVE_DXF_IMPORT_NOT_REGISTERED", "AD26's dynamic PCB importer list has no enabled DXF/DWG entry.", new
            {
                entries
            });
        if (!entry.Enabled)
            throw new ApiException(409, "NATIVE_DXF_IMPORT_DISABLED", "AD26 registered DXF/DWG import, but it is disabled for the active document.", entry);
        return ("PCB:Import", "PCB", "Import", new Dictionary<string, string> { { "Index", entry.Index.ToString(System.Globalization.CultureInfo.InvariantCulture) } });
    }
    /// <summary>The command_parameters guard. Import and Export run it first, before a document is opened, a folder
    /// is created or an exporter command is looked up, so it holds on a host without that command too.</summary>
    private static void ValidateCommandParameters(JsonElement request)
    {
        if (!request.TryGetProperty("command_parameters", out var values))
            return;
        if (values.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_FIELD_TYPE", "command_parameters must be an object.");
        foreach (var pair in values.EnumerateObject())
        {
            if (pair.Value.ValueKind != JsonValueKind.String)
                throw new ApiException(400, "INVALID_COMMAND_PARAMETER", pair.Name);
            if (Etch.ProviderData.OutputFolderCore.IsPathProcessParameter(pair.Name))
                throw new ApiException(400, "COMMAND_PARAMETER_PATH_FORBIDDEN", $"command_parameters may not set {pair.Name}: the action sets file and folder parameters from its checked output_path or source.");
            if (pair.Name.Contains('|') || (pair.Value.GetString() ?? "").IndexOfAny(['|', '\r', '\n']) >= 0)
                throw new ApiException(400, "PROCESS_PARAMETER_DELIMITER_FORBIDDEN", pair.Name);
        }
    }

    private static string Parameters(JsonElement request, Dictionary<string, string> defaults)
    {
        ValidateCommandParameters(request);
        if (request.TryGetProperty("command_parameters", out var values))
            foreach (var pair in values.EnumerateObject())
                defaults[pair.Name] = pair.Value.GetString() ?? "";
        foreach (var pair in defaults)
            if (pair.Key.Contains('|') || pair.Value.Contains('|') || pair.Value.Contains('\r') || pair.Value.Contains('\n'))
                throw new ApiException(400, "PROCESS_PARAMETER_DELIMITER_FORBIDDEN", pair.Key);
        return string.Join("|", defaults.Select(pair => pair.Key + "=" + pair.Value));
    }
    private static void ValidateMapping(JsonElement p)
    {
        var units = JsonFields.String(p, "units") ?? "Metric";
        if (units is not ("Metric" or "Imperial" or "Millimeter" or "Inch"))
            throw new ApiException(400, "EXCHANGE_UNITS_INVALID", units);
        var origin = JsonFields.String(p, "origin") ?? "Absolute";
        if (origin is not ("Absolute" or "User" or "Relative"))
            throw new ApiException(400, "EXCHANGE_ORIGIN_INVALID", origin);
        if (p.TryGetProperty("layer_map", out var map) && (map.ValueKind != JsonValueKind.Object || map.EnumerateObject().Any(v => v.Value.ValueKind != JsonValueKind.String)))
            throw new ApiException(400, "LAYER_MAP_INVALID", "layer_map values must be native layer names.");
    }
    private static string Path(JsonElement p, string name)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(p, name));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        return path;
    }
    private static string Required(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Backup(string path)
    {
        var root = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = System.IO.Path.Combine(root, System.IO.Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var doc = IClientHelper.GetDocumentByPath(client, path);
            if (doc is null)
                return;
            ForegroundLease.CloseDocument(client, doc);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }
}
