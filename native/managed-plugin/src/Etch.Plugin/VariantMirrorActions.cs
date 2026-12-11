using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;
using Rt = RT_Workspace;

namespace Etch.Plugin;

/// <summary>Mirror-first project-variant pull; never shows or focuses a document.</summary>
internal static class VariantMirrorActions
{
    internal static object Pull(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.variant.pull params", "project_path", "output_directory", "snapshot_path", "policy_hash", "force_refresh");
        var project = WorkspaceActions.ResolveProject(parameters);
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(project.DM_ProjectFullPath());
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        if (File.Exists(output))
            throw new ApiException(400, "BUNDLE_OUTPUT_NOT_DIRECTORY", output);
        if (MirrorBundleTarget.Check(output, path, "project-variants") is { } unsafeTarget)
            throw new ApiException(409, "BUNDLE_OUTPUT_UNSAFE", "Refused output_directory: " + unsafeTarget.Hint, MirrorBundleTarget.Details(unsafeTarget));
        var policyHash = JsonFields.String(parameters, "policy_hash") ?? VariantMirrorCodec.DefaultPolicyHash;
        var nativeHash = "sha256:" + Hash(path);
        var manifestPath = Path.Combine(output, "manifest.json");
        JsonObject? prior = null;
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath)) as JsonObject;
                prior = DesignMerkle.ReadCollections(manifestPath, output);
                if (!JsonFields.Bool(parameters, "force_refresh", false) && manifest?["native"]?["sha256"]?.GetValue<string>() == nativeHash &&
                    manifest["native"]?["provider_fingerprint"]?.GetValue<string>() == VariantMirrorCodec.ProviderFingerprint && manifest["policy_hash"]?.GetValue<string>() == policyHash && DependenciesCurrent(prior, Path.GetDirectoryName(path)!))
                    return new
                    {
                        status = "cache-hit",
                        project_path = path,
                        output_directory = output,
                        native_sha256 = nativeHash,
                        manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                        verified = DesignMerkle.VerifyBundle(manifestPath, output),
                        altium_object_model_touched = false,
                        dirty_resource_count = 0,
                        authority = "project/dependency file hashes plus provider fingerprint and policy short-circuit over recursively verified variant bundle"
                    };
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
            {
                throw new ApiException(409, "PRIOR_VARIANT_MIRROR_INVALID", "Existing project-variant mirror cannot be trusted or reused.", new
                {
                    output,
                    error = error.Message
                });
            }
        }
        var projectDocument = IProjectHelper.DM_ServerDocument(project);
        if (projectDocument?.GetModified() == true)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Variant pull requires saved project state.", new
            {
                path
            });
        var sourcePaths = LogicalSourcePaths(project);
        var modified = sourcePaths.Where(source => IClientHelper.GetDocumentByPath(client, source)?.GetModified() == true).ToArray();
        if (modified.Length != 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Variant pull requires saved component-source documents.", new
            {
                paths = modified
            });
        var beforeProject = Hash(path);
        var beforeSources = sourcePaths.ToDictionary(source => source, Hash, StringComparer.OrdinalIgnoreCase);
        project.DM_ClearViolations();
        if (!WorkspaceActions.CompileLeased(project, client))
            throw new ApiException(422, "PROJECT_COMPILE_FAILED", "Project compilation failed before project-variant pull.", new
            {
                violation_count = project.DM_ViolationCount()
            });
        var snapshot = Snapshot(project, beforeProject);
        var afterProject = Hash(path);
        var afterSources = sourcePaths.ToDictionary(source => source, Hash, StringComparer.OrdinalIgnoreCase);
        if (beforeProject != afterProject || beforeSources.Any(pair => afterSources[pair.Key] != pair.Value) || projectDocument?.GetModified() == true || sourcePaths.Any(source => IClientHelper.GetDocumentByPath(client, source)?.GetModified() == true))
            throw new ApiException(500, "READ_ONLY_PULL_MUTATED_DOCUMENT", "Project or source files changed during read-only variant pull.");
        if (JsonFields.String(parameters, "snapshot_path") is string snapshotPath)
        {
            snapshotPath = config.RequireAllowedPath(snapshotPath);
            DesignMerkle.WriteBomFree(snapshotPath, snapshot, true);
        }
        var projected = VariantMirrorCodec.Project(snapshot, prior, policyHash);
        var stage = output + ".stage-" + Guid.NewGuid().ToString("N");
        var backup = output + ".previous-" + Guid.NewGuid().ToString("N");
        try
        {
            var built = DesignMerkle.BuildBundle(projected.BundleInput, stage);
            var verified = DesignMerkle.VerifyBundle(Path.Combine(stage, "manifest.json"), stage);
            if (Directory.Exists(output))
                Directory.Move(output, backup);
            Directory.Move(stage, output);
            if (Directory.Exists(backup))
                Directory.Delete(backup, true);
            var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(output, "manifest.json"))) as JsonObject ?? throw new InvalidDataException("Published project-variant manifest is invalid.");
            return new
            {
                status = "pulled",
                project_path = path,
                output_directory = output,
                native_sha256 = "sha256:" + beforeProject,
                manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                provider_fingerprint = VariantMirrorCodec.ProviderFingerprint,
                dirty_resource_count = projected.DirtyAddresses.Length,
                dirty_addresses = projected.DirtyAddresses,
                reused_resource_count = projected.ReusedAddresses.Length,
                reused_addresses = projected.ReusedAddresses,
                removed_resource_count = projected.RemovedAddresses.Length,
                removed_addresses = projected.RemovedAddresses,
                loss_complete = projected.BundleInput["loss_report"]?["complete"]?.GetValue<bool>(),
                loss_blocker_count = projected.BundleInput["loss_report"]?["blockers"]?.AsArray().Count,
                object_count = built["object_count"]?.GetValue<int>(),
                verified,
                altium_object_model_touched = true,
                read_only_unchanged = true,
                compiled = true,
                violation_count = project.DM_ViolationCount(),
                authority = "serial compiled project/variant/component model read plus shared .NET IR-v2 projection and recursively verified Merkle publication; no show/focus calls"
            };
        }
        catch { if (Directory.Exists(stage)) Directory.Delete(stage, true); if (!Directory.Exists(output) && Directory.Exists(backup)) Directory.Move(backup, output); throw; }
    }

    internal static object Query(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.variant.query params", "manifest_path", "object_root", "variant_names", "artifact_path");
        JsonFields.Require(parameters, "manifest_path", "object_root");
        var config = ServerConfig.Load();
        var manifest = config.RequireAllowedPath(Required(parameters, "manifest_path"));
        var root = config.RequireAllowedPath(Required(parameters, "object_root"));
        var names = parameters.TryGetProperty("variant_names", out _) ? JsonFields.Strings(parameters, "variant_names") : [];
        var result = VariantMirrorCodec.BuildQuery(manifest, root, names);
        return InspectionArtifacts.Complete(parameters, result);
    }

    internal static JsonObject Snapshot(IProject project, string projectHash)
    {
        var flattened = IProjectHelper.DM_DocumentFlattened(project) ?? throw new ApiException(422, "FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document.");
        var blockers = new JsonArray();
        // H4 live proof: native Groups persist, but this legacy projection omits them.
        // Do not report complete loss coverage or approve writes that erase that graph.
        try
        {
            var groupCount = ((Rt.IProject)(object)project).DM_VariantManager().DM_GroupCount();
            if (groupCount > 0) blockers.Add(Blocker("VARIANT_GROUP_GRAPH_NOT_MIRRORED", groupCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (Exception error) { blockers.Add(Blocker("VARIANT_GROUP_CENSUS_UNAVAILABLE", error.GetType().Name)); }
        var raw = new List<JsonObject>();
        var projectRoot = Path.GetDirectoryName(project.DM_ProjectFullPath())!;
        for (var index = 0; index < flattened.DM_PartCount(); index++)
            if (flattened.Internal_DM_Parts(index) is IPart part)
            {
                var designator = part.DM_FullPhysicalDesignator() ?? part.DM_PhysicalDesignator() ?? "";
                var sourcePath = part.DM_OwnerDocumentFullPath() ?? "";
                var sourceUniqueId = part.DM_SourceUniqueId() ?? "";
                if (designator.Length == 0)
                {
                    blockers.Add(Blocker("COMPILED_COMPONENT_DESIGNATOR_MISSING", index.ToString()));
                    continue;
                }
                if (sourcePath.Length == 0 || !File.Exists(sourcePath))
                {
                    blockers.Add(Blocker("COMPILED_COMPONENT_SOURCE_MISSING", designator));
                    continue;
                }
                if (sourceUniqueId.Length == 0 && string.IsNullOrWhiteSpace(part.DM_UniqueId()))
                    blockers.Add(Blocker("COMPILED_COMPONENT_STABLE_ID_MISSING", designator));
                raw.Add(new JsonObject
                {
                    ["physical_designator"] = designator,
                    ["logical_designator"] = part.DM_FullLogicalDesignator() ?? part.DM_LogicalDesignator() ?? "",
                    ["unique_id"] = part.DM_UniqueId() ?? "",
                    ["unique_id_path"] = part.DM_UniqueIdPath() ?? "",
                    ["source_path"] = sourcePath,
                    ["source_relative_path"] = Path.GetRelativePath(projectRoot, sourcePath).Replace('\\', '/'),
                    ["source_sha256"] = "sha256:" + Hash(sourcePath),
                    ["source_unique_id"] = sourceUniqueId,
                    ["source_designator"] = part.DM_SourceDesignator() ?? "",
                    ["library_reference"] = part.DM_LibraryReference() ?? "",
                    ["source_library"] = part.DM_SourceLibraryName() ?? "",
                    ["footprint"] = part.DM_Footprint() ?? ""
                });
            }
        var components = new JsonArray();
        // Native Parts are eIdPart, not full Components, even when a legacy managed
        // wrapper passes `is IComponent`. H4 live proofs require the actual typed
        // full-component collection and exact variation UID. The multipart identity guard
        // stays; only a `<uid>@<project variant>` row folds onto `<uid>` (main ruling 22:18,
        // E1-VARIANTS14 journal14: an alternate is a variation, not a second part).
        var richFlattened = ((Rt.IProject)(object)project).DM_DocumentFlattened();
        var fullComponents = Enumerable.Range(0, richFlattened.DM_ComponentCount()).Select(richFlattened.DM_Components)
            .GroupBy(value => value.DM_UniqueId() ?? "", StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var variantNames = Enumerable.Range(0, project.DM_ProjectVariantCount())
            .Select(index => IProjectHelper.DM_ProjectVariants(project, index)?.DM_Description() ?? "")
            .Where(name => name.Length > 0).ToArray();
        foreach (var group in raw.GroupBy(value => value["physical_designator"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            var identities = VariantMirrorCodec.CompiledIdentities(group, variantNames);
            if (identities.Length != 1)
                blockers.Add(Blocker("COMPILED_COMPONENT_MULTIPART_IDENTITY_CONFLICT", group.Key + " identities=" + identities.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + ": " + string.Join(" ; ", identities.Select(identity => "[" + identity.Replace("\n", " | ", StringComparison.Ordinal) + "]"))));
            // Keep the base row (unsuffixed uid) as the component record, else the first row.
            var kept = group.FirstOrDefault(value => (value["unique_id"]?.GetValue<string>() ?? "") is var uid
                && string.Equals(uid, VariantMirrorCodec.CompiledBaseUniqueId(uid, variantNames), StringComparison.Ordinal)) ?? group.First();
            components.Add(kept.DeepClone());
        }
        var variants = new JsonArray();
        for (var index = 0; index < project.DM_ProjectVariantCount(); index++)
        {
            var variant = IProjectHelper.DM_ProjectVariants(project, index);
            if (variant is null)
                continue;
            Rt.IProjectVariant? rich = null;
            var semanticName = variant.DM_Description() ?? "";
            var internalName = variant.DM_Name() ?? "";
            try
            {
                rich = (Rt.IProjectVariant)(object)variant;
            }
            catch { blockers.Add(Blocker("PROJECT_VARIANT_RICH_INTERFACE_UNAVAILABLE", semanticName.Length == 0 ? index.ToString() : semanticName)); }
            var parameters = rich is null ? new JsonObject() : Parameters(rich, blockers, "variant:" + (semanticName.Length == 0 ? index.ToString() : semanticName));
            var variations = new JsonArray();
            for (var variationIndex = 0; variationIndex < variant.DM_VariationCount(); variationIndex++)
            {
                var variation = IProjectVariantHelper.DM_Variations(variant, variationIndex);
                if (variation is null)
                    continue;
                var designator = variation.DM_PhysicalDesignator() ?? "";
                var kind = Kind(IComponentVariationHelper.DM_VariationKind(variation), blockers, semanticName + ":" + designator);
                var alternateLink = IComponentVariationHelper.DM_AlternateLibraryLink(variation);
                string calculated = "";
                if (kind == "alternate")
                {
                    if (!fullComponents.TryGetValue(variation.DM_UniqueId() ?? "", out var matches) || matches.Length != 1 ||
                        !string.Equals(matches[0].DM_FullPhysicalDesignator() ?? matches[0].DM_PhysicalDesignator(), designator, StringComparison.OrdinalIgnoreCase))
                        blockers.Add(Blocker("COMPONENT_VARIATION_FULL_COMPONENT_UNRESOLVED", designator));
                    else
                    {
                        try { calculated = ((Rt.IComponentVariation)(object)variation).DM_CalculatedAlternatePart(matches[0]) ?? ""; }
                        catch (Exception error) { blockers.Add(Blocker("COMPONENT_VARIATION_ALTERNATE_CALCULATION_FAILED", designator + ":" + error.Message)); }
                    }
                }
                variations.Add(new JsonObject
                {
                    ["physical_designator"] = designator,
                    ["unique_id"] = variation.DM_UniqueId() ?? "",
                    ["kind"] = kind,
                    ["alternate_part"] = variation.DM_AlternatePart(),
                    ["calculated_alternate_part"] = calculated,
                    ["reference_group_option"] = RichString(variation, "DM_ReferenceGroupOption"),
                    ["parameters"] = VariationParameters(variation, blockers, semanticName + ":" + designator),
                    ["alternate_link"] = AlternateLink(alternateLink)
                });
            }
            variants.Add(new JsonObject
            {
                ["name"] = semanticName,
                ["description"] = null,
                ["internal_name"] = internalName,
                ["unique_id"] = variant.DM_UniqueId(),
                ["parameters"] = parameters,
                ["allow_variation_past_mask"] = rich?.DM_AllowVariationPastMask(),
                ["allow_fabrication_outputs"] = rich?.DM_AllowFabricationOutputs(),
                ["overwrite_schematic_symbol"] = rich?.DM_OverwriteSchematicSymbol(),
                ["overwrite_pcb_footprint"] = variant.DM_OverwritePCBFootprint(),
                ["variations"] = variations
            });
        }
        var sourceDependencies = new JsonArray(LogicalSourcePaths(project).OrderBy(source => source, StringComparer.OrdinalIgnoreCase).Select(source => (JsonNode?)new JsonObject
        {
            ["relative_path"] = Path.GetRelativePath(projectRoot, source).Replace('\\', '/'),
            ["sha256"] = "sha256:" + Hash(source)
        }).ToArray());
        return new JsonObject
        {
            ["schema"] = VariantMirrorCodec.SnapshotSchema,
            ["version"] = DesignMerkle.Version,
            ["document_id"] = "project-variants:" + Path.GetFileName(project.DM_ProjectFullPath()).Normalize(NormalizationForm.FormC),
            ["project_path"] = project.DM_ProjectFullPath(),
            ["native_sha256"] = "sha256:" + projectHash,
            ["compiled"] = true,
            ["violation_count"] = project.DM_ViolationCount(),
            ["source_dependencies"] = sourceDependencies,
            ["components"] = components,
            ["variants"] = variants,
            ["blockers"] = blockers
        };
    }

    private static JsonObject Parameters(Rt.IProjectVariant variant, JsonArray blockers, string owner)
    {
        var result = new JsonObject();
        for (var index = 0; index < variant.DM_ParameterCount(); index++)
        {
            var value = variant.DM_Parameters(index);
            if (value is null)
                continue;
            var name = value.DM_Name() ?? "";
            if (name.Length == 0 || result.ContainsKey(name))
            {
                blockers.Add(Blocker("VARIANT_PARAMETER_IDENTITY_AMBIGUOUS", owner + ":" + name));
                continue;
            }
            result[name] = value.DM_Value() ?? value.DM_RawText() ?? "";
        }
        return result;
    }
    private static JsonObject VariationParameters(IComponentVariation variation, JsonArray blockers, string owner)
    {
        var result = new JsonObject();
        for (var index = 0; index < variation.DM_VariationCount(); index++)
        {
            var value = IComponentVariationHelper.DM_Variations(variation, index);
            if (value is null)
                continue;
            var name = value.DM_ParameterName() ?? "";
            if (name.Length == 0 || result.ContainsKey(name))
            {
                blockers.Add(Blocker("COMPONENT_VARIATION_PARAMETER_IDENTITY_AMBIGUOUS", owner + ":" + name));
                continue;
            }
            result[name] = value.DM_VariedValue() ?? "";
        }
        return result;
    }
    private static JsonObject? AlternateLink(IComponentLibraryLink? value) => value is null ? null : new JsonObject
    {
        ["identifier_kind"] = value.Internal_DM_LibIdentifierKind(),
        ["library_identifier"] = value.DM_LibraryIdentifier(),
        ["symbol_reference"] = value.DM_SymbolReference(),
        ["design_item_id"] = value.DM_DesignItemID(),
        ["source_library"] = value.DM_SourceLibraryName(),
        ["database_table"] = value.DM_DatabaseTableName(),
        ["vault_guid"] = value.DM_VaultGUID(),
        ["item_guid"] = value.DM_ItemGUID(),
        ["revision_guid"] = value.DM_RevisionGUID(),
        ["footprint"] = value.DM_Footprint(),
        ["same_footprint"] = value.DM_IsSameFootprint(),
        ["display"] = RichString(value, "DM_AsDisplayString"),
        ["valid"] = value.DM_IsValid(),
        ["linked_to_vault"] = value.DM_IsLinkedToVault()
    };
    private static string RichString(object value, string method)
    {
        try
        {
            return value.GetType().GetMethod(method, Type.EmptyTypes)?.Invoke(value, null) as string ?? "";
        }
        catch { return ""; }
    }
    private static string Kind(TVariationKind value, JsonArray blockers, string owner) => AltiumEnum.NameOf(value) switch { "eVariation_None" => "fitted", "eVariation_NotFitted" => "not-fitted", "eVariation_Alternate" => "alternate", _ => Unknown(blockers, owner, value) };
    private static string Unknown(JsonArray blockers, string owner, TVariationKind value)
    {
        blockers.Add(Blocker("COMPONENT_VARIATION_KIND_UNKNOWN", owner + ":" + (int)value));
        return "unknown";
    }
    private static bool DependenciesCurrent(JsonObject collections, string projectRoot)
    {
        var dependencySets = collections["resources"]?.AsArray().OfType<JsonObject>().Where(value => value["resource_type"]?.GetValue<string>() == "dependency-set").ToArray() ?? [];
        if (dependencySets.Length != 1)
            return false;
        foreach (var source in dependencySets[0]["spec"]?["sources"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var relative = source["relative_path"]?.GetValue<string>();
            var expected = source["sha256"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(relative))
                return false;
            var path = Path.GetFullPath(Path.Combine(projectRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(path) || expected != "sha256:" + Hash(path))
                return false;
        }
        return true;
    }
    private static string[] LogicalSourcePaths(IProject project) => Enumerable.Range(0, project.DM_LogicalDocumentCount()).Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath()).Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path) && path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase)).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static JsonObject Blocker(string code, string detail) => new() { ["code"] = code, ["detail"] = detail };
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
