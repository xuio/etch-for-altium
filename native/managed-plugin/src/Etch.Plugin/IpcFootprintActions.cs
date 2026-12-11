using System.Diagnostics;
using System.Collections.Concurrent;
using System.IO;
using Etch.ProviderData;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using System.Reflection;
using System.Globalization;
using System.Text.RegularExpressions;
using DXP;
using EDP;

namespace Etch.Plugin;

internal static class IpcFootprintActions
{
    private const string ServerName = "FootprintWizard";
    private const string SingleCommand = "PCBLibCreate";
    private const string BatchCommand = "BatchPCBLibCreate";
    private const uint WmClose = 0x0010;
    private const uint WmSetFocus = 0x0007;
    private const uint WmSetText = 0x000C;
    private const uint BmClick = 0x00F5;
    private const uint BmGetCheck = 0x00F0;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmCommand = 0x0111;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const int VkRight = 0x27;
    private const int VkDown = 0x28;
    private const int VkReturn = 0x0D;
    private const int VkHome = 0x24;
    private const int VkEnd = 0x23;
    private const int MkLButton = 0x0001;
    private const uint EmSetSel = 0x00B1;
    private const uint EmReplaceSel = 0x00C2;
    private const uint CbSelectString = 0x014D;
    private const int BstChecked = 1;
    private static readonly IReadOnlyDictionary<string, string> PackageFamilies =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BGA"] = "BGA",
            ["BQFP"] = "BQFP",
            ["CAPAE"] = "CAPAE",
            ["CFP"] = "CFP",
            ["CHIPARRAY"] = "Chip Array",
            ["CHIP ARRAY"] = "Chip Array",
            ["DFN"] = "DFN",
            ["CHIP"] = "CHIP",
            ["CHIP2PINSM"] = "CHIP",
            ["CQFP"] = "CQFP",
            ["DPAK"] = "DPAK",
            ["LCC"] = "LCC",
            ["LEADLESSCC"] = "LCC",
            ["LGA"] = "LGA",
            ["MELF"] = "MELF",
            ["MELFCOMPONENTS"] = "MELF",
            ["MOLDED"] = "MOLDED",
            ["MOLDEDCOMPONENTS"] = "MOLDED",
            ["PLCC"] = "PLCC",
            ["PLCCSQ"] = "PLCC",
            ["PQFN"] = "PQFN",
            ["PQFP"] = "PQFP",
            ["QFP"] = "PQFP",
            ["PSON"] = "PSON",
            ["QFN"] = "QFN",
            ["QFN2ROW"] = "QFN-2ROW",
            ["QFN-2ROW"] = "QFN-2ROW",
            ["SODFL"] = "SODFL",
            ["SOIC"] = "SOIC",
            ["SOJ"] = "SOJ",
            ["SOICJ"] = "SOJ",
            ["SON"] = "SON",
            ["SOP"] = "SOP/TSOP",
            ["TSOP"] = "SOP/TSOP",
            ["SOP/TSOP"] = "SOP/TSOP",
            ["SOT143/343"] = "SOT143/343",
            ["SOT143_343"] = "SOT143/343",
            ["SOT143343"] = "SOT143/343",
            ["SOT223"] = "SOT223",
            ["SOT23"] = "SOT23",
            ["SOT89"] = "SOT89",
            ["SOTFL"] = "SOTFL",
            ["WIRE WOUND"] = "WIRE WOUND",
            ["WIREWOUND"] = "WIRE WOUND",
            ["PRECISIONWIREWOUND"] = "WIRE WOUND",
            ["CAN"] = "CAN",
            ["CAN-FM"] = "CAN-FM",
            ["CANFM"] = "CAN-FM",
            ["DIP"] = "DIP",
            ["FM"] = "FM",
            ["PCY"] = "PCY",
            ["SIP"] = "SIP",
            ["SOF"] = "SOF",
            ["ZIP"] = "ZIP"
        };
    private static readonly ConcurrentDictionary<string, SessionRecord> Sessions = new();
    private static readonly TimeSpan BatchQuietWindow = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan BatchSettleLimit = TimeSpan.FromSeconds(120);
    private static bool IsBatchWindowRecord(WindowRecord window) =>
        window.Children.Any(child => child.ClassName == "TXPBitBtn" && child.Caption == "Add Files") &&
        window.Children.Any(child => child.ClassName == "TXPBitBtn" && child.Caption == "Start");
    private static readonly ConcurrentDictionary<string, GenerationSession> GenerationSessions = new();
    private static readonly ConcurrentDictionary<string, byte> CancellationRequests = new();
    private static string ArmBatchDialogExpectation(string sessionId, string outputDirectory, DateTimeOffset deadlineUtc)
    {
        var root = Path.Combine(ServerConfig.Root, "ipc-batch-dialog-expectations");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, sessionId + ".json");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var value = new
        {
            schema = "org.etch.ipc-batch-dialog-expectation",
            version = "1.0.0",
            action = "ipc_footprint.batch",
            session_id = sessionId,
            process_id = Environment.ProcessId,
            candidate_only = true,
            output_directory = Path.GetFullPath(outputDirectory),
            deadline_utc = deadlineUtc
        };
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions.Indented));
        File.Move(temporary, path, true);
        return path;
    }

    private static void ReleaseBatchDialogExpectation(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) { AutomationModule.WriteDiagnostic("ipc-batch-dialog-expectation-cleanup", error.ToString()); }
    }

    internal static object Discover(IClient client)
    {
        var server = IClientHelper.GetServerRecordByName(client, ServerName);
        if (server is null)
            return new
            {
                installed = false,
                server = ServerName,
                commands = Array.Empty<object>(),
                authority = "AD26 IClient.GetServerRecordByName"
            };
        var commands = new List<object>();
        for (var index = 0; index < server.GetCommandCount(); index++)
        {
            var command = IServerRecordHelper.GetCommand(server, index);
            if (command is null)
                continue;
            var commandParameters = new List<object>();
            for (var parameterIndex = 0; parameterIndex < command.GetParameterCount(); parameterIndex++)
            {
                var parameter = command.GetParameter(parameterIndex);
                if (parameter is not null)
                    commandParameters.Add(new
                    {
                        index = parameterIndex,
                        value = parameter.ToString()
                    });
            }
            commands.Add(new
            {
                index,
                name = command.GetOriginalId(),
                summary = command.GetLongSummary(),
                parameter_count = command.GetParameterCount(),
                parameters = commandParameters
            });
        }
        return new
        {
            installed = true,
            server = server.GetName(),
            version = server.GetVersion(),
            description = server.GetDescription(),
            executable = server.GetExePath(),
            command_count = server.GetCommandCount(),
            commands,
            batch_process = $"{ServerName}:{BatchCommand}",
            interactive_process = $"{ServerName}:{SingleCommand}",
            batch_headless_status = "named-control-canary",
            authority = "AD26 IServerRecord typed registration readback"
        };
    }

    internal static object Options() => new
    {
        package_families = PackageFamilies.Values.Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
        accepted_tokens = PackageFamilies.OrderBy(pair => pair.Key).Select(pair => new { token = pair.Key, wizard_node = pair.Value }).ToArray(),
        primary_strategy = "native-batch-with-built-in-single-wizard-fallback",
        batch_package_families = PackageFamilies.Values.Where(value => !BatchCsvUnsupportedFamilies.Contains(value)).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
        batch_csv_unsupported_families = BatchCsvUnsupportedFamilies.Order().Select(value => new
        {
            family = value,
            reason = value == "SOF"
            ? "AD26 batch CSV parser rejects its exact installed SOF workbook and SOF is absent from the built-in single-footprint wizard; generation is explicitly unavailable"
            : "AD26 batch CSV parser rejects both the exact installed workbook token and its canonical no-space spelling; auto uses Altium's built-in single-footprint wizard"
        }).ToArray(),
        native_3d_model_families = PackageFamilies.Values.Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
        native_step_model_families = PackageFamilies.Values.Where(value => !NativeStepUnsupportedFamilies.Contains(value)).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
        native_step_unsupported_families = NativeStepUnsupportedFamilies.Order().Select(value => new { family = value, reason = "Altium AD26 built-in legacy THT batch generator creates embedded component-body geometry but emits no separate STEP file even when Produce STEP model is enabled" }).ToArray(),
        single_wizard_package_families = SingleWizardFamilies.Order().ToArray(),
        omitted_from_single_wizard = PackageFamilies.Values.Where(value => !SingleWizardFamilies.Contains(value)).Distinct(StringComparer.OrdinalIgnoreCase).Order().Select(value => new { family = value, reason = "not exposed by Altium's built-in single-footprint wizard; available only through Altium's built-in batch generator" }).ToArray(),
        density_levels = new[] { new { token="M",meaning="Most",wizard="Level A" },new { token="N",meaning="Nominal",wizard="Level B" },
            new { token="L",meaning="Least",wizard="Level C" } },
        density_level_default = "N",
        density_level_default_meaning = "general-purpose land pattern (Nominal / IPC Level B); ask for L (compact) or M (robust) explicitly",
        template_schema = LoadTemplateSchema(),
        template_contract_anomalies = TemplateContractAnomalies(),
        field_mapping = "The primary native-batch path passes every validated installed-template CSV directly to Altium. The single-wizard fallback consumes and reads back every nonblank package input field through its named editor/combo/checkbox/radio control.",
        generate_report_default = true,
        output_mode_default = "per-input-file",
        output_modes = new[] { "per-input-file", "per-footprint" },
        generate_3d_model_default = true,
        native_model_control = "Produce 3D/STEP model",
        native_dialog_control = "Generate STEP Model Preview",
        generate_3d_model_opt_out = "Set params.no_3d_model=true.",
        authority = "AD26 live wizard tree plus installed FootprintWizard package-frame inventory"
    };

    private static JsonElement LoadTemplateSchema()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Etch.IpcTemplateSchema.json")
            ?? throw new InvalidOperationException("IPC_TEMPLATE_SCHEMA_RESOURCE_MISSING");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }

    private static object[] TemplateContractAnomalies()
    {
        var schema = LoadTemplateSchema();
        var result = new List<object>();
        foreach (var package in schema.GetProperty("packages").EnumerateArray())
        {
            var token = package.GetProperty("token").GetString()!;
            var fields = package.GetProperty("fields").EnumerateArray().Select(value => value.GetString()!).ToArray();
            if (!PackageFamilies.TryGetValue(NormalizeFamilyToken(token), out var family) || !SingleWizardFamilies.Contains(family))
                continue;
            foreach (var legend in package.GetProperty("legends").EnumerateArray())
            {
                var section = legend.GetProperty("section").GetString() ?? "";
                if (!section.Contains("Package", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var name in legend.GetProperty("names").EnumerateArray().Select(value => value.GetString()!))
                    if (!fields.Any(field => CanonicalToken(field) == CanonicalToken(name)))
                        result.Add(new
                        {
                            token,
                            legend_name = name,
                            reason = "legend name is absent from the installed CSV header; not treated as an input field"
                        });
            }
        }
        return result.ToArray();
    }

    internal static object Batch(IClient client, JsonElement parameters)
    {
        var request = Validate(parameters);
        var items = request.InputFiles.SelectMany(ReadInputFile).ToArray();
        if (items.Length > 512)
            throw new ApiException(400, "IPC_QUEUE_TOO_LARGE", "A single IPC generation request is limited to 512 footprints.");
        var unsupported = items.Where(item => !SingleWizardFamilies.Contains(item.Family)).Select(item => item.Family).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
        var batchCsvUnsupported = items.Where(item => BatchCsvUnsupportedFamilies.Contains(item.Family)).Select(item => item.Family).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
        if (request.Strategy == "native-batch" && batchCsvUnsupported.Length > 0)
            throw new ApiException(409, "IPC_BATCH_CSV_UNSUPPORTED", "AD26's built-in batch CSV parser rejects this installed template token. Strategy=auto uses the built-in single-wizard fallback only where that family is exposed there; otherwise generation remains unavailable.", new
            {
                families = batchCsvUnsupported
            });
        var useNativeBatch = request.Strategy == "native-batch" || (request.Strategy == "auto" && batchCsvUnsupported.Length == 0);
        if (!request.ProbeOnly && !useNativeBatch)
        {
            if (unsupported.Length > 0)
                throw new ApiException(409, "IPC_SINGLE_WIZARD_UNSUPPORTED",
                "These installed AD26 batch-template families are not exposed by Altium's built-in single-footprint wizard and are omitted from the managed single-wizard queue.",
                new
                {
                    families = unsupported,
                    generated = false,
                    native_batch_available = "Use strategy=auto (default) or native-batch to run Altium's built-in batch generator."
                });
            return Generate(client, request, items);
        }
        var duplicateInputStem = request.InputFiles.GroupBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicateInputStem is not null && request.OutputMode == "per-input-file")
            throw new ApiException(409, "IPC_DUPLICATE_INPUT_STEM", $"Multiple batch inputs would create the same PcbLib: {duplicateInputStem.Key}");
        var sessionId = Guid.NewGuid().ToString("N");
        var driver = new DialogDriver(client, request, items, () => CancellationRequests.ContainsKey(sessionId));
        var expectsNative3d = !request.ProbeOnly && request.Generate3dModel;
        var session = new SessionRecord(sessionId, DateTimeOffset.UtcNow, "running", null, null, expectsNative3d);
        // Lease first, then the empty check (a run finishing between the two could otherwise leave its output here).
        var runStart = IpcOutputCleanup.BeginRun(request.OutputDirectory, request.ProbeOnly, () => AutomationModule.BeginExclusiveOperation("ipc-native-batch"));
        if (runStart.NonEmptyEntries is { } entries)
            throw new ApiException(409, "IPC_OUTPUT_DIRECTORY_NOT_EMPTY", "Native IPC batch generation requires a fresh empty output directory; a failed or canceled run removes only its own output, so these entries are from a successful run, another tool, or files Altium still held open. Use a new output_directory or empty this one.", new
            {
                request.OutputDirectory,
                entries
            });
        var lease = runStart.Lease!;
        var ownedLibraries = BatchLibraryPaths(request, items);
        Sessions[sessionId] = session;
        var dialogExpectationPath = ArmBatchDialogExpectation(sessionId, request.OutputDirectory, DateTimeOffset.UtcNow.AddSeconds(request.TimeoutSeconds));
        var stopwatch = Stopwatch.StartNew();
        Exception? invocationError = null;
        try
        {
            var launcher = (IProcessLauncher)client;
            var processParameters = string.Empty;
            launcher.PostMessage($"{ServerName}:{BatchCommand}", ref processParameters, null);
        }
        catch (Exception ex) { invocationError = ex; }
        stopwatch.Stop();
        if (invocationError is not null)
        {
            Sessions.TryRemove(sessionId, out _);
            ReleaseBatchDialogExpectation(dialogExpectationPath);
            var launchCleanup = request.ProbeOnly ? null : IpcOutputCleanup.CleanFailedRun(request.OutputDirectory, ownedLibraries, runStart.StartedUtc);
            lease.Dispose();
            throw new ApiException(500, "IPC_BATCH_PROCESS_FAILED", invocationError.Message,
                new
                {
                    exception = invocationError.GetType().FullName,
                    output_cleanup = launchCleanup
                });
        }
        _ = Task.Run(() =>
        {
            // The terminal status is published only after the cleanup below, so a poller that sees
            // "failed"/"canceled" also sees output_cleanup.
            SessionRecord? ended = null;
            try
            {
                var observation = driver.Run();
                ended = session with
                {
                    Status = observation.Succeeded ? "succeeded" : observation.Error == "IPC_BATCH_CANCELED" ? "canceled" : "failed",
                    Observation = observation,
                    Error = observation.Succeeded ? null : observation.Error
                };
            }
            catch (Exception ex)
            {
                var canceled = ex is OperationCanceledException || ex.Message.Equals("IPC_BATCH_CANCELED", StringComparison.OrdinalIgnoreCase);
                if (canceled)
                    driver.CancelAndCleanup();
                ended = session with
                {
                    Status = canceled ? "canceled" : "failed",
                    Error = ex.Message
                };
            }
            finally
            {
                CancellationRequests.TryRemove(sessionId, out _);
                ReleaseBatchDialogExpectation(dialogExpectationPath);
                // A failed or canceled run removes only what it can have written (expected PcbLibs, reports, STEP Models,
                // created or changed since the start) before the lease is released; anything else stays and is listed.
                // Closing the dialog does not stop Altium's generator: it can still write libraries and the report
                // for a few seconds, so cleanup waits until the batch window is gone and the folder is quiet.
                ended ??= session with { Status = "failed", Error = "IPC_BATCH_ENDED_WITHOUT_RESULT" };
                if (!request.ProbeOnly && ended.Status is "failed" or "canceled")
                {
                    var settle = IpcOutputCleanup.WaitForQuiet(request.OutputDirectory, BatchQuietWindow, BatchSettleLimit,
                        () => TopWindowsForCurrentProcess().Any(IsBatchWindowRecord));
                    var cleanup = IpcOutputCleanup.CleanFailedRun(request.OutputDirectory, ownedLibraries, runStart.StartedUtc) with { SettleMs = settle.WaitedMs, Settled = settle.Settled };
                    ended = ended with { OutputCleanup = cleanup };
                }
                Sessions[sessionId] = ended;
                lease.Dispose();
                TrimSessions();
            }
        });
        return new
        {
            session_id = sessionId,
            status = "running",
            mode = request.ProbeOnly ? "probe-only" : "generate",
            strategy = "sdk-hosted-native-batch-dialog",
            process = $"{ServerName}:{BatchCommand}",
            input_files = request.InputFiles,
            output_directory = request.OutputDirectory,
            output_mode = request.OutputMode,
            generate_report = request.GenerateReport,
            generate_3d_model = request.Generate3dModel,
            native_3d_expected_footprints = items.Where(item => request.Generate3dModel).Select(item => item.FootprintName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            native_step_expected_footprints = items.Where(item => request.Generate3dModel && !NativeStepUnsupportedFamilies.Contains(item.Family)).Select(item => item.FootprintName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            native_step_unsupported_footprints = items.Where(item => request.Generate3dModel && NativeStepUnsupportedFamilies.Contains(item.Family)).Select(item => item.FootprintName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            launch_elapsed_ms = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 3),
            productive_generation = !request.ProbeOnly,
            authority = "AD26 IClient/IProcessLauncher plus in-process native dialog driver"
        };
    }

    internal static object Generate(IClient client, JsonElement parameters) => Generate(client, Validate(parameters));

    private static object Generate(IClient client, BatchRequest request) => Generate(client, request, request.InputFiles.SelectMany(ReadInputFile).ToArray());

    private static object Generate(IClient client, BatchRequest request, IpcItem[] items)
    {
        if (items.Length == 0)
            throw new ApiException(400, "IPC_INPUT_EMPTY", "No footprint rows were found in the supplied IPC CSV files.");
        var duplicate = items.GroupBy(item => item.FootprintName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new ApiException(409, "IPC_DUPLICATE_FOOTPRINT", $"Duplicate footprint in IPC queue: {duplicate.Key}");
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new GenerationSession(sessionId, DateTimeOffset.UtcNow, "running", items.Length, 0, 0, [], null, new());
        var lease = AutomationModule.BeginExclusiveOperation("ipc-single-wizard-queue");
        GenerationSessions[sessionId] = session;
        _ = Task.Run(() => { try { RunSingleQueue(client, request, items, session); } finally { CancellationRequests.TryRemove(sessionId, out _); lease.Dispose(); TrimSessions(); } });
        return new
        {
            session_id = sessionId,
            status = "running",
            mode = "generate",
            strategy = "sdk-single-wizard-managed-queue",
            item_count = items.Length,
            input_files = request.InputFiles,
            output_directory = request.OutputDirectory,
            generate_3d_model = request.Generate3dModel,
            authority = "AD26 IProcessLauncher plus in-process wizard accessibility and typed IPCB_Library save/readback"
        };
    }

    internal static object LauncherProbe(IClient client)
    {
        var launcher = IClientHelper.GetCommandLauncher(client)
            ?? throw new ApiException(500, "PROCESS_LAUNCHER_UNAVAILABLE", "Altium command launcher is unavailable.");
        var processControl = IClientHelper.GetProcessControl(client);
        var guiManager = IClientHelper.GetGUIManager(client);
        var currentView = IClientHelper.GetCurrentView(client);
        var serverModule = IClientHelper.GetServerModuleByName(client, ServerName);
        var ownCommandLauncher = AutomationModule.OwnCommandLauncher;
        var candidates = new Dictionary<string, object?>
        {
            ["constructor-client"] = client,
            ["global-client"] = GlobalVars.Client,
            ["global-server"] = GlobalVars.Server,
            ["global-client-api"] = GlobalVars.ClientApi,
            ["client-command-launcher"] = launcher,
            ["gui-manager"] = guiManager,
            ["own-command-launcher"] = ownCommandLauncher
        };
        var methods = launcher.GetType().GetMethods().Where(method =>
                method.Name.Contains("Launch", StringComparison.OrdinalIgnoreCase) ||
                method.Name.Contains("Message", StringComparison.OrdinalIgnoreCase) ||
                method.Name.Contains("CommandState", StringComparison.OrdinalIgnoreCase))
            .Select(method => new
            {
                method.Name,
                parameters = method.GetParameters().Select(parameter => new
                {
                    parameter.Name,
                    type = parameter.ParameterType.FullName,
                    parameter.IsOut
                }).ToArray()
            }).ToArray();
        return new
        {
            launcher_type = launcher.GetType().FullName,
            launcher_interfaces = launcher.GetType().GetInterfaces().Select(type => type.FullName).ToArray(),
            is_process_launcher = launcher is IProcessLauncher,
            process_control_type = processControl?.GetType().FullName,
            process_control_interfaces = processControl?.GetType().GetInterfaces().Select(type => type.FullName).ToArray(),
            client_type = client.GetType().FullName,
            client_interfaces = client.GetType().GetInterfaces().Select(type => type.FullName).ToArray(),
            gui_manager_type = guiManager?.GetType().FullName,
            gui_manager_interfaces = guiManager?.GetType().GetInterfaces().Select(type => type.FullName).ToArray(),
            current_view_type = currentView?.GetType().FullName,
            current_view_interfaces = currentView?.GetType().GetInterfaces().Select(type => type.FullName).ToArray(),
            server_module_type = serverModule?.GetType().FullName,
            server_module_interfaces = serverModule?.GetType().GetInterfaces().Select(type => type.FullName).ToArray(),
            own_command_launcher_type = ownCommandLauncher?.GetType().FullName,
            own_command_launcher_is_process_launcher = ownCommandLauncher is IProcessLauncher,
            process_dispatch_candidates = candidates.Select(pair => ProbeProcessDispatcher(pair.Key, pair.Value)).ToArray(),
            methods,
            authority = "AD26 live ICommandLauncher typed instance"
        };
    }

    internal static object SingleProbe(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "ipc_footprint.single_probe params", "timeout_seconds", "package_type", "advance_to_finish", "press_finish", "target_page", "expand_density");
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "ipc_footprint.single_probe requires an object.");
        var timeout = JsonFields.Int(parameters, "timeout_seconds", 10);
        if (timeout < 2 || timeout > 30)
            throw new ApiException(400, "INVALID_TIMEOUT", "timeout_seconds must be between 2 and 30.");
        var package = JsonFields.String(parameters, "package_type");
        var advanceToFinish = JsonFields.Bool(parameters, "advance_to_finish", false);
        var pressFinish = JsonFields.Bool(parameters, "press_finish", false);
        var targetPage = JsonFields.Int(parameters, "target_page", -1);
        if (targetPage < -1 || targetPage > 15)
            throw new ApiException(400, "INVALID_TARGET_PAGE", "target_page must be -1 or between 0 and 15.");
        var expandDensity = JsonFields.Bool(parameters, "expand_density", false);
        var before = TopWindowsForCurrentProcess().Select(window => window.Handle).ToHashSet();
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new SessionRecord(sessionId, DateTimeOffset.UtcNow, "running", null, null, false);
        var launcher = (IProcessLauncher)client;
        var processParameters = string.Empty;
        launcher.PostMessage($"{ServerName}:{SingleCommand}", ref processParameters, null);
        var lease = AutomationModule.BeginExclusiveOperation("ipc-single-probe");
        Sessions[sessionId] = session;
        _ = Task.Run(() =>
        {
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(timeout);
                while (DateTime.UtcNow < deadline)
                {
                    var windows = TopWindowsForCurrentProcess();
                    var dialog = windows.Where(window => !before.Contains(window.Handle))
                        .OrderByDescending(window => window.Children.Count).FirstOrDefault();
                    if (dialog is not null)
                    {
                        Thread.Sleep(500);
                        windows = TopWindowsForCurrentProcess();
                        dialog = windows.FirstOrDefault(window => window.Handle == dialog.Handle) ?? dialog;
                        var next = dialog.Children.FirstOrDefault(item => item.ClassName == "TXPBitBtn" && item.Caption.Contains("Next", StringComparison.OrdinalIgnoreCase));
                        if (next is not null)
                            InvokeAutomation(new IntPtr(next.Handle));
                        Thread.Sleep(500);
                        windows = TopWindowsForCurrentProcess();
                        dialog = windows.FirstOrDefault(window => window.Handle == dialog.Handle) ?? dialog;
                        if (!string.IsNullOrWhiteSpace(package))
                        {
                            SelectAutomationItem(new IntPtr(dialog.Handle), "TreeNode " + package);
                            Thread.Sleep(150);
                            next = dialog.Children.FirstOrDefault(item => item.ClassName == "TXPBitBtn" && item.Caption.Contains("Next", StringComparison.OrdinalIgnoreCase));
                            if (next is not null)
                                InvokeAutomation(new IntPtr(next.Handle));
                            Thread.Sleep(500);
                            windows = TopWindowsForCurrentProcess();
                            dialog = windows.FirstOrDefault(window => window.Handle == dialog.Handle) ?? dialog;
                        }
                        if (advanceToFinish)
                        {
                            for (var step = 0; step < 16; step++)
                            {
                                if (targetPage >= 0 && step >= targetPage)
                                    break;
                                next = dialog.Children.FirstOrDefault(item => item.ClassName == "TXPBitBtn" && item.Caption.Contains("Next", StringComparison.OrdinalIgnoreCase));
                                if (next is null || !next.Enabled)
                                    break;
                                InvokeAutomation(new IntPtr(next.Handle));
                                Thread.Sleep(250);
                                windows = TopWindowsForCurrentProcess();
                                dialog = windows.FirstOrDefault(window => window.Handle == dialog.Handle) ?? dialog;
                            }
                        }
                        if (pressFinish)
                        {
                            var finish = dialog.Children.FirstOrDefault(item => item.ClassName == "TXPBitBtn" && item.Caption.Equals("Finish", StringComparison.OrdinalIgnoreCase));
                            if (finish is null || !finish.Enabled)
                                throw new InvalidOperationException("IPC_SINGLE_FINISH_UNAVAILABLE");
                            InvokeAutomation(new IntPtr(finish.Handle));
                            Thread.Sleep(1500);
                            windows = TopWindowsForCurrentProcess();
                            var remaining = windows.FirstOrDefault(window => window.Handle == dialog.Handle);
                            if (remaining is null)
                            {
                                var completed = new ProbeObservation(true, false, true, null, null, null, null, windows, [], [], [], [], new());
                                Sessions[sessionId] = session with
                                {
                                    Status = "succeeded",
                                    Observation = completed
                                };
                                return;
                            }
                            dialog = remaining;
                        }
                        if (expandDensity)
                            ExpandAutomationElement(new IntPtr(dialog.Handle), "cbDensityLevel");
                        Thread.Sleep(expandDensity ? 250 : 0);
                        var automation = ReadAutomationTree(new IntPtr(dialog.Handle));
                        var closed = dialog.ClassName == "TForm_FootprintWizard" && dialog.Visible
                            ? PostMessage(new IntPtr(dialog.Handle), WmClose, IntPtr.Zero, IntPtr.Zero) : true;
                        var observation = new ProbeObservation(true, closed, true, null, dialog.Handle, dialog.ClassName, dialog.Caption, windows, automation, [], [], [], new());
                        Sessions[sessionId] = session with
                        {
                            Status = "succeeded",
                            Observation = observation
                        };
                        return;
                    }
                    Thread.Sleep(25);
                }
                Sessions[sessionId] = session with
                {
                    Status = "failed",
                    Error = "IPC_SINGLE_DIALOG_NOT_FOUND"
                };
            }
            catch (Exception ex)
            {
                foreach (var window in TopWindowsForCurrentProcess().Where(window => window.ClassName == "TForm_FootprintWizard"))
                    PostMessage(new IntPtr(window.Handle), WmClose, IntPtr.Zero, IntPtr.Zero);
                Sessions[sessionId] = session with
                {
                    Status = "failed",
                    Error = ex.Message
                };
            }
            finally { lease.Dispose(); TrimSessions(); }
        });
        return new
        {
            session_id = sessionId,
            status = "running",
            process = $"{ServerName}:{SingleCommand}",
            authority = "AD26 IClient/IProcessLauncher"
        };
    }

    internal static object FinalizeFocused(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "ipc_footprint.finalize_focused params", "output_path");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("output_path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "OUTPUT_PATH_REQUIRED", "ipc_footprint.finalize_focused requires params.output_path.");
        var output = ServerConfig.Load().RequireAllowedPath(pathValue.GetString() ?? "");
        if (!output.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INVALID_OUTPUT_EXTENSION", "IPC output must be a .PcbLib file.");
        if (File.Exists(output))
            throw new ApiException(409, "OUTPUT_EXISTS", "Refusing to overwrite existing PcbLib: " + output);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var workspace = (IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace
            ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is unavailable.");
        // The project-panel focus, else the editor's current view: a free PcbLib shown by design.show (no project)
        // has no DM focus but is the PCB server's current library.
        var focused = IWorkspaceHelper.DM_FocusedDocument(workspace);
        var viewPath = focused is null ? WorkspaceActions.CurrentViewDocumentPath(client) : null;
        var sourcePath = focused?.DM_FullPath() ?? viewPath
            ?? throw new ApiException(404, "FOCUSED_DOCUMENT_NOT_FOUND", "No focused Altium document is available.");
        var focusedKind = focused?.DM_DocumentKind() ?? (sourcePath.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) ? "PCBLIB" : Path.GetExtension(sourcePath));
        if (!focusedKind.Equals("PCBLIB", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "FOCUSED_DOCUMENT_NOT_PCBLIB", "Focused document is not a PcbLib.", new
            {
                sourcePath,
                kind = focusedKind
            });
        var server = PCB.GlobalVars.PCBServer
            ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var library = PCB.IPCB_ServerInterfaceHelper.GetCurrentPCBLibrary(server)
            ?? throw new ApiException(404, "FOCUSED_PCB_LIBRARY_NOT_FOUND", "The focused PcbLib has no live IPCB_Library object.", new
            {
                sourcePath
            });
        var libraryPath = PCB.IPCB_LibraryHelper.GetState_Board(library)?.GetState_FileName();
        if (FocusedLibrarySource.Problem(sourcePath, libraryPath) is { } mismatch)
            throw new ApiException(409, FocusedLibrarySource.Code, mismatch, new { sourcePath, libraryPath });
        var current = PCB.IPCB_LibraryHelper.GetState_CurrentComponent(library)
            ?? throw new ApiException(404, "FOCUSED_FOOTPRINT_NOT_FOUND", "The focused PcbLib has no current footprint.", new
            {
                sourcePath
            });
        var componentName = current.GetState_Pattern();
        var saved = library.SaveComponentWithLibrary(componentName, output);
        if (!saved || !File.Exists(output))
            throw new ApiException(500, "IPC_PCBLIB_SAVE_FAILED", "IPCB_Library.SaveComponentWithLibrary did not create the requested PcbLib.", new
            {
                sourcePath,
                output,
                componentName,
                saved
            });
        var inspected = InspectGeneratedLibrary(output);
        return new
        {
            source_path = sourcePath,
            output_path = output,
            component_name = componentName,
            readback = inspected,
            authority = "AD26 IPCB_ServerInterface.GetCurrentPCBLibrary/IPCB_Library.SaveComponentWithLibrary plus typed IPCB_Library readback"
        };
    }

    private static object ProbeProcessDispatcher(string name, object? candidate)
    {
        if (candidate is null)
            return new
            {
                name,
                status = "null",
                type = (string?)null
            };
        var type = candidate.GetType().FullName;
        try
        {
            var process = (IProcessLauncher)candidate;
            var parameters = string.Empty;
            var enabled = false;
            var checkedState = false;
            var visible = false;
            var caption = string.Empty;
            var image = string.Empty;
            process.GetCommandState($"{ServerName}:{BatchCommand}", ref parameters, null,
                ref enabled, ref checkedState, ref visible, ref caption, ref image);
            return new
            {
                name,
                status = "callable",
                type,
                enabled,
                visible,
                caption,
                image
            };
        }
        catch (Exception ex)
        {
            return new
            {
                name,
                status = "rejected",
                type,
                error = ex.Message,
                hresult = ex.HResult
            };
        }
    }

    internal static object Status(JsonElement parameters)
    {
        JsonFields.Only(parameters, "ipc_footprint.status params", "session_id");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("session_id", out var value) || value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ApiException(400, "SESSION_ID_REQUIRED", "ipc_footprint.status requires params.session_id.");
        var id = value.GetString()!;
        if (id.Length != 32 || id.Any(character => !Uri.IsHexDigit(character)))
            throw new ApiException(400, "IPC_SESSION_ID_INVALID", "session_id must be a 32-character hexadecimal value.");
        if (!Sessions.TryGetValue(id, out var session))
        {
            if (GenerationSessions.TryGetValue(id, out var generation))
                return generation;
            throw new ApiException(404, "IPC_SESSION_NOT_FOUND", $"IPC session not found: {id}");
        }
        if (session.Status == "succeeded" && session.Observation is not null &&
           session.Observation.GeneratedLibraries.Any(item => item.ComponentCount < 0))
        {
            var stopwatch = Stopwatch.StartNew();
            var inspected = session.Observation.GeneratedLibraries.Select(item => InspectGeneratedLibrary(item.Path, session.Require3dModel)).ToList();
            stopwatch.Stop();
            var timings = new Dictionary<string, double>(session.Observation.TimingsMs)
            {
                ["native_readback"] = stopwatch.Elapsed.TotalMilliseconds
            };
            session = session with
            {
                Observation = session.Observation with
                {
                    GeneratedLibraries = inspected,
                    TimingsMs = timings
                }
            };
            Sessions[id] = session;
        }
        return session;
    }

    internal static object GenerationSummary(string id)
    {
        if (!GenerationSessions.TryGetValue(id, out var session))
            throw new ApiException(404, "IPC_SESSION_NOT_FOUND", $"IPC generation session not found: {id}");
        return session;
    }

    internal static object CancelSession(string id)
    {
        if (id.Length != 32 || id.Any(character => !Uri.IsHexDigit(character)))
            throw new ApiException(400, "IPC_SESSION_ID_INVALID", "session_id must be a 32-character hexadecimal value.");
        if (Sessions.TryGetValue(id, out var batch))
        {
            if (batch.Status is "succeeded" or "failed" or "canceled")
                return new
                {
                    session_id = id,
                    status = batch.Status,
                    cancellation_requested = false
                };
            CancellationRequests[id] = 1;
            Sessions[id] = batch with
            {
                Status = "canceling"
            };
            return new
            {
                session_id = id,
                status = "canceling",
                cancellation_requested = true
            };
        }
        if (GenerationSessions.TryGetValue(id, out var single))
        {
            if (single.Status is "succeeded" or "failed" or "canceled")
                return new
                {
                    session_id = id,
                    status = single.Status,
                    cancellation_requested = false
                };
            CancellationRequests[id] = 1;
            GenerationSessions[id] = single with
            {
                Status = "canceling"
            };
            return new
            {
                session_id = id,
                status = "canceling",
                cancellation_requested = true
            };
        }
        throw new ApiException(404, "IPC_SESSION_NOT_FOUND", $"IPC session not found: {id}");
    }

    internal static object SessionSummary(string id)
    {
        if (GenerationSessions.ContainsKey(id))
            return GenerationSummary(id);
        if (!Sessions.TryGetValue(id, out var session))
            throw new ApiException(404, "IPC_SESSION_NOT_FOUND", $"IPC session not found: {id}");
        var observation = session.Observation;
        return new
        {
            session_id = session.SessionId,
            created_utc = session.CreatedUtc,
            status = session.Status,
            error = session.Error,
            require_3d_model = session.Require3dModel,
            found = observation?.Found,
            close_posted = observation?.ClosePosted,
            succeeded = observation?.Succeeded,
            observation_error = observation?.Error,
            dialog_class = observation?.DialogClass,
            dialog_caption = observation?.DialogCaption,
            controls = observation?.Windows.FirstOrDefault(window => window.Handle == observation.DialogHandle)?.Children
                .Select(item => new { handle = item.Handle, class_name = item.ClassName, caption = item.Caption, control_id = item.ControlId, enabled = item.Enabled, visible = item.Visible }).ToArray() ?? [],
            automation = observation?.Automation ?? [],
            generated_libraries = observation?.GeneratedLibraries ?? [],
            step_files = observation?.StepFiles ?? [],
            report_files = observation?.ReportFiles ?? [],
            timings_ms = observation?.TimingsMs.Select(pair => new { name = pair.Key, value = Math.Round(pair.Value, 3) }).ToArray() ?? []
        };
    }

    private static void TrimSessions()
    {
        const int maximum = 512;
        foreach (var key in Sessions.Where(pair => pair.Value.Status != "running").OrderBy(pair => pair.Value.CreatedUtc).Take(Math.Max(0, Sessions.Count - maximum)).Select(pair => pair.Key).ToArray())
            Sessions.TryRemove(key, out _);
        foreach (var key in GenerationSessions.Where(pair => pair.Value.Status != "running").OrderBy(pair => pair.Value.CreatedUtc).Take(Math.Max(0, GenerationSessions.Count - maximum)).Select(pair => pair.Key).ToArray())
            GenerationSessions.TryRemove(key, out _);
    }

    private static BatchRequest Validate(JsonElement parameters)
    {
        JsonFields.Only(parameters, "ipc_footprint.batch params", "input_files", "output_directory", "probe_only", "timeout_seconds", "no_3d_model", "strategy", "produce_step_model", "generate_report", "output_mode");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("input_files", out var files) || files.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INPUT_FILES_REQUIRED", "ipc_footprint.batch requires params.input_files.");
        if (!parameters.TryGetProperty("output_directory", out var outputValue) || outputValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(outputValue.GetString()))
            throw new ApiException(400, "OUTPUT_DIRECTORY_REQUIRED", "ipc_footprint.batch requires params.output_directory.");
        var config = ServerConfig.Load();
        var inputFiles = new List<string>();
        var inputIndex = 0;
        foreach (var value in files.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
                throw new ApiException(400, "INVALID_FIELD_TYPE", $"input_files[{inputIndex}] must be a non-empty string.");
            inputFiles.Add(config.RequireAllowedPath(value.GetString()!));
            inputIndex++;
        }
        if (inputFiles.Count == 0)
            throw new ApiException(400, "INPUT_FILES_REQUIRED", "At least one IPC batch CSV is required.");
        foreach (var path in inputFiles)
        {
            if (!File.Exists(path))
                throw new ApiException(404, "INPUT_FILE_NOT_FOUND", $"IPC batch input not found: {path}");
            if (!path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "INVALID_INPUT_EXTENSION", $"IPC batch input must be CSV: {path}");
        }
        var outputDirectory = config.RequireAllowedPath(outputValue.GetString()!);
        Directory.CreateDirectory(outputDirectory);
        var probeOnly = JsonFields.Bool(parameters, "probe_only", true);
        var timeout = JsonFields.Int(parameters, "timeout_seconds", 900);
        if (timeout < 2 || timeout > 3600)
            throw new ApiException(400, "INVALID_TIMEOUT", "timeout_seconds must be between 2 and 3600.");
        if (parameters.TryGetProperty("produce_step_model", out _))
            throw new ApiException(400, "IPC_PARAMETER_RENAMED", "produce_step_model was replaced by no_3d_model; omit it for the default 3D body or set no_3d_model=true.");
        var generate3dModel = !JsonFields.Bool(parameters, "no_3d_model", false);
        var generateReport = JsonFields.Bool(parameters, "generate_report", true);
        var outputMode = (JsonFields.String(parameters, "output_mode", "per-input-file") ?? "per-input-file").ToLowerInvariant();
        if (outputMode is not ("per-input-file" or "per-footprint"))
            throw new ApiException(400, "IPC_OUTPUT_MODE_INVALID", outputMode);
        var strategy = (JsonFields.String(parameters, "strategy", "auto") ?? "auto").ToLowerInvariant();
        if (strategy is not ("auto" or "single-wizard" or "native-batch"))
            throw new ApiException(400, "IPC_STRATEGY_INVALID", strategy);
        return new BatchRequest([.. inputFiles], outputDirectory, probeOnly, timeout, generate3dModel, generateReport, outputMode, strategy);
    }

    private static IpcItem[] ReadInputFile(string path)
    {
        var lines = File.ReadAllLines(path).Select((text, index) => (text, line: index + 1)).Where(item => !string.IsNullOrWhiteSpace(item.text)).ToArray();
        if (lines.Length < 3)
            throw new ApiException(422, "IPC_CSV_INVALID", $"IPC CSV requires token, header, and data rows: {path}");
        var token = ParseCsvLine(lines[0].text, path, lines[0].line).FirstOrDefault()?.Trim() ?? "";
        var normalizedToken = NormalizeFamilyToken(token);
        if (!PackageFamilies.TryGetValue(normalizedToken, out var family))
            throw new ApiException(422, "IPC_PACKAGE_FAMILY_UNSUPPORTED", $"Unsupported IPC package-family token {token} in {path}.",
                new
                {
                    token,
                    supported = PackageFamilies.Keys.Order().ToArray()
                });
        var contract = TemplateContractFor(normalizedToken);
        var headers = ParseCsvLine(lines[1].text, path, lines[1].line).Select(value => value.Trim()).ToArray();
        if (headers.Any(string.IsNullOrWhiteSpace))
            throw new ApiException(422, "IPC_CSV_INVALID", $"IPC CSV contains an empty header: {path}:{lines[1].line}");
        var duplicateHeader = headers.GroupBy(value => value, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicateHeader is not null)
            throw new ApiException(422, "IPC_CSV_INVALID", $"IPC CSV contains duplicate header {duplicateHeader.Key}: {path}:{lines[1].line}");
        if (!headers.Contains("FootprintName", StringComparer.OrdinalIgnoreCase))
            throw new ApiException(422, "IPC_CSV_INVALID", $"IPC CSV requires a FootprintName header: {path}:{lines[1].line}");
        var unknownHeaders = headers.Where(value => !contract.AllFields.Contains(value)).Order().ToArray();
        if (unknownHeaders.Length > 0)
            throw new ApiException(422, "IPC_CSV_UNKNOWN_FIELD", $"IPC CSV contains fields that are not in the installed {contract.Token} template: {path}:{lines[1].line}", new
            {
                fields = unknownHeaders
            });
        var items = new List<IpcItem>();
        for (var lineIndex = 2; lineIndex < lines.Length; lineIndex++)
        {
            var values = ParseCsvLine(lines[lineIndex].text, path, lines[lineIndex].line);
            if (values.Count != headers.Length)
                throw new ApiException(422, "IPC_CSV_COLUMN_COUNT_MISMATCH", $"Expected {headers.Length} columns but found {values.Count}: {path}:{lines[lineIndex].line}");
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < headers.Length; index++)
                fields[headers[index]] = values[index].Trim();
            if (!fields.TryGetValue("FootprintName", out var name) || string.IsNullOrWhiteSpace(name))
                throw new ApiException(422, "IPC_FOOTPRINT_NAME_REQUIRED", $"FootprintName is blank: {path}:{lines[lineIndex].line}");
            var missing = contract.RequiredInputFields.Concat(BatchConditionalRequiredFields(contract.Token, fields)).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(field => !fields.TryGetValue(field, out var content) || string.IsNullOrWhiteSpace(content)).Order().ToArray();
            if (missing.Length > 0)
                throw new ApiException(422, "IPC_REQUIRED_FIELD_MISSING", $"Required {contract.Token} package fields are blank or absent: {path}:{lines[lineIndex].line}", new
                {
                    fields = missing
                });
            foreach (var pair in fields.Where(pair => !string.IsNullOrWhiteSpace(pair.Value)))
            {
                if (!contract.Formats.TryGetValue(pair.Key, out var format))
                    continue;
                if (format.Equals("Real", StringComparison.OrdinalIgnoreCase) && (!double.TryParse(pair.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) || !double.IsFinite(real)))
                    throw new ApiException(422, "IPC_FIELD_FORMAT_INVALID", $"{pair.Key} must be a finite real number: {path}:{lines[lineIndex].line}");
                if (format.Equals("Integer", StringComparison.OrdinalIgnoreCase) && !int.TryParse(pair.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    throw new ApiException(422, "IPC_FIELD_FORMAT_INVALID", $"{pair.Key} must be an integer: {path}:{lines[lineIndex].line}");
                var allowed = EnumTokens(format);
                if (pair.Key != "DensityLevel" && allowed.Length > 0 && !allowed.Contains(pair.Value, StringComparer.OrdinalIgnoreCase))
                    throw new ApiException(422, "IPC_FIELD_FORMAT_INVALID", $"{pair.Key} must be one of {string.Join(", ", allowed)}: {path}:{lines[lineIndex].line}");
            }
            if (fields.TryGetValue("DensityLevel", out var density))
            {
                if (string.IsNullOrWhiteSpace(density))
                    throw new ApiException(422, "IPC_DENSITY_REQUIRED", $"DensityLevel is required by Altium's built-in batch generator when its installed template exposes the column; use N (Nominal, etch's default) unless the design needs L or M: {path}:{lines[lineIndex].line}");
                if (density.Trim().ToUpperInvariant() is not ("M" or "N" or "L"))
                    throw new ApiException(422, "IPC_DENSITY_INVALID", $"DensityLevel must be M (Most/Level A), N (Nominal/Level B), or L (Least/Level C): {path}:{lines[lineIndex].line}");
            }
            CheckBallMatrix(contract.Token, fields, path, lines[lineIndex].line);
            items.Add(new IpcItem(family, contract.Token, name, fields, path, lines[lineIndex].line));
        }
        return items.ToArray();
    }

    /// <summary>BGA/LGA rows: Altium's generator removes the DepopulateBalls positions (and restores RepopulateBalls)
    /// only for MatrixType SD (Selectively Depopulated); with F it places every position and ignores both columns, so a
    /// footprint silently kept a ball the package does not have. Refused at input, as is a full matrix whose PinCount
    /// is not Nmax.</summary>
    internal static void CheckBallMatrix(string token, Dictionary<string, string> fields, string path, int line)
    {
        if (!token.Equals("BGA", StringComparison.OrdinalIgnoreCase) && !token.Equals("LGA", StringComparison.OrdinalIgnoreCase))
            return;
        var matrix = (fields.GetValueOrDefault("MatrixType") ?? "").Trim().ToUpperInvariant();
        var depopulate = (fields.GetValueOrDefault("DepopulateBalls") ?? "").Trim();
        var repopulate = (fields.GetValueOrDefault("RepopulateBalls") ?? "").Trim();
        if ((depopulate.Length > 0 || repopulate.Length > 0) && matrix != "SD")
            throw new ApiException(422, "IPC_DEPOPULATE_NEEDS_SD_MATRIX",
                $"DepopulateBalls/RepopulateBalls take effect only with MatrixType SD (Selectively Depopulated); with {matrix} Altium's generator places every ball position: {path}:{line}",
                new { matrix_type = matrix, depopulate_balls = depopulate, repopulate_balls = repopulate, use = "MatrixType=SD" });
        if (matrix == "F" && int.TryParse(fields.GetValueOrDefault("PinCount"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pins)
            && int.TryParse(fields.GetValueOrDefault("Nmax"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maximum) && pins != maximum)
            throw new ApiException(422, "IPC_FULL_MATRIX_PIN_COUNT_MISMATCH",
                $"A full matrix (MatrixType F) has every one of the Nmax={maximum} positions, but PinCount is {pins}; for missing balls use MatrixType SD with DepopulateBalls: {path}:{line}",
                new { pin_count = pins, nmax = maximum });
    }

    private static string[] BatchConditionalRequiredFields(string token, Dictionary<string, string> fields)
    {
        if (token.Equals("CFP", StringComparison.OrdinalIgnoreCase))
            return ["Lmin", "Lmax"];
        if (token.Equals("DFN", StringComparison.OrdinalIgnoreCase))
            return ["Amin", "A1max", "e1", "e"];
        if (token.Equals("PLCC", StringComparison.OrdinalIgnoreCase))
            return ["D2min", "D2max", "E2min", "E2max"];
        if (token.Equals("SOF", StringComparison.OrdinalIgnoreCase))
            return ["B1min", "B1max", "cmin", "cmax", "L1min", "L1max"];
        if (token.Equals("SOJ", StringComparison.OrdinalIgnoreCase))
            return ["E2min", "E2max", "Lmin", "Lmax"];
        if (token.Equals("CAN-FM", StringComparison.OrdinalIgnoreCase) && fields.TryGetValue("PinCount", out var countText) &&
           int.TryParse(countText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count > 2)
            return ["Cmin", "Cmax", "Alpha"];
        if (token.Equals("MELF", StringComparison.OrdinalIgnoreCase) && fields.TryGetValue("PackageType", out var packageType) && packageType.Equals("D", StringComparison.OrdinalIgnoreCase))
            return ["Cathode"];
        return [];
    }

    private static HashSet<string> InputFields(IpcItem item) => TemplateContractFor(item.TemplateToken).InputFields;

    private static TemplateContract TemplateContractFor(string token)
    {
        var canonical = CanonicalToken(token);
        var schema = LoadTemplateSchema();
        var package = schema.GetProperty("packages").EnumerateArray().FirstOrDefault(value => CanonicalToken(value.GetProperty("token").GetString() ?? "") == canonical);
        if (package.ValueKind == JsonValueKind.Undefined)
            throw new ApiException(500, "IPC_TEMPLATE_CONTRACT_MISSING", "The embedded installed-template contract has no entry for " + token);
        var packageToken = package.GetProperty("token").GetString()!;
        var all = package.GetProperty("fields").EnumerateArray().Select(value => value.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var input = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var formats = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var legend in package.GetProperty("legends").EnumerateArray())
        {
            var section = legend.GetProperty("section").GetString() ?? "";
            if (!section.Contains("Package", StringComparison.OrdinalIgnoreCase))
                continue;
            var isRequired = string.Equals(legend.GetProperty("required").GetString(), "Yes", StringComparison.OrdinalIgnoreCase);
            var format = legend.GetProperty("format").GetString() ?? "";
            foreach (var nameValue in legend.GetProperty("names").EnumerateArray())
            {
                var legendName = nameValue.GetString()!;
                var name = all.FirstOrDefault(candidate => CanonicalToken(candidate) == CanonicalToken(legendName));
                if (name is null)
                    continue; // Some installed legends contain redundant names absent from their own CSV header (for example PLCC PinCount).
                input.Add(name);
                formats[name] = format;
                if (isRequired)
                    required.Add(name);
            }
        }
        return new(packageToken, all, input, required, formats);
    }

    private static string CanonicalToken(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
    private static string[] EnumTokens(string format) => format.Contains(',') && format is not ("Real" or "Integer" or "String" or "Optional")
        ? format.Split(',').Select(value => value.Trim()).Where(value => value.Length > 0).ToArray() : [];

    private static List<string> ParseCsvLine(string line, string path, int lineNumber)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else
                    quoted = !quoted;
            }
            else if (character == ',' && !quoted)
            {
                values.Add(current.ToString());
                current.Clear();
            }
            else
                current.Append(character);
        }
        if (quoted)
            throw new ApiException(422, "IPC_CSV_UNTERMINATED_QUOTE", $"Unterminated quoted field: {path}:{lineNumber}");
        values.Add(current.ToString());
        return values;
    }

    private static void RunSingleQueue(IClient client, BatchRequest request, IpcItem[] items, GenerationSession initial)
    {
        var outputs = new List<GeneratedLibrary>();
        var timings = new Dictionary<string, double>();
        var total = Stopwatch.StartNew();
        try
        {
            for (var index = 0; index < items.Length; index++)
            {
                if (CancellationRequests.ContainsKey(initial.SessionId))
                    throw new OperationCanceledException("IPC_SINGLE_QUEUE_CANCELED");
                var item = items[index];
                var itemTimer = Stopwatch.StartNew();
                GenerationSessions[initial.SessionId] = initial with
                {
                    Completed = index,
                    Current = index,
                    Outputs = outputs.ToArray(),
                    TimingsMs = new(timings)
                };
                var baseline = TopWindowsForCurrentProcess().Select(window => window.Handle).ToHashSet();
                AutomationModule.InvokeOnMainThread(() =>
                {
                    var launcher = (IProcessLauncher)client;
                    var processParameters = string.Empty;
                    launcher.PostMessage($"{ServerName}:{SingleCommand}", ref processParameters, null);
                    return true;
                });
                var dialog = WaitForNewWizard(baseline, DateTime.UtcNow.AddSeconds(request.TimeoutSeconds));
                var appliedFields = DriveSingleWizard(dialog, item, DateTime.UtcNow.AddSeconds(request.TimeoutSeconds), request.Generate3dModel);
                var output = Path.Combine(request.OutputDirectory, item.FootprintName + ".PcbLib");
                if (File.Exists(output))
                    throw new ApiException(409, "OUTPUT_EXISTS", "Refusing to overwrite IPC output: " + output);
                var description = item.Fields.GetValueOrDefault("FootprintDescription") ?? "";
                var generated = AutomationModule.InvokeOnMainThread(() => SaveCurrentLibrary(client, output, item.FootprintName, description, request.Generate3dModel, appliedFields));
                outputs.Add(generated);
                itemTimer.Stop();
                timings[$"item_{index}"] = itemTimer.Elapsed.TotalMilliseconds;
            }
            total.Stop();
            timings["total"] = total.Elapsed.TotalMilliseconds;
            GenerationSessions[initial.SessionId] = initial with
            {
                Status = "succeeded",
                Completed = items.Length,
                Current = items.Length,
                Outputs = outputs.ToArray(),
                TimingsMs = timings
            };
        }
        catch (Exception ex)
        {
            foreach (var window in TopWindowsForCurrentProcess().Where(window => window.ClassName == "TForm_FootprintWizard"))
                PostMessage(new IntPtr(window.Handle), WmClose, IntPtr.Zero, IntPtr.Zero);
            total.Stop();
            timings["total"] = total.Elapsed.TotalMilliseconds;
            GenerationSessions[initial.SessionId] = initial with
            {
                Status = ex is OperationCanceledException ? "canceled" : "failed",
                Completed = outputs.Count,
                Outputs = outputs.ToArray(),
                Error = ex.Message,
                TimingsMs = timings
            };
        }
    }

    private static WindowRecord WaitForNewWizard(HashSet<long> baseline, DateTime deadline)
    {
        while (DateTime.UtcNow < deadline)
        {
            var dialog = TopWindowsForCurrentProcess().FirstOrDefault(window => window.ClassName == "TForm_FootprintWizard" && !baseline.Contains(window.Handle));
            if (dialog is not null)
            {
                Thread.Sleep(250);
                return TopWindowsForCurrentProcess().FirstOrDefault(window => window.Handle == dialog.Handle) ?? dialog;
            }
            Thread.Sleep(20);
        }
        throw new InvalidOperationException("IPC_SINGLE_DIALOG_NOT_FOUND");
    }

    private static string[] DriveSingleWizard(WindowRecord dialog, IpcItem item, DateTime deadline, bool generate3dModel)
    {
        var expected = InputFields(item).Where(name => item.Fields.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var applied = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "FootprintName" };
        var seenControls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var controlClaims = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var model3dControlApplied = false;
        var preview3dControlApplied = false;
        if (item.Fields.TryGetValue("FootprintDescription", out var description) && !string.IsNullOrWhiteSpace(description))
            applied.Add("FootprintDescription");
        ClickWizardButton(dialog, "Next");
        Thread.Sleep(200);
        dialog = RefreshWindow(dialog.Handle);
        SelectAutomationItem(new IntPtr(dialog.Handle), "TreeNode " + item.Family);
        Thread.Sleep(150);
        ClickWizardButton(dialog, "Next");
        Thread.Sleep(300);
        dialog = RefreshWindow(dialog.Handle);
        ApplyFields(dialog, item, expected, applied, seenControls, controlClaims);
        for (var step = 0; step < 16; step++)
        {
            dialog = RefreshWindow(dialog.Handle);
            ApplyFields(dialog, item, expected, applied, seenControls, controlClaims);
            ApplyDensity(dialog, item, expected, applied);
            model3dControlApplied |= TrySetCheckedByAutomationId(dialog, "CheckBox_Create3DModel", "Produce 3D/STEP model", generate3dModel);
            preview3dControlApplied |= TrySetCheckedByAutomationId(dialog, "CheckBox_GenerateStepModel", "Generate STEP Model Preview", generate3dModel);
            var next = dialog.Children.FirstOrDefault(child => child.ClassName == "TXPBitBtn" && child.Caption.Contains("Next", StringComparison.OrdinalIgnoreCase));
            if (next?.Enabled == true)
            {
                InvokeAutomation(new IntPtr(next.Handle));
                Thread.Sleep(150);
                continue;
            }
            var finish = dialog.Children.FirstOrDefault(child => child.ClassName == "TXPBitBtn" && child.Caption.Equals("Finish", StringComparison.OrdinalIgnoreCase));
            if (finish?.Enabled == true)
            {
                var missing = expected.Except(applied, StringComparer.OrdinalIgnoreCase).Order().ToArray();
                if (missing.Length > 0)
                    throw new InvalidOperationException($"IPC_FIELD_CONTROL_NOT_FOUND: {item.TemplateToken}:{string.Join(',', missing)}; SEEN_CONTROLS={string.Join('|', seenControls.Order(StringComparer.OrdinalIgnoreCase).Take(256))}");
                if (!model3dControlApplied || !preview3dControlApplied)
                    throw new InvalidOperationException($"IPC_3D_CONTROLS_INCOMPLETE: Produce 3D/STEP model={model3dControlApplied}; Generate STEP Model Preview={preview3dControlApplied}");
                InvokeAutomation(new IntPtr(finish.Handle));
                WaitForWindowClose(dialog.Handle, deadline);
                return applied.Order().ToArray();
            }
            throw new InvalidOperationException("IPC_SINGLE_FINAL_PAGE_INVALID");
        }
        throw new InvalidOperationException("IPC_SINGLE_FINISH_UNAVAILABLE");
    }

    private static void ApplyDensity(WindowRecord dialog, IpcItem item, HashSet<string> expected, HashSet<string> applied)
    {
        if (!expected.Contains("DensityLevel") || applied.Contains("DensityLevel") || !item.Fields.TryGetValue("DensityLevel", out var density) || string.IsNullOrWhiteSpace(density))
            return;
        var normalized = density.Trim().ToUpperInvariant();
        if (normalized is not ("M" or "N" or "L"))
            throw new InvalidOperationException("IPC_DENSITY_INVALID: " + density);
        var comboElement = FindAutomationElement(new IntPtr(dialog.Handle), "cbDensityLevel");
        if (comboElement is not null)
        {
            var labelPrefix = normalized switch
            {
                "M" => "Level A",
                "N" => "Level B",
                "L" => "Level C",
                _ => density
            };
            var combo = new IntPtr(comboElement.Current.NativeWindowHandle);
            if (combo == IntPtr.Zero)
                throw new InvalidOperationException("IPC_DENSITY_NATIVE_HANDLE_UNAVAILABLE");
            SetFocus(combo);
            var key = normalized == "M" ? VkHome : normalized == "L" ? VkEnd : 0;
            if (key != 0)
            {
                SendMessage(combo, WmKeyDown, new IntPtr(key), IntPtr.Zero);
                SendMessage(combo, WmKeyUp, new IntPtr(key), IntPtr.Zero);
            }
            SendMessage(combo, WmKeyDown, new IntPtr(VkReturn), IntPtr.Zero);
            SendMessage(combo, WmKeyUp, new IntPtr(VkReturn), IntPtr.Zero);
            Thread.Sleep(150);
            var current = ReadText(combo, false);
            if (string.IsNullOrWhiteSpace(current))
                current = FindAutomationElement(new IntPtr(dialog.Handle), "cbDensityLevel")?.Current.Name ?? "";
            if (!current.StartsWith(labelPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"IPC_DENSITY_SELECTION_FAILED: expected {labelPrefix}, got {current}");
            applied.Add("DensityLevel");
            return;
        }
        var automation = ReadAutomationTree(new IntPtr(dialog.Handle));
        var candidates = normalized switch
        {
            "M" => new[] { "most", "level a", "density m" },
            "N" => new[] { "nominal", "medium", "level n", "density n" },
            "L" => new[] { "least", "level c", "density l" },
            _ => new[] { density }
        };
        var match = automation.FirstOrDefault(entry => entry.ControlType.Contains("RadioButton", StringComparison.OrdinalIgnoreCase) &&
            candidates.Any(candidate => entry.Name.Contains(candidate, StringComparison.OrdinalIgnoreCase) || entry.AutomationId.Contains(candidate.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)));
        if (match is null)
            return;
        var handle = FindDescendantHandle(dialog, match.AutomationId);
        if (handle != IntPtr.Zero)
        {
            PostMessage(handle, BmClick, IntPtr.Zero, IntPtr.Zero);
            applied.Add("DensityLevel");
        }
    }

    private static AutomationElement? FindAutomationElement(IntPtr rootHandle, string automationId) => AutomationElement.FromHandle(rootHandle)
        .FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));

    private static void ExpandAutomationElement(IntPtr rootHandle, string automationId)
    {
        var element = FindAutomationElement(rootHandle, automationId) ?? throw new InvalidOperationException("IPC_AUTOMATION_ITEM_NOT_FOUND: " + automationId);
        if (!element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var pattern))
            throw new InvalidOperationException("IPC_AUTOMATION_EXPAND_UNAVAILABLE: " + automationId);
        ((ExpandCollapsePattern)pattern).Expand();
    }

    private static void ApplyFields(WindowRecord dialog, IpcItem item, HashSet<string> expected, HashSet<string> applied, HashSet<string> seenControls, Dictionary<string, string> controlClaims)
    {
        var automation = ReadAutomationTree(new IntPtr(dialog.Handle));
        foreach (var record in automation.Where(value => value.Enabled && !value.Offscreen && !string.IsNullOrWhiteSpace(value.AutomationId) &&
            (value.ControlType.Contains("Edit", StringComparison.OrdinalIgnoreCase) || value.ControlType.Contains("ComboBox", StringComparison.OrdinalIgnoreCase) ||
             value.ControlType.Contains("CheckBox", StringComparison.OrdinalIgnoreCase) || value.ControlType.Contains("RadioButton", StringComparison.OrdinalIgnoreCase) ||
             value.ControlType.Contains("ListItem", StringComparison.OrdinalIgnoreCase) || value.ControlType.Contains("TreeItem", StringComparison.OrdinalIgnoreCase))))
            seenControls.Add($"UIA:{record.AutomationId}:{record.ControlType}:{record.Name}");
        foreach (var record in dialog.Children.Where(value => value.Enabled && value.Visible &&
            (value.ClassName.Contains("Edit", StringComparison.OrdinalIgnoreCase) || value.ClassName.Contains("Combo", StringComparison.OrdinalIgnoreCase) ||
             value.ClassName.Contains("Check", StringComparison.OrdinalIgnoreCase) || value.ClassName.Contains("Radio", StringComparison.OrdinalIgnoreCase) ||
             value.ClassName.Contains("Button", StringComparison.OrdinalIgnoreCase))))
            seenControls.Add($"NATIVE:{record.ControlId}:{record.ClassName}:{record.Caption}");
        ApplyDerivedSingleWizardFields(item, expected, applied);
        foreach (var pair in item.Fields)
        {
            var key = pair.Key;
            var value = pair.Value;
            if (string.IsNullOrWhiteSpace(value) || !expected.Contains(key) || applied.Contains(key) || key is "FootprintName" or "FootprintDescription" or "DensityLevel" or "PackageType" or "PolarityPin")
                continue;
            var ids = new List<string> { "ec" + key, "ed" + key, "cb" + key, "ComboBox_" + key, "CheckBox_" + key, "RadioButton_" + key, key };
            if (key.Equals("PinCount", StringComparison.OrdinalIgnoreCase))
            {
                ids.Add("edN");
                ids.Add("edNref");
                ids.Add("ecNref");
            }
            if (item.TemplateToken.Equals("BGA", StringComparison.OrdinalIgnoreCase) && key.Equals("PinCount", StringComparison.OrdinalIgnoreCase))
                ids.Add("edNp");
            if (item.TemplateToken.Equals("BGA", StringComparison.OrdinalIgnoreCase) && (key.Equals("PitchD", StringComparison.OrdinalIgnoreCase) || key.Equals("PitchE", StringComparison.OrdinalIgnoreCase)))
                ids.Add("ecPitch");
            if (item.TemplateToken.Equals("Chip Array", StringComparison.OrdinalIgnoreCase) && key.Equals("Pitch", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecPitchE");
            if ((item.TemplateToken.Equals("BQFP", StringComparison.OrdinalIgnoreCase) || item.TemplateToken.Equals("CQFP", StringComparison.OrdinalIgnoreCase)) && key.Equals("Pin1", StringComparison.OrdinalIgnoreCase))
            {
                ids.Clear();
                ids.Add(value.ToUpperInvariant() switch
                {
                    "S" => "RadioButton_SideOfD",
                    "C" => "RadioButton_CenterOfE",
                    _ => "__unsupported_pin1__"
                });
            }
            if (item.TemplateToken.Equals("CFP", StringComparison.OrdinalIgnoreCase) && key.Equals("E1min", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecEmin");
            if (item.TemplateToken.Equals("CFP", StringComparison.OrdinalIgnoreCase) && key.Equals("E1max", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecEmax");
            if (item.TemplateToken.Equals("CFP", StringComparison.OrdinalIgnoreCase) && key.Equals("Dfmin", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecHmin");
            if (item.TemplateToken.Equals("CFP", StringComparison.OrdinalIgnoreCase) && key.Equals("Dfmax", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecHmax");
            if (item.TemplateToken.Equals("CFP", StringComparison.OrdinalIgnoreCase) && key.Equals("A2max", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecAmax");
            if (item.TemplateToken.Equals("DPAK", StringComparison.OrdinalIgnoreCase) && key.Equals("B2min", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecB3min");
            if (item.TemplateToken.Equals("DPAK", StringComparison.OrdinalIgnoreCase) && key.Equals("B2max", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecB3max");
            if (item.TemplateToken.Equals("DPAK", StringComparison.OrdinalIgnoreCase) && key.Equals("L2min", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecD1min");
            if (item.TemplateToken.Equals("DPAK", StringComparison.OrdinalIgnoreCase) && key.Equals("L2max", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecD1max");
            if (item.TemplateToken.Equals("DPAK", StringComparison.OrdinalIgnoreCase) && key.Equals("Pitch", StringComparison.OrdinalIgnoreCase))
                ids.Add("ecE");
            if (item.TemplateToken.Equals("DPAK", StringComparison.OrdinalIgnoreCase) && key.Equals("TabNumber", StringComparison.OrdinalIgnoreCase))
                ids.Add("cbTabDesignator");
            var record = automation.FirstOrDefault(entry => entry.Enabled && !entry.Offscreen && ids.Any(id => entry.AutomationId.Equals(id, StringComparison.OrdinalIgnoreCase)));
            if (record is null)
                continue;
            if (controlClaims.TryGetValue(record.AutomationId, out var claimedBy) && !claimedBy.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                if (IsTiedSingleWizardField(item.TemplateToken, claimedBy, key) && item.Fields.TryGetValue(claimedBy, out var claimedValue) && EquivalentValue(claimedValue, value))
                {
                    applied.Add(key);
                    continue;
                }
                throw new InvalidOperationException($"IPC_SINGLE_WIZARD_FIELD_COLLISION: {item.TemplateToken}.{claimedBy} and {item.TemplateToken}.{key} map to {record.AutomationId}; the single wizard cannot represent both inputs independently.");
            }
            controlClaims[record.AutomationId] = key;
            ApplyNamedControl(new IntPtr(dialog.Handle), record, SingleWizardControlValue(item.TemplateToken, key, value));
            applied.Add(key);
        }
        if (expected.Contains("PackageType") && !applied.Contains("PackageType") && item.Family == "CHIP" && item.Fields.TryGetValue("PackageType", out var packageType) && !string.IsNullOrWhiteSpace(packageType))
        {
            var combo = FindDescendantHandle(dialog, "ComboBox_PackageType");
            var label = packageType.ToUpperInvariant() switch
            {
                "R" => "Chip Resistor",
                "C" => "Chip Capacitor",
                "I" => "Chip Inductor",
                _ => packageType
            };
            if (combo != IntPtr.Zero && SendMessage(combo, CbSelectString, new IntPtr(-1), label).ToInt32() >= 0)
            {
                var current = ReadText(combo, false);
                if (!EquivalentValue(label, current))
                    throw new InvalidOperationException($"IPC_OPTION_READBACK_FAILED: PackageType expected {label}, got {current}");
                applied.Add("PackageType");
            }
        }
        if (expected.Contains("PolarityPin") && !applied.Contains("PolarityPin") && item.Fields.TryGetValue("PolarityPin", out var polarity) && !string.IsNullOrWhiteSpace(polarity))
        {
            var id = polarity == "1" ? "RadioButton_Pin1Positive" : polarity == "2" ? "RadioButton_Pin2Positive" : "RadioButton_NoPositivePin";
            var handle = FindDescendantHandle(dialog, id);
            if (handle != IntPtr.Zero)
            {
                PostMessage(handle, BmClick, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(40);
                var element = AutomationElement.FromHandle(handle);
                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection) && !((SelectionItemPattern)selection).Current.IsSelected)
                    throw new InvalidOperationException("IPC_POLARITY_READBACK_FAILED");
                applied.Add("PolarityPin");
            }
        }
    }

    private static void ApplyNamedControl(IntPtr root, AutomationRecord record, string value)
    {
        var element = FindAutomationElement(root, record.AutomationId);
        if (element is null)
            return;
        if (record.ControlType.Contains("Edit", StringComparison.OrdinalIgnoreCase))
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var valueObject))
            {
                var pattern = (ValuePattern)valueObject;
                pattern.SetValue(value);
                if (!EquivalentValue(value, pattern.Current.Value))
                    throw new InvalidOperationException($"IPC_FIELD_READBACK_FAILED: {record.AutomationId} expected {value}, got {pattern.Current.Value}");
            }
            else if (element.Current.NativeWindowHandle != 0)
            {
                var handle = new IntPtr(element.Current.NativeWindowHandle);
                SetNativeText(handle, value);
                var actual = ReadText(handle, false);
                if (!EquivalentValue(value, actual))
                    throw new InvalidOperationException($"IPC_FIELD_READBACK_FAILED: {record.AutomationId} expected {value}, got {actual}");
            }
            else
                throw new InvalidOperationException("IPC_FIELD_WRITE_UNAVAILABLE: " + record.AutomationId);
            return;
        }
        if (record.ControlType.Contains("ComboBox", StringComparison.OrdinalIgnoreCase))
        {
            var option = element.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.NameProperty, value, PropertyConditionFlags.IgnoreCase)));
            if (option is not null && option.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
            {
                var item = (SelectionItemPattern)selection;
                item.Select();
                if (!item.Current.IsSelected)
                    throw new InvalidOperationException("IPC_OPTION_READBACK_FAILED: " + record.AutomationId);
                return;
            }
            if (element.Current.NativeWindowHandle != 0)
            {
                var handle = new IntPtr(element.Current.NativeWindowHandle);
                if (SendMessage(handle, CbSelectString, new IntPtr(-1), value).ToInt32() >= 0)
                {
                    var actual = ReadText(handle, false);
                    if (!EquivalentValue(value, actual))
                        throw new InvalidOperationException($"IPC_OPTION_READBACK_FAILED: {record.AutomationId} expected {value}, got {actual}");
                    return;
                }
            }
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var comboValue))
            {
                var pattern = (ValuePattern)comboValue;
                pattern.SetValue(value);
                if (!EquivalentValue(value, pattern.Current.Value))
                    throw new InvalidOperationException("IPC_OPTION_READBACK_FAILED: " + record.AutomationId);
                return;
            }
            throw new InvalidOperationException($"IPC_OPTION_SELECTION_FAILED: {record.AutomationId}={value}");
        }
        if (record.ControlType.Contains("CheckBox", StringComparison.OrdinalIgnoreCase) && element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggleObject))
        {
            var desired = value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase) || value == "1";
            var toggle = (TogglePattern)toggleObject;
            if ((toggle.Current.ToggleState == ToggleState.On) != desired)
                toggle.Toggle();
            if ((toggle.Current.ToggleState == ToggleState.On) != desired)
                throw new InvalidOperationException("IPC_CHECKBOX_READBACK_FAILED: " + record.AutomationId);
            return;
        }
        if (record.ControlType.Contains("RadioButton", StringComparison.OrdinalIgnoreCase) && element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var radio))
        {
            var selection = (SelectionItemPattern)radio;
            selection.Select();
            if (!selection.Current.IsSelected)
                throw new InvalidOperationException("IPC_RADIO_READBACK_FAILED: " + record.AutomationId);
            return;
        }
        throw new InvalidOperationException("IPC_CONTROL_TYPE_UNSUPPORTED: " + record.AutomationId);
    }

    private static bool EquivalentValue(string expected, string actual)
    {
        if (string.Equals(expected.Trim(), actual.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;
        return double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var left) && double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var right) &&
            double.IsFinite(left) && double.IsFinite(right) && Math.Abs(left - right) <= Math.Max(1e-9, Math.Abs(left) * 1e-9);
    }

    private static void ApplyDerivedSingleWizardFields(IpcItem item, HashSet<string> expected, HashSet<string> applied)
    {
        if (item.TemplateToken.Equals("Chip Array", StringComparison.OrdinalIgnoreCase) && expected.Contains("PackageType") && !applied.Contains("PackageType") &&
           item.Fields.TryGetValue("PackageType", out var arrayType))
        {
            if (!arrayType.Equals("Flat", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("IPC_SINGLE_WIZARD_DERIVED_FIELD_MISMATCH: Chip Array fallback currently represents the built-in Flat package node only.");
            applied.Add("PackageType");
        }
        if (!item.TemplateToken.Equals("BGA", StringComparison.OrdinalIgnoreCase) || !expected.Contains("Nmax") || applied.Contains("Nmax"))
            return;
        if (!item.Fields.TryGetValue("Nmax", out var maximum) || !int.TryParse(maximum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var declared) ||
           !item.Fields.TryGetValue("Rows", out var rowsValue) || !int.TryParse(rowsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows) ||
           !item.Fields.TryGetValue("Columns", out var columnsValue) || !int.TryParse(columnsValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var columns) || declared != checked(rows * columns))
            throw new InvalidOperationException("IPC_SINGLE_WIZARD_DERIVED_FIELD_MISMATCH: BGA.Nmax must equal Rows*Columns because Altium's single wizard derives it.");
        applied.Add("Nmax");
    }

    private static bool IsTiedSingleWizardField(string family, string left, string right)
    {
        if (!family.Equals("BGA", StringComparison.OrdinalIgnoreCase))
            return false;
        return (left.Equals("PitchD", StringComparison.OrdinalIgnoreCase) && right.Equals("PitchE", StringComparison.OrdinalIgnoreCase)) ||
               (left.Equals("PitchE", StringComparison.OrdinalIgnoreCase) && right.Equals("PitchD", StringComparison.OrdinalIgnoreCase));
    }

    private static string SingleWizardControlValue(string family, string field, string value)
    {
        if (family.Equals("BGA", StringComparison.OrdinalIgnoreCase) && field.Equals("GridType", StringComparison.OrdinalIgnoreCase))
            return value.ToUpperInvariant() switch
            {
                "P" => "Plain Grid",
                "S" => "Staggered Grid",
                _ => value
            };
        if (family.Equals("BGA", StringComparison.OrdinalIgnoreCase) && field.Equals("MatrixType", StringComparison.OrdinalIgnoreCase))
            return value.ToUpperInvariant() switch
            {
                "F" => "Full Matrix",
                "P" => "Perimeter",
                "SD" => "Selectively Depopulated",
                "TE" => "Thermally Enhanced",
                _ => value
            };
        return value;
    }

    private static string NormalizeFamilyToken(string value) => new(value.Trim().Where(character => char.IsLetterOrDigit(character) || character is '-' or '/' or ' ').ToArray());

    private static bool TrySetCheckedByAutomationId(WindowRecord dialog, string automationId, string caption, bool value)
    {
        var element = FindAutomationElement(new IntPtr(dialog.Handle), automationId);
        if (element is null)
            return false;
        try
        {
            if (element.Current.IsOffscreen || !element.Current.IsEnabled)
                return false;
        }
        catch (ElementNotAvailableException) { return false; }
        var handle = new IntPtr(element.Current.NativeWindowHandle);
        try
        {
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggleObject))
            {
                var toggle = (TogglePattern)toggleObject;
                var currentToggle = toggle.Current.ToggleState == ToggleState.On;
                if (currentToggle != value)
                {
                    if (handle != IntPtr.Zero)
                    {
                        SendMessage(handle, BmClick, IntPtr.Zero, IntPtr.Zero);
                        if (WaitForToggleState(dialog, automationId, value, 250))
                            return true;
                    }
                    try
                    {
                        if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invokeObject))
                            ((InvokePattern)invokeObject).Invoke();
                        else
                            toggle.Toggle();
                    }
                    catch (COMException) { }
                    if (WaitForToggleState(dialog, automationId, value, 250))
                        return true;
                    if (handle != IntPtr.Zero)
                    {
                        var parent = GetParent(handle);
                        var controlId = GetDlgCtrlID(handle) & 0xffff;
                        if (parent != IntPtr.Zero)
                            PostMessage(parent, WmCommand, new IntPtr(controlId), handle);
                        if (WaitForToggleState(dialog, automationId, value, 250))
                            return true;
                        if (GetClientRect(handle, out var bounds))
                        {
                            var x = Math.Max(1, (bounds.Right - bounds.Left) / 2);
                            var y = Math.Max(1, (bounds.Bottom - bounds.Top) / 2);
                            var point = new IntPtr((y << 16) | (x & 0xffff));
                            PostMessage(handle, WmLButtonDown, new IntPtr(MkLButton), point);
                            PostMessage(handle, WmLButtonUp, IntPtr.Zero, point);
                        }
                    }
                }
                if (!WaitForToggleState(dialog, automationId, value, 500))
                    throw new InvalidOperationException($"IPC_3D_CONTROL_STATE_FAILED: {caption} ({automationId})");
                return true;
            }
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException($"IPC_3D_CONTROL_HANDLE_UNAVAILABLE: {caption} ({automationId})");
            var current = SendMessage(handle, BmGetCheck, IntPtr.Zero, IntPtr.Zero).ToInt32() == BstChecked;
            if (current != value)
                SendMessage(handle, BmClick, IntPtr.Zero, IntPtr.Zero);
            current = SendMessage(handle, BmGetCheck, IntPtr.Zero, IntPtr.Zero).ToInt32() == BstChecked;
            if (current != value)
                throw new InvalidOperationException($"IPC_3D_CONTROL_STATE_FAILED: {caption} ({automationId})");
            return true;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException($"IPC_3D_CONTROL_OPERATION_FAILED: {caption} ({automationId}): {ex.Message}", ex);
        }
    }

    private static bool WaitForToggleState(WindowRecord dialog, string automationId, bool expected, int milliseconds)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        do
        {
            try
            {
                var element = FindAutomationElement(new IntPtr(dialog.Handle), automationId);
                if (element is not null && element.TryGetCurrentPattern(TogglePattern.Pattern, out var value) &&
                   (((TogglePattern)value).Current.ToggleState == ToggleState.On) == expected)
                    return true;
            }
            catch (ElementNotAvailableException) { }
            Thread.Sleep(20);
        } while (DateTime.UtcNow < deadline);
        return false;
    }

    private static IntPtr FindDescendantHandle(WindowRecord dialog, string automationId)
    {
        var root = AutomationElement.FromHandle(new IntPtr(dialog.Handle));
        var element = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
        return element is null ? IntPtr.Zero : new IntPtr(element.Current.NativeWindowHandle);
    }

    private static void SetNativeText(IntPtr handle, string value)
    {
        SendMessage(handle, EmSetSel, IntPtr.Zero, new IntPtr(-1));
        SendMessage(handle, EmReplaceSel, new IntPtr(1), value);
        if (!ReadText(handle, false).Equals(value, StringComparison.Ordinal))
            SendMessage(handle, WmSetText, IntPtr.Zero, value);
    }

    private static void ClickWizardButton(WindowRecord dialog, string caption)
    {
        var button = dialog.Children.FirstOrDefault(child => child.ClassName == "TXPBitBtn" && child.Caption.Contains(caption, StringComparison.OrdinalIgnoreCase));
        if (button is null || !button.Enabled)
            throw new InvalidOperationException("IPC_SINGLE_BUTTON_UNAVAILABLE: " + caption);
        InvokeAutomation(new IntPtr(button.Handle));
    }

    private static WindowRecord RefreshWindow(long handle) => TopWindowsForCurrentProcess().FirstOrDefault(window => window.Handle == handle)
        ?? throw new InvalidOperationException("IPC_SINGLE_DIALOG_CLOSED_UNEXPECTEDLY");

    private static void WaitForWindowClose(long handle, DateTime deadline)
    {
        while (DateTime.UtcNow < deadline)
        {
            if (TopWindowsForCurrentProcess().All(window => window.Handle != handle))
                return;
            Thread.Sleep(20);
        }
        throw new InvalidOperationException("IPC_SINGLE_FINISH_TIMEOUT");
    }

    private static GeneratedLibrary SaveCurrentLibrary(IClient client, string output, string requestedName, string requestedDescription, bool require3dModel, string[] appliedFields)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var library = PCB.IPCB_ServerInterfaceHelper.GetCurrentPCBLibrary(server) ?? throw new ApiException(404, "FOCUSED_PCB_LIBRARY_NOT_FOUND", "No current PcbLib after IPC generation.");
        var current = PCB.IPCB_LibraryHelper.GetState_CurrentComponent(library) ?? throw new ApiException(404, "FOCUSED_FOOTPRINT_NOT_FOUND", "No current footprint after IPC generation.");
        var generatedName = current.GetState_Pattern();
        if (!generatedName.Equals(requestedName, StringComparison.OrdinalIgnoreCase))
            current.SetState_Pattern(requestedName);
        if (!string.IsNullOrWhiteSpace(requestedDescription))
            current.SetState_Description(requestedDescription);
        if (!library.SaveComponentWithLibrary(requestedName, output))
            throw new ApiException(500, "IPC_PCBLIB_SAVE_FAILED", "SaveComponentWithLibrary returned false.", new
            {
                output,
                requestedName,
                generatedName
            });
        var workspace = (IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace;
        var focused = workspace is null ? null : IWorkspaceHelper.DM_FocusedDocument(workspace);
        if (focused is not null)
        {
            var sourcePath = focused.DM_FullPath();
            var document = IClientHelper.GetDocumentByPath(client, sourcePath);
            if (document is not null)
            {
                document.SetModified(false);
                ForegroundLease.CloseDocument(client, document);
            }
        }
        if (!require3dModel)
            StripBodiesFromSavedLibrary(client, server, output);
        var inspected = InspectGeneratedLibrary(output, require3dModel, appliedFields);
        if (!string.IsNullOrWhiteSpace(requestedDescription) && !inspected.Descriptions.Contains(requestedDescription, StringComparer.Ordinal))
            throw new ApiException(422, "IPC_DESCRIPTION_READBACK_MISMATCH", "FootprintDescription did not survive native save/readback.", new
            {
                requestedDescription,
                inspected.Descriptions
            });
        return inspected;
    }

    private static void StripBodiesFromSavedLibrary(IClient client, PCB.IPCB_ServerInterface server, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCBLIB", path)
            ?? throw new ApiException(422, "IPC_STEP_SUPPRESSION_OPEN_FAILED", path);
        ForegroundLease.ShowDocument(client, document);
        document.Focus();
        var library = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path)
            ?? throw new ApiException(422, "IPC_STEP_SUPPRESSION_LIBRARY_UNAVAILABLE", path);
        server.PreProcess();
        try
        {
            var components = Enumerable.Range(0, library.ComponentCount()).Select(index => PCB.IPCB_LibraryHelper.GetComponent(library, index)).Where(component => component is not null).Cast<PCB.IPCB_LibComponent>().ToArray();
            foreach (var component in components)
                ReplaceWithoutBodies(server, library, component);
        }
        finally { server.PostProcess(); }
        document.SetModified(true);
        PcbPreSave.Clear(document);
        { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        ForegroundLease.CloseDocument(client, document);
    }

    private static void ReplaceWithoutBodies(PCB.IPCB_ServerInterface server, PCB.IPCB_Library library, PCB.IPCB_LibComponent source)
    {
        var expectedPattern = source.GetState_Pattern();
        var expectedDescription = source.GetState_Description();
        var expectedPadSet = IpcPadSetHash(source);
        var replacement = PCB.IPCB_ServerInterfaceHelper.CreatePCBLibComp(server)
            ?? throw new ApiException(422, "IPC_STEP_SUPPRESSION_COMPONENT_CREATE_FAILED", source.GetState_Pattern());
        replacement.SetState_Pattern(source.GetState_Pattern());
        replacement.SetState_Description(source.GetState_Description());
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create((PCB.IPCB_Group)source)
            ?? throw new ApiException(422, "IPC_STEP_SUPPRESSION_ITERATOR_FAILED", source.GetState_Pattern());
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null;
                primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                    continue;
                var clone = (PCB.IPCB_Primitive)primitive.Internal_Replicate();
                replacement.AddPCBObject(clone);
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy((PCB.IPCB_Group)source, ref owned); }
        var removed = source;
        PCB.IPCB_LibraryHelper.RemoveComponent(library, ref removed);
        if (!PCB.IPCB_LibraryHelper.RegisterComponent(library, replacement))
            throw new ApiException(422, "IPC_STEP_SUPPRESSION_REGISTER_FAILED", replacement.GetState_Pattern());
        var registered = PCB.IPCB_LibraryHelper.GetComponentByName(library, expectedPattern) ?? throw new ApiException(422, "IPC_STEP_SUPPRESSION_REGISTER_READBACK_MISSING", expectedPattern);
        var actualPadSet = IpcPadSetHash(registered);
        if (registered.GetState_Pattern() != expectedPattern || registered.GetState_Description() != expectedDescription || actualPadSet != expectedPadSet)
            throw new ApiException(422, "IPC_STEP_SUPPRESSION_REPLICATION_MISMATCH", "Body suppression changed the footprint identity or native pad set.", new
            {
                component = expectedPattern,
                expected_description = expectedDescription,
                actual_description = registered.GetState_Description(),
                expected_pad_set_sha256 = expectedPadSet,
                actual_pad_set_sha256 = actualPadSet
            });
    }

    private static string IpcPadSetHash(PCB.IPCB_LibComponent component)
    {
        var rows = new List<object>();
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group) ?? throw new ApiException(422, "IPC_STEP_SUPPRESSION_PAD_ITERATOR_FAILED", component.GetState_Pattern());
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    continue;
                var pad = (PCB.IPCB_Pad)primitive;
                rows.Add(new
                {
                    name = pad.GetState_Name() ?? "",
                    x = pad.GetState_XLocation(),
                    y = pad.GetState_YLocation(),
                    rotation = pad.GetState_Rotation(),
                    mode = (int)pad.Internal_GetState_Mode(),
                    plated = pad.GetState_Plated(),
                    hole = pad.GetState_HoleSize(),
                    hole_width = pad.GetState_HoleWidth(),
                    hole_rotation = pad.GetState_HoleRotation(),
                    drill_type = (int)pad.Internal_GetState_DrillType(),
                    hole_type = (int)pad.Internal_GetState_HoleType(),
                    top_x = pad.GetState_TopXSize(),
                    top_y = pad.GetState_TopYSize(),
                    mid_x = pad.GetState_MidXSize(),
                    mid_y = pad.GetState_MidYSize(),
                    bottom_x = pad.GetState_BotXSize(),
                    bottom_y = pad.GetState_BotYSize(),
                    top_shape = (int)pad.Internal_GetState_TopShape(),
                    mid_shape = (int)pad.Internal_GetState_MidShape(),
                    bottom_shape = (int)pad.Internal_GetState_BotShape(),
                    corner = ((PCB.IPCB_Pad2)pad).GetState_CornerRadiusOnLayer(pad.Internal_GetState_V7Layer())
                });
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return CanonicalJson.Hash(rows.OrderBy(value => JsonSerializer.Serialize(value, JsonOptions.Default), StringComparer.Ordinal).ToArray());
    }

    private static readonly HashSet<string> SingleWizardFamilies = new(PackageFamilies.Values.Where(value => value is not ("CAN" or "CAN-FM" or "DIP" or "FM" or "PCY" or "SIP" or "SOF" or "ZIP")), StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> BatchCsvUnsupportedFamilies = new(["Chip Array", "SOF"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> NativeStepUnsupportedFamilies = new(["CAN", "CAN-FM", "DIP", "FM", "PCY", "SIP", "ZIP"], StringComparer.OrdinalIgnoreCase);
    private sealed record BatchRequest(string[] InputFiles, string OutputDirectory, bool ProbeOnly, int TimeoutSeconds, bool Generate3dModel, bool GenerateReport, string OutputMode, string Strategy);
    private sealed record TemplateContract(string Token, HashSet<string> AllFields, HashSet<string> InputFields, HashSet<string> RequiredInputFields, Dictionary<string, string> Formats);
    private sealed record IpcItem(string Family, string TemplateToken, string FootprintName, Dictionary<string, string> Fields, string SourcePath, int SourceLine);
    private sealed record GenerationSession(string SessionId, DateTimeOffset CreatedUtc, string Status, int Total, int Completed, int Current, GeneratedLibrary[] Outputs, string? Error, Dictionary<string, double> TimingsMs);
    private sealed record SessionRecord(string SessionId, DateTimeOffset CreatedUtc, string Status, ProbeObservation? Observation, string? Error, bool Require3dModel, IpcOutputCleanup.Result? OutputCleanup = null);
    private sealed record WindowRecord(long Handle, string ClassName, string Caption, int ControlId, bool Enabled, bool Visible, List<WindowRecord> Children);
    private sealed record GeneratedLibrary(string Path, long Bytes, string Sha256, int ComponentCount, string[] Components, string[] Descriptions, int PrimitiveCount, int BodyCount, string[] AppliedFields);
    private sealed record AutomationRecord(string AutomationId, string Name, string ClassName, string ControlType, bool Enabled, bool Offscreen, double? Left, double? Top, double? Width, double? Height);
    private sealed record ProbeObservation(bool Found, bool ClosePosted, bool Succeeded, string? Error, long? DialogHandle, string? DialogClass, string? DialogCaption, List<WindowRecord> Windows, List<AutomationRecord> Automation, List<GeneratedLibrary> GeneratedLibraries, string[] StepFiles, string[] ReportFiles, Dictionary<string, double> TimingsMs);
    private sealed record GeneratedOutputSet(string[] Libraries, string[] StepFiles, string[] ReportFiles);

    private static string[] BatchLibraryPaths(BatchRequest request, IpcItem[] items) => request.OutputMode == "per-footprint"
        ? items.Select(item => Path.Combine(request.OutputDirectory, item.FootprintName + ".PcbLib")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        : request.InputFiles.Select(path => Path.Combine(request.OutputDirectory, Path.GetFileNameWithoutExtension(path) + ".PcbLib")).ToArray();

    private sealed class DialogDriver(IClient client, BatchRequest request, IpcItem[] items, Func<bool> cancellationRequested)
    {
        private readonly IpcControlProfile profile = IpcControlProfile.Load();
        private string[] lastAddFileMessages = [];
        private string ModelDirectory => Path.Combine(request.OutputDirectory, IpcOutputCleanup.ModelFolderName);
        private string[] ExpectedLibraryPaths => BatchLibraryPaths(request, items);

        internal ProbeObservation Run()
        {
            var timings = new Dictionary<string, double>();
            var total = Stopwatch.StartNew();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(request.TimeoutSeconds);
            var launchAttempts = 1;
            var nextLaunchRetry = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                ThrowIfCancellationRequested();
                var candidates = TopWindowsForCurrentProcess();
                var dialog = candidates.FirstOrDefault(IsBatchWindow);
                if (dialog is not null)
                {
                    timings["launch_attempts"] = launchAttempts;
                    Thread.Sleep(250);
                    candidates = TopWindowsForCurrentProcess();
                    dialog = candidates.FirstOrDefault(window => window.Handle == dialog.Handle) ?? dialog;
                    if (request.ProbeOnly)
                    {
                        var posted = PostMessage(new IntPtr(dialog.Handle), WmClose, IntPtr.Zero, IntPtr.Zero);
                        total.Stop();
                        timings["total"] = total.Elapsed.TotalMilliseconds;
                        return new(true, posted, true, null, dialog.Handle, dialog.ClassName, dialog.Caption, candidates, [], [], [], [], timings);
                    }
                    try
                    {
                        var configure = Stopwatch.StartNew();
                        Configure(dialog, deadline);
                        configure.Stop();
                        timings["configure_dialog"] = configure.Elapsed.TotalMilliseconds;
                        var generate = Stopwatch.StartNew();
                        ClickByAutomationId(dialog, profile.StartButton, "Start");
                        var generated = WaitForOutputs(deadline);
                        generate.Stop();
                        timings["generate_and_stabilize"] = generate.Elapsed.TotalMilliseconds;
                        var close = CloseBatchDialog(dialog, deadline);
                        CloseReportDocuments(generated.ReportFiles);
                        var inspected = generated.Libraries.Select(path =>
                        {
                            var info = new FileInfo(path);
                            using var stream = File.OpenRead(path);
                            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
                            return new GeneratedLibrary(path, info.Length, hash, -1, [], [], -1, -1, []);
                        }).ToList();
                        total.Stop();
                        timings["total"] = total.Elapsed.TotalMilliseconds;
                        return new(true, close, true, null, dialog.Handle, dialog.ClassName, dialog.Caption, [], [], inspected, generated.StepFiles, generated.ReportFiles, timings);
                    }
                    catch (Exception ex)
                    {
                        CloseOwnedDialogs(dialog.Handle);
                        total.Stop();
                        timings["total"] = total.Elapsed.TotalMilliseconds;
                        return new(true, true, false, ex.Message, dialog.Handle, dialog.ClassName, dialog.Caption, CompactDiagnosticWindows(dialog.Handle), [], [], [], [], timings);
                    }
                }
                if (DateTime.UtcNow >= nextLaunchRetry && launchAttempts < 4)
                {
                    // AD26 can ignore the first process message immediately
                    // after a cold start while FootprintWizard is still being
                    // initialized. Retry the registered native command on the
                    // Altium UI thread, but only while no batch dialog exists.
                    AutomationModule.InvokeOnMainThread(() =>
                    {
                        var launcher = (IProcessLauncher)client;
                        var processParameters = string.Empty;
                        launcher.PostMessage($"{ServerName}:{BatchCommand}", ref processParameters, null);
                        return true;
                    });
                    launchAttempts++;
                    nextLaunchRetry = DateTime.UtcNow.AddSeconds(2);
                }
                Thread.Sleep(25);
            }
            total.Stop();
            timings["launch_attempts"] = launchAttempts;
            timings["total"] = total.Elapsed.TotalMilliseconds;
            return new(false, false, false, "IPC_BATCH_DIALOG_NOT_FOUND", null, null, null, CompactDiagnosticWindows(null), [], [], [], [], timings);
        }

        internal void CancelAndCleanup()
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            do
            {
                CloseOwnedDialogs(0);
                Thread.Sleep(50);
            } while (DateTime.UtcNow < deadline);
        }

        private static bool IsBatchWindow(WindowRecord window)
        {
            return window.Children.Any(child => Matches(child, "TXPBitBtn", "Add Files")) &&
                   window.Children.Any(child => Matches(child, "TXPBitBtn", "Start"));
        }

        private void Configure(WindowRecord dialog, DateTime deadline)
        {
            SetBatchToggle(dialog, profile.OpenGeneratedLibraries, "Open generated PcbLib files on completion", false, true);
            SetBatchToggle(dialog, profile.ReportEnabled, "Generate report on completion", request.GenerateReport, true);
            SetBatchToggle(dialog, profile.OpenReport, "Open generated report", false, true);
            SetBatchToggle(dialog, profile.GenerateStepModel, "Produce STEP model", request.Generate3dModel, true);
            SetTextByAutomationId(dialog, profile.OutputDirectory, request.OutputDirectory.TrimEnd('\\') + "\\");
            var outputRadio = request.OutputMode == "per-footprint" ? profile.PerFootprintRadio : profile.PerInputFileRadio;
            SetRadioByAutomationId(dialog, outputRadio, request.OutputMode);
            if (request.Generate3dModel)
            {
                Directory.CreateDirectory(ModelDirectory);
                SetTextByAutomationId(dialog, profile.ModelDirectory, ModelDirectory.TrimEnd('\\') + "\\");
            }
            foreach (var path in request.InputFiles)
                AddFile(dialog, path, deadline);
            WaitUntil(() =>
            {
                var current = FindBatchWindow();
                var start = current?.Children.FirstOrDefault(child => Matches(child, "TXPBitBtn", "Start"));
                return start?.Enabled == true;
            }, deadline, "IPC_BATCH_START_NOT_ENABLED");
        }

        private void AddFile(WindowRecord dialog, string path, DateTime deadline)
        {
            var existing = TopWindowsForCurrentProcess().Select(window => window.Handle).ToHashSet();
            ClickByAutomationId(dialog, profile.AddFilesButton, "Add Files");
            WindowRecord? chooser = null;
            var chooserDeadline = DateTime.UtcNow.AddSeconds(12) < deadline ? DateTime.UtcNow.AddSeconds(12) : deadline;
            WaitUntil(() =>
            {
                chooser = TopWindowsForCurrentProcess().FirstOrDefault(window =>
                    !existing.Contains(window.Handle) && window.ClassName == "#32770" && window.Children.Any(child =>
                        child.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase) && child.ControlId == profile.FileNameControlId) && window.Children.Any(child =>
                        child.ClassName.Equals("Button", StringComparison.OrdinalIgnoreCase) && child.ControlId == profile.FileOpenControlId));
                if (chooser is null)
                {
                    var refreshed = FindBatchWindow();
                    if (refreshed is not null)
                        TryClickByAutomationId(refreshed, profile.AddFilesButton, "Add Files");
                }
                return chooser is not null;
            }, chooserDeadline, "IPC_INPUT_CHOOSER_NOT_FOUND");
            var refreshed = TopWindowsForCurrentProcess().FirstOrDefault(window => window.Handle == chooser!.Handle)
                ?? throw new InvalidOperationException("IPC_INPUT_CHOOSER_DISAPPEARED");
            var fileName = refreshed.Children.FirstOrDefault(child => child.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase) && child.ControlId == profile.FileNameControlId)
                ?? throw new InvalidOperationException("IPC_INPUT_FILENAME_CONTROL_NOT_FOUND");
            var open = refreshed.Children.FirstOrDefault(child => child.ClassName.Equals("Button", StringComparison.OrdinalIgnoreCase) && child.ControlId == profile.FileOpenControlId)
                ?? throw new InvalidOperationException("IPC_INPUT_OPEN_CONTROL_NOT_FOUND");
            var fileHandle = new IntPtr(fileName.Handle);
            SendMessage(fileHandle, WmSetText, IntPtr.Zero, path);
            if (!ReadText(fileHandle, false).Equals(path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("IPC_INPUT_FILENAME_READBACK_FAILED");
            SendMessage(new IntPtr(open.Handle), BmClick, IntPtr.Zero, IntPtr.Zero);
            var closeDeadline = DateTime.UtcNow.AddSeconds(8) < deadline ? DateTime.UtcNow.AddSeconds(8) : deadline;
            var chooserHandle = chooser!.Handle;
            WaitUntil(() => TopWindowsForCurrentProcess().All(window => window.Handle != chooserHandle), closeDeadline, "IPC_INPUT_CHOOSER_DID_NOT_CLOSE");
            ReadAndCloseAddFileMessages();
            var addDeadline = DateTime.UtcNow.AddSeconds(15) < deadline ? DateTime.UtcNow.AddSeconds(15) : deadline;
            WaitForInputAdded(addDeadline);
        }

        private void ReadAndCloseAddFileMessages()
        {
            var windows = TopWindowsForCurrentProcess();
            var panel = windows.FirstOrDefault(window => window.Visible &&
                (window.ClassName.Equals("TForm_AddFileMessages", StringComparison.OrdinalIgnoreCase) ||
                 window.Caption.Equals("Add File Messages", StringComparison.OrdinalIgnoreCase)));
            if (panel is null)
            {
                var batch = windows.FirstOrDefault(IsBatchWindow);
                if (batch is null)
                    return;
                panel = batch.Children.FirstOrDefault(child => child.Visible && child.Caption.Equals("Add File Messages", StringComparison.OrdinalIgnoreCase));
            }
            if (panel is null)
                return;
            var tree = ReadWindow(new IntPtr(panel.Handle));
            List<AutomationRecord> automation;
            try
            {
                automation = ReadAutomationTree(new IntPtr(panel.Handle));
            }
            catch { automation = []; }
            foreach (var node in automation.Where(item => item.AutomationId.StartsWith("TreeNode ", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                try
                {
                    ExpandAutomationElement(new IntPtr(panel.Handle), node.AutomationId);
                }
                catch { }
            }
            var messageTree = tree.Children.FirstOrDefault(child => child.ClassName.Equals("TdxTreeList", StringComparison.OrdinalIgnoreCase));
            if (messageTree is not null)
            {
                var handle = new IntPtr(messageTree.Handle);
                SendMessage(handle, WmKeyDown, new IntPtr(VkHome), IntPtr.Zero);
                SendMessage(handle, WmKeyUp, new IntPtr(VkHome), IntPtr.Zero);
                SendMessage(handle, WmKeyDown, new IntPtr(VkRight), IntPtr.Zero);
                SendMessage(handle, WmKeyUp, new IntPtr(VkRight), IntPtr.Zero);
            }
            if (automation.Any(item => item.AutomationId.StartsWith("TreeNode ", StringComparison.OrdinalIgnoreCase)))
            {
                Thread.Sleep(100);
                try
                {
                    automation = ReadAutomationTree(new IntPtr(panel.Handle));
                }
                catch { }
            }
            var messages = tree.Children.Where(child => !string.IsNullOrWhiteSpace(child.Caption) &&
                    !child.Caption.Equals("Close", StringComparison.OrdinalIgnoreCase)).Select(child => child.Caption.Trim())
                .Concat(automation.Where(item => !string.IsNullOrWhiteSpace(item.Name) &&
                    !item.Name.Equals(item.AutomationId, StringComparison.OrdinalIgnoreCase) &&
                    !item.Name.Equals("Close", StringComparison.OrdinalIgnoreCase) &&
                    !item.Name.Equals("Add File Messages", StringComparison.OrdinalIgnoreCase)).Select(item => item.Name.Trim()))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            lastAddFileMessages = messages;
            AutomationModule.WriteDiagnostic("ipc-add-file-messages", JsonSerializer.Serialize(new
            {
                captured_utc = DateTimeOffset.UtcNow,
                window = tree,
                automation,
                messages
            }, JsonOptions.Indented));
            var close = tree.Children.FirstOrDefault(child => child.Visible && child.Enabled && child.Caption.Equals("Close", StringComparison.OrdinalIgnoreCase));
            if (close is not null)
                ActivateCustomControl(new IntPtr(close.Handle));
            else
                PostMessage(new IntPtr(panel.Handle), WmClose, IntPtr.Zero, IntPtr.Zero);
            var closeDeadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < closeDeadline && TopWindowsForCurrentProcess().Any(window => window.Handle == panel.Handle))
                Thread.Sleep(25);
            if (messages.Any(message => message.Contains("Fatal Error", StringComparison.OrdinalIgnoreCase) || message.Contains("Error:", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("Invalid", StringComparison.OrdinalIgnoreCase) || message.Contains("Unsupported", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("Cannot", StringComparison.OrdinalIgnoreCase) || message.Contains("Failed", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("IPC_INPUT_REJECTED: " + string.Join(" | ", messages));
        }

        private GeneratedOutputSet WaitForOutputs(DateTime deadline)
        {
            var stable = new Dictionary<string, (long Length, DateTime Write, int Count)>(StringComparer.OrdinalIgnoreCase);
            var expected = ExpectedLibraryPaths;
            while (DateTime.UtcNow < deadline)
            {
                ThrowIfCancellationRequested();
                var actualLibraries = Directory.EnumerateFiles(request.OutputDirectory, "*.PcbLib", SearchOption.TopDirectoryOnly).ToArray();
                var unexpected = actualLibraries.Where(path => !expected.Contains(path, StringComparer.OrdinalIgnoreCase)).ToArray();
                if (unexpected.Length > 0)
                    throw new InvalidOperationException("IPC_UNEXPECTED_OUTPUT_LIBRARY: " + string.Join('|', unexpected));
                foreach (var path in actualLibraries)
                    TrackStable(path, stable);
                var reports = Directory.EnumerateFiles(request.OutputDirectory, "*.htm*", SearchOption.TopDirectoryOnly).ToArray();
                foreach (var path in reports)
                    TrackStable(path, stable);
                if (Directory.Exists(ModelDirectory))
                    foreach (var path in Directory.EnumerateFiles(ModelDirectory, "*", SearchOption.AllDirectories).Where(IsStepFile))
                        TrackStable(path, stable);
                // A rejected native batch creates and closes its report without a
                // PcbLib. Surface that authoritative Altium error immediately
                // instead of waiting for the library timeout.
                if (request.GenerateReport && reports.Length > 0 && reports.All(path => stable.TryGetValue(path, out var state) && state.Count >= 4 && state.Length > 0))
                    ValidateReports(reports);
                var librariesReady = expected.All(path => stable.TryGetValue(path, out var state) && state.Count >= 4 && state.Length > 0);
                if (librariesReady)
                {
                    var stepFiles = Directory.Exists(ModelDirectory)
                        ? Directory.EnumerateFiles(ModelDirectory, "*", SearchOption.AllDirectories).Where(IsStepFile).ToArray() : [];
                    var expectedStepCount = items.Where(item => !NativeStepUnsupportedFamilies.Contains(item.Family)).Select(item => item.FootprintName).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                    if (request.Generate3dModel && stepFiles.Length < expectedStepCount)
                    {
                        Thread.Sleep(100);
                        continue;
                    }
                    if (!request.Generate3dModel && stepFiles.Length > 0)
                        throw new InvalidOperationException("IPC_3D_OUTPUT_PRESENT_WHEN_DISABLED");
                    if (stepFiles.Any(path => !stable.TryGetValue(path, out var state) || state.Count < 4 || state.Length == 0))
                    {
                        Thread.Sleep(100);
                        continue;
                    }
                    if (request.GenerateReport)
                    {
                        if (reports.Length == 0 || reports.Any(path => !stable.TryGetValue(path, out var state) || state.Count < 4 || state.Length == 0))
                        {
                            Thread.Sleep(100);
                            continue;
                        }
                        ValidateReports(reports);
                    }
                    else if (reports.Length > 0)
                        throw new InvalidOperationException("IPC_REPORT_PRESENT_WHEN_DISABLED");
                    return new(expected, stepFiles, reports);
                }
                Thread.Sleep(100);
            }
            throw new InvalidOperationException("IPC_GENERATED_LIBRARY_TIMEOUT");
        }

        private static void TrackStable(string path, Dictionary<string, (long Length, DateTime Write, int Count)> stable)
        {
            var info = new FileInfo(path);
            if (stable.TryGetValue(path, out var state) && state.Length == info.Length && state.Write == info.LastWriteTimeUtc)
                stable[path] = (state.Length, state.Write, state.Count + 1);
            else
                stable[path] = (info.Length, info.LastWriteTimeUtc, 0);
        }

        private static bool IsStepFile(string path) => Path.GetExtension(path).Equals(".step", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".stp", StringComparison.OrdinalIgnoreCase);

        private static void ValidateReports(string[] reports)
        {
            var parsedRows = 0;
            var failures = new List<string>();
            var rowPattern = new Regex("<td[^>]*class=\\\"column1\\\"[^>]*>(.*?)</td>\\s*<td[^>]*class=\\\"column2\\\"[^>]*>(\\d+)</td>\\s*<td[^>]*class=\\\"column3\\\"[^>]*>(\\d+)</td>\\s*<td[^>]*class=\\\"column4\\\"[^>]*>(\\d+)</td>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (var report in reports)
                foreach (Match match in rowPattern.Matches(File.ReadAllText(report)))
                {
                    parsedRows++;
                    var fatal = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                    var errors = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
                    if (fatal > 0 || errors > 0)
                        failures.Add($"{Path.GetFileName(report)} fatal={fatal} errors={errors}");
                }
            if (parsedRows == 0)
                throw new InvalidOperationException("IPC_BATCH_REPORT_UNPARSEABLE");
            if (failures.Count > 0)
                throw new InvalidOperationException("IPC_BATCH_REPORT_ERRORS: " + string.Join(" | ", failures));
        }

        private static WindowRecord? FindBatchWindow() => TopWindowsForCurrentProcess().FirstOrDefault(IsBatchWindow);
        private void WaitForInputAdded(DateTime deadline)
        {
            while (DateTime.UtcNow < deadline)
            {
                ThrowIfCancellationRequested();
                ReadAndCloseAddFileMessages();
                var batch = FindBatchWindow();
                if (batch?.Children.FirstOrDefault(child => Matches(child, "TXPBitBtn", "Remove Files"))?.Enabled == true ||
                   batch?.Children.FirstOrDefault(child => Matches(child, "TXPBitBtn", "Start"))?.Enabled == true)
                    return;
                Thread.Sleep(25);
            }
            var observed = FindBatchWindow();
            if (observed is not null)
                AutomationModule.WriteDiagnostic("ipc-batch-after-add", JsonSerializer.Serialize(new
                {
                    captured_utc = DateTimeOffset.UtcNow,
                    window = observed,
                    automation = ReadAutomationTree(new IntPtr(observed.Handle))
                }, JsonOptions.Indented));
            throw new InvalidOperationException(lastAddFileMessages.Length == 0 ? "IPC_INPUT_FILE_NOT_ADDED" : "IPC_INPUT_FILE_NOT_ADDED: " + string.Join(" | ", lastAddFileMessages));
        }
        private static bool Matches(WindowRecord item, string className, string? caption) =>
            item.ClassName.Equals(className, StringComparison.OrdinalIgnoreCase) &&
            (caption is null || item.Caption.Equals(caption, StringComparison.OrdinalIgnoreCase));
        private static void SetBatchToggle(WindowRecord root, string automationId, string caption, bool value, bool required)
        {
            var applied = TrySetCheckedByAutomationId(root, automationId, caption, value);
            if (required && !applied)
                throw new InvalidOperationException($"IPC_BATCH_CONTROL_NOT_FOUND_OR_DISABLED: {caption} ({automationId})");
        }

        private static void SetTextByAutomationId(WindowRecord root, string automationId, string value)
        {
            var element = FindAutomationElement(new IntPtr(root.Handle), automationId)
                ?? throw new InvalidOperationException($"IPC_BATCH_TEXT_CONTROL_NOT_FOUND: {automationId}");
            var handle = new IntPtr(element.Current.NativeWindowHandle);
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException($"IPC_BATCH_TEXT_HANDLE_UNAVAILABLE: {automationId}");
            SendMessage(handle, WmSetText, IntPtr.Zero, value);
            Thread.Sleep(80);
            var actual = ReadText(handle, false);
            if (!actual.Equals(value, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"IPC_BATCH_TEXT_READBACK_FAILED: {automationId} expected {value}, got {actual}");
        }

        private static void SetRadioByAutomationId(WindowRecord root, string automationId, string description)
        {
            var element = FindAutomationElement(new IntPtr(root.Handle), automationId)
                ?? throw new InvalidOperationException($"IPC_BATCH_RADIO_NOT_FOUND: {automationId}");
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selectionObject))
            {
                var selection = (SelectionItemPattern)selectionObject;
                if (!selection.Current.IsSelected)
                {
                    try
                    {
                        selection.Select();
                    }
                    catch (COMException) { ActivateCustomControl(new IntPtr(element.Current.NativeWindowHandle)); }
                    Thread.Sleep(100);
                    element = FindAutomationElement(new IntPtr(root.Handle), automationId) ?? element;
                }
                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out selectionObject) && ((SelectionItemPattern)selectionObject).Current.IsSelected)
                    return;
            }
            ActivateCustomControl(new IntPtr(element.Current.NativeWindowHandle));
            Thread.Sleep(100);
            element = FindAutomationElement(new IntPtr(root.Handle), automationId) ?? element;
            if (!element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out selectionObject) || !((SelectionItemPattern)selectionObject).Current.IsSelected)
                throw new InvalidOperationException($"IPC_BATCH_RADIO_READBACK_FAILED: {description} ({automationId})");
        }

        private static void ClickByAutomationId(WindowRecord root, string automationId, string caption)
        {
            if (!TryClickByAutomationId(root, automationId, caption))
                throw new InvalidOperationException($"IPC_BATCH_BUTTON_NOT_FOUND_OR_DISABLED: {caption} ({automationId})");
        }

        private static bool TryClickByAutomationId(WindowRecord root, string automationId, string caption)
        {
            var element = FindAutomationElement(new IntPtr(root.Handle), automationId);
            if (element is null || !element.Current.IsEnabled || element.Current.IsOffscreen)
                return false;
            var handle = new IntPtr(element.Current.NativeWindowHandle);
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException($"IPC_BATCH_BUTTON_HANDLE_UNAVAILABLE: {caption} ({automationId})");
            ActivateCustomControl(handle);
            return true;
        }
        private void WaitUntil(Func<bool> condition, DateTime deadline, string error)
        {
            while (DateTime.UtcNow < deadline)
            {
                ThrowIfCancellationRequested();
                if (condition())
                    return;
                Thread.Sleep(25);
            }
            throw new InvalidOperationException(error);
        }
        private static void CloseOwnedDialogs(long batchHandle)
        {
            foreach (var window in TopWindowsForCurrentProcess().Where(window => window.Handle == batchHandle || window.ClassName == "#32770" || window.Caption.Equals("Add File Messages", StringComparison.OrdinalIgnoreCase)))
                PostMessage(new IntPtr(window.Handle), WmClose, IntPtr.Zero, IntPtr.Zero);
        }
        private bool CloseBatchDialog(WindowRecord dialog, DateTime deadline)
        {
            var closeDeadline = DateTime.UtcNow.AddSeconds(1) < deadline ? DateTime.UtcNow.AddSeconds(1) : deadline;
            while (DateTime.UtcNow < closeDeadline)
            {
                var current = FindBatchWindow();
                if (current is null)
                    return true;
                if (TryClickByAutomationId(current, profile.CloseButton, "Close"))
                {
                    Thread.Sleep(100);
                    if (FindBatchWindow() is null)
                        return true;
                }
                Thread.Sleep(50);
            }
            PostMessage(new IntPtr(dialog.Handle), WmClose, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(100);
            return FindBatchWindow() is null;
        }
        private void CloseReportDocuments(string[] reports)
        {
            AutomationModule.InvokeOnMainThread(() =>
            {
                foreach (var report in reports)
                {
                    var document = IClientHelper.GetDocumentByPath(client, report);
                    if (document is null)
                        continue;
                    document.SetModified(false);
                    ForegroundLease.CloseDocument(client, document);
                }
                return true;
            });
        }
        private void ThrowIfCancellationRequested()
        {
            if (cancellationRequested())
                throw new OperationCanceledException("IPC_BATCH_CANCELED");
        }
        private static List<WindowRecord> CompactDiagnosticWindows(long? batchHandle) => TopWindowsForCurrentProcess()
            .Where(window => window.Handle == batchHandle || window.ClassName == "#32770" || IsBatchWindow(window)).Take(4).ToList();
        private static void ActivateCustomControl(IntPtr handle)
        {
            if (!GetClientRect(handle, out var bounds))
                throw new InvalidOperationException("IPC_BATCH_CONTROL_BOUNDS_UNAVAILABLE");
            var x = Math.Max(1, (bounds.Right - bounds.Left) / 2);
            var y = Math.Max(1, (bounds.Bottom - bounds.Top) / 2);
            var point = new IntPtr((y << 16) | (x & 0xffff));
            PostMessage(handle, WmLButtonDown, new IntPtr(MkLButton), point);
            PostMessage(handle, WmLButtonUp, IntPtr.Zero, point);
        }
    }

    private static GeneratedLibrary InspectGeneratedLibrary(string path, bool require3dModel = false, string[]? appliedFields = null)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var library = PCB.IPCB_ServerInterfaceHelper.LoadPCBLibraryFromFile(server, path)
            ?? throw new ApiException(422, "IPC_GENERATED_LIBRARY_READBACK_FAILED", "Altium could not read generated library: " + path);
        try
        {
            var names = new List<string>();
            var descriptions = new List<string>();
            var primitiveCount = 0;
            var bodyCount = 0;
            for (var index = 0; index < library.ComponentCount(); index++)
            {
                var component = PCB.IPCB_LibraryHelper.GetComponent(library, index);
                if (component is null)
                    continue;
                names.Add(component.GetState_Pattern());
                descriptions.Add(component.GetState_Description());
                var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create((PCB.IPCB_Group)component);
                if (iterator is null)
                    continue;
                try
                {
                    iterator.SetState_FilterAll();
                    for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null;
                        primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    {
                        primitiveCount++;
                        if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                            bodyCount++;
                    }
                }
                finally
                {
                    var owned = iterator;
                    PCB.IPCB_GroupHelper.GroupIterator_Destroy((PCB.IPCB_Group)component, ref owned);
                }
            }
            if (names.Count == 0)
                throw new ApiException(422, "IPC_GENERATED_LIBRARY_EMPTY", "Generated library contains no footprints: " + path);
            if (require3dModel && bodyCount == 0)
                throw new ApiException(422, "IPC_3D_BODY_MISSING", "3D-body generation was requested but native read-back found no component body: " + path);
            var info = new FileInfo(path);
            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
            return new(path, info.Length, hash, names.Count, names.ToArray(), descriptions.ToArray(), primitiveCount, bodyCount, appliedFields ?? []);
        }
        finally
        {
            var owned = library;
            PCB.IPCB_ServerInterfaceHelper.DestroyPCBLibrary(server, ref owned);
        }
    }

    private static List<WindowRecord> TopWindowsForCurrentProcess()
    {
        var pid = Environment.ProcessId;
        var result = new List<WindowRecord>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var owner);
            if (owner == (uint)pid && IsWindowVisible(handle))
                result.Add(ReadWindow(handle));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    private static List<AutomationRecord> ReadAutomationTree(IntPtr handle)
    {
        var root = AutomationElement.FromHandle(handle);
        var elements = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        var result = new List<AutomationRecord>();
        foreach (AutomationElement element in elements)
        {
            try
            {
                var current = element.Current;
                var bounds = current.BoundingRectangle;
                if (string.IsNullOrWhiteSpace(current.AutomationId) && string.IsNullOrWhiteSpace(current.Name))
                    continue;
                result.Add(new(current.AutomationId ?? "", current.Name ?? "", current.ClassName ?? "", current.ControlType?.ProgrammaticName ?? "",
                    current.IsEnabled, current.IsOffscreen, FiniteOrNull(bounds.Left), FiniteOrNull(bounds.Top), FiniteOrNull(bounds.Width), FiniteOrNull(bounds.Height)));
            }
            catch (ElementNotAvailableException) { }
        }
        return result;
    }
    private static double? FiniteOrNull(double value) => double.IsFinite(value) ? value : null;

    private static void InvokeAutomation(IntPtr handle)
    {
        var element = AutomationElement.FromHandle(handle);
        if (!element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
            throw new InvalidOperationException("IPC_AUTOMATION_INVOKE_UNAVAILABLE");
        ((InvokePattern)pattern).Invoke();
    }
    private static void SelectAutomationItem(IntPtr rootHandle, string automationId)
    {
        var root = AutomationElement.FromHandle(rootHandle);
        var element = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
            ?? throw new InvalidOperationException("IPC_AUTOMATION_ITEM_NOT_FOUND: " + automationId);
        if (element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scrollObject))
        {
            ((ScrollItemPattern)scrollObject).ScrollIntoView();
            Thread.Sleep(40);
            element = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId)) ?? element;
        }
        if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selectionObject))
        {
            ((SelectionItemPattern)selectionObject).Select();
            Thread.Sleep(80);
            var refreshed = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
            if (refreshed is not null && refreshed.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var refreshedSelection) && ((SelectionItemPattern)refreshedSelection).Current.IsSelected)
                return;
        }
        var tree = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "TreeList_FootprintTypes"))
            ?? throw new InvalidOperationException("IPC_PACKAGE_TREE_NOT_FOUND");
        var treeHandle = new IntPtr(tree.Current.NativeWindowHandle);
        if (treeHandle == IntPtr.Zero)
            throw new InvalidOperationException("IPC_PACKAGE_TREE_HANDLE_UNAVAILABLE");
        var nodes = root.FindAll(TreeScope.Descendants, Condition.TrueCondition)
            .Cast<AutomationElement>().Where(node => node.Current.AutomationId.StartsWith("TreeNode ", StringComparison.OrdinalIgnoreCase)).ToArray();
        var targetIndex = Array.FindIndex(nodes, node => node.Current.AutomationId.Equals(automationId, StringComparison.OrdinalIgnoreCase));
        if (targetIndex < 0)
            throw new InvalidOperationException("IPC_PACKAGE_TREE_INDEX_NOT_FOUND: " + automationId);
        // The TXP virtual-tree provider advertises SelectionItemPattern but its
        // Select operation is a no-op for many nodes and its screen bounds can
        // be infinite. Drive the native tree deterministically by logical
        // order instead of synthesizing a coordinate click.
        SendMessage(treeHandle, WmSetFocus, IntPtr.Zero, IntPtr.Zero);
        SendMessage(treeHandle, WmKeyDown, new IntPtr(VkHome), IntPtr.Zero);
        SendMessage(treeHandle, WmKeyUp, new IntPtr(VkHome), IntPtr.Zero);
        for (var index = 0; index < targetIndex; index++)
        {
            SendMessage(treeHandle, WmKeyDown, new IntPtr(VkDown), IntPtr.Zero);
            SendMessage(treeHandle, WmKeyUp, new IntPtr(VkDown), IntPtr.Zero);
        }
        Thread.Sleep(80);
    }

    private static WindowRecord ReadWindow(IntPtr handle)
    {
        var children = new List<WindowRecord>();
        EnumChildWindows(handle, (child, _) => { children.Add(ReadWindowShallow(child)); return true; }, IntPtr.Zero);
        var shallow = ReadWindowShallow(handle);
        return shallow with
        {
            Children = children
        };
    }

    private static WindowRecord ReadWindowShallow(IntPtr handle) => new(
        handle.ToInt64(), ReadText(handle, true), ReadText(handle, false), GetDlgCtrlID(handle),
        IsWindowEnabled(handle), IsWindowVisible(handle), []);

    private static string ReadText(IntPtr handle, bool className)
    {
        var buffer = new StringBuilder(1024);
        if (className)
            GetClassName(handle, buffer, buffer.Capacity);
        else
            GetWindowText(handle, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private delegate bool EnumWindowProc(IntPtr handle, IntPtr parameter);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maximum);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder text, int maximum);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr handle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wParam, string lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
}
