using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

/// <summary>Schematic DWG/DXF export. Altium registers schematic DWG/DXF only as the SchDwgUtility File > Export filter
/// (an interactive save dialog) and as the OutJob outputer 'AutoCAD dwg/dxf Schematic'; etch uses the OutJob route
/// (outjob.outputs.apply kind "mcad", type "schematic-dxf" adds the output), never the dialog. The source sheet is
/// hashed before and after the run and every fresh .dwg/.dxf is read back with the installed Altium.Dxf parser.</summary>
internal static class SchematicExchangeActions
{
    // DXF is not offered: the output's DWG/DXF choice lives in its configuration record and no record field for it is
    // known from a native readback (no typed or outputs[].settings route), so only the default DWG is requested.
    internal static readonly string[] Formats = ["dwg"];

    // The schematic outputer's source is a virtual SCH document of this exact name (no file behind it).
    internal const string VirtualSourceServer = "SCH";
    internal const string VirtualSourceName = "[Project Physical Documents]";

    private const string OutJobHint = "outjob.outputs.apply outputs [{kind: \"mcad\", type: \"schematic-dxf\"}] adds the 'AutoCAD dwg/dxf Schematic' output to a project OutJob; then pass project_path, outjob_path and output_medium";

    public static object Export(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.export params", "format", "path", "project_path", "outjob_path", "out_dir", "output_medium", "variant_name");
        var format = (JsonFields.String(parameters, "format") ?? throw new ApiException(400, "FIELD_REQUIRED", "format")).Trim().ToLowerInvariant();
        if (!Formats.Contains(format))
            throw new ApiException(400, "SCH_EXPORT_FORMAT_UNSUPPORTED", format, new { supported = Formats, reason = "the output's DWG/DXF setting has no typed or settings route; the default output writes DWG" });
        var config = ServerConfig.Load();
        var source = config.RequireAllowedPath(Required(parameters, "path"));
        if (!source.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SCH_EXPORT_PATH_NOT_SCHDOC", "path must be a .SchDoc", new { path = source });
        var projectPath = JsonFields.String(parameters, "project_path");
        var outjobPath = JsonFields.String(parameters, "outjob_path");
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(outjobPath))
            throw new ApiException(409, "SCH_EXPORT_NEEDS_OUTJOB", "Schematic DWG/DXF has no headless export command (SchDwgUtility export is the interactive File > Export dialog); it runs through a project OutJob.", new { route = OutJobHint });
        var outDir = config.RequireAllowedPath(Required(parameters, "out_dir"));
        var request = new Dictionary<string, object?> { { "project_path", projectPath }, { "path", outjobPath }, { "output_directory", outDir }, { "output_kind", "folder" }, { "output_medium", Required(parameters, "output_medium") }, { "overwrite_existing", true } };
        if (JsonFields.String(parameters, "variant_name") is { } variant)
            request["variant_name"] = variant;
        var sourceBefore = Hash(source);
        var before = DxfFiles(outDir).ToDictionary(file => file.Path, file => (file.Sha256, file.WriteTicks), StringComparer.OrdinalIgnoreCase);
        var projectFolder = Path.GetDirectoryName(config.RequireAllowedPath(projectPath))!;
        var outjobFull = config.RequireAllowedPath(outjobPath);
        var openBefore = OpenDocumentPaths(client);
        var documentsBefore = OpenDocuments(client).Select(item => item.State).ToArray();
        object run;
        try { run = OutJobActions.Run(client, JsonSerializer.SerializeToElement(request, JsonOptions.Default)); }
        finally
        {
            // The schematic outputer (source "[Project Physical Documents]") opens project documents of its own, which
            // lifecycle reconciliation reported as UNEXPECTED_DOCUMENT_OPENED (live S18-DWG-LIVE1 a153c26a). Declare every
            // document the run opened under the project folder or out_dir, so reconciliation closes them as job-owned;
            // anything opened elsewhere stays unexpected.
            var opened = OpenDocumentPaths(client).Where(path => !openBefore.Contains(path) && (IsUnder(path, projectFolder) || IsUnder(path, outDir))).ToArray();
            AutomationModule.LeaseDocumentPaths(opened);
            // The outputer also opens its virtual source "[Project Physical Documents]" (server SCH, no file), which no
            // path lease matches (live S18-DWG-LIVE2 507fe972), and leaves the OutJob open as a free document. The run
            // closes both itself, by exact server + name / exact path, only when it opened them and they are unmodified.
            CloseJobOpenedDocuments(client, documentsBefore, outjobFull);
        }
        var sourceAfter = Hash(source);
        if (sourceAfter != sourceBefore)
            throw new ApiException(500, "SCH_EXPORT_MUTATED_FILE", "The source SchDoc changed during the export.", new { path = source, sha256_before = sourceBefore, sha256_after = sourceAfter });
        var fresh = Etch.ProviderData.BoardSweepCore.FreshDxfFiles(before, DxfFiles(outDir));
        if (fresh.Length == 0)
            throw new ApiException(422, "SCH_EXPORT_MISSING", "The OutJob ran but wrote no fresh .dwg/.dxf file; check that it holds an 'AutoCAD dwg/dxf Schematic' output in the given medium.", new { out_dir = outDir, route = OutJobHint, run });
        var wanted = fresh.Where(path => Path.GetExtension(path).Equals("." + format, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (wanted.Length == 0)
            throw new ApiException(422, "SCH_EXPORT_FORMAT_MISMATCH", "The OutJob output wrote no .dwg file; its own setting chose DXF (etch requests the default DWG only).", new { format, written = fresh, run });
        // Altium names the file after the output's source, e.g. "[Project Physical Documents].dwg"; every fresh DWG is
        // listed. Header first (AutoCAD version magic "AC10xx"), then the Altium.Dxf entity readback.
        var files = wanted.Select(path => (path, version: AcadVersion(path) ?? throw new ApiException(422, "SCH_EXPORT_NOT_DWG", "An exported .dwg file has no AutoCAD DWG header (AC10xx).", new { path, run })))
            .Select(item => (item.path, item.version, content: NativeDxfImport.ReadContent(item.path)))
            .Select(item => new { item.path, bytes = new FileInfo(item.path).Length, sha256 = Hash(item.path), acad_version = item.version, layers = item.content.Layers, model_space_entities = item.content.ModelSpaceEntities }).ToArray();
        if (files.FirstOrDefault(file => !Etch.ProviderData.BoardSweepCore.DxfHasContent(file.layers, file.model_space_entities)) is { } empty)
            throw new ApiException(422, "SCH_EXPORT_EMPTY", "An exported DWG/DXF has no model-space entity and no layer besides the default 0.", new { empty.path, empty.layers, run });
        return new
        {
            status = "exported",
            format,
            route = "outjob",
            source = new { path = source, sha256 = sourceBefore, unchanged = true },
            out_dir = outDir,
            files,
            outjob = run,
            authority = "an OutJob 'AutoCAD dwg/dxf Schematic' output run through outjob.run, source SchDoc hash unchanged, plus Altium.Dxf parser readback of every fresh file"
        };
    }

    /// <summary>The AutoCAD version magic of a DWG file ("AC1027" = AutoCAD 2013), null when the header is not DWG.</summary>
    internal static string? AcadVersion(string path)
    {
        var head = new byte[6];
        using var stream = File.OpenRead(path);
        return stream.Read(head, 0, head.Length) == head.Length && head[0] == (byte)'A' && head[1] == (byte)'C' && head.Skip(2).All(value => value is >= (byte)'0' and <= (byte)'9')
            ? Encoding.ASCII.GetString(head)
            : null;
    }

    internal readonly record struct OpenDocument(string Server, string Name, bool Modified);

    /// <summary>The documents schematic.export closes after its OutJob run: the outputer's virtual source document
    /// (server SCH, name exactly "[Project Physical Documents]") and the OutJob document (exact full path), each only
    /// when it was not open before the run and is unmodified. A modified one stays for lifecycle reconciliation, which
    /// fails closed; nothing is matched by folder.</summary>
    internal static OpenDocument[] JobOpenedToClose(IReadOnlyCollection<OpenDocument> before, IEnumerable<OpenDocument> after, string outjobPath)
    {
        static bool Same(OpenDocument left, OpenDocument right) =>
            left.Server.Equals(right.Server, StringComparison.OrdinalIgnoreCase)
            && left.Name.Equals(right.Name, Path.IsPathFullyQualified(left.Name) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        return after.Where(document => !document.Modified && !before.Any(previous => Same(previous, document))
                && ((document.Server.Equals(VirtualSourceServer, StringComparison.OrdinalIgnoreCase) && document.Name.Equals(VirtualSourceName, StringComparison.Ordinal))
                    || document.Name.Equals(outjobPath, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    /// <summary>Every named document open in any server module (server, name or normalised full path, modified flag).</summary>
    private static List<(OpenDocument State, IServerDocument Document)> OpenDocuments(IClient client)
    {
        var result = new List<(OpenDocument, IServerDocument)>();
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            var server = module.GetModuleName() ?? "";
            for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
                if (module.GetDocuments(documentIndex) is { } document && document.GetFileName() is { Length: > 0 } name)
                    result.Add((new(server, Path.IsPathFullyQualified(name) ? Path.GetFullPath(name) : name, document.GetModified()), document));
        }
        return result;
    }

    private static void CloseJobOpenedDocuments(IClient client, OpenDocument[] before, string outjobPath)
    {
        var after = OpenDocuments(client);
        foreach (var state in JobOpenedToClose(before, after.Select(item => item.State).ToArray(), outjobPath))
            IClientHelper.CloseDocument(client, after.First(item => item.State == state).Document);
    }

    /// <summary>Full paths of every file-backed document open in any server module.</summary>
    private static HashSet<string> OpenDocumentPaths(IClient client)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
                if (module.GetDocuments(documentIndex)?.GetFileName() is { } name && Path.IsPathFullyQualified(name) && File.Exists(name))
                    paths.Add(Path.GetFullPath(name));
        }
        return paths;
    }

    private static bool IsUnder(string path, string folder) =>
        Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static (string Path, string Sha256, long WriteTicks)[] DxfFiles(string directory) => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Where(Etch.ProviderData.BoardSweepCore.IsDxfOutput)
            .Select(path => (path, Hash(path), File.GetLastWriteTimeUtc(path).Ticks)).ToArray()
        : [];

    private static string Required(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
