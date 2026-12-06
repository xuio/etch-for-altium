using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using EDP;

namespace Etch.Plugin;

internal static class LibraryPackageActions
{
    internal static object Compile(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.package.compile params", "project_path", "output_path");
        var project = WorkspaceActions.ResolveProject(parameters);
        var projectPath = project.DM_ProjectFullPath();
        if (!projectPath.EndsWith(".LibPkg", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "LIBPKG_REQUIRED", projectPath);
        var output = ServerConfig.Load().RequireAllowedPath(RequiredString(parameters, "output_path"));
        if (!output.EndsWith(".IntLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "INTLIB_OUTPUT_REQUIRED", output);
        var profSources = Prof.Span("package.source_hash");
        var sources = Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)).Where(document => document is not null && File.Exists(document.DM_FullPath()) && (document.DM_FullPath().EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) || document.DM_FullPath().EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))).Select(document => new { path = document!.DM_FullPath(), kind = Path.GetExtension(document.DM_FullPath()).TrimStart('.'), sha256 = Hash(document.DM_FullPath()) }).OrderBy(document => document.path, StringComparer.OrdinalIgnoreCase).ToArray();
        if (sources.Length == 0)
            throw new ApiException(422, "INTLIB_SOURCE_LIBRARIES_MISSING", projectPath);
        var before = File.Exists(output) ? Fingerprint(output) : null;
        profSources.Dispose();
        var started = DateTimeOffset.UtcNow;
        bool compiled;
        using (Prof.Span("package.dm_compile"))
            compiled = project.DM_Compile();
        if (!compiled)
            throw new ApiException(422, "INTLIB_COMPILE_FAILED", projectPath);
        using var profVerify = Prof.Span("package.verify");
        if (!File.Exists(output))
            throw new ApiException(422, "INTLIB_OUTPUT_MISSING", output);
        var after = Fingerprint(output);
        if (before == after)
            throw new ApiException(422, "INTLIB_OUTPUT_NOT_FRESH", output);
        foreach (var source in sources)
            if (!File.Exists(source.path) || Hash(source.path) != source.sha256)
                throw new ApiException(422, "INTLIB_SOURCE_CHANGED_DURING_COMPILE", source.path);
        var info = new FileInfo(output);
        return new
        {
            status = "compiled",
            project_path = projectPath,
            output_path = output,
            bytes = info.Length,
            sha256 = Hash(output),
            started_utc = started,
            completed_utc = DateTimeOffset.UtcNow,
            source_documents = sources,
            authority = "AD26 IProject.DM_Compile plus fresh IntLib SHA-256 bound to byte-exact SchLib/PcbLib source documents"
        };
    }
    private static string Fingerprint(string path) => new FileInfo(path).Length + ":" + Hash(path);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}
