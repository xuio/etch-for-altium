using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using EDP;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Release bundle of a project without Altium's Project Packager (a wizard dialog with no typed or dialog-free
/// route): the member list comes from Altium's own project model (IProject logical documents), the files are
/// copied from disk into a deterministic zip with a hashed manifest (<see cref="ProjectPackageCore"/>), and the
/// zip is re-read before it is admitted. No Altium document is written or saved.
/// </summary>
internal static class ProjectPackageActions
{
    static readonly HashSet<string> LibraryKinds = new(StringComparer.OrdinalIgnoreCase) { "SCHLIB", "PCBLIB", "INTLIB", "PCB3DLIB", "PCBLIBRARY", "SCHLIBRARY" };

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.package.apply params", "project_path", "archive_path", "outputs_directory", "library_paths", "engine");
        var engine = JsonFields.String(parameters, "engine") ?? "etch";
        if (engine is not ("etch" or "native"))
            throw new ApiException(400, "PACKAGE_ENGINE_INVALID", "engine must be \"etch\" (default) or \"native\".");
        if (engine == "native" && (parameters.TryGetProperty("outputs_directory", out _) || parameters.TryGetProperty("library_paths", out _)))
            throw new ApiException(400, "PACKAGE_NATIVE_PARAM_UNSUPPORTED", "outputs_directory and library_paths belong to the etch engine; the native packager takes the project only.");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var archivePath = config.RequireAllowedPath(Required(parameters, "archive_path"));
        var outputs = JsonFields.String(parameters, "outputs_directory") is { } supplied ? config.RequireAllowedPath(supplied) : null;
        var project = WorkspaceActions.ResolveProject(parameters);
        if (!string.Equals(Path.GetFullPath(project.DM_ProjectFullPath()), Path.GetFullPath(projectPath), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "PROJECT_RESOLVE_MISMATCH", project.DM_ProjectFullPath());

        var members = new List<ProjectPackageMember>();
        var modified = new List<string>();
        for (var index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, index);
            if (document is null || document.DM_IsVirtualDocument())
                continue;
            var path = config.RequireAllowedPath(document.DM_FullPath());
            var kind = document.DM_DocumentKind() ?? "";
            members.Add(new(path, LibraryKinds.Contains(kind) ? "library" : "document", kind));
            if (IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true)
                modified.Add(path);
        }
        if (parameters.TryGetProperty("library_paths", out var libraries))
        {
            if (libraries.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "INVALID_FIELD_TYPE", "library_paths must be an array of library paths.");
            foreach (var item in libraries.EnumerateArray())
            {
                var path = config.RequireAllowedPath(item.ValueKind == JsonValueKind.String ? item.GetString()! : throw new ApiException(400, "INVALID_FIELD_TYPE", "library_paths must contain strings."));
                var kind = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
                if (!LibraryKinds.Contains(kind))
                    throw new ApiException(400, "PACKAGE_LIBRARY_KIND_INVALID", path);
                if (!members.Any(member => string.Equals(Path.GetFullPath(member.Path), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)))
                    members.Add(new(path, "library", kind));
                if (IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true)
                    modified.Add(path);
            }
        }
        if (IClientHelper.GetDocumentByPath(client, projectPath)?.GetModified() == true)
            modified.Add(projectPath);
        if (modified.Count != 0)
            throw new ApiException(409, "PACKAGE_SOURCE_MODIFIED", "Save the project first: the package is built from the files on disk.", new { modified });
        if (engine == "native")
            return ApplyNative(projectPath, archivePath, members);

