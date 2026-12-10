using System.Text.Json;
using System.Text.Json.Nodes;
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
            git_refs = RefsOrReason(project),
            authority = "AD26 typed IVcsManager/IVcsProject/IGitVcsProject readback; git_refs from the installed Git CLI (read-only, credentials redacted)"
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

    internal static object RefsPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.refs.plan params", "project_path", "operation", "name", "start_point", "target", "message", "remote");
        var project = WorkspaceActions.ResolveProject(parameters);
        return Git(project, core => core.PlanRefs(Request(parameters), new HostDocumentGate(client)));
    }

    internal static object RefsApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "vcs.refs.apply params", "project_path", "operation", "name", "start_point", "target", "message", "remote", "expected_plan_hash");
        var expected = JsonFields.String(parameters, "expected_plan_hash");
        if (string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "EXPECTED_PLAN_HASH_REQUIRED", "vcs.refs.apply requires expected_plan_hash from vcs.refs.plan.");
        var project = WorkspaceActions.ResolveProject(parameters);
        return Git(project, core => core.ApplyRefs(Request(parameters), expected!, new HostDocumentGate(client)));
    }

    private static object? RefsOrReason(IProject project)
    {
        try
        {
            return Git(project, core => core.Refs());
        }
        catch (ApiException error)
        {
            return new { available = false, code = error.Code, reason = error.Message };
        }
    }

    private static JsonNode Git(IProject project, Func<VcsGitCore, JsonNode> run)
    {
        var root = Path.GetDirectoryName(project.DM_ProjectFullPath())!;
        ServerConfig.Load().RequireAllowedPath(root);
        var exe = VcsGitCore.FindGit() ?? throw new ApiException(503, "VCS_GIT_UNAVAILABLE", "No Git executable was found (PATH, Git for Windows default location or ETCH_GIT_EXE); branch, tag, fetch and pull need it.");
        try
        {
            return run(new VcsGitCore(exe, root));
        }
        catch (VcsGitRefusal refusal)
        {
            throw new ApiException(refusal.Status, refusal.Code, refusal.Message, refusal.Details);
        }
    }

    private static JsonObject Request(JsonElement parameters)
    {
        return new JsonObject
        {
            ["operation"] = JsonFields.String(parameters, "operation"),
            ["name"] = JsonFields.String(parameters, "name"),
            ["start_point"] = JsonFields.String(parameters, "start_point"),
            ["target"] = JsonFields.String(parameters, "target"),
            ["message"] = JsonFields.String(parameters, "message"),
            ["remote"] = JsonFields.String(parameters, "remote")
        };
    }

    /// <summary>Altium side of a switch or pull: unsaved-change census, open-project check, native close and reopen.</summary>
    private sealed class HostDocumentGate(IClient client) : IVcsDocumentGate
    {
        public IReadOnlyList<string> Modified(string root)
        {
            var result = new List<string>();
            foreach (var document in OpenDocuments())
                if (document.GetModified() && Within(document.GetFileName() ?? "", root))
                    result.Add(document.GetFileName()!);
            return result;
        }

        public bool IsOpenProject(string path)
        {
            var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available."));
            for (var index = 0; index < workspace.DM_ProjectCount(); index++)
                if (IWorkspaceHelper.DM_Projects(workspace, index) is { } candidate && Same(candidate.DM_ProjectFullPath(), path))
                    return true;
            return false;
        }

        public IReadOnlyList<(string Path, string Kind)> Close(IReadOnlyCollection<string> paths)
        {
            var closed = new List<(string, string)>();
            foreach (var path in paths)
            {
                var document = IClientHelper.GetDocumentByPath(client, path);
                if (document is null)
                    continue;
                if (document.GetModified())
                {
                    var reopened = Reopen(closed);
                    throw new ApiException(409, "VCS_UNSAVED_DOCUMENTS", "An open document has unsaved changes; save or close it first.", new { path, reopened });
                }
                var kind = document.GetKind();
                IClientHelper.CloseDocument(client, document);
                Pump();
                if (IClientHelper.GetDocumentByPath(client, path) is not null)
                {
                    var reopened = Reopen(closed);
                    throw new ApiException(422, "VCS_DOCUMENT_CLOSE_FAILED", "Could not close an open document before changing it on disk; nothing was switched and the documents closed so far were reopened.", new { path, reopened });
                }
                closed.Add((path, kind));
            }
            return closed;
        }

        public JsonArray Reopen(IReadOnlyList<(string Path, string Kind)> closed)
        {
            var rows = new JsonArray();
            foreach (var (path, kind) in closed)
            {
                IServerDocument? document = null;
                try
                {
                    document = File.Exists(path) ? IClientHelper.OpenDocument(client, kind, path) : null;
                }
                catch { }
                Pump();
                rows.Add(new JsonObject { ["path"] = path, ["kind"] = kind, ["open"] = document is not null, ["modified"] = document?.GetModified(), ["exists"] = File.Exists(path) });
            }
            return rows;
        }

        private IEnumerable<IServerDocument> OpenDocuments()
        {
            for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
            {
                var module = client.GetServerModule(moduleIndex);
                if (module is null)
                    continue;
                for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
                    if (module.GetDocuments(documentIndex) is { } document)
                        yield return document;
            }
        }

        private static void Pump()
        {
            for (var index = 0; index < 4; index++)
            {
                System.Windows.Forms.Application.DoEvents();
                Thread.Sleep(15);
            }
        }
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
        PcbPreSave.Clear(document);
        { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
    }
}
