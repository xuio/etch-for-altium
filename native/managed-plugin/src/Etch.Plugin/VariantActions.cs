using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class VariantActions
{
    internal static object Apply(JsonElement parameters)
    {
        JsonFields.Only(parameters, "variant.apply params", "project_path", "expected_sha256", "variants", "allow_replace");
        var project = WorkspaceActions.ResolveProject(parameters);
        var path = project.DM_ProjectFullPath();
        // Legacy seed-only writer, superseded by the approval-bound design.variant.plan/apply. It is canary-required (the
        // dispatcher refuses it unless server.json opts in), and even then it only writes seed projects in a work root's
        // canaries folder: it has no approval, so it never touches a daily, release or other design project.
        if (!EtchPaths.HasRootSegment(System.IO.Path.GetFullPath(path), "canaries"))
            throw new ApiException(403, "VARIANT_APPLY_CANARY_ONLY", "variant.apply writes only seed projects under <work root>\\canaries; use design.variant.plan and design.variant.apply (approval-bound) for any other project.", path);
        var expected = RequiredString(parameters, "expected_sha256");
        var input = Hash(path);
        if (!FileSha256.Matches(expected, input))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual = input
            });
        if (!parameters.TryGetProperty("variants", out var values) || values.ValueKind != JsonValueKind.Array || values.GetArrayLength() == 0)
            throw new ApiException(400, "VARIANTS_REQUIRED", "variants must be non-empty.");
        var specs = values.EnumerateArray().ToArray();
        var names = specs.Select(value => RequiredString(value, "name")).ToArray();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ApiException(400, "DUPLICATE_VARIANT_NAME", "");
        foreach (var spec in specs)
            Validate(spec);
        var before = Snapshot(project);
        var backup = Backup(path);
        var replace = JsonFields.Bool(parameters, "allow_replace", false);
        try
        {
            foreach (var spec in specs)
            {
                var name = RequiredString(spec, "name");
                var variant = Find(project, name);
                if (variant is not null && !replace)
                    throw new ApiException(409, "VARIANT_EXISTS", name);
                if (variant is null)
                {
                    variant = IProjectHelper.DM_AddProjectVariant(project) ?? throw new ApiException(422, "VARIANT_CREATE_FAILED", name);
                    variant.DM_SetName("Variant");
                }
                variant.DM_SetDescription(name);
                if (replace)
                    while (variant.DM_VariationCount() > 0)
                        variant.DM_RemoveComponentVariation(variant.DM_VariationCount() - 1);
                foreach (var variation in spec.GetProperty("component_variations").EnumerateArray())
                    ApplyVariation(variant, variation);
            }
            Save(project);
            var readback = Snapshot(project);
            Verify(specs, readback);
            return new
            {
                status = "applied",
                project = path,
                backup,
                input_sha256 = input,
                output_sha256 = Hash(path),
                variants = readback,
                authority = "AD26 typed IProjectVariant/IComponentVariation/IParameterVariation with project safe-save and exact native readback"
            };
        }
        catch (Exception error)
        {
            try
            {
                Restore(project, before);
                Save(project);
                if (Hash(path) != input)
                {
                    File.Copy(backup, path, true);
                    throw new IOException("native restore hash mismatch; file backup restored");
                }
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Variant apply and native rollback failed.", new { error = error.Message, rollback = rollback.Message, backup }); }
            throw new ApiException(422, "VARIANT_APPLY_ROLLED_BACK", "Variant apply failed; original native model restored.", new
            {
                error = error.Message,
                code = (error as ApiException)?.Code
            });
        }
    }

    private static void ApplyVariation(IProjectVariant variant, JsonElement spec)
    {
        var designator = RequiredString(spec, "designator");
        var value = IProjectVariantHelper.DM_FindComponentVariationByDesignator(variant, designator) ?? IProjectVariantHelper.DM_AddComponentVariation(variant) ?? throw new ApiException(422, "COMPONENT_VARIATION_CREATE_FAILED", designator);
        value.DM_SetPhysicalDesignator(designator);
        value.DM_SetUniqueId(JsonFields.String(spec, "unique_id") ?? designator);
        var kind = RequiredString(spec, "kind").ToLowerInvariant() switch
        {
            "fitted" => AltiumEnum.Value<TVariationKind>("eVariation_None"),
            "not-fitted" => AltiumEnum.Value<TVariationKind>("eVariation_NotFitted"),
            "alternate" => AltiumEnum.Value<TVariationKind>("eVariation_Alternate"),
            _ => throw new ApiException(400, "VARIATION_KIND_INVALID", designator)
        };
        IComponentVariationHelper.DM_SetVariationKind(value, kind);
        value.DM_SetAlternatePart(JsonFields.String(spec, "alternate_part") ?? "");
        while (value.DM_VariationCount() > 0)
            value.DM_RemoveParameterVariation(value.DM_VariationCount() - 1);
        foreach (var parameter in spec.GetProperty("parameters").EnumerateObject())
        {
            var p = IComponentVariationHelper.DM_AddParameterVariation(value) ?? throw new ApiException(422, "PARAMETER_VARIATION_CREATE_FAILED", parameter.Name);
            p.DM_SetParameterName(parameter.Name);
            p.DM_SetVariedValue(parameter.Value.GetString()!);
        }
    }

    private static object[] Snapshot(IProject project)
    {
        var result = new List<object>();
        for (var index = 0; index < project.DM_ProjectVariantCount(); index++)
        {
            var variant = IProjectHelper.DM_ProjectVariants(project, index)!;
            var variations = new List<object>();
            for (var v = 0; v < variant.DM_VariationCount(); v++)
            {
                var value = IProjectVariantHelper.DM_Variations(variant, v)!;
                var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal);
                for (var p = 0; p < value.DM_VariationCount(); p++)
                {
                    var item = IComponentVariationHelper.DM_Variations(value, p)!;
                    parameters[item.DM_ParameterName()] = item.DM_VariedValue();
                }
                variations.Add(new
                {
                    designator = value.DM_PhysicalDesignator(),
                    unique_id = value.DM_UniqueId(),
                    kind = Kind(IComponentVariationHelper.DM_VariationKind(value)),
                    alternate_part = value.DM_AlternatePart() ?? "",
                    parameters
                });
            }
            result.Add(new
            {
                name = variant.DM_Description(),
                internal_name = variant.DM_Name(),
                unique_id = variant.DM_UniqueId(),
                component_variations = variations.OrderBy(value => JsonSerializer.SerializeToElement(value).GetProperty("designator").GetString(), StringComparer.OrdinalIgnoreCase).ToArray()
            });
        }
        return result.OrderBy(value => JsonSerializer.SerializeToElement(value).GetProperty("name").GetString(), StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void Restore(IProject project, object[] snapshot)
    {
        while (project.DM_ProjectVariantCount() > 0)
            project.DM_RemoveProjectVariant(project.DM_ProjectVariantCount() - 1);
        foreach (var raw in snapshot)
        {
            var spec = JsonSerializer.SerializeToElement(raw);
            var variant = IProjectHelper.DM_AddProjectVariant(project)!;
            variant.DM_SetName(spec.GetProperty("internal_name").GetString() ?? "Variant");
            variant.DM_SetDescription(spec.GetProperty("name").GetString() ?? "");
            foreach (var variation in spec.GetProperty("component_variations").EnumerateArray())
                ApplyVariation(variant, variation);
        }
    }
    private static void Verify(JsonElement[] specs, object[] snapshot)
    {
        var values = snapshot.Select(value => JsonSerializer.SerializeToElement(value)).ToArray();
        foreach (var spec in specs)
        {
            var name = RequiredString(spec, "name");
            var actual = values.SingleOrDefault(value => value.GetProperty("name").GetString()!.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (actual.ValueKind == JsonValueKind.Undefined)
                throw new ApiException(422, "VARIANT_READBACK_MISMATCH", "Native readback did not retain the requested project variant.", new
                {
                    expected_name = name,
                    actual_names = values.Select(value => value.GetProperty("name").GetString()).ToArray()
                });
            var expected = spec.GetProperty("component_variations").EnumerateArray().OrderBy(value => RequiredString(value, "designator"), StringComparer.OrdinalIgnoreCase).Select(Normalize).ToArray();
            var observed = actual.GetProperty("component_variations").EnumerateArray().Select(value => value.Clone()).ToArray();
            if (JsonSerializer.Serialize(expected, JsonOptions.Default) != JsonSerializer.Serialize(observed, JsonOptions.Default))
                throw new ApiException(422, "VARIANT_READBACK_MISMATCH", "Native component-variation readback differs from the requested state.", new
                {
                    expected_name = name,
                    expected,
                    actual = observed
                });
        }
    }
    private static object Normalize(JsonElement value) => new { designator = RequiredString(value, "designator"), unique_id = JsonFields.String(value, "unique_id") ?? RequiredString(value, "designator"), kind = RequiredString(value, "kind"), alternate_part = JsonFields.String(value, "alternate_part") ?? "", parameters = value.GetProperty("parameters").EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal) };
    private static void Validate(JsonElement spec)
    {
        JsonFields.Only(spec, "variant", "name", "description", "component_variations");
        RequiredString(spec, "name");
        if (!spec.TryGetProperty("component_variations", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "COMPONENT_VARIATIONS_REQUIRED", "");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values.EnumerateArray())
        {
            JsonFields.Only(value, "component variation", "designator", "unique_id", "kind", "alternate_part", "parameters");
            var designator = RequiredString(value, "designator");
            if (!seen.Add(designator))
                throw new ApiException(400, "DUPLICATE_COMPONENT_VARIATION", designator);
            var kind = RequiredString(value, "kind");
            if (kind is not ("fitted" or "not-fitted" or "alternate"))
                throw new ApiException(400, "VARIATION_KIND_INVALID", kind);
            if (kind == "alternate" && string.IsNullOrWhiteSpace(JsonFields.String(value, "alternate_part")))
                throw new ApiException(400, "ALTERNATE_PART_REQUIRED", designator);
            if (!value.TryGetProperty("parameters", out var p) || p.ValueKind != JsonValueKind.Object || p.EnumerateObject().Any(x => x.Value.ValueKind != JsonValueKind.String))
                throw new ApiException(400, "VARIATION_PARAMETERS_INVALID", designator);
        }
    }
    private static IProjectVariant? Find(IProject project, string name)
    {
        for (var i = 0; i < project.DM_ProjectVariantCount(); i++)
        {
            var value = IProjectHelper.DM_ProjectVariants(project, i);
            if (value is not null && string.Equals(value.DM_Description(), name, StringComparison.OrdinalIgnoreCase))
                return value;
        }
        return null;
    }
    private static string Kind(TVariationKind value) => AltiumEnum.NameOf(value) switch { "eVariation_None" => "fitted", "eVariation_NotFitted" => "not-fitted", "eVariation_Alternate" => "alternate", _ => throw new ApiException(422, "VARIATION_KIND_UNKNOWN", ((int)value).ToString()) };
    private static void Save(IProject project)
    {
        var document = IProjectHelper.DM_ServerDocument(project) ?? throw new ApiException(422, "PROJECT_SERVER_DOCUMENT_UNAVAILABLE", project.DM_ProjectFullPath());
        document.SetModified(true);
        PcbPreSave.Clear(document);
        { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
}
