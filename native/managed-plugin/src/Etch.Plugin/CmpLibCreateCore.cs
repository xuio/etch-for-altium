using System.Security.Cryptography;
using System.Text.Json;
using System.IO;

namespace Etch.Plugin;

/// <summary>One requested component definition: id plus flat string parameters (name -> value).</summary>
internal sealed record CmpLibComponentSpec(string Id, IReadOnlyDictionary<string, string> Parameters);

/// <summary>
/// Altium-free core of library.cmplib.create.apply (compiled by the Worker and by PluginCoreTests): request validation and
/// the publish protocol. Nothing existed before, so the only rollback is deleting this call's own temp file:
/// target exists -> 409 OUTPUT_EXISTS (no write); save to a unique temp .CmpLib next to the target -> false/throw =
/// LIBRARY_CMPLIB_SAVE_FAILED; reload the temp file on a fresh set -> null = LIBRARY_CMPLIB_LOAD_FAILED; compare
/// with the request -> LIBRARY_CMPLIB_READBACK_MISMATCH; then an atomic move without overwrite. Every failure
/// deletes the temp file and leaves the target (and every other file) untouched.
/// </summary>
internal static class CmpLibCreateCore
{
    internal const int MaxComponents = 100;
    internal const int MaxParameters = 200;
    private const string Code = "LIBRARY_CMPLIB_FILE_REQUIRED";