        JsonObject manifest, verification;
        try
        {
            using (Prof.Span("project.package.build"))
                manifest = ProjectPackageCore.Build(projectPath, members, outputs, archivePath);
            using (Prof.Span("project.package.verify"))
                verification = ProjectPackageCore.Verify(archivePath);
        }
        catch (ProjectPackageException error) { throw new ApiException(error.Status, error.Code, error.Message, error.Details); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new ApiException(422, "PACKAGE_WRITE_FAILED", error.Message); }
        var files = manifest["files"]!.AsArray();
        return new
        {
            schema = "org.etch.project-package-receipt",
            status = "passed",
            archive_path = archivePath,
            archive_sha256 = FileSha256.Prefixed(archivePath),
            package_hash = manifest["package_hash"]!.GetValue<string>(),
            counts = ProjectPackageCore.Roles.ToDictionary(role => role, role => files.Count(row => row!["role"]!.GetValue<string>() == role)),
            route = "etch bundle from the native project document list (engine \"native\" runs Altium's Project Packager instead)",
            readback = verification,
            manifest
        };
    }

    /// <summary>engine "native": Altium's Project Packager through the typed IWSM_Workspace.DM_CreateProjectPackage with a
    /// fixed managed config (no history, no generated outputs, no server unlink). No allow-list is started: the
    /// global monitor fails every modal closed, and any new visible top-level window of this process
    /// fails the action and removes the archive. Source files are hashed before and after.</summary>
    static object ApplyNative(string projectPath, string archivePath, IReadOnlyList<ProjectPackageMember> members)
    {
        try { ProjectPackageCore.CheckNativeTarget(projectPath, archivePath); }
        catch (ProjectPackageException error) { throw new ApiException(error.Status, error.Code, error.Message, error.Details); }
        var sources = new[] { projectPath }.Concat(members.Select(member => member.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var before = sources.ToDictionary(path => path, FileSha256.Prefixed, StringComparer.OrdinalIgnoreCase);
        var workspace = (WS_Interfaces.IWSM_Workspace)(object)(GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        var allBefore = CamBitmapDialogDriver.OwnedTopLevelWindows().Select(window => window.Handle).ToHashSet();
        var windowsBefore = CamBitmapDialogDriver.OwnedTopLevelWindows().Where(window => window.Visible).Select(window => window.Handle).ToHashSet();
        // Name-only variant (P06 ruling): Altium gets the archive file name, never a full path; the packager writes it
        // into a folder of its choice (the project folder or the parent), from where it is moved to archive_path.
        var config = new NativePackagerConfig(Path.GetFileName(archivePath));
        var projectFolder = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var candidates = new[] { projectFolder, Path.GetDirectoryName(projectFolder) }.Where(folder => !string.IsNullOrEmpty(folder))
            .Select(folder => Path.Combine(folder!, Path.GetFileName(archivePath))).Where(path => !File.Exists(path)).ToArray();
        Exception? failure = null;
        var timedOut = 0;
        // Hard time limit (fails closed): at the deadline the watchdog marks the call timed out, every later config
        // getter throws (E_ABORT) so the packager stops, and every window the call created (visible or not) gets
        // WM_CLOSE (cancel; no control is activated). The action then fails with 504 PACKAGE_NATIVE_TIMEOUT and the
        // archive is removed; the job's documents are released by the lifecycle as for any failed job.
        using (var watchdog = new System.Threading.Timer(_ =>
        {
            Interlocked.Exchange(ref timedOut, 1);
            config.Abort();
            foreach (var window in CamBitmapDialogDriver.OwnedTopLevelWindows().Where(window => !allBefore.Contains(window.Handle)))
                _ = PostMessage(window.Handle, WmClose, IntPtr.Zero, IntPtr.Zero);
            AutomationModule.ReportActivity("project.package.native-timeout", "Native packager exceeded its time limit", null, null, new { time_limit_s = NativeTimeLimit.TotalSeconds, getters = config.Calls() });
        }, null, NativeTimeLimit, Timeout.InfiniteTimeSpan))
        using (Prof.Span("project.package.native"))
        {
            try { workspace.DM_CreateProjectPackage(projectPath, config); }
            catch (Exception error) when (error is COMException or InvalidCastException or ArgumentException or InvalidOperationException) { failure = error; }
        }
        if (Volatile.Read(ref timedOut) != 0)
        {
            DeleteArchive(archivePath);
            foreach (var candidate in candidates)
                DeleteArchive(candidate);
            throw new ApiException(504, "PACKAGE_NATIVE_TIMEOUT", $"The native packager did not finish within {NativeTimeLimit.TotalSeconds:0} s; the call was aborted, new windows were closed and no archive was kept.",
                new { time_limit_s = NativeTimeLimit.TotalSeconds, getters = config.Calls() });
        }
        if (!File.Exists(archivePath) && candidates.FirstOrDefault(File.Exists) is { } written)
            File.Move(written, archivePath);
        var opened = CamBitmapDialogDriver.OwnedTopLevelWindows().Where(window => window.Visible && !windowsBefore.Contains(window.Handle)).ToArray();
        foreach (var window in opened)
            _ = PostMessage(window.Handle, WmClose, IntPtr.Zero, IntPtr.Zero);
        if (opened.Length != 0)
        {
            DeleteArchive(archivePath);
            throw new ApiException(409, "PACKAGE_NATIVE_WINDOW", "The native packager opened a window; it was closed without activating any control and the archive was removed.",
                new { windows = opened.Select(window => new { @class = window.Class, title = DialogPrivacy.PublicText(window.Title) }).ToArray() });
        }
        if (failure is not null)
        {
            DeleteArchive(archivePath);
            throw new ApiException(422, "PACKAGE_NATIVE_FAILED", failure.GetType().Name + ": " + failure.Message);
        }
        var changed = sources.Where(path => !File.Exists(path) || FileSha256.Prefixed(path) != before[path]).ToArray();
        if (changed.Length != 0)
            throw new ApiException(500, "PACKAGE_MUTATED_FILE", "The native packager changed project sources.", new { changed });
        JsonObject inspection;
        try { inspection = ProjectPackageCore.InspectNative(archivePath, projectPath, members.Select(member => member.Path).ToArray()); }
        catch (ProjectPackageException error)
        {
            if (error.Code != "PACKAGE_NATIVE_NO_ARCHIVE")
                DeleteArchive(archivePath);
            throw new ApiException(error.Status, error.Code, error.Message, error.Details);
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            DeleteArchive(archivePath);
            throw new ApiException(422, "PACKAGE_NATIVE_INCOMPLETE", error.Message);
        }
        return new
        {
            schema = "org.etch.project-package-native-receipt",
            status = "passed",
            engine = "native",
            archive_path = archivePath,
            readback = inspection,
            source_hashes_unchanged = true,
            windows_opened = 0,
            config = NativePackagerConfig.Describe(),
            getters = config.Calls(),
            time_limit_s = NativeTimeLimit.TotalSeconds,
            route = "IWSM_Workspace.DM_CreateProjectPackage (Altium Project Packager, typed, no wizard)"
        };
    }

    static void DeleteArchive(string archivePath)
    {
        try { if (File.Exists(archivePath)) File.Delete(archivePath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Hard time limit of one native packager call (a demo project packages in seconds).</summary>
    internal static readonly TimeSpan NativeTimeLimit = TimeSpan.FromSeconds(90);
    private const uint WmClose = 0x0010;
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    internal static object Unpack(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.package.unpack params", "archive_path", "destination");
        var config = ServerConfig.Load();
        var archivePath = config.RequireAllowedPath(Required(parameters, "archive_path"));
        var destination = config.RequireAllowedPath(Required(parameters, "destination"));
        if (!File.Exists(archivePath))
            throw new ApiException(404, "PACKAGE_NOT_FOUND", archivePath);
        try
        {
            var result = ProjectPackageCore.Unpack(archivePath, destination);
            result["project_path"] = config.RequireAllowedPath(result["project_path"]!.GetValue<string>());
            return result;
        }
        catch (ProjectPackageException error) { throw new ApiException(error.Status, error.Code, error.Message, error.Details); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { throw new ApiException(422, "PACKAGE_UNPACK_FAILED", error.Message); }
    }

    static string Required(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}

/// <summary>Fixed Project Packager settings for engine "native": the archive name only; no absolute paths, generated
/// outputs, output folder, history, EDIF, whole project tree or other-drive copies, and never an unlink from a server.
/// Altium's setters are ignored, so the packager cannot widen the package.</summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class NativePackagerConfig(string archiveFileName) : RT_Workspace.IProjectPackagerConfig
{
    internal static object Describe() => new { use_absolute_paths = false, archive_generated = false, archive_output_folder = false, archive_history = false, archive_edif = false, archive_entire_project_tree = false, copy_files_in_diff_drive = false, unlink_from_server = false };

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> calls = new();
    private int aborted;

    /// <summary>Called by the time-limit watchdog: every later getter throws E_ABORT so the packager stops.</summary>
    internal void Abort() => Interlocked.Exchange(ref aborted, 1);

    /// <summary>The getters Altium called, in order (repeats folded to name x count), for the receipt and the timeout error.</summary>
    internal object[] Calls()
    {
        var rows = new List<(string Name, int Count)>();
        foreach (var name in calls)
            if (rows.Count > 0 && rows[^1].Name == name) rows[^1] = (name, rows[^1].Count + 1); else rows.Add((name, 1));
        return rows.Select(row => (object)new { name = row.Name, count = row.Count }).ToArray();
    }

    T Log<T>(string name, T value)
    {
        if (calls.Count < 4096) calls.Enqueue(name);
        if (Volatile.Read(ref aborted) != 0)
            throw new COMException("Native packager time limit reached.", unchecked((int)0x80004004));
        return value;
    }

    /// <inheritdoc />
    public string GetArchiveFileName() => Log(nameof(GetArchiveFileName), archiveFileName);
    /// <inheritdoc />
    public bool GetUseAbsolutePaths() => Log(nameof(GetUseAbsolutePaths), false);
    /// <inheritdoc />
    public bool GetArchiveGenerated() => Log(nameof(GetArchiveGenerated), false);
    /// <inheritdoc />
    public bool GetArchiveOutputFolder() => Log(nameof(GetArchiveOutputFolder), false);
    /// <inheritdoc />
    public bool GetArchiveHistory() => Log(nameof(GetArchiveHistory), false);
    /// <inheritdoc />
    public bool GetArchiveEDIF() => Log(nameof(GetArchiveEDIF), false);
    /// <inheritdoc />
    public bool GetArchiveEntireProjectTree() => Log(nameof(GetArchiveEntireProjectTree), false);
    /// <inheritdoc />
    public bool GetCopyFilesInDiffDrive() => Log(nameof(GetCopyFilesInDiffDrive), false);
    /// <inheritdoc />
    public bool GetUnlinkFromServer() => Log(nameof(GetUnlinkFromServer), false);
    /// <inheritdoc />
    public void SetArchiveFileName(string argValue) { }
    /// <inheritdoc />
    public void SetUseAbsolutePaths(bool argValue) { }
    /// <inheritdoc />
    public void SetArchiveGenerated(bool argValue) { }
    /// <inheritdoc />
    public void SetArchiveOutputFolder(bool argValue) { }
    /// <inheritdoc />
    public void SetArchiveHistory(bool argValue) { }
    /// <inheritdoc />
    public void SetArchiveEDIF(bool argValue) { }
    /// <inheritdoc />
    public void SetArchiveEntireProjectTree(bool argValue) { }
    /// <inheritdoc />
    public void SetCopyFilesInDiffDrive(bool argValue) { }
    /// <inheritdoc />
    public void SetUnlinkFromServer(bool argValue) { }
}
