using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Provider-grade OutJob plan/apply. The Altium object model is always used serially and never focused.</summary>
internal static class OutJobStateActions
{
    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.outjob.plan params", "path", "desired_bundle_path", "observed_bundle_path", "plan_path", "artifact_path");
        var input = Inputs(parameters);
        var plan = Build(input);
        DesignMerkle.WriteBomFree(input.PlanPath, plan, true);
        return new
        {
            status = plan["blockers"]?.AsArray().Count == 0 ? "planned" : "blocked",
            path = input.Path,
            plan_path = input.PlanPath,
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            summary = plan["summary"]?.DeepClone(),
            altium_object_model_touched = false,
            authority = "shared .NET IR-v2 OutJob planner; candidate low-tier policy and exact native/desired/observed hash binding"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.outjob.apply params", "project_path", "path", "desired_bundle_path", "observed_bundle_path", "plan_path", "expected_plan_hash", "journal_path", "receipt_path", "approval_path", "attribution_ledger_path", "fault_after", "artifact_path");
        ApprovalAttributionActions.Preflight(parameters);
        var input = Inputs(parameters);
        var saved = ApprovalInputGuard.Plan(() => SavedPlanInputs.OutJob(input.PlanPath));
        OutputFolders.Prepare(parameters, ServerConfig.Load(), "journal_path", "receipt_path", "attribution_ledger_path", "artifact_path");
        _ = WorkspaceActions.ResolveProject(parameters);
        var config = ServerConfig.Load();
        var expected = Required(parameters, "expected_plan_hash");
        RequireHash(expected, "expected_plan_hash");
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        using var stateLock = ProviderStateLock.Acquire(input.Path, "design.outjob.apply");
        var fresh = Build(input);
        if (!FileSha256.Matches(expected, saved["content_hash"]?.GetValue<string>()) || !FileSha256.Matches(expected, fresh["content_hash"]?.GetValue<string>()) || !JsonNode.DeepEquals(saved, fresh))
            throw new ApiException(409, "OUTJOB_PLAN_STALE", "Saved and freshly reproduced OutJob plans are not the exact approved plan.", new
            {
                expected,
                saved = saved["content_hash"]?.GetValue<string>(),
                fresh = fresh["content_hash"]?.GetValue<string>()
            });
        if ((fresh["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(409, "OUTJOB_PLAN_BLOCKED", "OutJob plan has blockers.", fresh["blockers"]?.DeepClone());
        var attribution = ApprovalAttributionActions.Require(parameters, fresh);
        var nativeBefore = QualifiedHash(input.Path);
        if (nativeBefore != fresh["native_sha256"]?.GetValue<string>())
            throw new ApiException(409, "NATIVE_STATE_STALE", "OutJob changed after planning.", new
            {
                expected = fresh["native_sha256"]?.GetValue<string>(),
                actual = nativeBefore
            });
        var open = IClientHelper.GetDocumentByPath(client, input.Path);
        if (open?.GetModified() == true)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", input.Path);
        var operations = fresh["operations"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        var desired = Index(DesignMerkle.ReadCollections(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot));
        var observed = Index(DesignMerkle.ReadCollections(Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot));
        var beforeHashes = ResourceHashes(DesignMerkle.ReadCollections(Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot));
        var affected = operations.Select(row => row["address"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        var backup = journalPath + ".native.bak";
        { File.Copy(input.Path, backup, true); Etch.ProviderData.RestartRollbackCore.Track(input.Path, backup); }
        var journal = new JsonObject
        {
            ["schema"] = "org.etch.outjob-transaction-journal",
            ["version"] = DesignMerkle.Version,
            ["status"] = "prepared",
            ["path"] = input.Path,
            ["plan_hash"] = expected,
            ["native_sha256_before"] = nativeBefore,
            ["backup_path"] = backup,
            ["started_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["affected_addresses"] = new JsonArray(affected.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray())
        };
        Stamp(journalPath, journal);
        var setters = 0;
        var faultAfter = JsonFields.String(parameters, "fault_after");
        try
        {
            var document = open ?? IClientHelper.OpenDocument(client, "OUTPUTJOB", input.Path) ?? throw new ApiException(422, "OUTJOB_OPEN_FAILED", input.Path);
            var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
            var model = IWorkspaceHelper.DM_GetOutputJobDocumentByPath(workspace, input.Path) ?? throw new ApiException(422, "OUTJOB_MODEL_UNAVAILABLE", input.Path);
            journal["status"] = "mutating";
            Stamp(journalPath, journal);
            ApplyResources(model, desired, observed, operations, () => Fault(ref setters, faultAfter));
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            Close(client, input.Path);
            _ = IClientHelper.OpenDocument(client, "OUTPUTJOB", input.Path) ?? throw new ApiException(422, "OUTJOB_REOPEN_FAILED", input.Path);
            _ = OutJobMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
            {
                path = input.Path,
                output_directory = input.ObservedRoot,
                force_refresh = true
            }, JsonOptions.Default));
            var second = Build(input);
            if ((second["operations"]?.AsArray().Count ?? 0) != 0 || (second["blockers"]?.AsArray().Count ?? 0) != 0)
                throw new ApiException(422, "OUTJOB_CONVERGENCE_FAILED", "Save/reopen/re-pull did not produce an empty second plan.", new
                {
                    second_plan_hash = second["content_hash"]?.GetValue<string>(),
                    summary = second["summary"]?.DeepClone(),
                    operations = second["operations"]?.DeepClone(),
                    blockers = second["blockers"]?.DeepClone()
                });
            var afterHashes = ResourceHashes(DesignMerkle.ReadCollections(Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot));
            // IWSM models one outputer membership for every medium. Creating a
            // medium or outputer therefore materializes deterministic
            // cross-product resources beyond the explicit managed operation.
            // Admit only that exact stable-address closure as related churn.
            var createdMediaSuffixes = operations.Where(row => row["action"]?.GetValue<string>() == "create")
                .Select(row => row["address"]!.GetValue<string>()).Where(address => desired[address]["resource_type"]?.GetValue<string>() == "media")
                .Select(address => "/" + address.Split('/')[^1]).ToArray();
            var createdGeneratorPrefixes = operations.Where(row => row["action"]?.GetValue<string>() == "create")
                .Select(row => row["address"]!.GetValue<string>()).Where(address => desired[address]["resource_type"]?.GetValue<string>() == "generator")
                .Select(address => address[..address.LastIndexOf('/')]).ToArray();
            foreach (var address in afterHashes.Keys.Where(address => address.StartsWith("outjob/generator/", StringComparison.Ordinal) &&
                (createdMediaSuffixes.Any(suffix => address.EndsWith(suffix, StringComparison.Ordinal)) || createdGeneratorPrefixes.Any(prefix => address.StartsWith(prefix + "/", StringComparison.Ordinal)))))
                affected.Add(address);
            var unrelated = beforeHashes.Keys.Union(afterHashes.Keys, StringComparer.Ordinal).Where(address => !affected.Contains(address) && beforeHashes.GetValueOrDefault(address) != afterHashes.GetValueOrDefault(address)).Order(StringComparer.Ordinal).ToArray();
            if (unrelated.Length != 0)
                throw new ApiException(422, "UNRELATED_OUTJOB_CHURN", "OutJob apply changed unrelated resources.", new
                {
                    changes = unrelated
                });
            var receipt = new JsonObject
            {
                ["schema"] = "org.etch.outjob-apply-receipt",
                ["version"] = DesignMerkle.Version,
                ["status"] = "converged",
                ["path"] = input.Path,
                ["plan_hash"] = expected,
                ["native_sha256_before"] = nativeBefore,
                ["native_sha256_after"] = QualifiedHash(input.Path),
                ["second_plan_hash"] = second["content_hash"]?.DeepClone(),
                ["second_plan_empty"] = true,
                ["unrelated_resource_changes"] = new JsonArray(),
                ["setter_count"] = setters,
                ["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            ApprovalAttributionActions.Attach(receipt, attribution);
            Stamp(receiptPath, receipt);
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Stamp(journalPath, journal);
            ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "converged",
                path = input.Path,
                plan_hash = expected,
                native_sha256 = QualifiedHash(input.Path),
                second_plan_hash = second["content_hash"]?.GetValue<string>(),
                second_plan_empty = true,
                unrelated_resource_changes = 0,
                setter_count = setters,
                journal_path = journalPath,
                receipt_path = receiptPath,
                backup_path = backup,
                authority = "serial typed IWSM OutJob transaction, safe-save close/reopen, forced native re-pull, empty second plan and byte-exact rollback"
            };
        }
        catch (Exception error)
        {
            try
            {
                Close(client, input.Path);
                File.Copy(backup, input.Path, true);
                if (QualifiedHash(input.Path) != nativeBefore)
                    throw new IOException("Restored OutJob hash mismatch.");
                _ = IClientHelper.OpenDocument(client, "OUTPUTJOB", input.Path) ?? throw new IOException("Restored OutJob could not reopen.");
                _ = OutJobMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
                {
                    path = input.Path,
                    output_directory = input.ObservedRoot,
                    force_refresh = true
                }, JsonOptions.Default));
                journal["status"] = "rolled-back";
                journal["rollback_verified"] = true;
                journal["error"] = error.Message;
                journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Stamp(journalPath, journal);
            }
            catch (Exception rollback) { throw new ApiException(500, "OUTJOB_ROLLBACK_FAILED", "OutJob apply and byte-exact rollback both failed.", new { apply_error = error.Message, rollback_error = rollback.Message, journal_path = journalPath }); }
            throw new ApiException(422, "OUTJOB_APPLY_ROLLED_BACK", "OutJob apply failed; byte-exact native state and observed mirror were restored.", new
            {
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details,
                journal_path = journalPath,
                rollback_verified = true
            });
        }
    }

    private static void ApplyResources(IWSM_OutputJobDocument model, Dictionary<string, JsonObject> desired, Dictionary<string, JsonObject> observed, JsonObject[] operations, Action setter)
    {
        var changes = operations.ToDictionary(row => row["address"]!.GetValue<string>(), row => row["changes"]!.AsArray().OfType<JsonObject>().Select(change => change["path"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var creates = operations.Where(row => row["action"]?.GetValue<string>() == "create").Select(row => row["address"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var rawMedia = Enumerable.Range(0, model.GetState_OutputMediumCount()).Select(i => IWSM_OutputJobDocumentHelper.GetState_OutputMedium(model, i)).Where(v => v is not null).Cast<IOutputMedium>().ToList();
        var media = rawMedia.ToDictionary(v => v.GetState_Name(), v => (WS_Interfaces.IWSM_OutputMedium)(object)v, StringComparer.Ordinal);
        var group = media.Values.FirstOrDefault()?.OutputGroup() ?? throw new ApiException(422, "OUTPUT_GROUP_MODEL_UNAVAILABLE", "OutJob has no native output group.");
        foreach (var resource in desired.Values.Where(r => changes.ContainsKey(r["address"]!.GetValue<string>()) && r["resource_type"]?.GetValue<string>() == "media").OrderBy(r => r["address"]!.GetValue<string>(), StringComparer.Ordinal))
        {
            var address = resource["address"]!.GetValue<string>();
            var paths = changes[address];
            var create = creates.Contains(address);
            var spec = resource["spec"]!.AsObject();
            var name = Text(spec, "name");
            WS_Interfaces.IWSM_OutputMedium? medium = null;
            var priorName = observed.GetValueOrDefault(address)?["spec"]?["name"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(priorName))
                media.TryGetValue(priorName, out medium);
            if (medium is null)
                media.TryGetValue(name, out medium);
            if (medium is null)
            {
                var kind = Text(spec, "medium_kind");
                var seed = rawMedia.Select(v => (WS_Interfaces.IWSM_OutputMedium)(object)v).FirstOrDefault(v => string.Equals(((IOutputMedium)(object)v).GetState_TypeString(), kind, StringComparison.Ordinal));
                if (seed is null)
                    throw new ApiException(409, "OUTJOB_MEDIUM_CREATE_SEED_MISSING", "Creating a medium requires an existing native medium of the same class.", new
                    {
                        name,
                        kind
                    });
                medium = seed.Clone();
                medium.SetName(name);
                group.AddOutputMedium(medium);
                media.Add(name, medium);
                setter();
            }
            else if (paths.Contains("/spec/name") && !string.Equals(priorName, name, StringComparison.Ordinal))
            {
                if (media.ContainsKey(name))
                    throw new ApiException(409, "OUTJOB_MEDIUM_NAME_COLLISION", name);
                medium.SetName(name);
                if (!string.IsNullOrEmpty(priorName))
                    media.Remove(priorName);
                media[name] = medium;
                setter();
            }
            if (create || paths.Contains("/spec/output_path"))
            {
                medium.SetState_OutputPath(spec["output_path"]?.GetValue<string>() ?? "");
                setter();
            }
            var settings = medium.Settings() ?? throw new ApiException(422, "OUTPUT_MEDIUM_SETTINGS_UNAVAILABLE", name);
            var desiredSettings = resource["altium"]?["properties"]?["settings"]?.AsObject();
            if (desiredSettings is not null)
                ApplySettings(settings, desiredSettings, paths, create, setter);
            if ((create || paths.Contains("/spec/enabled")) && spec["enabled"]?.GetValue<bool>() == true)
            {
                group.SetTargetOutputMediumName(name);
                setter();
            }
        }
        var rawOutputers = Enumerable.Range(0, model.GetState_OutputerCount()).Select(i => IWSM_OutputJobDocumentHelper.GetState_Outputer(model, i)).Where(v => v is not null).Cast<IOutputer>().ToList();
        foreach (var resource in desired.Values.Where(r => changes.ContainsKey(r["address"]!.GetValue<string>()) && r["resource_type"]?.GetValue<string>() == "generator").OrderBy(r => r["address"]!.GetValue<string>(), StringComparer.Ordinal))
        {
            var address = resource["address"]!.GetValue<string>();
            var paths = changes[address];
            var create = creates.Contains(address);
            var spec = resource["spec"]!.AsObject();
            var name = Text(spec, "name");
            var nativeName = Text(spec, "native_generator");
            var documentPath = spec["settings"]?["document_path"]?.GetValue<string>() ?? "";
            var matches = rawOutputers.Where(v => { var x = (WS_Interfaces.IWSM_Outputer)(object)v; return x.DM_ViewName() == name && x.DM_GeneratorName() == nativeName && (x.DM_GetDocumentPath() ?? "") == documentPath; }).ToArray();
            if (matches.Length > 1)
                throw new ApiException(409, "OUTJOB_GENERATOR_IDENTITY_AMBIGUOUS", name);
            IOutputer raw;
            if (matches.Length == 0)
            {
                var category = spec["settings"]?["category"]?.GetValue<string>() ?? "";
                // Native readback exposes the enum-style category while the
                // registered outputer factory accepts the OUT-file category.
                // Preserve eOutput_* in IR, but project it only at creation.
                var registrationCategory = category.StartsWith("eOutput_", StringComparison.Ordinal) ? category["eOutput_".Length..] : category;
                raw = IWSM_OutputJobDocumentHelper.CreateOutputer(model, registrationCategory, nativeName, name) ?? throw new ApiException(422, "OUTJOB_GENERATOR_CREATE_FAILED", name);
                group.AddConfiguration((WS_Interfaces.IWSM_Outputer)(object)raw);
                rawOutputers.Add(raw);
                setter();
            }
            else
                raw = matches[0];
            var outputer = (WS_Interfaces.IWSM_Outputer)(object)raw;
            var mediumAddress = Text(spec, "media_address");
            var mediumName = Text(desired[mediumAddress]["spec"]!.AsObject(), "name");
            if (!media.TryGetValue(mediumName, out var medium))
                throw new ApiException(422, "OUTJOB_MEDIUM_REFERENCE_UNRESOLVED", mediumAddress);
            // These projected setters own their invalidation. AD's broader
            // BeginModifyOutputer/EndModifyOutputer scope rebuilds the
            // parameter bag and can discard untouched generator parameters.
            if (create || paths.Contains("/spec/enabled"))
            {
                if (spec["enabled"]?.GetValue<bool>() == true)
                {
                    if (!outputer.CanEnableForOutputMedium(medium))
                        throw new ApiException(422, "OUTPUT_CONTAINER_INCOMPATIBLE", name);
                    outputer.EnableForOutputMedium(mediumName);
                }
                else
                    outputer.DisableForOutputMedium(mediumName);
                setter();
            }
            if ((create || paths.Contains("/altium/properties/print_order")) && resource["altium"]?["properties"]?["print_order"]?.GetValue<int>() is int order)
            {
                outputer.SetPrintOrderForOutputMedium(mediumName, order);
                setter();
            }
            var variant = spec["variant_name"]?.GetValue<string>();
            if (paths.Contains("/spec/variant_name") || create && !string.IsNullOrEmpty(variant))
            {
                if (string.IsNullOrEmpty(variant))
                    outputer.DM_ClearConfigurationLevelVariant();
                else if (outputer.DM_SupportsVariants())
                    outputer.DM_SetConfigurationLevelVariant(variant);
                else
                    throw new ApiException(422, "OUTPUT_VARIANT_UNSUPPORTED", name);
                setter();
            }
            if (create || paths.Contains("/spec/settings/explicit_target_file"))
            {
                outputer.SetGenExplicitTargetFileName(spec["settings"]?["explicit_target_file"]?.GetValue<string>() ?? "");
                setter();
            }
            if (spec["settings"]?["parameters"] is JsonObject desiredParameters &&
                (create || paths.Any(path => path.StartsWith("/spec/settings/parameters/", StringComparison.Ordinal))))
            {
                // A generator's parameters are one native bag. Replacing it as
                // a collection is the only way to make removals and additions
                // exact; individual setters cannot delete stale parameters.
                outputer.DM_ClearParameters();
                setter();
                foreach (var pair in desiredParameters.OrderBy(value => value.Key, StringComparer.Ordinal))
                {
                    outputer.DM_AddParameter(pair.Key, pair.Value?["value"]?.GetValue<string>() ?? "");
                    setter();
                }
            }
        }
        var jobResource = desired.Values.SingleOrDefault(r => changes.ContainsKey(r["address"]!.GetValue<string>()) && r["resource_type"]?.GetValue<string>() == "release-setting");
        if (jobResource is not null)
        {
            var paths = changes[jobResource["address"]!.GetValue<string>()];
            var value = jobResource["spec"]?["value"]?.AsObject() ?? throw new ApiException(422, "OUTJOB_JOB_SETTING_INVALID", "job");
            if (paths.Contains("/spec/value/variant_name"))
            {
                model.SetState_VariantName(value["variant_name"]?.GetValue<string>() ?? "");
                setter();
            }
            if (paths.Contains("/spec/value/target_medium"))
            {
                group.SetTargetOutputMediumName(value["target_medium"]?.GetValue<string>() ?? "");
                setter();
            }
            if (paths.Contains("/spec/value/silent_file_generation") && value["silent_file_generation"]?.GetValue<bool>() is bool silent)
            {
                group.SetSilentFileGeneration(silent);
                setter();
            }
        }
    }

    private static void ApplySettings(WS_Interfaces.IWSM_OutputMediumSettings value, JsonObject spec, HashSet<string> paths, bool create, Action setter)
    {
        void Set(string path, Action action)
        {
            if (create || paths.Contains(path))
            {
                action();
                setter();
            }
        }
        Set("/altium/properties/settings/output_base_path", () => value.SetState_OutputBasePath(spec["output_base_path"]?.GetValue<string>() ?? ""));
        Set("/altium/properties/settings/release_managed", () => value.SetState_ReleaseManaged(spec["release_managed"]?.GetValue<bool>() == true));
        Set("/altium/properties/settings/output_filename_special_string", () => value.SetOutputFileNameSpecialString(spec["output_filename_special_string"]?.GetValue<string>() ?? ""));
        Set("/altium/properties/settings/output_filename", () => value.SetOutputFileName(spec["output_filename"]?.GetValue<string>() ?? ""));
        Set("/altium/properties/settings/output_filename_multi", () => value.SetOutputFileNameMulti(spec["output_filename_multi"]?.GetValue<string>() ?? ""));
        Set("/altium/properties/settings/use_output_name_for_multi", () => value.SetUseOutputNameForMulti(spec["use_output_name_for_multi"]?.GetValue<bool>() == true));
        Set("/altium/properties/settings/open_output", () => value.SetOpenOutput(spec["open_output"]?.GetValue<bool>() == true));
        Set("/altium/properties/settings/outputer_prefix", () => value.SetOutputFolder_OutputerPrefix(spec["outputer_prefix"]?.GetValue<string>() ?? ""));
        Set("/altium/properties/settings/outputer_value", () => value.SetOutputFolder_OutputerValue(spec["outputer_value"]?.GetValue<string>() ?? ""));
        Set("/altium/properties/settings/media_value", () => value.SetOutputFolder_MediaValue(spec["media_value"]?.GetValue<string>() ?? ""));
    }

    private static InputsValue Inputs(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".OutJob", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "OUTJOB_NOT_FOUND", path);
        var desired = config.RequireAllowedPath(Required(parameters, "desired_bundle_path"));
        var observed = config.RequireAllowedPath(Required(parameters, "observed_bundle_path"));
        if (!File.Exists(Path.Combine(desired, "manifest.json")) || !File.Exists(Path.Combine(observed, "manifest.json")))
            throw new ApiException(404, "OUTJOB_BUNDLE_NOT_FOUND", "Desired and observed roots require manifest.json.");
        return new(path, desired, observed, config.RequireAllowedPath(Required(parameters, "plan_path")));
    }
    private static JsonObject Build(InputsValue input) => OutJobPlanCore.Build(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot, Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot);
    private static Dictionary<string, JsonObject> Index(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).ToDictionary(r => r["address"]!.GetValue<string>(), r => r, StringComparer.Ordinal);
    private static Dictionary<string, string> ResourceHashes(JsonObject collections) => Index(collections).ToDictionary(pair => pair.Key, pair => SemanticResourceHash(pair.Value), StringComparer.Ordinal);
    private static string SemanticResourceHash(JsonObject resource)
    {
        var value = resource.DeepClone().AsObject();
        if (value["resource_type"]?.GetValue<string>() == "generator" && value["spec"] is JsonObject spec)
            spec.Remove("output_path");
        return DesignMerkle.QualifiedHash(value);
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Text(JsonObject value, string name) => value[name]?.GetValue<string>() is { Length: > 0 } text ? text : throw new ApiException(422, "OUTJOB_SPEC_FIELD_REQUIRED", name);
    private static void Fault(ref int setters, string? faultAfter)
    {
        setters++;
        if (faultAfter is not null && int.TryParse(faultAfter, out var requested) && setters >= requested)
            throw new ApiException(422, "OUTJOB_FORCED_FAULT", "Deliberate OutJob setter fault.", new
            {
                setters
            });
    }
    private static void Close(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null)
            IClientHelper.CloseDocument(client, document);
    }
    private static string QualifiedHash(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void RequireHash(string value, string label)
    {
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(char.IsAsciiHexDigit))
            throw new ApiException(400, "HASH_INVALID", label);
    }
    private static void Stamp(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = ProviderDocuments.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private sealed record InputsValue(string Path, string DesiredRoot, string ObservedRoot, string PlanPath);
}
