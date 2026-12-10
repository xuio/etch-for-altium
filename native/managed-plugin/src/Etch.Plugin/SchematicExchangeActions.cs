using System.Security.Cryptography;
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
    internal static readonly string[] Formats = ["dwg", "dxf"];

    private const string OutJobHint = "outjob.outputs.apply outputs [{kind: \"mcad\", type: \"schematic-dxf\"}] adds the 'AutoCAD dwg/dxf Schematic' output to a project OutJob; then pass project_path, outjob_path and output_medium";

    public static object Export(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.export params", "format", "path", "project_path", "outjob_path", "out_dir", "output_medium", "variant_name");
        var format = (JsonFields.String(parameters, "format") ?? throw new ApiException(400, "FIELD_REQUIRED", "format")).Trim().ToLowerInvariant();
        if (!Formats.Contains(format))
            throw new ApiException(400, "SCH_EXPORT_FORMAT_UNSUPPORTED", format, new { supported = Formats });
        var config = ServerConfig.Load();
        var source = config.RequireAllowedPath(Required(parameters, "path"));
        if (!source.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SCH_EXPORT_PATH_NOT_SCHDOC", "path must be a .SchDoc", new { path = source });
        if (!parameters.TryGetProperty("project_path", out _) || !parameters.TryGetProperty("outjob_path", out _))
            throw new ApiException(409, "SCH_EXPORT_NEEDS_OUTJOB", "Schematic DWG/DXF has no headless export command (SchDwgUtility export is the interactive File > Export dialog); it runs through a project OutJob.", new { route = OutJobHint });
        var outDir = config.RequireAllowedPath(Required(parameters, "out_dir"));
        var request = new Dictionary<string, object?> { { "project_path", Required(parameters, "project_path") }, { "path", Required(parameters, "outjob_path") }, { "output_directory", outDir }, { "output_kind", "folder" }, { "output_medium", Required(parameters, "output_medium") }, { "overwrite_existing", true } };
        if (JsonFields.String(parameters, "variant_name") is { } variant)
            request["variant_name"] = variant;
        var sourceBefore = Hash(source);
        var before = DxfFiles(outDir).ToDictionary(file => file.Path, file => (file.Sha256, file.WriteTicks), StringComparer.OrdinalIgnoreCase);
        var run = OutJobActions.Run(client, JsonSerializer.SerializeToElement(request, JsonOptions.Default));
        var sourceAfter = Hash(source);
        if (sourceAfter != sourceBefore)
            throw new ApiException(500, "SCH_EXPORT_MUTATED_FILE", "The source SchDoc changed during the export.", new { path = source, sha256_before = sourceBefore, sha256_after = sourceAfter });
        var fresh = Etch.ProviderData.BoardSweepCore.FreshDxfFiles(before, DxfFiles(outDir));
        if (fresh.Length == 0)
            throw new ApiException(422, "SCH_EXPORT_MISSING", "The OutJob ran but wrote no fresh .dwg/.dxf file; check that it holds an 'AutoCAD dwg/dxf Schematic' output in the given medium.", new { out_dir = outDir, route = OutJobHint, run });
        var wanted = fresh.Where(path => Path.GetExtension(path).Equals("." + format, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (wanted.Length == 0)
            throw new ApiException(422, "SCH_EXPORT_FORMAT_MISMATCH", "The OutJob output wrote no file of the requested format; the output's own setting chooses DWG or DXF.", new { format, written = fresh, run });
        var files = wanted.Select(path => (path, content: NativeDxfImport.ReadContent(path))).Select(item => new { item.path, bytes = new FileInfo(item.path).Length, sha256 = Hash(item.path), layers = item.content.Layers, model_space_entities = item.content.ModelSpaceEntities }).ToArray();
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
