using System.Text.Json;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

internal static class VcsActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.inspect params", "project_path", "files", "artifact_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        var manager = Manager(client);
        var vcs = Project(project, false);
        var files = Files(project, parameters, allowMissing: true);
        var rows = new List<object>();
        foreach (var file in files)
        {
            var status = vcs is null ? Array.Empty<string>() : Status(IVcsProjectHelper.GetLocalStatus(vcs, file));
            rows.Add(new
            {
                path = file,
                status,
                location = vcs is null ? null : Safe(() => vcs.GetLocationInRepository(file)),
                revision = Safe(() => manager.GetVcsRevisionStringForDocumentExt(file, true))
            });
        }
        var git = vcs as IGitVcsProject;
        var result = new
        {
            project = project.DM_ProjectFullPath(),
            linked = vcs is not null,
            provider = vcs is null ? null : IVcsProjectHelper.ProviderType(vcs).ToString(),
            connected = vcs?.GetConnected(),
            repository_root = vcs?.GetRepositoryRoot(),
            working_copy_root = vcs?.GetWorkingCopyRoot(),
            current_revision = git?.GetCurrentRevision(),
            ahead = git?.GetAheadCount(),
            behind = git?.GetBehindCount(),
            files = rows,
            authority = "AD26 typed IVcsManager/IVcsProject/IGitVcsProject readback"
        };
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static object Initialize(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.initialize params", "project_path", "repository_path", "initial_commit_message", "files");
        var project = WorkspaceActions.ResolveProject(parameters);
        var native = (WS_Interfaces.IWSM_Project)(object)project;
        if (Project(project, false) is not null)
            throw new ApiException(409, "VCS_ALREADY_LINKED", "Project already has a native VCS project association.");
        var root = Path.GetFullPath(JsonFields.String(parameters, "repository_path") ?? Path.GetDirectoryName(project.DM_ProjectFullPath())!);
        root = ServerConfig.Load().RequireAllowedPath(root);
        var projectRoot = Path.GetDirectoryName(project.DM_ProjectFullPath())!;
        if (!Same(root, projectRoot))
            throw new ApiException(400, "LOCAL_REPOSITORY_ROOT_MISMATCH", "A local Altium Git repository must use the project directory as its working-copy root.", new
            {
                root,
                project_root = projectRoot
            });
        var manager = Manager(client);
        var provider = IVcsManagerHelper.GetProviderByType(manager, AltiumEnum.Value<TProviderType>("ptGit")) ?? throw new ApiException(503, "GIT_PROVIDER_UNAVAILABLE", "Altium's native Git provider is unavailable.");
        var repository = root;
        if (!provider.CreateRepositorySilently(ref repository, true))
            throw new ApiException(422, "GIT_REPOSITORY_CREATE_FAILED", repository);
        var vcs = IVcsProviderHelper.CreateProject(provider) ?? throw new ApiException(422, "VCS_PROJECT_CREATE_FAILED", project.DM_ProjectFullPath());
        vcs.SetLocalProj(root);
        vcs.SetProjectName(Path.GetFileNameWithoutExtension(project.DM_ProjectFullPath()));
        vcs.LinkLocalFolder(root);
        IVcsProjectHelper.SetProject(vcs, (IDXPProject)(object)project);
        native.DM_SetVCSProject(vcs);
        Save(project);
        var message = JsonFields.String(parameters, "initial_commit_message");
        object? initial = null;
        if (!string.IsNullOrWhiteSpace(message))
            initial = CommitCore(project, vcs, Files(project, parameters, allowMissing: false), message!, stage: true);
        var readback = Project(project, true)!;
        return new
        {
            status = "succeeded",
            project = project.DM_ProjectFullPath(),
            repository_root = readback.GetRepositoryRoot(),
            working_copy_root = readback.GetWorkingCopyRoot(),
            provider = IVcsProjectHelper.ProviderType(readback).ToString(),
            initial_commit = initial,
            authority = "AD26 native Git provider CreateRepositorySilently plus typed IVcsProject association/readback"
        };
    }

    internal static object Stage(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.stage params", "project_path", "files", "comment");
        var project = WorkspaceActions.ResolveProject(parameters);
        var vcs = Project(project, true)!;
        var files = Files(project, parameters, false);
        var list = Names(Manager(client), files);
        var result = IVcsProjectHelper.Add(vcs, list, JsonFields.String(parameters, "comment") ?? string.Empty, new TVcsAddFlagSet());
        return new
        {
            status = "completed",
            project = project.DM_ProjectFullPath(),
            files,
            result,
            readback = FileStatus(vcs, files),
            authority = "AD26 typed IVcsProject.Add"
        };
    }

    internal static object Commit(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.commit params", "project_path", "files", "message", "stage");
        var project = WorkspaceActions.ResolveProject(parameters);
        var vcs = Project(project, true)!;
        var message = JsonFields.String(parameters, "message");
        if (string.IsNullOrWhiteSpace(message))
            throw new ApiException(400, "COMMIT_MESSAGE_REQUIRED", "vcs.commit requires a non-empty message.");
        var files = Files(project, parameters, false);
        return CommitCore(project, vcs, files, message!, JsonFields.Bool(parameters, "stage", true));
    }

    internal static object Update(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.update params", "project_path", "files", "recurse");
        var project = WorkspaceActions.ResolveProject(parameters);
        var vcs = Project(project, true)!;
        RequireRemote(vcs, "update");
        var files = Files(project, parameters, true);
        var result = IVcsProjectHelper.Update(vcs, Names(Manager(client), files), JsonFields.Bool(parameters, "recurse", true));
        return new
        {
            status = "completed",
            project = project.DM_ProjectFullPath(),
            files,
            result,
            readback = FileStatus(vcs, files),
            authority = "AD26 typed IVcsProject.Update"
        };
    }

    internal static object Revert(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.revert params", "project_path", "files");
        var project = WorkspaceActions.ResolveProject(parameters);
        var vcs = Project(project, true)!;
        var files = Files(project, parameters, true);
        var result = IVcsProjectHelper.Revert(vcs, Names(Manager(client), files));
        return new
        {
            status = "completed",
            project = project.DM_ProjectFullPath(),
            files,
            result,
            readback = FileStatus(vcs, files),
            authority = "AD26 typed IVcsProject.Revert"
        };
    }

    internal static object Push(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.push params", "project_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        var vcs = Project(project, true)!;
        var git = vcs as IGitVcsProject ?? throw new ApiException(409, "PROJECT_NOT_GIT", "The linked native VCS project is not Git.");
        RequireRemote(vcs, "push");
        var result = git.Push();
        return new
        {
            status = "completed",
            project = project.DM_ProjectFullPath(),
            result,
            current_revision = git.GetCurrentRevision(),
            ahead = git.GetAheadCount(),
            behind = git.GetBehindCount(),
            authority = "AD26 typed IGitVcsProject.Push using the working copy's configured upstream; Push2(string) is an object-id API, not a remote selector"
        };
    }

    private static object CommitCore(IProject project, IVcsProject vcs, string[] files, string message, bool stage)
    {
        var manager = Manager(GlobalVars.Client);
        var list = Names(manager, files);
        string? addResult = null;
        if (stage)
            addResult = IVcsProjectHelper.Add(vcs, list, string.Empty, new TVcsAddFlagSet());
        var result = IVcsProjectHelper.Commit(vcs, list, message);
        var git = vcs as IGitVcsProject;
        return new
        {
            status = "completed",
            project = project.DM_ProjectFullPath(),
            files,
            staged = stage,
            add_result = addResult,
            result,
            current_revision = git?.GetCurrentRevision(),
            readback = FileStatus(vcs, files),
            authority = "AD26 typed IVcsProject.Add/Commit with native Git readback"
        };
    }

    private static IVcsManager Manager(IClient client)
    {
        client.StartServer("VersionControl");
        var module = IClientHelper.GetServerModuleByName(client, "VersionControl") ?? throw new ApiException(503, "VERSION_CONTROL_SERVER_UNAVAILABLE", "Altium VersionControl server could not be started.");
        return module as IVcsManager ?? throw new ApiException(503, "VCS_MANAGER_UNAVAILABLE", module.GetModuleName());
    }
    private static IVcsProject? Project(IProject project, bool required)
    {
        var value = ((WS_Interfaces.IWSM_Project)(object)project).DM_GetVCSProject() as IVcsProject;
        if (required && value is null)
            throw new ApiException(409, "PROJECT_NOT_UNDER_VCS", "Project has no native Altium VCS association.");
        return value;
    }
    private static IVcsFileNames Names(IVcsManager manager, IEnumerable<string> files)
    {
        var factory = IVcsManagerHelper.GetVcsFileNamesFactory(manager);
        var result = IVcsFileNamesFactoryHelper.GetEmptyList(factory);
        foreach (var file in files)
            result.Add(file);
        return result;
    }
    private static string[] Files(IProject project, JsonElement parameters, bool allowMissing)
    {
        var root = Path.GetDirectoryName(project.DM_ProjectFullPath())!;
        var values = parameters.TryGetProperty("files", out _) ? JsonFields.Strings(parameters, "files").ToArray() : DefaultFiles(project).ToArray();
        var result = new List<string>();
        foreach (var value in values)
        {
            var path = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(root, value));
            if (!Within(path, root))
                throw new ApiException(403, "VCS_FILE_OUTSIDE_PROJECT", path);
            ServerConfig.Load().RequireAllowedPath(path);
            if (!allowMissing && !File.Exists(path))
                throw new ApiException(404, "VCS_FILE_NOT_FOUND", path);
            result.Add(path);
        }
        if (result.Count == 0)
            throw new ApiException(400, "VCS_FILES_REQUIRED", "No project files were selected.");
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    private static IEnumerable<string> DefaultFiles(IProject project)
    {
        yield return project.DM_ProjectFullPath();
        for (var i = 0; i < project.DM_LogicalDocumentCount(); i++)
        {
            var document = IProjectHelper.DM_LogicalDocuments(project, i);
            if (document is not null && !string.IsNullOrWhiteSpace(document.DM_FullPath()))
                yield return document.DM_FullPath();
        }
    }
    private static object[] FileStatus(IVcsProject vcs, IEnumerable<string> files) => files.Select(path => (object)new { path, status = Status(IVcsProjectHelper.GetLocalStatus(vcs, path)) }).ToArray();
    private static string[] Status(TVCSStatusSet set) => set.Select(value => value.ToString()).OrderBy(value => value, StringComparer.Ordinal).ToArray();
    private static T? Safe<T>(Func<T> value)
    {
        try
        {
            return value();
        }
        catch { return default; }
    }
    private static bool Same(string left, string right) => string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    private static bool Within(string path, string root)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || Same(path, root);
    }
    private static void RequireRemote(IVcsProject vcs, string operation)
    {
        if (!string.IsNullOrWhiteSpace(vcs.GetRepositoryRoot()))
            return;
        // AD26's Git provider returns a null RepositoryRoot for ordinary local
        // working copies even when .git/config has a configured remote. Read the
        // repository configuration only as a fail-closed preflight; the actual
        // update/push remains Altium's typed native operation.
        var root = vcs.GetWorkingCopyRoot();
        var config = string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, ".git", "config");
        if (config is not null && File.Exists(config) && File.ReadAllText(config).Contains("[remote \"", StringComparison.OrdinalIgnoreCase))
            return;
        throw new ApiException(409, "VCS_REMOTE_REQUIRED", $"Native VCS {operation} requires a configured upstream repository; refusing a call that AD26 otherwise leaves blocking on the UI thread.");
    }
    private static void Save(IProject project)
    {
        var document = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", project.DM_ProjectFullPath());
        document.SetModified(true);
        document.DoSafeFileSave("");
    }
}
