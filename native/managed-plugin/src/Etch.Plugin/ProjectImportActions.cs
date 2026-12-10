using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using DXP;
using EDP;
using Importer = RT_Importer;

namespace Etch.Plugin;

/// <summary>
/// <c>project.import</c>: another tool's design becomes a new Altium project through Altium's own Import Wizard
/// engine, without the wizard. The typed <c>IImporterManager_ServerInterface</c> names the controller; per source
/// file the controller's <c>CreateImporterFile</c> makes an importer file, <c>Analyze(handler)</c> reads it and
/// <c>Import(handler, logSection, outputDir, project)</c> writes the Altium documents into a fresh folder and the
/// new project. The status handler and the log are etch's own objects that implement the public interfaces
/// (no native wizard object is needed). <c>EditOptions</c> and <c>DisplayDialog</c> are never called: the
/// importer's default options apply. The output folder must be a fresh candidate target (canaries or the daily
/// work root, never a release root), so nothing existing is overwritten.
/// </summary>
internal static class ProjectImportActions
{
    // Formats the action accepts (live-proven on Altium 26.12), each mapped to its ImporterManager controller name.
    internal static readonly Dictionary<string, string> Controllers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eagle"] = "EAGLE"
    };
    // Controllers whose typed route is not proven: KiCad's CreateImporterFile returns no importer file on 26.12 (it
    // imports only through the wizard); PADS and OrCAD have not been run yet.
    private static readonly Dictionary<string, string> Unproven = new(StringComparer.OrdinalIgnoreCase)
    {
        ["kicad"] = "KiCad CreateImporterFile returns no importer file on Altium 26.12 (.kicad_pro, .kicad_sch and .kicad_pcb); only the Import Wizard imports KiCad. " +
            "The wizard's KiCad row opens a separate WinForms window, the KiCad Import Wizard. Matching WinForms windows (classes without " +
            "their per-process suffix, designer control names, a settled structure) needs a host plugin built with that rule, and only " +
            "its first page is mapped; its design list is filled only through a file dialog. etch does not drive it yet.",
        ["pads"] = "not live-proven yet", ["orcad"] = "not live-proven yet"
    };
    private static readonly string[] DesignExtensions = [".SchDoc", ".PcbDoc", ".SchLib", ".PcbLib", ".PrjPcb", ".OutJob", ".Harness"];

    internal static object Import(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.import params", "format", "source_paths", "output_directory", "project_name");
        var config = ServerConfig.Load();
        var format = (JsonFields.String(parameters, "format") ?? throw new ApiException(400, "FIELD_REQUIRED", "format")).ToLowerInvariant();
        if (!Controllers.TryGetValue(format, out var controllerName))
            throw new ApiException(400, "PROJECT_IMPORT_FORMAT_UNSUPPORTED", format, new { supported = Controllers.Keys, reason = Unproven.GetValueOrDefault(format) });
        var sources = JsonFields.Strings(parameters, "source_paths").Select(config.RequireAllowedPath).ToArray();
        if (sources.Length == 0 || sources.Length > 32)
            throw new ApiException(400, "SOURCE_PATHS_REQUIRED", "project.import needs 1..32 source files.");
        if (sources.Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Length)
            throw new ApiException(400, "SOURCE_PATH_DUPLICATE", "Each source file may be named once.");
        foreach (var source in sources)
            if (!File.Exists(source))
                throw new ApiException(404, "IMPORT_SOURCE_NOT_FOUND", source);
        var outputDirectory = Path.GetFullPath(config.RequireAllowedPath(JsonFields.String(parameters, "output_directory") ?? throw new ApiException(400, "FIELD_REQUIRED", "output_directory")));
        if (!ServerConfig.IsCandidateOrDaily(outputDirectory))
            throw new ApiException(403, "CANDIDATE_REQUIRED", "project.import writes only into a candidate (canaries) or daily work-root folder; release roots are refused.", new { output_directory = outputDirectory });
        if (File.Exists(outputDirectory) || Directory.Exists(outputDirectory) && Directory.EnumerateFileSystemEntries(outputDirectory).Any())
            throw new ApiException(409, "OUTPUT_DIRECTORY_NOT_EMPTY", "project.import writes into a new or empty folder only; it never overwrites.", new { output_directory = outputDirectory });
        foreach (var source in sources)
            if (Path.GetFullPath(source).StartsWith(outputDirectory.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "SOURCE_INSIDE_OUTPUT", source);
        var projectName = JsonFields.String(parameters, "project_name") is { Length: > 0 } name ? name : Path.GetFileNameWithoutExtension(sources[0]);
        if (projectName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || projectName.Length > 100)
            throw new ApiException(400, "PROJECT_NAME_INVALID", projectName);
        var projectPath = Path.Combine(outputDirectory, projectName + ".PrjPcb");

        client.StartServer("ImporterManager");
        var module = IClientHelper.GetServerModuleByName(client, "ImporterManager") ?? throw new ApiException(503, "IMPORTER_MANAGER_UNAVAILABLE", "AD26 ImporterManager server did not start.");
        var manager = module as Importer.IImporterManager_ServerInterface ?? throw new ApiException(503, "IMPORTER_MANAGER_INTERFACE_UNAVAILABLE", module.GetType().FullName ?? module.GetType().Name);
        var controller = manager.GetControllerByName(controllerName) ?? throw new ApiException(503, "IMPORTER_CONTROLLER_UNAVAILABLE", controllerName);
        if (!controller.IsEnabled())
            throw new ApiException(503, "IMPORTER_CONTROLLER_DISABLED", controllerName);
        var kinds = sources.Select(source => new { path = source, can_import = controller.CanImportFile(source), document_kind = controller.GetDocKindForDocument(source) }).ToArray();
        if (kinds.Any(value => !value.can_import))
            throw new ApiException(422, "IMPORTER_CANNOT_IMPORT_FILE", "The importer does not accept every source file.", new { controller = controllerName, sources = kinds });
        var sourceHashes = sources.ToDictionary(source => source, Hash, StringComparer.OrdinalIgnoreCase);

        // Importer files first: a controller that cannot make one refuses before anything is written.
        var importerFiles = new List<(string Source, Importer.IImporterFile File)>();
        try
        {
            foreach (var source in sources)
                importerFiles.Add((source, controller.CreateImporterFile(source) ?? throw new ApiException(422, "IMPORTER_FILE_CREATE_FAILED", "The importer made no importer file for this source; nothing was written.", new { controller = controllerName, source })));
        }
        catch (Exception)
        {
            Destroy(controller, importerFiles);
            throw;
        }
        var workspace = (RT_Workspace.IWorkspace)(object)(GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available."));
        AutomationModule.LeaseDocumentPaths([projectPath]);
        Directory.CreateDirectory(outputDirectory);
        var status = new ImportStatusHandler();
        var log = new ImportLogReport(projectName);
        var files = new List<object>();
        var phase = "create-project";
        AutomationModule.ReportActivity("project.import", $"Importing {format}");
        try
        {
            var projectCreation = MultiBoardProjectActions.CreateProjectFile(client, workspace, projectPath);
            var project = IWorkspaceHelper.DM_GetProjectFromPath((IWorkspace)(object)workspace, projectPath) ?? IWorkspaceHelper.DM_LoadProjectHidden((IWorkspace)(object)workspace, projectPath)
                ?? throw new ApiException(422, "PRJPCB_NOT_LOADED", projectPath);
            foreach (var (source, importerFile) in importerFiles)
            {
                phase = "analyze:" + Path.GetFileName(source);
                importerFile.Analyze(status);
                phase = "import:" + Path.GetFileName(source);
                importerFile.Import(status, log.AddSection(Path.GetFileName(source)), outputDirectory, (RT_Workspace.IProject)project);
                var outputs = Enumerable.Range(0, importerFile.Get_OutputFileCount()).Select(importerFile.Get_OutputFileNames).ToArray();
                files.Add(new { source_path = source, importer_file = importerFile.Get_FilePath(), outputs });
            }
            System.Windows.Forms.Application.DoEvents();
            phase = "save-documents";
            var produced = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories)
                .Where(path => DesignExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)).ToArray();
            AutomationModule.LeaseDocumentPaths(produced);
            var members = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
                .OfType<string>().ToArray();
            AutomationModule.LeaseDocumentPaths(members);
            var saved = new List<string>();
            foreach (var member in members)
                if (IClientHelper.GetDocumentByPath(client, member) is { } document && document.GetModified())
                {
                    PcbPreSave.Clear(document);
                    if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                        throw new ApiException(422, "IMPORTED_DOCUMENT_SAVE_FAILED", member);
                    saved.Add(member);
                }
            foreach (var path in produced)
                if (project.DM_IndexOfSourceDocument(path) < 0 && !path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
                    project.DM_AddSourceDocument(path);
            phase = "save-project";
            var projectSave = ProjectSave.Save(project);
            phase = "readback";
            WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            var reloaded = IWorkspaceHelper.DM_LoadProjectHidden((IWorkspace)(object)workspace, projectPath) ?? throw new ApiException(422, "PRJPCB_RELOAD_FAILED", projectPath);
            var documents = Enumerable.Range(0, reloaded.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(reloaded, index)?.DM_FullPath())
                .OfType<string>().Select(path => new { path, kind = Path.GetExtension(path).TrimStart('.'), exists = File.Exists(path), sha256 = File.Exists(path) ? Hash(path) : null }).ToArray();
            WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            if (documents.Length == 0 || documents.Any(value => !value.exists))
                throw new ApiException(422, "PROJECT_IMPORT_READBACK_EMPTY", projectPath, new { documents, files, log = log.Snapshot(), status = status.Snapshot() });
            Destroy(controller, importerFiles);
            importerFiles.Clear();
            var unchanged = sourceHashes.Where(pair => Hash(pair.Key) == pair.Value).Count() == sourceHashes.Count;
            return new
            {
                status = "imported",
                format,
                controller = controllerName,
                project_path = projectPath,
                project_sha256 = Hash(projectPath),
                output_directory = outputDirectory,
                sources = kinds,
                sources_unchanged = unchanged,
                importer_files = files,
                documents,
                saved_documents = saved,
                project_creation = projectCreation,
                project_save = projectSave,
                log = log.Snapshot(),
                handler = status.Snapshot(),
                approval = "candidate-target",
                authority = "AD26 typed IImporterManager_ServerInterface controller: CreateImporterFile, Analyze, Import with the importer's default options (EditOptions/DisplayDialog never called); new PrjPcb from IWorkspace; native save and close/reload readback"
            };
        }
        catch (Exception error)
        {
            Destroy(controller, importerFiles);
            importerFiles.Clear();
            try { WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default)); } catch (Exception) { /* not loaded */ }
            throw new ApiException(422, "PROJECT_IMPORT_FAILED", "Native project import failed; the fresh output folder is kept for inspection and nothing else was changed.", new
            {
                phase,
                error = error.GetBaseException().Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                output_directory = outputDirectory,
                importer_files = files,
                log = log.Snapshot(),
                handler = status.Snapshot()
            });
        }
    }

    private static void Destroy(Importer.IImporterController controller, List<(string Source, Importer.IImporterFile File)> files)
    {
        foreach (var (_, file) in files)
        {
            Importer.IImporterObject destroyed = file;
            try { controller.DestroyObject(ref destroyed); } catch (Exception) { /* the result stands; the native object leaks */ }
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

/// <summary>The importer's progress sink: status texts and percent ticks are recorded, nothing is shown.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ImportStatusHandler : RT_Importer.IHandler_Status
{
    private readonly Stack<(string, string, string)> _stack = new();
    private string _text1 = "", _text2 = "", _text3 = "";
    private int _total, _ticks, _updates;
    private readonly List<string> _seen = new();

    /// <inheritdoc />
    public string Get_StatusText1() => _text1;
    /// <inheritdoc />
    public string Get_StatusText2() => _text2;
    /// <inheritdoc />
    public string Get_StatusText3() => _text3;
    /// <inheritdoc />
    public void Set_StatusText1(string argValue) => _text1 = Note(argValue);
    /// <inheritdoc />
    public void Set_StatusText2(string argValue) => _text2 = Note(argValue);
    /// <inheritdoc />
    public void Set_StatusText3(string argValue) => _text3 = Note(argValue);
    /// <inheritdoc />
    public void PushStatusText() => _stack.Push((_text1, _text2, _text3));
    /// <inheritdoc />
    public void PopStatusText() { if (_stack.Count > 0) (_text1, _text2, _text3) = _stack.Pop(); }
    /// <inheritdoc />
    public void PercentBegin(int argTotalTicks) { _total = argTotalTicks; _ticks = 0; }
    /// <inheritdoc />
    public void PercentInc(int argTicks) { _ticks += argTicks; _updates++; }
    /// <inheritdoc />
    public void PercentEnd() => _ticks = _total;

    private string Note(string? value)
    {
        value ??= "";
        if (value.Length > 0 && _seen.Count < 40 && !_seen.Contains(value))
            _seen.Add(value.Length > 200 ? value[..200] : value);
        return value;
    }

    internal object Snapshot() => new { status_texts = _seen.ToArray(), percent_total = _total, percent_ticks = _ticks, percent_updates = _updates };
}

/// <summary>The log options the importer reads: every error, warning and event is kept.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ImportLogReportOption : RT_Importer.ILogReportOption
{
    private bool _errors = true, _warnings = true, _events = true;
    /// <inheritdoc />
    public bool Get_LogAllErrors() => _errors;
    /// <inheritdoc />
    public bool Get_LogAllWarnings() => _warnings;
    /// <inheritdoc />
    public bool Get_LogAllEvents() => _events;
    /// <inheritdoc />
    public void Set_LogAllErrors(bool argValue) => _errors = argValue;
    /// <inheritdoc />
    public void Set_LogAllWarnings(bool argValue) => _warnings = argValue;
    /// <inheritdoc />
    public void Set_LogAllEvents(bool argValue) => _events = argValue;
    /// <inheritdoc />
    public void SetState_Default() { _errors = true; _warnings = true; _events = true; }
}

/// <summary>The importer's log: sections and messages are kept in memory and returned in the action result.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ImportLogReport : RT_Importer.ILogReport
{
    internal const int MaxEntries = 500;
    private readonly ImportLogReportOption _options = new();
    private readonly List<ImportLogSection> _sections = new();
    private readonly List<string> _messages = new();
    private string _projectName;
    internal int Errors, Warnings, Events, Dropped;

    /// <inheritdoc />
    public ImportLogReport(string projectName) => _projectName = projectName;
    /// <inheritdoc />
    public RT_Importer.ILogReportOption Get_Options() => _options;
    /// <inheritdoc />
    public string Get_ProjectName() => _projectName;
    /// <inheritdoc />
    public void Set_ProjectName(string argValue) => _projectName = argValue ?? "";
    /// <inheritdoc />
    public RT_Importer.ILogSection AddSection(string argSectionName) => Add(new ImportLogSection(this, argSectionName));
    /// <inheritdoc />
    public void AddMessage(string argMessage) => Keep(_messages, argMessage);
    /// <inheritdoc />
    public bool WriteToFile(string argOutputFilePath) => false; // etch returns the log in the action result
    /// <inheritdoc />
    public void Clear() { _sections.Clear(); _messages.Clear(); Errors = Warnings = Events = Dropped = 0; }
    /// <inheritdoc />
    public void GetReportStatus(ref int argErrorCount, ref int argWarningCount, ref int argEventCount) { argErrorCount = Errors; argWarningCount = Warnings; argEventCount = Events; }
    /// <inheritdoc />
    public nint I_ObjectAddress() => 0;

    internal ImportLogSection Add(ImportLogSection section) { _sections.Add(section); return section; }
    internal void Keep(List<string> list, string? text)
    {
        if (Total() >= MaxEntries) { Dropped++; return; }
        text ??= "";
        list.Add(text.Length > 500 ? text[..500] : text);
    }
    private int Total() => _messages.Count + _sections.Sum(section => section.Count());

    internal object Snapshot() => new
    {
        project_name = _projectName,
        errors = Errors,
        warnings = Warnings,
        events = Events,
        dropped = Dropped,
        messages = _messages.ToArray(),
        sections = _sections.Select(section => section.Snapshot()).ToArray()
    };
}

/// <summary>One log section (a source file or a sub-step) of <see cref="ImportLogReport"/>.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class ImportLogSection : RT_Importer.ILogSection
{
    private readonly ImportLogReport _owner;
    private readonly string _name;
    private readonly List<ImportLogSection> _children = new();
    private readonly List<string> _entries = new();

    internal ImportLogSection(ImportLogReport owner, string name) { _owner = owner; _name = name ?? ""; }
    /// <inheritdoc />
    public RT_Importer.ILogReport Get_OwnerReport() => _owner;
    /// <inheritdoc />
    public RT_Importer.ILogSection AddSubSection(string argSectionName) { var child = new ImportLogSection(_owner, argSectionName); _children.Add(child); return child; }
    /// <inheritdoc />
    public void AddLogText(RT_Importer.TLogTextType argTextType, string argText)
    {
        var kind = AltiumEnum.Is(argTextType, "eLogTextType_Error") ? "error" : AltiumEnum.Is(argTextType, "eLogTextType_Warning") ? "warning" : "event";
        if (kind == "error") _owner.Errors++; else if (kind == "warning") _owner.Warnings++; else _owner.Events++;
        _owner.Keep(_entries, kind + ": " + argText);
    }
    /// <inheritdoc />
    public void AddLogMessage(string argMessage) => _owner.Keep(_entries, argMessage);

    internal int Count() => _entries.Count + _children.Sum(child => child.Count());
    internal object Snapshot() => new { name = _name, entries = _entries.ToArray(), sections = _children.Select(child => child.Snapshot()).ToArray() };
}
