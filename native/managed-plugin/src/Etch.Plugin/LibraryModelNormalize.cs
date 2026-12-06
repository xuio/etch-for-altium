using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static partial class LibraryModelActions
{
    /// <summary>Most Altium import/export rounds before a STEP must reach its fixed point.</summary>
    private const int NormalizeMaxRounds = 3;

    /// <summary>
    /// library.model.normalize: let Altium import a STEP into a detached component body and write it back out
    /// (ModelFactory_FromFilename + SetModel + SaveModelToFile, the same writer the library export uses), repeated
    /// until the StepSemanticIdentity stops changing. Returns Altium's file under its identity in output_directory.
    /// A vendor STEP and Altium's re-export of it differ, so a desired bundle that names the vendor identity never
    /// converges on its first apply; apply prep swaps in this file instead. No document is opened or changed.
    /// </summary>
    internal static object Normalize(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.model.normalize params", "path", "output_directory");
        JsonFields.Require(parameters, "path", "output_directory");
        var config = ServerConfig.Load();
        var source = config.RequireAllowedPath(Required(parameters, "path"));
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (extension is not (".step" or ".stp"))
            throw new ApiException(400, "MODEL_STEP_REQUIRED", source);
        if (!File.Exists(source))
            throw new ApiException(404, "MODEL_NOT_FOUND", source);
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        Directory.CreateDirectory(output);
        var cacheRoot = Path.Combine(output, ".provider-cache");
        var sourceRaw = Hash(source);
        var sourceSemantic = StepSemanticIdentity.HashFileCached(source, cacheRoot, sourceRaw);
        // Same source bytes -> same Altium file: a JSON note per source hash skips the OCC round trip next time.
        var note = Path.Combine(cacheRoot, "normalize-" + sourceRaw + ".json");
        if (File.Exists(note) && JsonNode.Parse(File.ReadAllText(note)) is JsonObject cached
            && cached["semantic_sha256"]?.GetValue<string>() is { Length: 64 } cachedSemantic
            && Path.Combine(output, cachedSemantic + ".step") is var cachedPath && File.Exists(cachedPath)
            && Hash(cachedPath) == cached["sha256"]?.GetValue<string>())
            return Result(source, sourceRaw, sourceSemantic, cachedPath, cached["sha256"]!.GetValue<string>(), cachedSemantic, cached["rounds"]?.GetValue<int>() ?? 0, true);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var scratch = Path.Combine(output, ".normalize-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(scratch);
        try
        {
            var current = source;
            var currentSemantic = sourceSemantic;
            var identities = new List<string> { sourceSemantic };
            for (var round = 1; round <= NormalizeMaxRounds; round++)
            {
                var body = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"), AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_ComponentBody
                    ?? throw new ApiException(422, "MODEL_NORMALIZE_BODY_FACTORY_FAILED", source);
                var model = PCB.IPCB_ComponentBodyHelper.ModelFactory_FromFilename(body, current, false) ?? throw new ApiException(422, "STEP_MODEL_LOAD_FAILED", current);
                PCB.IPCB_ComponentBodyHelper.SetModel(body, model);
                var exported = Path.Combine(scratch, "round-" + round + ".step");
                if (!body.SaveModelToFile(exported) || !File.Exists(exported) || new FileInfo(exported).Length < 64)
                    throw new ApiException(422, "MODEL_NORMALIZE_EXPORT_FAILED", source, new { round });
                var semantic = StepSemanticIdentity.HashFile(exported);
                identities.Add(semantic);
                var stable = semantic == currentSemantic;
                current = exported;
                currentSemantic = semantic;
                if (stable)
                    break;
                if (round == NormalizeMaxRounds)
                    throw new ApiException(422, "MODEL_NORMALIZE_NOT_STABLE", "Altium's STEP re-export did not reach a fixed point.", new { source, identities });
            }
            var final = Path.Combine(output, currentSemantic + ".step");
            File.Copy(current, final, true);
            var finalRaw = Hash(final);
            File.WriteAllText(note, JsonSerializer.Serialize(new { semantic_sha256 = currentSemantic, sha256 = finalRaw, rounds = identities.Count - 1 }, JsonOptions.Default));
            return Result(source, sourceRaw, sourceSemantic, final, finalRaw, currentSemantic, identities.Count - 1, false);
        }
        finally
        {
            try { Directory.Delete(scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static object Result(string source, string sourceRaw, string sourceSemantic, string path, string raw, string semantic, int rounds, bool cacheHit) => new
    {
        schema = "org.etch.model-normalize",
        version = "1.0.0",
        source_path = source,
        source_sha256 = sourceRaw,
        source_semantic_sha256 = sourceSemantic,
        normalized_path = path,
        normalized_sha256 = raw,
        semantic_sha256 = semantic,
        changed = !string.Equals(semantic, sourceSemantic, StringComparison.OrdinalIgnoreCase),
        rounds,
        cache_hit = cacheHit,
        authority = "detached IPCB_ComponentBody: ModelFactory_FromFilename + SetModel + SaveModelToFile until StepSemanticIdentity is stable; no document opened"
    };
}
