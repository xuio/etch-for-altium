using System.IO;
using System.Text.Json;
using Etch.ProviderData;
using DXP;
using EDP;
using WS_Interfaces;

namespace Etch.Plugin;

/// <summary>Import and export a project group (.DsnWrk) through the live native workspace
/// (IWSM_Workspace.Import_FromFile / Export_ToFile / DM_WorkspaceFullPath); no click input, no text writes.</summary>
internal static class WorkspaceProjectGroupActions
{
    internal static object Open(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "workspace.project_group.import params", "path");
        var path = GroupPath(parameters, "path");
        if (!File.Exists(path))
            throw new ApiException(404, "PROJECT_GROUP_NOT_FOUND", path);
        var workspace = Live();
        var pathBefore = workspace.DM_WorkspaceFullPath();
        var unsaved = UnsavedChanges(client, workspace);
        if (unsaved.Count != 0)
            throw new ApiException(409, "PROJECT_GROUP_UNSAVED_CHANGES", "The current workspace or an open document has unsaved changes; save or close them before workspace.project_group.import.", new { current_path = pathBefore, unsaved });
        var hashBefore = DocumentLifecycleCore.TryFileSha256(path);
        var openBefore = OpenDocumentPaths(client);
        workspace.Import_FromFile(path, true);
        var pathAfter = workspace.DM_WorkspaceFullPath();
        if (!SamePath(pathAfter, path))
            throw new ApiException(422, "PROJECT_GROUP_OPEN_PATH_DRIFT", "Native open did not make the project group the current workspace.", new { expected = path, actual = pathAfter });
        if (DocumentLifecycleCore.TryFileSha256(path) != hashBefore)
            throw new ApiException(500, "PROJECT_GROUP_MUTATED_FILE", "Opening the project group changed its file.", new { path });
        return new
        {
            status = "opened",
            path,
            previous_path = pathBefore,
            sha256 = hashBefore,
            members = Members(workspace),
            native_flow = "IWSM_Workspace.Import_FromFile(path, true) -> DM_WorkspaceFullPath readback",
            resource_actuals = new { document_paths = ReportedPaths(pathBefore, path), workspace_switch_released_paths = SwitchReleased(openBefore, client, pathBefore) }
        };
    }

    internal static object Save(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "workspace.project_group.export params", "out_path", "if_hash");
        var outPath = GroupPath(parameters, "out_path");
        var workspace = Live();
        var current = workspace.DM_WorkspaceFullPath();
        var currentHash = !string.IsNullOrWhiteSpace(current) && Path.IsPathRooted(current) && File.Exists(current) ? DocumentLifecycleCore.TryFileSha256(current) : null;
        var ifHash = JsonFields.String(parameters, "if_hash")?.Trim().ToLowerInvariant();
        if (ifHash is not null && !DocumentLifecycleCore.Sha256Equal(ifHash, currentHash))
            throw new ApiException(409, "PROJECT_GROUP_HASH_STALE", "The current workspace file does not match if_hash.", new { expected = ifHash, actual = currentHash, current_path = current });
        var inPlace = SamePath(current, outPath);
        if (File.Exists(outPath) && !(inPlace && ifHash is not null))
            throw new ApiException(409, "PROJECT_GROUP_OUT_EXISTS", "out_path exists; saving over a file needs it to be the current workspace and an if_hash.", new { out_path = outPath });
        // The reopen below closes every open document: a modified one would raise Altium's save prompt (and lose the
        // edit), so refuse first, like import (F17). The current workspace file itself is the export's subject (F17b):
        // open_project dirties it, and the export writes it, so it never refuses.
        var modified = ModifiedDocuments(client).Where(document => !DocumentLifecycleCore.ExportWorkspaceSubject(document, current)).ToList();
        if (modified.Count != 0)
            throw new ApiException(409, "PROJECT_GROUP_UNSAVED_CHANGES", "An open document has unsaved changes; save or close it before workspace.project_group.export.", new { current_path = current, unsaved = modified });
        var membersBefore = Members(workspace);
        workspace.Export_ToFile(outPath);
        var openBefore = OpenDocumentPaths(client);
        workspace.Import_FromFile(outPath, true);
        var pathAfter = workspace.DM_WorkspaceFullPath();
        var membersAfter = Members(workspace);
        if (!SamePath(pathAfter, outPath) || !membersBefore.SequenceEqual(membersAfter, StringComparer.OrdinalIgnoreCase))
            throw new ApiException(422, "PROJECT_GROUP_READBACK_MISMATCH", "Reopened project group differs from the saved workspace.", new { out_path = outPath, path_after = pathAfter, members_before = membersBefore, members_after = membersAfter });
        return new
        {
            status = "saved",
            out_path = outPath,
            previous_path = current,
            previous_sha256 = currentHash,
            sha256 = DocumentLifecycleCore.TryFileSha256(outPath),
            members = membersAfter,
            native_flow = "IWSM_Workspace.Export_ToFile(out_path) -> Import_FromFile(out_path, true) -> path + member readback",
            resource_actuals = new { document_paths = ReportedPaths(current, outPath), workspace_switch_released_paths = SwitchReleased(openBefore, client, current) }
        };
    }

    private static string GroupPath(JsonElement parameters, string name)
    {
        var raw = JsonFields.String(parameters, name) ?? throw new ApiException(400, "PROJECT_GROUP_PATH_REQUIRED", name);
        var path = Path.GetFullPath(ServerConfig.Load().RequireAllowedPath(raw));
        if (!path.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "PROJECT_GROUP_EXTENSION_INVALID", "A project group path ends in .DsnWrk.", new { path });
        return path;
    }

    private static List<string> UnsavedChanges(IClient client, IWSM_Workspace workspace)
    {
        var result = ModifiedDocuments(client);
        var current = workspace.DM_WorkspaceFullPath();
        if (string.IsNullOrWhiteSpace(current) || !Path.IsPathRooted(current) || !File.Exists(current))
            result.Add("(workspace has no saved file)");
        else if (!DiskMembers(current).SequenceEqual(Members(workspace), StringComparer.OrdinalIgnoreCase))
            result.Add(current);
        return result;
    }

    private static IEnumerable<IServerDocument> Documents(IClient client)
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

    private static List<string> ModifiedDocuments(IClient client) =>
        Documents(client).Where(document => document.GetModified()).Select(document => document.GetFileName() ?? "(unnamed)").ToList();

    /// <summary>The open documents inside the granted work roots (full paths); outside paths never enter a result.</summary>
    private static HashSet<string> OpenDocumentPaths(IClient client)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var config = ServerConfig.Load();
        foreach (var document in Documents(client))
        {
            var name = document.GetFileName();
            if (string.IsNullOrWhiteSpace(name) || !Path.IsPathRooted(name))
                continue;
            try { result.Add(Path.GetFullPath(config.RequireAllowedPath(name))); }
            catch (ApiException) { }
        }
        return result;
    }

    /// <summary>F17: what the Import_FromFile switch closed. The in-root documents open before it and no longer open,
    /// plus the previous project group when it was never saved (an unrooted "Project Group N.DsnWrk" name), which the
    /// lifecycle tracks by that name.</summary>
    private static string[] SwitchReleased(HashSet<string> openBefore, IClient client, string? previousPath)
    {
        var openAfter = OpenDocumentPaths(client);
        var released = openBefore.Where(path => !openAfter.Contains(path)).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        if (!string.IsNullOrWhiteSpace(previousPath) && !Path.IsPathRooted(previousPath) && previousPath.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase))
            released.Add(previousPath);
        return released.ToArray();
    }

    private static List<string> Members(IWSM_Workspace workspace)
    {
        var projects = (IWorkspace)(object)workspace;
        return Enumerable.Range(0, projects.DM_ProjectCount())
            .Select(index => IWorkspaceHelper.DM_Projects(projects, index)?.DM_ProjectFullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path))
            .Select(path => Path.GetFullPath(path!))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> DiskMembers(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        return File.ReadAllLines(path)
            .Where(line => line.StartsWith("ProjectPath=", StringComparison.OrdinalIgnoreCase))
            .Select(line => line[(line.IndexOf('=') + 1)..].Trim())
            .Where(value => value.Length != 0)
            .Select(value => Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(directory, value)))
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The previous and the new workspace file (the job lifecycle expects exactly these to close/stay open).</summary>
    private static string[] ReportedPaths(string? previous, string current) =>
        new[] { previous, current }.Where(value => !string.IsNullOrWhiteSpace(value) && Path.IsPathRooted(value))
            .Select(value => Path.GetFullPath(value!)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool SamePath(string? left, string right) =>
        !string.IsNullOrWhiteSpace(left) && Path.IsPathRooted(left) && string.Equals(Path.GetFullPath(left), right, StringComparison.OrdinalIgnoreCase);

    private static IWSM_Workspace Live() =>
        (IWSM_Workspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", "Altium workspace is not available."));
}
