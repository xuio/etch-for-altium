using System.IO;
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
        JsonFields.Only(parameters, "project.package.apply params", "project_path", "archive_path", "outputs_directory", "library_paths");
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
            route = "etch bundle from the native project document list (Altium's Project Packager is a wizard dialog with no dialog-free route)",
            readback = verification,
            manifest
        };
    }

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
