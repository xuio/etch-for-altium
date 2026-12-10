using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using ComponentLib; // Altium.SDK.Interfaces: the type GlobalVars.CmplibManager returns

namespace Etch.Plugin;

/// <summary>
/// library.cmplib.inspect: read-only view of a local component library (.CmpLib) through the public SDK.
/// Route: ComponentLib.GlobalVars.CmplibManager (Altium.SDK) -> IComponentLibraryManager.CreateComponentSet()
/// -> IComponentSet.LoadFromFile(path) on a detached set (no document, no editor, no UI), released again with
/// DestroyAbstractObject. Reads groups, component definitions, parameters, model choices/links, required
/// parameters/models and local part-choice data. No setter, no save; the file is hashed before and after
/// (LIBRARY_CMPLIB_MUTATED_FILE on change). Workspace/vault paths are refused (sign-in rule); vault GUIDs
/// stored in the file are reported raw and never resolved.
/// </summary>
internal static class CmpLibActions
{
    private const int DefaultMaxComponents = 500;

    internal static object Inspect(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.cmplib.inspect params", "path", "if_hash", "max_components");
        var raw = RequiredString(parameters, "path");
        if (raw.Contains("://", StringComparison.Ordinal) || raw.StartsWith("a365:", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "LIBRARY_CMPLIB_VAULT_REFUSED", "Workspace/vault component libraries need a sign-in; only local .CmpLib files are read");
        if (!raw.EndsWith(".CmpLib", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "LIBRARY_CMPLIB_FILE_REQUIRED", raw);
        var path = ServerConfig.Load().RequireAllowedPath(raw);
        if (!File.Exists(path))
            throw new ApiException(404, "LIBRARY_CMPLIB_FILE_REQUIRED", path);
        var maxComponents = DefaultMaxComponents;
        if (parameters.TryGetProperty("max_components", out var mc))
        {
            if (mc.ValueKind != JsonValueKind.Number || !mc.TryGetInt32(out maxComponents) || maxComponents < 1 || maxComponents > 10000)
                throw new ApiException(400, "LIBRARY_CMPLIB_FILE_REQUIRED", "max_components must be an integer 1..10000");
        }
        var before = Hash(path);
        if (parameters.TryGetProperty("if_hash", out var ih))
        {
            var expected = ih.ValueKind == JsonValueKind.String ? ih.GetString() ?? "" : "";
            if (!string.Equals(expected.Trim(), before, StringComparison.Ordinal))
                throw new ApiException(409, "LIBRARY_CMPLIB_HASH_MISMATCH", "if_hash must be the lower-case sha256 of the file; actual " + before);
        }
        var manager = ComponentLib.GlobalVars.CmplibManager
            ?? throw new ApiException(422, "LIBRARY_CMPLIB_NOT_AVAILABLE", "the component library manager is not loaded in this Altium instance");
        IComponentSet? set = null;
        object result;
        try
        {
            set = manager.CreateComponentSet()
                ?? throw new ApiException(422, "LIBRARY_CMPLIB_NOT_AVAILABLE", "CreateComponentSet returned no set");
            bool loaded;
            try
            {
                loaded = set.LoadFromFile(path);
            }
            catch (Exception error) when (error is not ApiException)
            {
                throw new ApiException(422, "LIBRARY_CMPLIB_LOAD_FAILED", path + ": " + error.Message);
            }
            if (!loaded)
                throw new ApiException(422, "LIBRARY_CMPLIB_LOAD_FAILED", path);
            result = Read(set, maxComponents);
        }
        finally
        {
            if (set is not null)
            {
                try { manager.DestroyAbstractObject(set); } catch (Exception) { /* detached set; release is best effort */ }
            }
        }
        var after = Hash(path);
        if (after != before)
            throw new ApiException(500, "LIBRARY_CMPLIB_MUTATED_FILE", path);
        return new { status = "inspected", path, sha256 = before, sha256_after = after, route = "cmplib_manager_detached_set", library = result,
            authority = "AD26 ComponentLib.IComponentSet.LoadFromFile (Altium.SDK.Interfaces) on a detached set (no document, no setter, no save); SHA-256 equal before/after" };
    }

    private static object Read(IComponentSet set, int maxComponents)
    {
        var components = new List<object>();
        var groups = new List<object>();
        var total = 0;
        void Walk(IAbstractGroup group, int depth)
        {
            var defs = group.ComponentDefinitions();
            var count = defs?.Count() ?? 0;
            groups.Add(new { path = Safe(group.GetPath), depth, components = count });
            for (var i = 0; i < count; i++)
            {
                total++;
                if (components.Count < maxComponents)
                    components.Add(Component(defs!.Get(i), Safe(group.GetPath)));
            }
            var children = group.Groups();
            var n = children?.Count() ?? 0;
            for (var i = 0; i < n && depth < 64; i++)
                Walk(children!.Get(i), depth + 1);
        }
        var top = set.TopGroup();
        if (top is not null)
            Walk(top, 0);
        var modelLinks = new List<object>();
        var links = set.ModelLinks();
        for (var i = 0; i < (links?.Count() ?? 0); i++)
            modelLinks.Add(Link(links!.Get(i)));
        var requiredParameters = new List<object>();
        var rp = set.RequiredParameters();
        for (var i = 0; i < (rp?.Count() ?? 0); i++)
        {
            var r = rp!.Get(i);
            requiredParameters.Add(new { name = r.GetParameterName(), type = r.GetParameterType(), unit = r.GetParameterUnit(),
                required = r.GetIsRequired(), read_only = r.GetIsReadOnly(), visible = r.GetVisible(), default_value = r.GetDefaultValue() });
        }
        var requiredModels = new List<object>();
        var rm = set.RequiredModels();
        for (var i = 0; i < (rm?.Count() ?? 0); i++)
        {
            var r = rm!.Get(i);
            requiredModels.Add(new { id = r.GetID(), kind = r.GetModelKind(), required = r.GetIsRequired(), system = r.GetIsSystemModel() });
        }
        return new
        {
            vault_guid = Safe(set.GetVaultGUID),
            folder_guid = Safe(set.GetFolderGUID),
            group_count = groups.Count,
            component_count = total,
            components_truncated = total > components.Count,
            groups,
            components,
            model_links = modelLinks,
            required_parameters = requiredParameters,
            required_models = requiredModels
        };
    }

    private static object Component(IComponentDefinition def, string groupPath)
    {
        var parameters = new List<object>();
        var plist = def.Parameters();
        for (var i = 0; i < (plist?.Count() ?? 0); i++)
        {
            var p = plist!.Get(i);
            parameters.Add(new { name = Safe(p.GetName), value = Safe(p.GetValue) });
        }
        var models = new List<object>();
        var choices = def.ModelChoices();
        for (var i = 0; i < (choices?.Count() ?? 0); i++)
        {
            var c = choices!.Get(i);
            var link = c.GetModelLink();
            models.Add(new { required_model = c.GetRequiredModel()?.GetID(), link = link is null ? null : Link(link) });
        }
        var partChoices = new List<object>();
        var pcs = def.GetPartChoiceDatas();
        for (var i = 0; i < (pcs?.Count() ?? 0); i++)
        {
            var pc = pcs!.Get(i);
            partChoices.Add(new { mpn = pc.GetMPN(), manufacturer = pc.GetManufacturerName(), rank = pc.GetRank(),
                description = pc.GetDescription(), part_source = pc.GetPartSourceName() });
        }
        return new
        {
            id = Safe(def.GetID),
            group = groupPath,
            item_hrid = Safe(def.GetItemHRID),
            revision_id = Safe(def.GetRevisionId),
            parameters,
            models,
            part_choices = partChoices
        };
    }

    private static object Link(IModelLink link) => new
    {
        name = Safe(link.GetModelName),
        kind = Safe(link.GetModelKind),
        alt_path = Safe(link.GetAltPath),
        vault_guid = Safe(link.GetVaultGUID),
        item_guid = Safe(link.GetItemGUID),
        revision_guid = Safe(link.GetRevisionGUID)
    };

    private static string Safe(Func<string> read)
    {
        try { return read() ?? ""; }
        catch (Exception) { return ""; }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string RequiredString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
            ? item.GetString()!
            : throw new ApiException(400, "LIBRARY_CMPLIB_FILE_REQUIRED", name + " is required");
}
