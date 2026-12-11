using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Altium.WorkspaceManager.Changes;
using Altium.WorkspaceManager.DataModel;
using Altium.WorkspaceManager.Differences;
using Changes.Interfaces;
using Differences.Interfaces;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// A new multi-board project without a template, and Altium's "Import from child projects", through
/// public routes only: the workspace creates the PrjMbd without a template
/// (<c>IWorkspace.DM_CreateNewDocumentWithoutUsingTemplate</c>), the client creates the MbsDoc and MbaDoc
/// (<c>IClient.OpenNewDocument</c>) and every document saves through its own server document. Child
/// projects join through <c>IProject.DM_AddSourceDocument</c>. Import runs the comparator
/// (<c>ProjectHelper.DoCompare</c> on the PrjMbd, MbsDoc as target) and performs the selected
/// differences one by one (<c>IDifference.DoEcoAction</c>, all validated first). Workspace-server capability calls are
/// never made (they can open the sign-in form).
/// </summary>
internal static class MultiBoardProjectActions
{
    private static readonly string[] ChildExtensions = [".PrjPcb", ".SchDoc", ".PcbDoc", ".Harness", ".PrjPcbVariants", ".BomDoc", ".OutJob", ".PcbLib", ".SchLib", ".IntLib"];

    internal static object Create(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.project.create params", "project_path", "child_projects", "system_path", "import_children", "assembly_path", "assembly_pcb_paths", "expected_module_count");
        var config = ServerConfig.Load();
        var projectPath = config.RequireAllowedPath(JsonFields.String(parameters, "project_path") ?? throw new ApiException(400, "PROJECT_PATH_REQUIRED", "multiboard.project.create requires project_path."));
        if (!projectPath.EndsWith(".PrjMbd", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PRJMBD_REQUIRED", projectPath);
        var directory = Path.GetDirectoryName(projectPath)!;
        var stem = Path.GetFileNameWithoutExtension(projectPath);
        var systemPath = config.RequireAllowedPath(JsonFields.String(parameters, "system_path") ?? Path.Combine(directory, stem + ".MbsDoc"));
        if (!systemPath.EndsWith(".MbsDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "MBSDOC_REQUIRED", systemPath);
        var children = JsonFields.Strings(parameters, "child_projects").Select(config.RequireAllowedPath).ToArray();
        if (children.Length == 0 || children.Length > 16)
            throw new ApiException(400, "CHILD_PROJECTS_REQUIRED", "multiboard.project.create needs 1..16 child projects (.PrjPcb).");
        foreach (var child in children)
            if (!child.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase) || !File.Exists(child))
                throw new ApiException(404, "CHILD_PROJECT_NOT_FOUND", child);
        if (children.Distinct(StringComparer.OrdinalIgnoreCase).Count() != children.Length)
            throw new ApiException(400, "CHILD_PROJECT_DUPLICATE", "Each child project may be named once.");
        var assemblyPath = JsonFields.String(parameters, "assembly_path") is { Length: > 0 } assembly ? config.RequireAllowedPath(assembly) : null;
        if (assemblyPath is not null && !assemblyPath.EndsWith(".MbaDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "MBADOC_EXTENSION_REQUIRED", assemblyPath);
        var assemblyPcbs = parameters.TryGetProperty("assembly_pcb_paths", out _) ? JsonFields.Strings(parameters, "assembly_pcb_paths").Select(config.RequireAllowedPath).ToArray() : null;
        if (assemblyPcbs is not null && assemblyPath is null)
            throw new ApiException(400, "ASSEMBLY_PATH_REQUIRED", "assembly_pcb_paths needs assembly_path.");
        foreach (var target in new[] { projectPath, systemPath, assemblyPath }.OfType<string>())
            if (File.Exists(target))
                throw new ApiException(409, "MULTIBOARD_TARGET_EXISTS", target);
        var importChildren = JsonFields.Bool(parameters, "import_children", true);
        var workspace = Workspace();
        if (IWorkspaceHelper.DM_GetProjectFromPath((IWorkspace)(object)workspace, projectPath) is not null)
            throw new ApiException(409, "PROJECT_ALREADY_LOADED", projectPath);
        AutomationModule.LeaseDocumentPaths([projectPath, systemPath, .. assemblyPath is null ? Array.Empty<string>() : [assemblyPath], .. children, .. ChildFiles(children)]);
        Directory.CreateDirectory(directory);
        var created = new List<string>();
        var phase = "create-project";
        try
        {
            var projectCreation = CreateProjectFile(client, workspace, projectPath);
            created.Add(projectPath);
            var project = IWorkspaceHelper.DM_GetProjectFromPath((IWorkspace)(object)workspace, projectPath) ?? IWorkspaceHelper.DM_LoadProjectHidden((IWorkspace)(object)workspace, projectPath)
                ?? throw new ApiException(422, "PRJMBD_NOT_LOADED", projectPath);
            phase = "create-system-document";
            var systemCreation = NativeNewDocument.Create(client, systemPath, "SystemDesigner");
            created.Add(systemPath);
            phase = "add-documents";
            project.DM_AddSourceDocument(systemPath);
            foreach (var child in children)
                project.DM_AddSourceDocument(child);
            phase = "save-project";
            var projectSave = ProjectSave.Save(project);
            phase = "membership";
            var missing = children.Append(systemPath).Where(value => project.DM_IndexOfSourceDocument(value) < 0).ToArray();
            if (missing.Length > 0)
                throw new ApiException(422, "PRJMBD_MEMBERSHIP_MISMATCH", projectPath, new { missing });
            object? import = null;
            if (importChildren)
            {
                phase = "import-children";
                import = ImportCore(client, project, systemPath, null);
            }
            object? assemblyResult = null;
            if (assemblyPath is not null)
            {
                phase = "create-assembly";
                var pcbs = assemblyPcbs ?? children.Select(ChildBoard).ToArray();
                assemblyResult = MultiBoardAssemblyActions.InitializeCore(client, assemblyPath, pcbs, null);
                created.Add(assemblyPath);
                project.DM_AddSourceDocument(assemblyPath);
                ProjectSave.Save(project);
            }
            phase = "readback";
            WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            var reloaded = IWorkspaceHelper.DM_LoadProjectHidden((IWorkspace)(object)workspace, projectPath) ?? throw new ApiException(422, "PRJMBD_RELOAD_FAILED", projectPath);
            var members = children.Append(systemPath).Concat(assemblyPath is null ? [] : [assemblyPath])
                .Select(value => new { path = value, member = reloaded.DM_IndexOfSourceDocument(value) >= 0 }).ToArray();
            if (members.Any(value => !value.member))
                throw new ApiException(422, "PRJMBD_READBACK_MISMATCH", projectPath, new { members });
            var system = JsonSerializer.SerializeToElement(MultiBoardActions.Inspect(client, JsonSerializer.SerializeToElement(new { path = systemPath }, JsonOptions.Default)), JsonOptions.Default);
            MultiBoardActions.CloseDocument(client, systemPath);
            var moduleCount = system.GetProperty("modules").GetArrayLength();
            // Import from child projects fills modules that exist; Altium has no public call that places a new
            // module, so a from-scratch MbsDoc normally reads back 0 modules. Check the count only on request.
            var expectedModules = parameters.TryGetProperty("expected_module_count", out var expectedValue) ? expectedValue.GetInt32() : moduleCount;
            if (moduleCount != expectedModules)
                throw new ApiException(422, "MULTIBOARD_MODULE_COUNT_MISMATCH", systemPath, new { expected = expectedModules, actual = moduleCount, modules = system.GetProperty("modules"), import });
            var modules = system.GetProperty("modules").EnumerateArray().Select(value => new
            {
                designator = value.GetProperty("designator").GetString(),
                source = value.GetProperty("source").GetString(),
                entry_count = value.GetProperty("entry_count").GetInt32()
            }).ToArray();
            WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default));
            return new
            {
                status = "created",
                project_path = projectPath,
                system_path = systemPath,
                assembly_path = assemblyPath,
                child_projects = children,
                project_creation = projectCreation,
                system_creation = systemCreation,
                project_save = projectSave,
                import,
                assembly = assemblyResult,
                members,
                module_count = moduleCount,
                modules,
                sha256 = new Dictionary<string, string?>
                {
                    [Path.GetFileName(projectPath)] = Hash(projectPath),
                    [Path.GetFileName(systemPath)] = Hash(systemPath),
                    [assemblyPath is null ? "assembly" : Path.GetFileName(assemblyPath)] = assemblyPath is null ? null : Hash(assemblyPath)
                },
                authority = "IWorkspace.DM_CreateNewDocumentWithoutUsingTemplate (PrjMbd), IClient.OpenNewDocument (MbsDoc/MbaDoc), IServerDocument.DoSafeChangeFileNameAndSave, IProject.DM_AddSourceDocument, project server-document DoSafeFileSave, ProjectHelper.DoCompare + IDifference.DoEcoAction, close/reload readback"
            };
        }
        catch (Exception error)
        {
            var cleanup = Cleanup(client, projectPath, systemPath, assemblyPath, created);
            throw error is ApiException api
                ? new ApiException(api.HttpStatus, api.Code, api.Message, new { phase, details = api.Details, cleanup })
                : new ApiException(422, "MULTIBOARD_PROJECT_CREATE_FAILED", error.GetBaseException().Message, new { phase, cleanup });
        }
    }

    internal static object ImportChildren(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "multiboard.import_children params", "project_path", "apply", "only", "expected_sha256");
        // SIGNIN-PRE3B: child-missing + sign-in preflight before the project load (focused project: right after the lookup).
        var requested = MultiBoardPreflight.ForProjectParameter("multiboard.import_children", parameters);
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        if (!projectPath.EndsWith(".PrjMbd", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PRJMBD_REQUIRED", projectPath);
        if (!requested)
            MultiBoardPreflight.ForProject("multiboard.import_children", projectPath);
        var mbsPath = SystemDocument(project);
        // Resolving the PrjMbd opens it and its MbsDoc: declare them as this job's documents.
        AutomationModule.LeaseDocumentPaths([projectPath, mbsPath]);
        var apply = JsonFields.Bool(parameters, "apply", false);
        if (apply && !FileSha256.Matches(JsonFields.String(parameters, "expected_sha256"), Hash(mbsPath)))
            throw new ApiException(409, "NATIVE_STATE_STALE", mbsPath, new { actual = Hash(mbsPath) });
        var only = parameters.TryGetProperty("only", out _) ? JsonFields.Strings(parameters, "only") : null;
        if (!apply)
        {
            var (differences, described, _) = Compare(client, project, mbsPath);
            return new
            {
                status = "planned",
                project_path = projectPath,
                mbsdoc = mbsPath,
                sha256 = Hash(mbsPath),
                difference_count = described.Length,
                differences = described,
                action_count = differences.GetActionCount(),
                authority = "ProjectHelper.DoCompare(eCompareOnly) on the PrjMbd with the MbsDoc as ECO target"
            };
        }
        var backup = mbsPath + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
        { File.Copy(mbsPath, backup, false); Etch.ProviderData.RestartRollbackCore.Track(mbsPath, backup); }
        try
        {
            var result = ImportCore(client, project, mbsPath, only);
            return new { status = "applied", project_path = projectPath, mbsdoc = mbsPath, backup, import = result, output_sha256 = Hash(mbsPath) };
        }
        catch
        {
            MultiBoardActions.CloseDocument(client, mbsPath);
            File.Copy(backup, mbsPath, true);
            throw;
        }
    }

    /// <summary>The Import from child projects differences of the PrjMbd against its MbsDoc (compare only, nothing applied).</summary>
    internal static object[] ImportDifferences(IClient client, IProject project, string mbsPath) => Compare(client, project, mbsPath).Described;

    /// <summary>Compare, select (all or <paramref name="only"/> by difference-id prefix), perform on the MbsDoc side, save it and read it back.</summary>
    internal static object ImportCore(IClient client, IProject project, string mbsPath, string[]? only)
    {
        var (differences, described, _) = Compare(client, project, mbsPath);
        var ids = described.Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default).GetProperty("difference_id").GetString() ?? "").ToArray();
        // The comparator puts the MbsDoc on side 1 and the child projects on side 2.
        var decision = AltiumEnum.Value<TSynchronizeDecision>("eUpdateDocument1");
        differences.SetActionTo(decision);
        var selected = 0;
        for (var index = 0; index < differences.GetDifferenceCount(); index++)
        {
            var take = only is null || only.Any(id => ids[index].StartsWith(id, StringComparison.OrdinalIgnoreCase));
            if (!take)
                differences.GetDifference(index).SetSynchronizeDecision(AltiumEnum.Value<TSynchronizeDecision>("eUpdateNone"));
            selected += take ? 1 : 0;
        }
        var actions = differences.GetActionCount();
        // Each selected difference performs its own ECO (IDifference.DoEcoAction, all validated first). The convenience
        // Action_PerformECOs opens the Engineering Change Order dialog, which a headless job cannot show (E_UNEXPECTED).
        // The shared typed route checks that the native set equals what was selected here.
        var performed = true;
        if (selected > 0)
        {
            try { PcbEcoActions.ExecuteSelectedDifferencesTyped(differences, selected, decision); }
            catch (ApiException error) { throw new ApiException(422, "MULTIBOARD_IMPORT_REJECTED", "Altium rejected the import ECO: " + error.Message, new { selected, actions, native = error.Code, details = error.Details }); }
        }
        System.Windows.Forms.Application.DoEvents();
        if (actions > 0)
            MultiBoardActions.SaveInPlace(client, mbsPath);
        var (_, remaining, _) = Compare(client, project, mbsPath);
        var readback = JsonSerializer.SerializeToElement(MultiBoardActions.Inspect(client, JsonSerializer.SerializeToElement(new { path = mbsPath }, JsonOptions.Default)), JsonOptions.Default);
        MultiBoardActions.CloseDocument(client, mbsPath);
        return new
        {
            difference_count = described.Length,
            selected,
            action_count = actions,
            performed,
            remaining_difference_count = remaining.Length,
            remaining = remaining.Take(20).ToArray(),
            differences = described.Take(40).ToArray(),
            module_count = readback.GetProperty("modules").GetArrayLength(),
            entry_count = readback.GetProperty("modules").EnumerateArray().Sum(value => value.GetProperty("entry_count").GetInt32()),
            route = "ProjectHelper.DoCompare(eCompareOnly) + IDifferenceManager.SetActionTo(eUpdateDocument1) + IDifference.DoEcoAction (validate all, then perform) + MbsDoc FileSave"
        };
    }

    private static (IDifferenceManager Differences, object[] Described, object Returned) Compare(IClient client, IProject project, string mbsPath)
    {
        var target = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index))
            .FirstOrDefault(value => value is not null && string.Equals(value.DM_FullPath(), mbsPath, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(422, "MBSDOC_NOT_IN_PROJECT", mbsPath);
        var children = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(value => value is not null && value.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)).Select(value => value!).ToArray();
        AutomationModule.LeaseDocumentPaths([.. children, .. ChildFiles(children)]);
        var targetEco = ((RT_Workspace.IDocument)target).DM_GetDocumentForECO() ?? (RT_Workspace.IDocument)target;
        IDifferenceService service = DifferenceServiceFactory.DifferenceService;
        service.SetChangeService(ChangeServiceFactory.ChangeService);
        var differences = service.CreateDocumentDifferenceManager();
        var reportRoot = Path.Combine(ServerConfig.Root, "eco-reports");
        Directory.CreateDirectory(reportRoot);
        var reportPath = Path.Combine(reportRoot, $"multiboard-import-{Guid.NewGuid():N}.txt");
        var returned = new ProjectHelper().DoCompare(targetEco, null, null, (RT_Workspace.IProject)project, AltiumEnum.Value<TCompareMode>("eCompareOnly"), reportPath, string.Empty, differences);
        return (differences, PcbEcoActions.Describe(differences, service), returned);
    }

    /// <summary>The new PrjMbd: the workspace's template-free project creation, then a save-as through its server document.</summary>
    internal static object CreateProjectFile(IClient client, RT_Workspace.IWorkspace workspace, string projectPath)
    {
        var kind = NativeNewDocument.Kind(client, projectPath);
        var temporary = workspace.DM_CreateNewDocumentWithoutUsingTemplate(kind);
        if (string.IsNullOrWhiteSpace(temporary))
            throw new ApiException(422, "PRJMBD_CREATE_FAILED", "IWorkspace.DM_CreateNewDocumentWithoutUsingTemplate returned no project.", new { kind });
        // The temporary name is an unsaved, folder-less project ("MultiBoard_Project1.PrjMbd"): never a file path to lease.
        var project = IWorkspaceHelper.DM_GetProjectFromPath((IWorkspace)(object)workspace, temporary);
        if (project is null)
        {
            workspace.DM_CloseProject(temporary);
            throw new ApiException(422, "PRJMBD_CREATE_NOT_LOADED", temporary, new { kind });
        }
        var document = IProjectHelper.DM_ServerDocument(project) ?? IClientHelper.GetDocumentByPath(client, temporary)
            ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", temporary);
        document.SetModified(true);
        PcbPreSave.Clear(document);
        if (!document.DoSafeChangeFileNameAndSave(projectPath, ""))
        {
            var name = document.GetFileName();
            workspace.DM_CloseProject(temporary);
            throw new ApiException(422, "PRJMBD_SAVE_REJECTED", projectPath, new { kind, temporary, native_filename = name });
        }
        if (!File.Exists(projectPath) || new FileInfo(projectPath).Length == 0)
            throw new ApiException(422, "PRJMBD_SAVE_MISSING", projectPath, new { kind, temporary, native_filename = document.GetFileName() });
        return new { kind, temporary, native_filename = document.GetFileName(), route = "IWorkspace.DM_CreateNewDocumentWithoutUsingTemplate + project server-document DoSafeChangeFileNameAndSave" };
    }

    private static object Cleanup(IClient client, string projectPath, string systemPath, string? assemblyPath, List<string> created)
    {
        var notes = new List<string>();
        try { MultiBoardActions.CloseDocument(client, systemPath); } catch (Exception error) { notes.Add("close MbsDoc: " + error.GetBaseException().Message); }
        try { WorkspaceActions.CloseProject(client, JsonSerializer.SerializeToElement(new { project_path = projectPath }, JsonOptions.Default)); } catch (Exception error) { notes.Add("close project: " + error.GetBaseException().Message); }
        foreach (var path in created.Where(File.Exists))
        {
            try { File.Delete(path); notes.Add("deleted " + Path.GetFileName(path)); }
            catch (Exception error) { notes.Add("delete " + Path.GetFileName(path) + ": " + error.GetBaseException().Message); }
        }
        return notes;
    }

    internal static string SystemDocument(IProject project)
    {
        var targets = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(value => value is not null && value.EndsWith(".MbsDoc", StringComparison.OrdinalIgnoreCase)).Select(value => value!).ToArray();
        if (targets.Length != 1)
            throw new ApiException(409, "MBSDOC_COUNT", "The PrjMbd must hold exactly one MbsDoc.", new { count = targets.Length });
        return targets[0];
    }

    /// <summary>The single PcbDoc of a child project folder (the board an assembly part shows).</summary>
    private static string ChildBoard(string child)
    {
        var boards = Directory.EnumerateFiles(Path.GetDirectoryName(child)!, "*.PcbDoc", SearchOption.TopDirectoryOnly).ToArray();
        return boards.Length == 1 ? boards[0] : throw new ApiException(400, "ASSEMBLY_PCB_AMBIGUOUS", "Name assembly_pcb_paths: the child project folder does not hold exactly one PcbDoc.", new { child, count = boards.Length });
    }

    internal static string[] ChildFiles(IEnumerable<string> children) => children.SelectMany(child => Directory.EnumerateFiles(Path.GetDirectoryName(child)!, "*", SearchOption.TopDirectoryOnly)
        .Where(path => ChildExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static RT_Workspace.IWorkspace Workspace() => (RT_Workspace.IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available."));

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

/// <summary>A new document made by Altium itself (no template file): <c>IClient.OpenNewDocument</c> of the kind Altium
/// registers for the file extension, then a native save-as through the document's own server document.</summary>
internal static class NativeNewDocument
{
    internal static string Kind(IClient client, string path)
    {
        var kind = client.GetDocumentKindFromDocumentFileName(path, false);
        return string.IsNullOrWhiteSpace(kind) ? throw new ApiException(422, "NATIVE_DOCUMENT_KIND_UNKNOWN", path) : kind;
    }

    internal static object Create(IClient client, string path, string? server)
    {
        if (File.Exists(path))
            throw new ApiException(409, "NATIVE_DOCUMENT_EXISTS", path);
        if (server is not null)
            try { client.StartServer(server); } catch (Exception) { /* already running; OpenNewDocument reports a real failure */ }
        var kind = Kind(client, path);
        AutomationModule.LeaseDocumentPaths([path]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var created = IClientHelper.OpenNewDocument(client, kind, Path.GetFileName(path), path, false) ?? throw new ApiException(422, "NATIVE_NEW_DOCUMENT_FAILED", path, new { kind });
        created.SetModified(true);
        PcbPreSave.Clear(created);
        if (!created.DoSafeChangeFileNameAndSave(path, ""))
            throw new ApiException(422, "NATIVE_NEW_DOCUMENT_SAVE_REJECTED", path, new { kind, native_filename = created.GetFileName() });
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new ApiException(422, "NATIVE_NEW_DOCUMENT_SAVE_MISSING", path, new { kind, native_filename = created.GetFileName() });
        var name = created.GetFileName();
        IClientHelper.CloseDocument(client, created);
        return new { path, kind, native_filename = name, route = "IClient.OpenNewDocument + IServerDocument.DoSafeChangeFileNameAndSave" };
    }
}
