using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

internal static class VisualInspectionActions
{
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "visual.inspect params", "path", "output_directory", "manifest_path", "semantic_artifact_path", "width", "height", "force", "views", "layers", "components", "symbols", "selected_unique_ids", "resource_type", "resource_id", "resource_sha256", "target_label");
        JsonFields.Require(parameters, "path", "output_directory", "manifest_path", "semantic_artifact_path");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        var manifest = config.RequireAllowedPath(Required(parameters, "manifest_path"));
        var semantic = config.RequireAllowedPath(Required(parameters, "semantic_artifact_path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
        Directory.CreateDirectory(Path.GetDirectoryName(semantic)!);
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var library = extension is ".pcblib" or ".schlib";
        var document = extension is ".pcbdoc" or ".schdoc";
        if (!library && !document)
            throw new ApiException(409, "VISUAL_KIND_UNSUPPORTED", "visual.inspect supports PcbLib, SchLib, PcbDoc and SchDoc.");
        var renderFields = new Dictionary<string, object?> { { "path", path }, { "output_directory", output } };
        Copy(parameters, renderFields, "width", "height", "force", "views", "layers", "components", "symbols", "selected_unique_ids", "resource_type", "resource_id", "resource_sha256");
        var renderParams = JsonSerializer.SerializeToElement(renderFields, JsonOptions.Default);
        AutomationModule.ReportActivity("visual.render", "Capturing native Altium editor views");
        var render = library ? RenderActions.RenderLibrary(client, renderParams) : RenderActions.RenderDocument(client, renderParams);
        AutomationModule.ReportActivity("visual.semantic", "Extracting typed native state");
        object semanticResult;
        if (extension == ".pcblib" || extension == ".schlib")
        {
            var names = JsonFields.Strings(parameters, "components");
            if (names.Length == 0 && parameters.TryGetProperty("symbols", out var symbolValues) && symbolValues.ValueKind == JsonValueKind.Array)
                names = symbolValues.EnumerateArray().Select(value => Required(value, "name")).ToArray();
            var inspect = new Dictionary<string, object?> { { "path", path }, { "include_primitives", names.Length == 1 }, { "page_limit", 5000 }, { "artifact_path", semantic } };
            if (names.Length == 1)
                inspect["component"] = names[0];
            semanticResult = LibraryActions.Inspect(client, JsonSerializer.SerializeToElement(inspect, JsonOptions.Default));
        }
        else if (extension == ".schdoc")
            semanticResult = SchematicActions.Inspect(client, JsonSerializer.SerializeToElement(new
            {
                path,
                include_primitives = true,
                page_limit = 5000,
                artifact_path = semantic
            }, JsonOptions.Default));
        else
            semanticResult = PcbActions.Inspect(client, JsonSerializer.SerializeToElement(new
            {
                path,
                artifact_path = semantic
            }, JsonOptions.Default));
        var sourceHash = Hash(path);
        var target = JsonFields.String(parameters, "target_label") ?? Path.GetFileName(path);
        var payload = new
        {
            schema = "org.etch.altium-visual-inspection",
            version = "1.0.0",
            generated_utc = DateTimeOffset.UtcNow,
            source = new
            {
                path,
                sha256 = sourceHash,
                kind = extension[1..]
            },
            target_label = target,
            review_status = "unreviewed",
            render,
            semantic = semanticResult,
            authority = "native Altium editor canvas plus typed AD26 state; derived lint and crops must retain this manifest hash"
        };
        WriteAtomic(manifest, payload);
        var receipt = Receipt(manifest);
        AutomationModule.ReportActivity("visual.complete", "Native visual-inspection bundle ready");
        return new
        {
            status = "succeeded",
            source_path = path,
            source_sha256 = sourceHash,
            manifest = receipt,
            semantic = semanticResult,
            render,
            next = "download hash-bound artifacts, run deterministic lint, then record an LLM review receipt"
        };
    }

    private static void Copy(JsonElement source, Dictionary<string, object?> target, params string[] names)
    {
        foreach (var name in names)
            if (source.TryGetProperty(name, out var value))
                target[name] = value.Clone();
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static void WriteAtomic(string path, object value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions.Indented));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static object Receipt(string path)
    {
        var info = new FileInfo(path);
        return new
        {
            path,
            bytes = info.Length,
            sha256 = Hash(path),
            media_type = "application/json"
        };
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