    internal static string ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".CmpLib", StringComparison.OrdinalIgnoreCase)
            || name.Length <= ".CmpLib".Length || name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
            || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Trim() != name || name.StartsWith('.'))
            throw new ApiException(400, Code, "name must be a plain file name ending in .CmpLib (no folders): " + name);
        return name;
    }

    internal static void RequireIfAbsent(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("if_absent", out var value)) return;
        if (value.ValueKind != JsonValueKind.True)
            throw new ApiException(400, Code, "if_absent must be true (v1 never replaces an existing file)");
    }

    internal static IReadOnlyList<CmpLibComponentSpec> ParseComponents(JsonElement parameters)
    {
        var specs = new List<CmpLibComponentSpec>();
        if (!parameters.TryGetProperty("components", out var list)) return specs;
        if (list.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, Code, "components must be an array of {id, parameters}");
        if (list.GetArrayLength() > MaxComponents)
            throw new ApiException(400, Code, $"components is capped at {MaxComponents}");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, Code, "each component must be an object {id, parameters}");
            JsonFields.Only(item, "library.cmplib.create.apply components[]", "id", "parameters");
            var id = item.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.String
                ? (idValue.GetString() ?? "").Trim() : "";
            if (id.Length == 0)
                throw new ApiException(400, Code, "each component needs a non-empty string id");
            if (!ids.Add(id))
                throw new ApiException(400, Code, "duplicate component id: " + id);
            var parameterMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (item.TryGetProperty("parameters", out var ps))
            {
                if (ps.ValueKind != JsonValueKind.Object)
                    throw new ApiException(400, Code, "parameters must be an object of string values: " + id);
                foreach (var p in ps.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String || p.Name.Trim().Length == 0)
                        throw new ApiException(400, Code, $"parameter values must be strings with a non-empty name: {id}.{p.Name}");
                    if (parameterMap.Count >= MaxParameters)
                        throw new ApiException(400, Code, $"parameters are capped at {MaxParameters} per component: {id}");
                    if (!parameterMap.TryAdd(p.Name.Trim(), p.Value.GetString() ?? ""))
                        throw new ApiException(400, Code, $"duplicate parameter name: {id}.{p.Name}");
                }
            }
            specs.Add(new CmpLibComponentSpec(id, parameterMap));
        }
        return specs;
    }

    /// <summary>
    /// Compare the readback with the request. Every requested component and parameter must come back with an equal
    /// value; extra parameters are tolerated only when empty (a set-wide required parameter can show up on every
    /// definition). Returns null when equal, else the first difference.
    /// </summary>
    internal static string? Difference(IReadOnlyList<CmpLibComponentSpec> requested, IReadOnlyList<CmpLibComponentSpec> actual)
    {
        if (actual.Count != requested.Count)
            return $"component count {actual.Count} != requested {requested.Count}";
        var byId = new Dictionary<string, CmpLibComponentSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in actual)
            if (!byId.TryAdd(a.Id, a)) return "duplicate component id in readback: " + a.Id;
        foreach (var r in requested)
        {
            if (!byId.TryGetValue(r.Id, out var a)) return "component missing in readback: " + r.Id;
            foreach (var p in r.Parameters)
            {
                if (!a.Parameters.TryGetValue(p.Key, out var value)) return $"parameter missing in readback: {r.Id}.{p.Key}";
                if (!string.Equals(value, p.Value, StringComparison.Ordinal)) return $"parameter value differs in readback: {r.Id}.{p.Key}";
            }
            foreach (var extra in a.Parameters)
                if (!r.Parameters.ContainsKey(extra.Key) && extra.Value.Length > 0)
                    return $"unexpected parameter in readback: {r.Id}.{extra.Key}";
        }
        return null;
    }

    /// <summary>Temp file next to the target, unique per call, a plain name (no extra dots) ending in .CmpLib so the
    /// SDK sees the format.</summary>
    internal static string TempPath(string target) =>
        Path.Combine(Path.GetDirectoryName(target)!, "etchtmp" + Guid.NewGuid().ToString("N")[..12] + ".CmpLib");

    /// <summary>CMPLIB-CODEONLY (main 06:40): why library.cmplib.create.apply refuses before any native save.</summary>
    internal const string SaveUnavailableReason = "no CmpLib save route without the Workspace connection: the CmpLib editor "
        + "path opens the Workspace Connection window and the SDK set/document saves fail; nothing was written. "
        + "details.plan is the validated request; create the library in Altium by hand";

    /// <summary>The validated request that library.cmplib.create.apply refuses to save (LIBRARY_CMPLIB_SAVE_UNAVAILABLE
    /// details): target path, whether it or out_dir exists, and each component id with its parameter count. Reads the
    /// file system only (no write, no SDK).</summary>
    internal static object SavePlan(string outDir, string name, IReadOnlyList<CmpLibComponentSpec> requested)
    {
        var target = Path.Combine(outDir, ValidateName(name));
        return new
        {
            reason = "workspace_connection_required",
            plan = new
            {
                out_dir = outDir,
                out_dir_exists = Directory.Exists(outDir),
                name = Path.GetFileName(target),
                target,
                target_exists = File.Exists(target) || Directory.Exists(target),
                components = requested.Select(spec => new { id = spec.Id, parameters = spec.Parameters.Count }).ToArray(),
            },
        };
    }

    internal static object Publish(string outDir, string name, IReadOnlyList<CmpLibComponentSpec> requested,
        Func<string, bool> save, Func<string, IReadOnlyList<CmpLibComponentSpec>?> readBack) =>
        Publish(outDir, name, requested, (temp, _) => save(temp), readBack);

    /// <summary>CMPLIB-SAVE4: the save callback enters a named stage before each native step; a failed save reports
    /// that stage in LIBRARY_CMPLIB_SAVE_FAILED details.stage and in the message.</summary>
    internal static object Publish(string outDir, string name, IReadOnlyList<CmpLibComponentSpec> requested,
        Func<string, CmpLibSaveStage, bool> save, Func<string, IReadOnlyList<CmpLibComponentSpec>?> readBack)
    {
        if (!Directory.Exists(outDir))
            throw new ApiException(404, Code, "out_dir does not exist: " + outDir);
        var target = Path.Combine(outDir, ValidateName(name));
        if (File.Exists(target) || Directory.Exists(target))
            throw new ApiException(409, "OUTPUT_EXISTS", "Refusing to overwrite existing CmpLib: " + target);
        var temp = TempPath(target);
        var published = false;
        try
        {
            bool saved;
            var stage = new CmpLibSaveStage();
            try { saved = save(temp, stage); }
            catch (ApiException error) when (error.Code == "LIBRARY_CMPLIB_SAVE_FAILED" && error.Details is null)
            {
                throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", target + ": stage " + stage.Name + ": " + error.Message, new { stage = stage.Name, set_source = stage.SetSource });
            }
            catch (Exception error) when (error is not ApiException)
            {
                throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", target + ": stage " + stage.Name + ": " + error.Message, new { stage = stage.Name, set_source = stage.SetSource });
            }
            if (!saved)
                throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", target + ": stage " + stage.Name + ": the native save returned false", new { stage = stage.Name, set_source = stage.SetSource });
            if (!File.Exists(temp))
                throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_NO_FILE", target + ": the native save returned true but wrote no file at " + temp);
            var actual = readBack(temp)
                ?? throw new ApiException(422, "LIBRARY_CMPLIB_LOAD_FAILED", "the saved library did not load back: " + target);
            var difference = Difference(requested, actual);
            if (difference is not null)
                throw new ApiException(500, "LIBRARY_CMPLIB_READBACK_MISMATCH", difference);
            try { File.Move(temp, target, overwrite: false); }
            catch (IOException) when (File.Exists(target))
            {
                throw new ApiException(409, "OUTPUT_EXISTS", "Refusing to overwrite existing CmpLib: " + target);
            }
            published = true;
        }
        finally
        {
            if (!published)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { /* reported by the next call's listing */ }
            }
        }
        string sha256;
        long bytes;
        using (var stream = File.OpenRead(target))
        {
            bytes = stream.Length;
            sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        return new
        {
            status = "created", path = target, sha256, bytes, components = requested.Count,
            parameters = requested.Sum(spec => spec.Parameters.Count), readback = true, if_absent = true,
            route = "cmplib_client_document",
            authority = "AD26 IClient.OpenNewDocument(CmpLib, temp) + IComponentLibraryManager.GetComponentLibraryByFileName + SetComponentSet when the document has no set + IServerDocument.DoSafeChangeFileNameAndSave(temp), document closed; reloaded with LoadFromFile on a fresh set and compared before an atomic move (no overwrite)"
        };
    }
}

/// <summary>The native step of the CmpLib save path that is running (CMPLIB-SAVE4); "none" before the first step.</summary>
internal sealed class CmpLibSaveStage
{
    internal string Name { get; private set; } = "none";

    internal void Enter(string name) => Name = name;

    /// <summary>CMPLIB-SAVE5: "document" when the library document supplied its own component set, "created" when a new
    /// set was attached; "unknown" before the set step ran.</summary>
    internal string SetSource { get; set; } = "unknown";
}
