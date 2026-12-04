using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Mirror-first native OutJob pull; never shows or focuses a document.</summary>
internal static class OutJobMirrorActions
{
    internal static object Pull(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.outjob.pull params", "project_path", "path", "output_directory", "snapshot_path", "policy_hash", "force_refresh");
        JsonFields.Require(parameters, "path", "output_directory");
        _ = WorkspaceActions.ResolveProject(parameters);
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", path);
        var output = config.RequireAllowedPath(Required(parameters, "output_directory"));
        if (File.Exists(output))
            throw new ApiException(400, "BUNDLE_OUTPUT_NOT_DIRECTORY", output);
        var policyHash = JsonFields.String(parameters, "policy_hash") ?? OutJobMirrorCodec.DefaultPolicyHash;
        var nativeHash = "sha256:" + Hash(path);
        var manifestPath = Path.Combine(output, "manifest.json");
        JsonObject? prior = null;
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = JsonNode.Parse(File.ReadAllBytes(manifestPath)) as JsonObject;
                if (!JsonFields.Bool(parameters, "force_refresh", false) && manifest?["native"]?["sha256"]?.GetValue<string>() == nativeHash &&
                    manifest["native"]?["provider_fingerprint"]?.GetValue<string>() == OutJobMirrorCodec.ProviderFingerprint && manifest["policy_hash"]?.GetValue<string>() == policyHash)
                    return new
                    {
                        status = "cache-hit",
                        path,
                        output_directory = output,
                        native_sha256 = nativeHash,
                        manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                        verified = DesignMerkle.VerifyBundle(manifestPath, output),
                        altium_object_model_touched = false,
                        dirty_resource_count = 0,
                        authority = "native OutJob hash + provider fingerprint + policy short-circuit over recursively verified observed bundle"
                    };
                prior = DesignMerkle.ReadCollections(manifestPath, output);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or IOException)
            {
                throw new ApiException(409, "PRIOR_OUTJOB_MIRROR_INVALID", "Existing OutJob mirror cannot be trusted or reused.", new
                {
                    output,
                    error = error.Message
                });
            }
        }
        var wasOpen = IClientHelper.GetDocumentByPath(client, path) is not null;
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", path) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", path);
        if (document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Pull requires saved native OutJob state.", new
            {
                path
            });
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        var model = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", path);
        var before = Hash(path);
        var snapshot = Snapshot(path, model, before);
        var after = Hash(path);
        if (before != after || document.GetModified())
            throw new ApiException(500, "READ_ONLY_PULL_MUTATED_DOCUMENT", "OutJob changed during read-only pull.", new
            {
                before,
                after,
                modified = document.GetModified()
            });
        if (!wasOpen)
            IClientHelper.CloseDocument(client, document);
        if (JsonFields.String(parameters, "snapshot_path") is string snapshotPath)
        {
            snapshotPath = config.RequireAllowedPath(snapshotPath);
            DesignMerkle.WriteBomFree(snapshotPath, snapshot, true);
        }
        var projected = OutJobMirrorCodec.Project(snapshot, prior, policyHash);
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
            var manifest = JsonNode.Parse(File.ReadAllBytes(Path.Combine(output, "manifest.json"))) as JsonObject ?? throw new InvalidDataException("Published OutJob manifest is invalid.");
            return new
            {
                status = "pulled",
                path,
                output_directory = output,
                native_sha256 = "sha256:" + before,
                manifest_hash = manifest["content_hash"]?.GetValue<string>(),
                provider_fingerprint = OutJobMirrorCodec.ProviderFingerprint,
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
                authority = "serial typed IWSM OutJob read plus shared .NET IR-v2 projection and recursively verified Merkle publication; no show/focus calls"
            };
        }
        catch { if (Directory.Exists(stage)) Directory.Delete(stage, true); if (!Directory.Exists(output) && Directory.Exists(backup)) Directory.Move(backup, output); throw; }
    }

    internal static JsonObject Snapshot(string path, IWSM_OutputJobDocument model, string hash)
    {
        var blockers = new JsonArray();
        var media = new JsonArray();
        var outputers = new JsonArray();
        var nativeOutputers = Enumerable.Range(0, model.GetState_OutputerCount()).Select(index => IWSM_OutputJobDocumentHelper.GetState_Outputer(model, index)).Where(value => value is not null).Cast<IOutputer>().ToArray();
        var nativeMedia = Enumerable.Range(0, model.GetState_OutputMediumCount()).Select(index => IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, index)).Where(value => value is not null).Cast<IOutputMedium>().ToArray();
        WS_Interfaces.IWSM_OutputJob? group = null;
        for (var index = 0; index < nativeMedia.Length; index++)
        {
            var raw = nativeMedia[index];
            var value = (WS_Interfaces.IWSM_OutputMedium)(object)raw;
            var settings = value.Settings();
            group ??= value.OutputGroup();
            media.Add(new JsonObject
            {
                ["name"] = raw.GetState_Name() ?? "",
                ["type"] = raw.GetState_TypeString() ?? "",
                ["output_path"] = raw.GetState_OutputPath(),
                ["ordinal"] = index,
                ["targeted"] = string.Equals(value.OutputGroup()?.GetTargetOutputMediumName(), raw.GetState_Name(), StringComparison.OrdinalIgnoreCase),
                ["parameters"] = Parameters(value, blockers, "medium:" + (raw.GetState_Name() ?? index.ToString())),
                ["settings"] = settings is null ? null : new JsonObject
                {
                    ["output_base_path"] = settings.GetState_OutputBasePath(),
                    ["release_managed"] = settings.GetState_ReleaseManaged(),
                    ["output_filename_special_string"] = settings.GetOutputFileNameSpecialString(),
                    ["output_filename"] = settings.GetOutputFileName(),
                    ["output_filename_multi"] = settings.GetOutputFileNameMulti(),
                    ["use_output_name_for_multi"] = settings.GetUseOutputNameForMulti(),
                    ["open_output"] = settings.GetOpenOutput(),
                    ["outputer_selector"] = settings.GetOutputFolder_OutputerSelector().ToString(),
                    ["outputer_prefix"] = settings.GetOutputFolder_OutputerPrefix(),
                    ["outputer_value"] = settings.GetOutputFolder_OutputerValue(),
                    ["media_selector"] = settings.GetOutputFolder_MediaSelector().ToString(),
                    ["media_value"] = settings.GetOutputFolder_MediaValue(),
                    ["separate_file_for_each_output"] = settings.SeparateFileForEachOutput()
                }
            });
        }
        foreach (var raw in nativeOutputers)
        {
            var value = (WS_Interfaces.IWSM_Outputer)(object)raw;
            var memberships = new JsonArray();
            foreach (var medium in nativeMedia)
            {
                var nativeMedium = (WS_Interfaces.IWSM_OutputMedium)(object)medium;
                var name = medium.GetState_Name() ?? "";
                memberships.Add(new JsonObject { ["name"] = name, ["enabled"] = value.GetEnabledForOutputMedium(name), ["print_order"] = value.GetPrintOrderForOutputMedium(name), ["output_path"] = nativeMedium.OutputPathForConfiguration(value) });
            }
            outputers.Add(new JsonObject
            {
                ["view_name"] = value.DM_ViewName() ?? "",
                ["generator_name"] = value.DM_GeneratorName() ?? "",
                ["document_path"] = value.DM_GetDocumentPath(),
                ["document_kind"] = value.DM_GetDocumentKind(),
                ["description"] = value.DM_GetDescription(),
                ["supports_variants"] = value.DM_SupportsVariants(),
                ["variant_name"] = value.GetConfigurationLevelVariant(),
                ["shared_configuration"] = value.DM_SharedConfiguration(),
                ["explicit_target_file"] = value.GetGenExplicitTargetFileName(),
                ["category"] = value.DM_GetOutputCategory().ToString(),
                ["parameters"] = Parameters(value, blockers, "outputer:" + (value.DM_ViewName() ?? "")),
                ["media"] = memberships
            });
        }
        return new JsonObject
        {
            ["schema"] = OutJobMirrorCodec.SnapshotSchema,
            ["version"] = DesignMerkle.Version,
            ["document_id"] = "outjob:" + Path.GetFileName(path).Normalize(NormalizationForm.FormC),
            ["path"] = path,
            ["native_sha256"] = "sha256:" + hash,
            ["modified"] = false,
            ["job"] = new JsonObject { ["variant_scope"] = model.GetState_VariantScope().ToString(), ["variant_name"] = model.GetState_VariantName(), ["target_medium"] = group?.GetTargetOutputMediumName(), ["silent_file_generation"] = group?.GetSilentFileGeneration() },
            ["media"] = media,
            ["outputers"] = outputers,
            ["blockers"] = blockers
        };
    }

    private static JsonObject Parameters(WS_Interfaces.IWSM_Outputer value, JsonArray blockers, string owner)
    {
        var result = new JsonObject();
        for (var index = 0; index < value.DM_ParameterCount(); index++)
        {
            var parameter = value.DM_Parameters(index);
            if (parameter is null)
                continue;
            AddParameter(result, blockers, owner, parameter);
        }
        return result;
    }
    private static JsonObject Parameters(WS_Interfaces.IWSM_OutputMedium value, JsonArray blockers, string owner)
    {
        var result = new JsonObject();
        for (var index = 0; index < value.DM_ParameterCount(); index++)
        {
            var parameter = value.DM_Parameters(index);
            if (parameter is null)
                continue;
            AddParameter(result, blockers, owner, parameter);
        }
        return result;
    }
    private static void AddParameter(JsonObject result, JsonArray blockers, string owner, RT_Workspace.IParameter parameter)
    {
        var name = parameter.DM_Name() ?? "";
        if (name.Length == 0 || result.ContainsKey(name))
        {
            blockers.Add(new JsonObject { ["code"] = "OUTJOB_PARAMETER_IDENTITY_AMBIGUOUS", ["detail"] = owner + ":" + name });
            return;
        }
        result[name] = new JsonObject { ["value"] = parameter.DM_Value(), ["raw_text"] = parameter.DM_RawText(), ["kind"] = parameter.DM_Kind().ToString() };
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
