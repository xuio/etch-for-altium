using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using Etch.ProviderData;
using EDP;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Library-level native process calls: Altium's own library report (Sch:/PCB:GenerateLibraryReport)
/// and Make PCB Library from a board (PCB:BuildPCBLibrary). Candidate-only. Probe mode dispatches the
/// process, fingerprints and WM_CLOSEs every new process-owned window (cancel) and reports the file delta,
/// so the exact dialog contract can be registered before any dialog is answered.
/// </summary>
internal static class LibraryProcessActions
{
    /// <summary>Audited structural identities (config/dialog-structural-identities.json) of the
    /// "Library Report Settings" dialog (TReportLibraryForm), one per library kind.</summary>
    internal const string SchReportAlias = "sha256:cd2080214091f6d2e69f6eb267fca052d725d8e559bd34c6c64555be6f1732b7";
    internal const string PcbReportAlias = "sha256:dab71eba216f59903407b67cf410f7b1311047c1efabdd91472ae158913b30b0";
    internal const string ReportDialogClass = "TReportLibraryForm";
    internal const string ReportDialogTitle = "Library Report Settings";

    internal static object Report(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.report params", "path", "mode", "output_path", "overwrite", "style");
        var path = RequireCandidate(parameters, "library.report");
        var extension = Path.GetExtension(path);
        var isSch = extension.Equals(".SchLib", StringComparison.OrdinalIgnoreCase);
        if (!isSch && !extension.Equals(".PcbLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "LIBRARY_KIND_UNSUPPORTED", path);
        var mode = Mode(parameters);
        var style = JsonFields.String(parameters, "style") ?? "document";
        if (style is not ("document" or "browser"))
            throw new ApiException(400, "REPORT_STYLE_UNSUPPORTED", "style must be document (one file, default) or browser (an HTML file set).", new { style });
        var reportExtension = style == "document" ? DocumentReportExtension : ".html";
        var process = isSch ? "Sch:GenerateLibraryReport" : "PCB:GenerateLibraryReport";
        string[] replaced = [];
        var output = mode == "run"
            ? RequireOutput(parameters, "library.report", Path.ChangeExtension(path, (isSch ? ".SchLib-report" : ".PcbLib-report") + reportExtension), reportExtension, out replaced, companions: true)
            : null;
        var before = Hash(path);
        var document = WorkspaceActions.OpenShownDocument(client, isSch ? "SCHLIB" : "PCBLIB", path);
        if (document.GetModified())
            throw new ApiException(409, "LIBRARY_MODIFIED", "library.report requires a saved candidate library.", new { path });
        if (mode == "probe")
        {
            var census = RunCensused(client, process, "", Path.GetDirectoryName(path)!);
            var afterProbe = Hash(path);
            return new
            {
                schema = "org.etch.library-report",
                version = "0.1.0",
                status = "probed",
                candidate_only = true,
                path,
                library_kind = isSch ? "SchLib" : "PcbLib",
                process,
                mode,
                native_sha256_before = before,
                native_sha256_after = afterProbe,
                source_unchanged = before == afterProbe,
                census
            };
        }

        // Old report files go only now, after every refusal, right before the generation (Altium never sees them).
        foreach (var file in replaced)
            File.Delete(file);
        var started = DateTime.UtcNow;
        var directory = Path.GetDirectoryName(output!)!;
        var snapshot = Snapshot(directory);
        var prepared = "";
        var allow = new ActionDialogPolicy.Allow(isSch ? SchReportAlias : PcbReportAlias, ReportDialogClass, ReportDialogTitle, "TXPBitBtn", "OK",
            Activation: ActionDialogPolicy.ControlActivation.UiaInvoke,
            Prepare: new("report-settings", window => prepared = PrepareReportDialog(window, output!, style)));
        // Approved exception (library.report only): Altium's closing OK-only "Information" box is answered OK only
        // after etch has verified the chosen report file exists (non-empty, written by this run) and the source
        // library bytes are unchanged. The message text is painted (not exposed), so it is pinned by its audited
        // structure + content fingerprint. A failed check fails the action.
        var information = new ActionDialogPolicy.Allow(ReportInformationAlias, "TMessageForm", "Information", "TXPBitBtn", "OK",
            Activation: ActionDialogPolicy.ControlActivation.UiaInvoke,
            Prepare: new("report-output-verified", window => VerifyReportBeforeInformationOk(window, path, before, output!, started)));
        var events = DispatchWithPolicy(client, "library.report", process, "", [allow, information]);
        var after = Hash(path);
        if (after != before)
            throw new ApiException(422, "REPORT_MUTATED_LIBRARY", "Altium's library report changed the candidate library bytes.", new { before, after });
        if (!File.Exists(output!) || File.GetLastWriteTimeUtc(output!) < started.AddSeconds(-2))
            throw new ApiException(422, "REPORT_OUTPUT_MISSING", "Altium returned from the library report without writing the chosen report file.", new
            {
                output_path = output,
                written_files = Written(directory, snapshot),
                dialogs = Dialogs(events)
            });
        var bytes = new FileInfo(output!).Length;
        if (bytes == 0)
            throw new ApiException(422, "REPORT_OUTPUT_EMPTY", output!);
        var written = Written(directory, snapshot);
        return new
        {
            schema = "org.etch.library-report",
            version = "0.1.0",
            status = "written",
            candidate_only = true,
            path,
            library_kind = isSch ? "SchLib" : "PcbLib",
            process,
            mode,
            native_sha256_before = before,
            native_sha256_after = after,
            source_unchanged = true,
            report_path = output,
            report_sha256 = Hash(output!),
            report_bytes = bytes,
            report_style = style,
            report_format = style == "document" ? "single document (Document style)" : "html file set (Browser style)",
            written_count = written.Length,
            written_files = written,
            dialog_settings = prepared,
            dialogs = Dialogs(events),
            authority = "installed Altium library report process; settings dialog answered through an exact audited structure with read-back before OK"
        };
    }

    /// <summary>library.component_report: Altium's library component report (.SchLib/.PcbLib/.LibPkg; .IntLib refused) through the typed SDK
    /// services of the SCH server (SCH.IGetLibraryReportInfo + SCH.IGenerateReport, service names
    /// "GetLibraryReportInfo"/"GenerateReport"); no process call and no declared dialog (the always-on monitor fails
    /// any modal closed). Probe is read-only (title, component count, component list); run writes into out_dir.</summary>
    internal static object ComponentReport(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.component_report params", "path", "mode", "out_dir", "overwrite", "if_hash", "lib_type");
        var path = RequireCandidate(parameters, "library.component_report");
        var extension = Path.GetExtension(path);
        // An .IntLib makes Internal_GetLibraryReportInfo open "Open Integrated Library" (Extract/Install/Cancel):
        // refuse before any Altium call and point to the source libraries instead.
        if (extension.Equals(".IntLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "LIB_REPORT_INTLIB_NEEDS_SOURCE", "library.component_report does not open integrated libraries (Altium prompts Extract/Install); pass the source .SchLib or .PcbLib instead.", new { path, accepted = new[] { ".SchLib", ".PcbLib", ".LibPkg" } });
        if (!extension.Equals(".SchLib", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".PcbLib", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".LibPkg", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "LIBRARY_KIND_UNSUPPORTED", "library.component_report accepts only .SchLib, .PcbLib or .LibPkg sources.", new { path });
        var mode = Mode(parameters);
        var libType = JsonFields.String(parameters, "lib_type") ?? extension.TrimStart('.');
        var before = Hash(path);
        var expected = JsonFields.String(parameters, "if_hash");
        if (expected is not null && !expected.Equals(before, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "SOURCE_HASH_MISMATCH", "if_hash does not match the source library.", new { path, if_hash = expected, actual = before });
        string? output = null;
        string[] replaced = [];
        if (mode == "run")
        {
            var raw = JsonFields.String(parameters, "out_dir");
            var directory = Path.GetFullPath(raw is null ? Path.GetDirectoryName(path)! : ServerConfig.Load().RequireAllowedPath(raw)).Replace('/', '\\');
            if (!ServerConfig.Load().IsGovernedCandidatePath(directory))
                throw new ApiException(403, "OUTPUT_CANDIDATE_REQUIRED", "library.component_report writes only inside candidate roots.", new { out_dir = directory });
            if (!Directory.Exists(directory))
                throw new ApiException(404, "OUTPUT_DIRECTORY_NOT_FOUND", directory);
            output = Path.Combine(directory, Path.GetFileNameWithoutExtension(path) + "-components.html");
            OutputFolderCore.RefuseDesignFile(output, "out_dir");
            replaced = ReportFileSet(output);
            if (replaced.Length > 0 && !JsonFields.Bool(parameters, "overwrite", false))
                throw new ApiException(409, "OUTPUT_EXISTS", "library.component_report refuses to replace an existing report unless overwrite is true.", new { report_path = output, existing_count = replaced.Length, existing = replaced.Take(10).Select(Path.GetFileName).ToArray() });
        }

        // SCH.IGetLibraryReportInfo, SCH.IGenerateReport, SCH.ILibraryReportInfo and DXP.ISupportService are dispatch
        // interfaces (IID of IDispatch, InterfaceIsIDispatch): a .NET type test only asks for IDispatch and always says yes.
        // Whether an object really implements one shows on the first dispatched member call, so every check is that call
        // under AltiumCast.TryTyped (Altium's "Interface not supported" = false). Other discovery errors are recorded per step.
        var failures = new System.Collections.Generic.List<object>();
        T? Step<T>(string step, Func<T?> read) where T : class
        {
            try { return read(); }
            catch (Exception error) { failures.Add(new { step, error = error.GetType().Name, message = error.Message }); return null; }
        }
        var schServer = Step<SCH.ISch_ServerInterface>("SCH.GlobalVars.SchServer", () => SCH.GlobalVars.SchServer);
        var candidates = new (string Route, object? Value)[]
        {
            ("SCH.GlobalVars.SchServer", schServer),
            ("IClientHelper.GetServerModuleByName(SCH)", Step<object>("IClientHelper.GetServerModuleByName(SCH)", () => IClientHelper.GetServerModuleByName(client, "SCH")))
        };
        SCH.IGetLibraryReportInfo? getInfo = null;
        object? reportInfo = null;
        object? info = null;
        var routes = new System.Collections.Generic.List<object>();
        foreach (var c in candidates)
        {
            bool? implementsGetInfo = null;
            if (c.Value is not null && getInfo is null)
            {
                object? raw = null;
                try
                {
                    implementsGetInfo = AltiumCast.TryTyped(() => raw = RefusingAnyWindow(() => ((SCH.IGetLibraryReportInfo)c.Value).Internal_GetLibraryReportInfo(path, libType)));
                }
                catch (Exception error) when (error is not ApiException)
                {
                    failures.Add(new { step = c.Route + " Internal_GetLibraryReportInfo", error = error.GetType().Name, message = error.Message });
                }
                if (implementsGetInfo == true)
                {
                    getInfo = (SCH.IGetLibraryReportInfo)c.Value;
                    reportInfo = raw;
                    info = ReportInfoSummary(raw) ?? new { unexpected_type = raw?.GetType().FullName ?? "null" };
                }
            }
            routes.Add(new
            {
                route = c.Route,
                present = c.Value is not null,
                supports_get_info = c.Value is null ? null : Step<object>(c.Route + ".SupportsService(GetLibraryReportInfo)", () => ((DXP.ISupportService)c.Value).SupportsService("GetLibraryReportInfo")),
                supports_generate = c.Value is null ? null : Step<object>(c.Route + ".SupportsService(GenerateReport)", () => ((DXP.ISupportService)c.Value).SupportsService("GenerateReport")),
                implements_get_library_report_info = implementsGetInfo
            });
        }
        var afterInfo = Hash(path);
        if (afterInfo != before)
            throw new ApiException(422, "REPORT_MUTATED_LIBRARY", "Reading the report info changed the candidate library bytes.", new { before, after = afterInfo });
        if (getInfo is null)
            throw new ApiException(422, "REPORT_SERVICE_UNAVAILABLE", "The SCH server exposes no typed library report service.", new { routes, failures });

        if (mode == "probe")
        {
            return new
            {
                schema = "org.etch.library-component-report",
                version = "0.1.0",
                status = "probed",
                candidate_only = true,
                path,
                lib_type = libType,
                mode,
                routes,
                info,
                dialog_policy = ComponentReportDialogPolicy,
                native_sha256_before = before,
                native_sha256_after = afterInfo,
                source_unchanged = true
            };
        }

        if (ReportInfoSummary(reportInfo) is null)
            throw new ApiException(422, "REPORT_INFO_UNAVAILABLE", "Internal_GetLibraryReportInfo returned no ILibraryReportInfo.", new { unexpected_type = reportInfo?.GetType().FullName ?? "null", routes, failures });
        foreach (var file in replaced)
            File.Delete(file);
        var outDir = Path.GetDirectoryName(output!)!;
        var sourceDir = Path.GetDirectoryName(path)!;
        var snapshot = Snapshot(outDir);
        var sourceSnapshot = Snapshot(sourceDir);
        var started = DateTime.UtcNow;
        // Which object implements SCH.IGenerateReport is not documented: the SCH server itself answers "Interface not
        // supported" (live par6, L05 CODE3). Try each reachable object with each plausible first argument; the first call
        // Altium accepts writes the report, every refused pair is reported.
        var targets = candidates.Concat(new (string Route, object? Value)[]
        {
            ("ILibraryReportInfo", reportInfo),
            ("SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath", schServer is null ? null : Step<object>("SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath", () => SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(schServer, path))),
            ("IClientHelper.GetDocumentByPath", Step<object>("IClientHelper.GetDocumentByPath", () => IClientHelper.GetDocumentByPath(client, path)))
        }).Where(t => t.Value is not null).ToArray();
        var arguments = new (string Name, object Value)[] { ("ILibraryReportInfo", reportInfo!), ("IGetLibraryReportInfo service", getInfo) };
        var attempts = new System.Collections.Generic.List<object>();
        string? generatedBy = null;
        foreach (var target in targets)
        {
            foreach (var argument in arguments)
            {
                bool implemented;
                try
                {
                    implemented = AltiumCast.TryTyped(() => RefusingAnyWindow(() => { ((SCH.IGenerateReport)target.Value!).GenerateComponentReportAdvanced(argument.Value, output!, libType); return true; }));
                }
                catch (Exception error) when (error is not ApiException)
                {
                    throw new ApiException(422, "REPORT_GENERATION_FAILED", error.Message, new { error = error.GetType().Name, target = target.Route, argument = argument.Name, attempts, routes, failures });
                }
                attempts.Add(new { target = target.Route, argument = argument.Name, implements_generate_report = implemented });
                if (implemented)
                {
                    generatedBy = target.Route + " <- " + argument.Name;
                    break;
                }
            }
            if (generatedBy is not null)
                break;
        }
        if (generatedBy is null)
            throw new ApiException(501, "LIB_REPORT_GENERATE_UNAVAILABLE", "No object reachable through the typed SDK implements SCH.IGenerateReport for this library; mode probe still works.", new { attempts, routes, failures });
        var after = Hash(path);
        if (after != before)
            throw new ApiException(422, "REPORT_MUTATED_LIBRARY", "Altium's component report changed the candidate library bytes.", new { before, after });
        var written = Written(outDir, snapshot);
        var writtenBesideSource = sourceDir.Equals(outDir, StringComparison.OrdinalIgnoreCase) ? [] : Written(sourceDir, sourceSnapshot);
        if (!File.Exists(output!) || File.GetLastWriteTimeUtc(output!) < started.AddSeconds(-2) || new FileInfo(output!).Length == 0)
            throw new ApiException(422, "REPORT_OUTPUT_MISSING", "Altium returned from the component report without writing the chosen report file.", new
            {
                report_path = output,
                written_files = written,
                written_beside_source = writtenBesideSource
            });
        return new
        {
            schema = "org.etch.library-component-report",
            version = "0.1.0",
            status = "written",
            candidate_only = true,
            path,
            lib_type = libType,
            mode,
            native_sha256_before = before,
            native_sha256_after = after,
            source_unchanged = true,
            report_path = output,
            report_sha256 = Hash(output!),
            report_bytes = new FileInfo(output!).Length,
            replaced_count = replaced.Length,
            written_count = written.Length,
            written_files = written,
            written_beside_source = writtenBesideSource,
            dialog_policy = ComponentReportDialogPolicy,
            generated_by = generatedBy,
            attempts,
            authority = "typed SDK SCH.IGenerateReport.GenerateComponentReportAdvanced; no process call, no dialog answered"
        };
    }

    /// <summary>Title, component count and bounded component list of an ILibraryReportInfo, or null when the object
    /// does not implement it (dispatch interface: checked by the member calls, not a type test).</summary>
    private static object? ReportInfoSummary(object? raw)
    {
        if (raw is null)
            return null;
        object? summary = null;
        return AltiumCast.TryTyped(() =>
        {
            var report = (SCH.ILibraryReportInfo)raw;
            summary = new { title = report.GetTitle(), component_count = report.GetComponentCount(), component_list = Bounded(report.GetComponentList()) };
        }) ? summary : null;
    }

    internal const string ComponentReportDialogPolicy = "refuse-any-window";

    /// <summary>Run one typed report call under an explicit refuse-any-window dialog policy: any window it opens
    /// is closed unanswered and fails the action fast (ACTION_DIALOG_UNKNOWN with the window title and class).</summary>
    private static T RefusingAnyWindow<T>(Func<T> call)
    {
        using var policy = ActionDialogPolicy.StartRefuseAll("library.component_report", TimeSpan.FromSeconds(180));
        T value;
        try { value = call(); }
        catch (Exception) when (policy.Failure is not null) { throw policy.Failure!; }
        System.Windows.Forms.Application.DoEvents();
        policy.Complete(TimeSpan.FromMilliseconds(800));
        return value;
    }

    private static string Bounded(string? value) =>
        value is null ? "" : value.Length <= 4000 ? value : value[..4000] + "...(truncated)";

    /// <summary>Report settings: never open the result, never add it to a project, Browser style (HTML),
    /// output file = the etch-chosen path. Every write is read back; anything else fails closed.</summary>
    private static string PrepareReportDialog(nint window, string output, string style)
    {
        var root = System.Windows.Automation.AutomationElement.FromHandle(window);
        System.Windows.Automation.AutomationElement Find(string id) =>
            root.FindFirst(System.Windows.Automation.TreeScope.Descendants, new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.AutomationIdProperty, id))
            ?? throw new InvalidOperationException("REPORT_DIALOG_CONTROL_MISSING:" + id);
        System.Windows.Automation.TogglePattern Toggle(string id) =>
            Find(id).TryGetCurrentPattern(System.Windows.Automation.TogglePattern.Pattern, out var raw) ? (System.Windows.Automation.TogglePattern)raw
                : throw new InvalidOperationException("REPORT_DIALOG_TOGGLE_UNAVAILABLE:" + id);
        var open = Toggle("cbOpenReport");
        if (open.Current.ToggleState != System.Windows.Automation.ToggleState.Off)
            open.Toggle();
        if (open.Current.ToggleState != System.Windows.Automation.ToggleState.Off)
            throw new InvalidOperationException("REPORT_DIALOG_OPEN_REPORT_STILL_ON");
        if (Toggle("cbAddToProject").Current.ToggleState != System.Windows.Automation.ToggleState.Off)
            throw new InvalidOperationException("REPORT_DIALOG_ADD_TO_PROJECT_ON");
        var browser = Find(style == "document" ? "rbDocumentStyle" : "rbBrowserStyle");
        if (!browser.TryGetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern, out var rawSelect))
            throw new InvalidOperationException("REPORT_DIALOG_STYLE_SELECT_UNAVAILABLE");
        var select = (System.Windows.Automation.SelectionItemPattern)rawSelect;
        if (!select.Current.IsSelected)
            select.Select();
        if (!select.Current.IsSelected)
            throw new InvalidOperationException("REPORT_DIALOG_STYLE_NOT_SELECTED:" + style);
        var edit = Find("fneOutputFileName");
        if (!edit.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out var rawValue))
            throw new InvalidOperationException("REPORT_DIALOG_FILENAME_VALUE_UNAVAILABLE");
        var value = (System.Windows.Automation.ValuePattern)rawValue;
        if (value.Current.IsReadOnly)
            throw new InvalidOperationException("REPORT_DIALOG_FILENAME_READ_ONLY");
        value.SetValue(output);
        if (!string.Equals(value.Current.Value, output, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("REPORT_DIALOG_FILENAME_READBACK_MISMATCH");
        var checks = root.FindAll(System.Windows.Automation.TreeScope.Descendants, new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.CheckBox))
            .Cast<System.Windows.Automation.AutomationElement>()
            .Where(element => element.Current.AutomationId.StartsWith("xcb", StringComparison.Ordinal))
            .Select(element => element.Current.AutomationId + "=" + (element.TryGetCurrentPattern(System.Windows.Automation.TogglePattern.Pattern, out var t) ? ((System.Windows.Automation.TogglePattern)t).Current.ToggleState.ToString() : "?"));
        return "cbOpenReport=Off; cbAddToProject=Off; " + (style == "document" ? "rbDocumentStyle" : "rbBrowserStyle") + "=selected; fneOutputFileName=read-back; content defaults kept: " + string.Join(", ", checks);
    }

    internal const string DocumentReportExtension = ".doc";
    internal const string ReportInformationAlias = "sha256:6bac2d565315faaa4fdffb15c0dd4b3ac6742acd732d59a9ae6308245f843cea";

    private static string VerifyReportBeforeInformationOk(nint window, string source, string before, string output, DateTime started)
    {
        if (!File.Exists(output) || new FileInfo(output).Length == 0 || File.GetLastWriteTimeUtc(output) < started.AddSeconds(-2))
            throw new InvalidOperationException("REPORT_INFORMATION_BEFORE_OUTPUT");
        if (Hash(source) != before)
            throw new InvalidOperationException("REPORT_INFORMATION_SOURCE_CHANGED");
        return "output present + source unchanged; content " + ActionDialogPolicy.ContentSha256(window);
    }

    private static Dictionary<string, (long Bytes, DateTime Written)> Snapshot(string directory) =>
        Directory.EnumerateFiles(directory).ToDictionary(file => file, file => (new FileInfo(file).Length, File.GetLastWriteTimeUtc(file)), StringComparer.OrdinalIgnoreCase);

    /// <summary>Every file in the output folder that is new or changed since the snapshot (the report and,
    /// for the Browser style, its per-component pages and images).</summary>
    private static object[] Written(string directory, Dictionary<string, (long Bytes, DateTime Written)> before) =>
        Directory.EnumerateFiles(directory)
            .Where(file => !before.TryGetValue(file, out var old) || old != (new FileInfo(file).Length, File.GetLastWriteTimeUtc(file)))
            .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
            .Select(file => (object)new { name = Path.GetFileName(file), bytes = new FileInfo(file).Length })
            .ToArray();

    /// <summary>The report file plus every companion Altium writes next to it: files whose name starts with the
    /// report's stem (Browser style name_N.html) and every same-folder file those HTML/.doc pages reference
    /// (Document style writes randomly named .wmf images, Browser style .jpg images).</summary>
    internal static string[] ReportFileSet(string output)
    {
        // Only what Altium writes for one report: pages <stem><ext> and <stem>_<n><ext> (ext .html/.htm/.doc) plus the
        // images those pages reference. Never a design file or any other file that merely shares the stem (sl.SchLib).
        var directory = Path.GetDirectoryName(output)!;
        var stem = Path.GetFileNameWithoutExtension(output);
        var pagePattern = new System.Text.RegularExpressions.Regex(
            "^" + System.Text.RegularExpressions.Regex.Escape(stem) + "(?:_[0-9]+)?\\.(?:html|htm|doc)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        var pages = Directory.EnumerateFiles(directory)
            .Where(file => pagePattern.IsMatch(Path.GetFileName(file))).ToArray();
        var referenced = pages
            .SelectMany(file => ReferencePattern.Matches(File.ReadAllText(file)).Select(match => Path.Combine(directory, match.Groups[1].Value)))
            .Where(file => ReportImageExtensions.Contains(Path.GetExtension(file)) && File.Exists(file));
        return pages.Concat(referenced).Where(file => !OutputFolderCore.IsDesignFile(file))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(file => file, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static readonly System.Collections.Generic.HashSet<string> ReportImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".wmf", ".emf", ".png", ".gif", ".bmp" };

    private static readonly System.Text.RegularExpressions.Regex ReferencePattern =
        new("(?:src|href)=\"([^\"/\\\\:?#]+)\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static ActionDialogPolicy.Event[] DispatchWithPolicy(IClient client, string action, string process, string processParameters, ActionDialogPolicy.Allow[] allows)
    {
        var parameters = processParameters;
        if (allows.Length == 0)
        {
            // No dialog is expected: the always-on dialog monitor still stops on anything that appears.
            NativeProcessPolicy.Dispatch(client, process, ref parameters, IClientHelper.GetCurrentView(client));
            System.Windows.Forms.Application.DoEvents();
            return [];
        }
        using var policy = ActionDialogPolicy.Start(action, allows, TimeSpan.FromSeconds(180));
        NativeProcessPolicy.Dispatch(client, process, ref parameters, IClientHelper.GetCurrentView(client));
        System.Windows.Forms.Application.DoEvents();
        return policy.Complete(TimeSpan.FromMilliseconds(800));
    }

    private static object[] Dialogs(ActionDialogPolicy.Event[] events) =>
        events.Select(value => (object)new { value.Status, value.DialogClass, value.DialogTitle, value.ControlText, value.Action, value.StructuralIdentitySha256, value.SettleMs }).ToArray();

    /// <summary>Etch-chosen output: a governed candidate path with the required extension; an existing file is
    /// refused unless overwrite is set (then it is returned in <paramref name="replaced"/>; the caller deletes it right before
    /// the generation, after its own refusals, so Altium never raises its own overwrite prompt).</summary>
    private static string RequireOutput(JsonElement parameters, string action, string fallback, string requiredExtension, out string[] replaced, bool companions = false)
    {
        var raw = JsonFields.String(parameters, "output_path");
        var output = raw is null ? fallback : ServerConfig.Load().RequireAllowedPath(raw);
        output = Path.GetFullPath(output).Replace('/', '\\');
        OutputFolderCore.RefuseDesignFile(output, "output_path");   // never a design file (native backstop)
        if (!ServerConfig.Load().IsGovernedCandidatePath(output))
            throw new ApiException(403, "OUTPUT_CANDIDATE_REQUIRED", $"{action} writes only inside candidate roots.", new { output_path = output });
        if (!Path.GetExtension(output).Equals(requiredExtension, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "OUTPUT_EXTENSION_UNSUPPORTED", $"{action} output must end in {requiredExtension}.", new { output_path = output });
        if (!Directory.Exists(Path.GetDirectoryName(output)))
            throw new ApiException(404, "OUTPUT_DIRECTORY_NOT_FOUND", output);
        var existing = companions ? ReportFileSet(output) : File.Exists(output) ? [output] : [];
        if (existing.Length > 0 && !JsonFields.Bool(parameters, "overwrite", false))
            throw new ApiException(409, "OUTPUT_EXISTS", $"{action} refuses to replace an existing file unless overwrite is true.", new { output_path = output, existing_count = existing.Length, existing = existing.Take(10).Select(Path.GetFileName).ToArray() });
        replaced = existing;
        return output;
    }

    internal static object MakeFromBoard(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.make_from_board params", "path", "mode", "overwrite");
        var path = RequireCandidate(parameters, "library.make_from_board");
        if (!Path.GetExtension(path).Equals(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "BOARD_KIND_UNSUPPORTED", path);
        var mode = Mode(parameters);
        const string process = "PCB:BuildPCBLibrary";
        var folder = Path.GetDirectoryName(path)!;
        // Altium writes the new library next to the board as <board>.PcbLib and opens it modified (no dialog, 26.12).
        var output = Path.ChangeExtension(path, ".PcbLib");
        var projects = ProjectsNaming(folder, Path.GetFileName(path));
        if (projects.Length > 0)
            throw new ApiException(409, "BOARD_IN_PROJECT", "library.make_from_board runs only on a free candidate board; Altium could add the new library to the board's project.", new { path, projects });
        if (IClientHelper.GetDocumentByPath(client, output) is not null)
            throw new ApiException(409, "OUTPUT_OPEN", "The board's library path is already open in Altium; close it first.", new { output_path = output });
        var replaces = File.Exists(output);
        if (replaces && !JsonFields.Bool(parameters, "overwrite", false))
            throw new ApiException(409, "OUTPUT_EXISTS", "library.make_from_board refuses to replace an existing file unless overwrite is true.", new { output_path = output });
        var before = Hash(path);
        var projectsBefore = ProjectHashes(folder);
        var document = WorkspaceActions.OpenShownDocument(client, "PCB", path);
        if (document.GetModified())
            throw new ApiException(409, "BOARD_MODIFIED", "library.make_from_board requires a saved candidate board.", new { path });
        // The existing <board>.PcbLib is a design file: after every refusal it moves to the backups folder (Altium then
        // never prompts about it) and comes back after a probe and on any failure.
        var displaced = replaces ? PcbTopologyActions.Backup(output) : null;
        if (displaced is not null)
            File.Delete(output);
        void RestoreDisplaced()
        {
            if (displaced is null)
                return;
            CloseDiscarding(client, output);
            File.Copy(displaced, output, true);
        }
        try
        {
            return MakeFromBoardCore(client, path, mode, process, folder, output, before, projectsBefore, RestoreDisplaced, displaced);
        }
        catch (Exception error) when (displaced is not null)
        {
            try { RestoreDisplaced(); }
            catch (Exception restoreError) { throw new ApiException(500, "ROLLBACK_FAILED", "library.make_from_board failed and the previous library could not be restored.", new { output_path = output, backup = displaced, error = error.Message, restore_error = restoreError.Message }); }
            throw;
        }
    }

    private static object MakeFromBoardCore(IClient client, string path, string mode, string process, string folder, string output, string before, string[] projectsBefore, Action restoreDisplaced, string? displaced)
    {
        if (mode == "probe")
        {
            var census = RunCensused(client, process, "", folder);
            CloseDiscarding(client, output);
            if (File.Exists(output) && new FileInfo(output).Length == 0)
                File.Delete(output);
            restoreDisplaced();
            var afterProbe = Hash(path);
            return new
            {
                schema = "org.etch.library-make-from-board",
                version = "0.1.0",
                status = "probed",
                candidate_only = true,
                path,
                process,
                mode,
                native_sha256_before = before,
                native_sha256_after = afterProbe,
                source_unchanged = before == afterProbe,
                census
            };
        }

        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var expected = LibraryModelActions.BoardComponents(board).Select(component => component.GetState_Pattern())
            .Where(name => !string.IsNullOrEmpty(name)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var events = DispatchWithPolicy(client, "library.make_from_board", process, "AddLibraryToProject=False", []);
        var created = IClientHelper.GetDocumentByPath(client, output)
            ?? throw new ApiException(422, "MAKE_LIBRARY_NOT_CREATED", "Altium returned without opening the new library.", new { output_path = output, dialogs = Dialogs(events) });
        { created.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
        var saved = !created.GetModified();
        CloseDiscarding(client, output);
        if (!saved || !File.Exists(output) || new FileInfo(output).Length == 0)
            throw new ApiException(422, "MAKE_LIBRARY_SAVE_FAILED", output);
        var after = Hash(path);
        if (after != before)
            throw new ApiException(422, "MAKE_LIBRARY_MUTATED_BOARD", "Altium's Make PCB Library changed the candidate board bytes.", new { before, after });
        var projectsAfter = ProjectHashes(folder);
        if (!projectsAfter.SequenceEqual(projectsBefore))
            throw new ApiException(422, "MAKE_LIBRARY_CHANGED_PROJECT", "A project file next to the board changed.", new { before = projectsBefore, after = projectsAfter });
        var footprints = ReadFootprintNames(server, output);
        var missing = expected.Except(footprints, StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length > 0)
            throw new ApiException(422, "MAKE_LIBRARY_INCOMPLETE", "The reopened library lacks footprints the board uses.", new { output_path = output, missing });
        return new
        {
            schema = "org.etch.library-make-from-board",
            version = "0.1.0",
            status = "written",
            candidate_only = true,
            path,
            process,
            mode,
            native_sha256_before = before,
            native_sha256_after = after,
            source_unchanged = true,
            library_path = output,
            previous_library_backup = displaced,
            library_sha256 = Hash(output),
            library_bytes = new FileInfo(output).Length,
            board_footprints = expected.Length,
            library_footprints = footprints.Length,
            footprints,
            added_to_project = false,
            dialogs = Dialogs(events),
            authority = "installed Altium Make PCB Library process; new library saved through the document API, closed, reopened from disk and compared with the board's footprint names"
        };
    }

    private static string[] ProjectsNaming(string folder, string boardFile) =>
        Directory.GetFiles(folder, "*.PrjPcb")
            .Where(project => File.ReadAllText(project).Contains(boardFile, StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileName).ToArray()!;

    private static string[] ProjectHashes(string folder) =>
        Directory.GetFiles(folder, "*.PrjPcb").Order(StringComparer.OrdinalIgnoreCase).Select(file => Path.GetFileName(file) + "=" + Hash(file)).ToArray();

    private static void CloseDiscarding(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "MAKE_LIBRARY_CLOSE_FAILED", path);
    }

    private static string[] ReadFootprintNames(PCB.IPCB_ServerInterface server, string path)
    {
        var library = PCB.IPCB_ServerInterfaceHelper.LoadPCBLibraryFromFile(server, path)
            ?? throw new ApiException(422, "MAKE_LIBRARY_READBACK_FAILED", path);
        try
        {
            var names = new List<string>();
            for (var index = 0; index < library.ComponentCount(); index++)
                if (PCB.IPCB_LibraryHelper.GetComponent(library, index) is { } component)
                    names.Add(component.GetState_Pattern());
            return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally
        {
            var owned = library;
            PCB.IPCB_ServerInterfaceHelper.DestroyPCBLibrary(server, ref owned);
        }
    }

    private static string RequireCandidate(JsonElement parameters, string action)
    {
        var path = ServerConfig.Load().RequireAllowedPath(
            JsonFields.String(parameters, "path") ?? throw new ApiException(400, "PATH_REQUIRED", $"{action} requires params.path."));
        if (!File.Exists(path))
            throw new ApiException(404, "DOCUMENT_NOT_FOUND", path);
        var normalized = Path.GetFullPath(path).Replace('/', '\\');
        if (!ServerConfig.Load().IsGovernedCandidatePath(normalized))
            throw new ApiException(403, "LIBRARY_PROCESS_CANDIDATE_REQUIRED", $"{action} runs Altium's native process only on candidate copies.", new { path = normalized });
        return normalized;
    }

    private static string Mode(JsonElement parameters)
    {
        var mode = JsonFields.String(parameters, "mode") ?? "run";
        if (mode is not ("probe" or "run"))
            throw new ApiException(400, "LIBRARY_PROCESS_MODE_UNSUPPORTED", mode);
        return mode;
    }

    /// <summary>Dispatch the process while a background census fingerprints and WM_CLOSEs (= cancel) every new
    /// visible process-owned top-level window; report file and focused-document deltas.</summary>
    private static object RunCensused(IClient client, string process, string processParameters, string folder)
    {
        var filesBefore = Directory.GetFiles(folder).ToDictionary(file => file, File.GetLastWriteTimeUtc, StringComparer.OrdinalIgnoreCase);
        var focusedBefore = FocusedPath();
        var initial = CamBitmapDialogDriver.OwnedTopLevelWindows().Select(row => row.Handle).ToHashSet();
        var observed = new List<object>();
        using var stop = new CancellationTokenSource();
        var watcher = Task.Run(async () =>
        {
            var seen = new HashSet<nint>();
            while (!stop.IsCancellationRequested)
            {
                foreach (var row in CamBitmapDialogDriver.OwnedTopLevelWindows())
                {
                    if (initial.Contains(row.Handle) || !row.Visible || !seen.Add(row.Handle))
                        continue;
                    var fingerprint = CamBitmapDialogDriver.Fingerprint(row.Handle);
                    object? profile;
                    try
                    {
                        var identity = ActionDialogPolicy.IdentityOf(row.Handle);
                        profile = new { aliases = new[] { identity.Sha256 }, class_name = identity.ClassName, normalized_title = identity.NormalizedTitle, title_pattern = identity.TitlePattern, skeleton = identity.Skeleton, sha256 = identity.Sha256 };
                    }
                    catch (Exception error) { profile = new { error = error.GetType().Name + ": " + error.Message }; }
                    object[] automation;
                    try { automation = AutomationCensus(row.Handle); }
                    catch (Exception error) { automation = [new { error = error.GetType().Name }]; }
                    _ = PostMessage(row.Handle, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    lock (observed)
                        observed.Add(new { fingerprint, profile, automation, dismissal = "WM_CLOSE", observed_utc = DateTimeOffset.UtcNow });
                }
                await Task.Delay(15).ConfigureAwait(false);
            }
        });
        var started = DateTimeOffset.UtcNow;
        string? dispatchError = null;
        try
        {
            var parameters = processParameters;
            NativeProcessPolicy.Dispatch(client, process, ref parameters, IClientHelper.GetCurrentView(client));
            System.Windows.Forms.Application.DoEvents();
        }
        catch (Exception error)
        {
            dispatchError = error.GetType().Name + ": " + error.Message;
        }
        finally
        {
            var settle = DateTimeOffset.UtcNow.AddSeconds(2);
            while (DateTimeOffset.UtcNow < settle)
            {
                System.Windows.Forms.Application.DoEvents();
                Thread.Sleep(50);
            }
            stop.Cancel();
            try { watcher.Wait(1000); } catch { }
        }
        var filesAfter = Directory.GetFiles(folder);
        var changed = filesAfter
            .Where(file => !filesBefore.TryGetValue(file, out var written) || File.GetLastWriteTimeUtc(file) > written)
            .Select(file => new { name = Path.GetFileName(file), bytes = new FileInfo(file).Length, created = !filesBefore.ContainsKey(file) })
            .ToArray();
        return new
        {
            dispatch_ms = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
            dispatch_error = dispatchError,
            dialogs = observed.ToArray(),
            files_changed = changed,
            focused_before = focusedBefore,
            focused_after = FocusedPath()
        };
    }

    private static string? FocusedPath()
    {
        try
        {
            var view = IClientHelper.GetCurrentView(DXP.GlobalVars.Client);
            return view is null ? null : IServerDocumentViewHelper.GetOwnerDocument(view)?.GetFileName();
        }
        catch (Exception error)
        {
            return "unavailable: " + error.GetType().Name;
        }
    }

    /// <summary>UIA view of a dialog: automation id, control type, and for structural controls (buttons, check
    /// boxes, radio buttons, group boxes) the caption; edits report only whether they hold text.</summary>
    private static object[] AutomationCensus(IntPtr handle)
    {
        var root = System.Windows.Automation.AutomationElement.FromHandle(handle);
        var rows = new List<object>();
        foreach (System.Windows.Automation.AutomationElement element in root.FindAll(System.Windows.Automation.TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition))
        {
            var current = element.Current;
            var type = current.ControlType.ProgrammaticName.Replace("ControlType.", "");
            var structural = type is "Button" or "CheckBox" or "RadioButton" or "Group";
            string? toggle = element.TryGetCurrentPattern(System.Windows.Automation.TogglePattern.Pattern, out var t) ? ((System.Windows.Automation.TogglePattern)t).Current.ToggleState.ToString() : null;
            bool? selected = element.TryGetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern, out var si) ? ((System.Windows.Automation.SelectionItemPattern)si).Current.IsSelected : null;
            bool? hasValue = element.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out var v) ? ((System.Windows.Automation.ValuePattern)v).Current.Value.Length > 0 : null;
            rows.Add(new { id = current.AutomationId, type, cls = current.ClassName, name = structural ? DialogPrivacy.PublicText(current.Name) : null, enabled = current.IsEnabled, toggle, selected, has_value = hasValue });
        }
        return rows.ToArray();
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
}
