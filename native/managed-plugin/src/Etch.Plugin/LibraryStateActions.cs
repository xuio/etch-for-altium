using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using System.Diagnostics;
using System.Text.RegularExpressions;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Autonomous, fail-closed whole-library desired-state provider.</summary>
internal static class LibraryStateActions
{
    private const string BundleSchema = "org.etch.library-bundle";
    private const string LossSchema = "org.etch.library-loss-report";
    private const string PlanSchema = SavedPlanInputs.LibrarySchema;
    private const string StateSchema = "org.etch.library-state";
    private const string ReceiptSchema = "org.etch.library-apply-receipt";
    private const string AdoptionSchema = "org.etch.library-adoption-report";
    private const string Version = "1.0.0";
    // Bump only when native->bundle observation semantics change. Mutation,
    // review and transport changes must not invalidate a proven observation.
    private const string ObservationCodecFingerprint = "library-observation-v1-step-semantic-v2-angle-v1-schsave-v1-stable-id-v1";
    private sealed record Observation(JsonObject? Bundle, string NativeSha256, bool CacheHit, long ElapsedMs, string CachePath, string ContentHash, int ResourceCount, JsonObject LossReport, int StepExtractCount = 0, int StepCacheHits = 0, long BytesHashed = 0, int ComponentsExported = 0, int ComponentsReused = 0, int ComponentsRemoved = 0, bool Incremental = false);
    private sealed record Approval(string Address, string Risk, string? BeforeHash, string? AfterHash);
    private sealed record PlanSidecars(string? SummaryPath, string? ApprovalPath);

    private static class ObserveProfile
    {
        public static long SummaryMs, ModelsMs, InspectMs, SpecMs, WriteMs, HashMs, SetupMs, ShardMs, TotalMs;
        public static int Components, Primitives;
        public static void Reset()
        {
            SummaryMs = ModelsMs = InspectMs = SpecMs = WriteMs = HashMs = SetupMs = ShardMs = TotalMs = 0;
            Components = Primitives = 0;
        }
        public static JsonObject Snapshot()
        {
            var accounted = HashMs + SetupMs + SummaryMs + ModelsMs + InspectMs + SpecMs + ShardMs + WriteMs;
            return new()
            {
                ["hash_ms"] = HashMs,
                ["setup_ms"] = SetupMs,
                ["summary_ms"] = SummaryMs,
                ["models_ms"] = ModelsMs,
                ["inspect_ms"] = InspectMs,
                ["spec_ms"] = SpecMs,
                ["shard_ms"] = ShardMs,
                ["write_ms"] = WriteMs,
                ["total_ms"] = TotalMs,
                ["accounted_ms"] = accounted,
                ["residual_ms"] = Math.Max(0, TotalMs - accounted),
                ["components"] = Components,
                ["primitives"] = Primitives
            };
        }
    }

    internal static object Refresh(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.refresh params", "path", "bundle_path", "asset_directory", "layer_profile", "require_layer_profile", "require_complete", "disable_raw_step_cache", "disable_incremental_pull", "publication_registry_path", "publication_library_key", "artifact_path", "recycle_after", "allow_cache");
        var path = LibraryPath(parameters);
        using var stateLock = ProviderStateLock.Acquire(path, "library.refresh");
        var bundlePath = OptionalPath(parameters, "bundle_path");
        var assets = AssetDirectory(parameters, bundlePath, path);
        var recycleAfter = JsonFields.Bool(parameters, "recycle_after", false);
        AutomationModule.ReportActivity("library.refresh.open", $"Refreshing {Path.GetFileName(path)}", 0, 1, new
        {
            path,
            restart_safe = true
        });
        using var dialogExpectation = CandidateLibraryDialogExpectation.Arm("library.refresh", path);
        Observation Observe(bool allowCache) => ObserveBundle(client, path, assets, parameters.TryGetProperty("layer_profile", out var profile) ? profile : null,
            JsonFields.Bool(parameters, "require_layer_profile", false), allowCache, disableRawStepCache: JsonFields.Bool(parameters, "disable_raw_step_cache", false), disableIncrementalPull: JsonFields.Bool(parameters, "disable_incremental_pull", false));
        // allow_cache (daily etch pull): the observed state a verified converge/plan already
        // recorded for these exact library bytes is as exact as a fresh read, if its models
        // are still in the asset directory. Release/evidence refreshes keep the fresh read.
        var observation = Observe(JsonFields.Bool(parameters, "allow_cache", false));
        if (observation.CacheHit && !CachedAssetsPresent(observation, assets))
            observation = Observe(false);
        var complete = observation.LossReport["complete"]!.GetValue<bool>();
        if (bundlePath is not null && !string.Equals(Path.GetFullPath(bundlePath), Path.GetFullPath(observation.CachePath), StringComparison.OrdinalIgnoreCase))
        {
            OutputFolderCore.RefuseDesignFile(bundlePath, "bundle_path");     // backstop for direct /v1/jobs callers
            File.Copy(observation.CachePath, bundlePath, true);
        }
        AutomationModule.ReportActivity("library.refresh.complete", complete ? "Canonical library bundle exported" : "Library export has loss blockers", 1, 1, new
        {
            path,
            bundle_path = bundlePath,
            complete,
            restart_safe = true,
            recycle_after = recycleAfter
        });
        if (JsonFields.Bool(parameters, "require_complete", false) && !complete)
            throw new ApiException(422, "LIBRARY_EXPORT_INCOMPLETE", "Native library contains state not covered by the managed codecs.", new
            {
                path,
                bundle_path = bundlePath,
                loss_report = observation.LossReport
            });
        var publicationPath = OptionalPath(parameters, "publication_registry_path");
        if (publicationPath is not null && complete)
        {
            var libraryKey = JsonFields.String(parameters, "publication_library_key") ?? path;
            var publication = File.Exists(publicationPath) ? ProviderDocuments.Read(publicationPath) : new JsonObject();
            SheetDrawingPlanCore.PublishLibraryHash(publication, libraryKey, observation.ContentHash.StartsWith("sha256:", StringComparison.Ordinal) ? observation.ContentHash : "sha256:" + observation.ContentHash, HashFile(path));
            ProviderDocuments.Write(publicationPath, publication);
        }
        if (recycleAfter)
            ScheduleWorkerRecycle(path, complete);
        return new
        {
            status = complete ? "refreshed" : "blocked",
            path,
            native_sha256 = HashFile(path),
            cache_hit = observation.CacheHit,
            bundle_path = bundlePath,
            bundle_hash = observation.ContentHash.StartsWith("sha256:", StringComparison.Ordinal) ? observation.ContentHash : "sha256:" + observation.ContentHash,
            complete,
            resource_count = observation.ResourceCount,
            models_extracted = observation.StepExtractCount,
            models_skipped = observation.StepCacheHits,
            bytes_hashed = observation.BytesHashed,
            step_extract_count = observation.StepExtractCount,
            step_cache_hits = observation.StepCacheHits,
            components_exported = observation.ComponentsExported,
            components_reused = observation.ComponentsReused,
            components_removed = observation.ComponentsRemoved,
            incremental = observation.Incremental,
            publication_registry_path = publicationPath,
            recycle_scheduled = recycleAfter,
            observe_profile = ObserveProfile.Snapshot(),
            loss_report = observation.LossReport,
            authority = "single-session managed native library census to canonical exact provider state"
        };
    }

    internal static object Canonicalize(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.state.canonicalize params", "input_path", "output_path", "artifact_path");
        var inputPath = RequiredPath(parameters, "input_path");
        var outputPath = RequiredPath(parameters, "output_path");
        if (!File.Exists(inputPath))
            throw new ApiException(404, "LIBRARY_STATE_INPUT_NOT_FOUND", inputPath);
        JsonNode source;
        try
        {
            source = JsonNode.Parse(File.ReadAllText(inputPath)) ?? throw new JsonException("empty JSON document");
        }
        catch (Exception exception) when (exception is JsonException or IOException) { throw new ApiException(400, "LIBRARY_STATE_JSON_INVALID", exception.Message); }
        if (source is not JsonObject input)
            throw new ApiException(400, "LIBRARY_STATE_JSON_INVALID", "Canonical provider documents must be JSON objects.");
        var canonical = CanonicalNode(input).AsObject();
        canonical["content_hash"] = "sha256:" + CanonicalHash(canonical);
        WriteJson(outputPath, canonical);
        return new
        {
            status = "canonicalized",
            input_path = inputPath,
            output_path = outputPath,
            content_hash = canonical["content_hash"]!.GetValue<string>(),
            side_effect_free = true,
            altium_object_model_access = false,
            authority = "native provider canonicalizer; no document open and no Altium object-model access"
        };
    }

    internal static object Import(IClient client, JsonElement parameters)
    {
        // The observed bundle is never changed after the read, so its whole-bundle hash (used by the state and the
        // adoption report) is computed once; desired, state and report change after their first hash and are never frozen.
        using var frozenHashes = FrozenHashScope.Begin();
        JsonFields.Only(parameters, "library.import params", "path", "desired_bundle_path", "state_path", "adoption_report_path", "asset_directory", "layer_profile", "require_layer_profile", "ownership", "ownership_overrides", "artifact_path");
        var path = LibraryPath(parameters);
        using var stateLock = ProviderStateLock.Acquire(path, "library.import");
        var desiredPath = RequiredPath(parameters, "desired_bundle_path");
        var statePath = RequiredPath(parameters, "state_path");
        var reportPath = RequiredPath(parameters, "adoption_report_path");
        Etch.ProviderData.OutputFolderCore.RefuseDesignFile(reportPath, "adoption_report_path");
        var assetDirectory = AssetDirectory(parameters, desiredPath, path);
        var before = HashFile(path);
        var defaultOwnership = JsonFields.String(parameters, "ownership", "imported") ?? "imported";
        RequireOwnership(defaultOwnership, "ownership");
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parameters.TryGetProperty("ownership_overrides", out var overrideElement))
        {
            if (overrideElement.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "LIBRARY_OWNERSHIP_INVALID", "ownership_overrides must be an address-to-mode object.");
            foreach (var property in overrideElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                    throw new ApiException(400, "LIBRARY_OWNERSHIP_INVALID", property.Name);
                var mode = property.Value.GetString()!;
                RequireOwnership(mode, property.Name);
                if (!overrides.TryAdd(property.Name, mode))
                    throw new ApiException(400, "LIBRARY_OWNERSHIP_INVALID", property.Name);
            }
        }
        AutomationModule.ReportActivity("library.import.refresh", $"Importing {Path.GetFileName(path)} without mutation", 0, 1, new
        {
            path,
            restart_safe = true
        });
        using var dialogExpectation = CandidateLibraryDialogExpectation.Arm("library.import", path);
        var observed = BuildBundle(client, path, assetDirectory, parameters.TryGetProperty("layer_profile", out var profile) ? profile : null, JsonFields.Bool(parameters, "require_layer_profile", false));
        Freeze(observed);
        var after = HashFile(path);
        if (before != after)
            throw new ApiException(422, "LIBRARY_IMPORT_MUTATED_NATIVE", "Read-only import changed the native library hash.", new
            {
                before,
                after
            });
        var resources = observed["resources"]!.AsArray();
        var addresses = resources.Select(value => value!["address"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var unknown = overrides.Keys.Where(value => !addresses.Contains(value)).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
            throw new ApiException(400, "LIBRARY_OWNERSHIP_ADDRESS_UNKNOWN", "Ownership overrides reference resources absent from the native library.", new
            {
                addresses = unknown
            });
        var complete = observed["loss_report"]!["complete"]!.GetValue<bool>();
        if (!complete)
        {
            var blocked = AdoptionReport("blocked", path, before, after, observed, null, null, defaultOwnership, overrides, assetDirectory);
            WriteCanonical(reportPath, blocked);
            return new
            {
                status = "blocked",
                path,
                native_sha256 = before,
                adoption_report_path = reportPath,
                complete = false,
                loss_report = observed["loss_report"],
                native_mutations = 0,
                authority = "fresh native refresh with hash-before/hash-after proof; incomplete exports are not adopted"
            };
        }
        var desired = observed.DeepClone().AsObject();
        desired["source_snapshot"] = new JsonObject { { "kind", "native-library-import" }, { "native_sha256", before } };
        foreach (var resource in desired["resources"]!.AsArray())
        {
            var address = resource!["address"]!.GetValue<string>();
            resource["ownership"] = overrides.GetValueOrDefault(address, defaultOwnership);
        }
        desired["content_hash"] = "sha256:" + CanonicalHash(desired);
        var state = State(desired, observed, null, false);
        var report = AdoptionReport("adopted", path, before, after, observed, desired, state, defaultOwnership, overrides, assetDirectory);
        WriteCanonical(desiredPath, desired);
        WriteCanonical(statePath, state);
        WriteCanonical(reportPath, report);
        AutomationModule.ReportActivity("library.import.complete", "Library desired/state adoption artifacts published", 1, 1, new
        {
            path,
            restart_safe = true
        });
        var counts = OwnershipCounts(desired);
        return new
        {
            status = "adopted",
            path,
            native_sha256 = before,
            desired_bundle_path = desiredPath,
            state_path = statePath,
            adoption_report_path = reportPath,
            asset_directory = assetDirectory,
            desired_hash = "sha256:" + CanonicalHash(desired),
            state_hash = "sha256:" + CanonicalHash(state),
            resource_count = resources.Count,
            asset_count = desired["assets"]!.AsArray().Count,
            ownership_counts = counts,
            native_mutations = 0,
            complete = true,
            authority = "fresh native refresh plus content-addressed asset extraction and atomic host-artifact publication; hash-before/hash-after proves zero native mutation"
        };
    }

    internal static object Plan(IClient client, JsonElement parameters) => WithFrozenHashes(() => PlanFrozen(client, parameters));

    private static object PlanFrozen(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.state.plan params", "path", "desired_bundle_path", "prior_state_path", "plan_path", "summary_path", "approval_output_path", "asset_directory", "allow_delete", "approvals", "approvals_path", "response_mode", "layer_profile", "require_layer_profile", "artifact_path");
        var path = LibraryPath(parameters);
        using var stateLock = ProviderStateLock.Acquire(path, "library.state.plan");
        var desiredPath = RequiredPath(parameters, "desired_bundle_path");
        var planPath = OptionalPath(parameters, "plan_path");
        var assetDirectory = AssetDirectory(parameters, null, path);
        var allowDelete = JsonFields.Bool(parameters, "allow_delete", false);
        var requireLayerProfile = JsonFields.Bool(parameters, "require_layer_profile", false);
        JsonElement? layerProfile = parameters.TryGetProperty("layer_profile", out var profile) ? profile : null;
        var kind = path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) ? "PcbLib" : "SchLib";
        var resolvedProfile = ResolveLayerProfile(layerProfile, kind, requireLayerProfile);
        var approvals = ParseApprovals(parameters);
        var priorPath = OptionalPath(parameters, "prior_state_path");
        var nativeSha = HashFile(path);
        var desiredSha = HashFile(desiredPath);
        var priorSha = priorPath is not null && File.Exists(priorPath) ? HashFile(priorPath) : "";
        var approvalHash = CanonicalHash(new JsonArray(approvals.Select(value => (JsonNode)ApprovalNode(value.Address, value.Risk, value.BeforeHash, value.AfterHash)).ToArray()));
        var observedCachePath = ObservedCachePath(path, nativeSha, resolvedProfile, assetDirectory);
        var bindingPath = PlanBindingPath(assetDirectory, nativeSha, desiredSha, priorSha, allowDelete, approvalHash, resolvedProfile, path);
        var summaryOnly = string.Equals(JsonFields.String(parameters, "response_mode", "full"), "summary", StringComparison.Ordinal);
        if (summaryOnly && TryReplayPlan(bindingPath, nativeSha, desiredSha, priorSha, allowDelete, planPath, OptionalPath(parameters, "summary_path"), OptionalPath(parameters, "approval_output_path"), out var replayed))
            return replayed;
        var observation = ObserveBundle(client, path, assetDirectory, layerProfile, requireLayerProfile, allowCache: true);
        var desired = ReadCanonical(desiredPath, BundleSchema);
        RequireComplete(desired, "desired");
        Freeze(desired);
        var observed = observation.Bundle ?? ReadCanonical(observation.CachePath, BundleSchema);
        RequireComplete(observed, "observed");
        Freeze(observed);
        JsonObject? prior = null;
        if (priorPath is not null && File.Exists(priorPath))
        {
            prior = ReadCanonical(priorPath, StateSchema);
            RequireStateKind(prior, desired, priorPath);
            Freeze(prior);
        }
        RequireLayerProfileMatch(desired, observed);
        var plan = CreatePlan(desired, observed, prior, allowDelete, approvals);
        StorePlanBinding(bindingPath, plan, nativeSha, desiredSha, priorSha, allowDelete, path, desiredPath, observation.CachePath);
        if (planPath is not null)
            WriteCanonical(planPath, plan);
        return PlanResult(parameters, path, desiredPath, planPath, EmitPlanSidecars(parameters, plan, "plan"), plan, observation.NativeSha256, observation.CacheHit, planReplayed: false, observation.CachePath, observation.ElapsedMs);
    }

    internal static object Apply(IClient client, JsonElement parameters) => ConvergeCore(client, parameters, requirePlan: true);
    internal static object Converge(IClient client, JsonElement parameters) => ConvergeCore(client, parameters, requirePlan: false);

    private static object ConvergeCore(IClient client, JsonElement parameters, bool requirePlan)
        => WithFrozenHashes(() => ConvergeCoreFrozen(client, parameters, requirePlan));

    /// <summary>A frozen-hash scope for a method body (see <see cref="WithFrozenHashes"/>); a nested scope reuses the outer one.</summary>
    private readonly struct FrozenHashScope : IDisposable
    {
        private readonly bool _owner;
        private FrozenHashScope(bool owner) => _owner = owner;
        internal static FrozenHashScope Begin()
        {
            if (_frozenHashes is not null)
                return new FrozenHashScope(false);
            _frozenHashes = new Dictionary<JsonNode, string?>(ReferenceEqualityComparer.Instance);
            return new FrozenHashScope(true);
        }
        public void Dispose()
        {
            if (_owner)
                _frozenHashes = null;
        }
    }

    private static object WithFrozenHashes(Func<object> action)
    {
        _frozenHashes = new Dictionary<JsonNode, string?>(ReferenceEqualityComparer.Instance);
        try
        {
            return action();
        }
        finally
        {
            _frozenHashes = null;
        }
    }

    internal static object Review(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.state.review params", "path", "desired_bundle_path", "prior_state_path", "plan_path", "review_path", "output_directory", "asset_directory", "allow_delete", "approvals", "layer_profile", "require_layer_profile", "width", "height", "force", "views", "layers", "formats", "artifact_path");
        var path = LibraryPath(parameters);
        var supplied = ApprovalInputGuard.Plan(() => SavedPlanInputs.Library(RequiredPath(parameters, "plan_path")));
        using var stateLock = ProviderStateLock.Acquire(path, "library.state.review");
        var desiredPath = RequiredPath(parameters, "desired_bundle_path");
        var desired = ReadCanonical(desiredPath, BundleSchema);
        RequireComplete(desired, "desired");
        var reviewPath = RequiredPath(parameters, "review_path");
        var outputDirectory = RequiredPath(parameters, "output_directory");
        var beforeNative = HashFile(path);
        var observation = ObserveBundle(client, path, AssetDirectory(parameters, null, path), parameters.TryGetProperty("layer_profile", out var profile) ? profile : null, JsonFields.Bool(parameters, "require_layer_profile", false), allowCache: true);
        var observed = observation.Bundle ?? ReadCanonical(observation.CachePath, BundleSchema);
        RequireComplete(observed, "observed");
        JsonObject? prior = null;
        var priorPath = OptionalPath(parameters, "prior_state_path");
        if (priorPath is not null && File.Exists(priorPath))
        {
            prior = ReadCanonical(priorPath, StateSchema);
            RequireStateKind(prior, desired, priorPath);
        }
        RequireLayerProfileMatch(desired, observed);
        var calculated = CreatePlan(desired, observed, prior, JsonFields.Bool(parameters, "allow_delete", false), ParseApprovals(parameters));
        if (CanonicalHash(supplied) != CanonicalHash(calculated))
            throw new ApiException(409, "LIBRARY_PLAN_STALE", "The reviewed plan no longer matches fresh desired/native state.", new
            {
                expected = "sha256:" + CanonicalHash(supplied),
                actual = "sha256:" + CanonicalHash(calculated)
            });
        var names = observed["resources"]!.AsArray().Select(value => value!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var requested = supplied["summary"]!["render_targets"]!["before"]!.AsArray().Select(value => value!.GetValue<string>()).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var targets = requested.Where(names.Contains).ToArray();
        var unavailable = requested.Where(value => !names.Contains(value)).ToArray();
        object? renderResult = null;
        if (targets.Length > 0)
        {
            var render = new JsonObject { { "path", path }, { "output_directory", outputDirectory } };
            if (desired["library_kind"]!.GetValue<string>() == "PcbLib")
                render["components"] = new JsonArray(targets.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            else
            {
                var partCounts = observed["resources"]!.AsArray().ToDictionary(
                    value => value!["name"]!.GetValue<string>(),
                    value => value!["spec"]?["part_count"]?.GetValue<int>() ?? 1,
                    StringComparer.Ordinal);
                render["symbols"] = new JsonArray(targets.Select(value => (JsonNode)new JsonObject
                {
                    ["name"] = value,
                    ["parts"] = partCounts[value]
                }).ToArray());
            }
            foreach (var field in new[] { "width", "height", "force", "views", "layers", "formats" })
                if (parameters.TryGetProperty(field, out var value))
                    render[field] = JsonNode.Parse(value.GetRawText());
            renderResult = RenderActions.RenderLibrary(client, JsonElementOf(render));
        }
        var afterNative = HashFile(path);
        if (beforeNative != afterNative)
            throw new ApiException(422, "LIBRARY_REVIEW_MUTATED_NATIVE", "Changed-only review rendering mutated the native library.", new
            {
                before = beforeNative,
                after = afterNative
            });
        var review = new JsonObject { { "schema", "org.etch.library-plan-review" }, { "version", Version }, { "status", "reviewed" }, { "path", path }, { "native_sha256", afterNative }, { "plan_hash", "sha256:" + CanonicalHash(supplied) }, { "desired_hash", supplied["desired_hash"]!.DeepClone() }, { "observed_hash", supplied["observed_hash"]!.DeepClone() }, { "property_change_count", supplied["summary"]!["property_change_count"]!.DeepClone() }, { "electrical_risk_count", supplied["summary"]!["electrical_risk_count"]!.DeepClone() }, { "render_targets", new JsonArray(targets.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) }, { "unavailable_before_targets", new JsonArray(unavailable.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) }, { "render_result", renderResult is null ? null : JsonSerializer.SerializeToNode(renderResult, JsonOptions.Default) }, { "side_effect_free", true }, { "authority", "fresh hash-bound native replan plus affected-resource-only Altium native rendering" } };
        review["content_hash"] = "sha256:" + CanonicalHash(review);
        WriteJson(reviewPath, review);
        return new
        {
            status = "reviewed",
            path,
            review_path = reviewPath,
            plan_hash = "sha256:" + CanonicalHash(supplied),
            native_sha256 = afterNative,
            render_target_count = targets.Length,
            unavailable_before_target_count = unavailable.Length,
            render_result = renderResult,
            side_effect_free = true,
            authority = "fresh hash-bound native replan plus affected-resource-only Altium native rendering"
        };
    }

    internal static object CaptureGenerator(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.generator.capture params", "path", "bundle_path", "asset_directory", "layer_profile", "require_layer_profile", "generator", "inputs", "capability_fingerprint", "artifact_path");
        var path = LibraryPath(parameters);
        using var stateLock = ProviderStateLock.Acquire(path, "library.generator.capture");
        var bundlePath = RequiredPath(parameters, "bundle_path");
        if (!parameters.TryGetProperty("inputs", out var inputs))
            throw new ApiException(400, "GENERATOR_INPUTS_REQUIRED", "inputs");
        var bundle = BuildBundle(client, path, AssetDirectory(parameters, bundlePath, path), parameters.TryGetProperty("layer_profile", out var profile) ? profile : null, JsonFields.Bool(parameters, "require_layer_profile", false));
        RequireComplete(bundle, "generator baseline");
        var generator = JsonFields.String(parameters, "generator", "altium-native")!;
        var defaultFingerprint = typeof(LibraryStateActions).Assembly.GetName().Version?.ToString() ?? "managed-plugin";
        var fingerprint = JsonFields.String(parameters, "capability_fingerprint", defaultFingerprint)!;
        var inputNode = JsonNode.Parse(inputs.GetRawText())!;
        var source = new JsonObject { { "schema", "org.etch.library-generator-source" }, { "version", Version }, { "generator", generator }, { "capability_fingerprint", fingerprint }, { "input_hash", "sha256:" + CanonicalHash(inputNode) }, { "cache_key", "sha256:" + CanonicalHash(new JsonObject { { "generator", generator }, { "capability_fingerprint", fingerprint }, { "inputs", inputNode.DeepClone() } }) }, { "baseline_bundle_hash", "sha256:" + CanonicalHash(bundle) }, { "inputs", inputNode }, { "deltas", new JsonArray() } };
        source["content_hash"] = "sha256:" + CanonicalHash(source);
        bundle["generator_sources"] = new JsonArray(source);
        WriteCanonical(bundlePath, bundle);
        return new
        {
            status = "captured",
            path,
            bundle_path = bundlePath,
            bundle_hash = "sha256:" + CanonicalHash(bundle),
            generator_source = source,
            authority = "native generator output re-exported as a content-addressed desired-state data source"
        };
    }

    internal static object Recover(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.recover params", "path", "mode");
        var path = LibraryPath(parameters);
        var root = JournalRoot(path);
        Directory.CreateDirectory(root);
        var mode = JsonFields.String(parameters, "mode", "inspect") ?? "inspect";
        var rows = new List<object>();
        var journalPaths = EtchSidecars.ReadRoots(Path.GetDirectoryName(path)!, EtchSidecars.LibraryTransactions)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*.json").OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
            .ToList();
        foreach (var journalPath in journalPaths)
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(journalPath));
            var row = document.RootElement;
            var status = JsonFields.String(row, "status") ?? "unknown";
            var staging = JsonFields.String(row, "staging_path");
            var backup = JsonFields.String(row, "backup_path");
            var published = JsonFields.Bool(row, "published", false);
            if (mode == "rollback" && status is not ("complete" or "rolled-back"))
            {
                Close(client, path);
                if (published && backup is not null && File.Exists(backup))
                    File.Copy(backup, path, true);
                if (staging is not null && File.Exists(staging))
                {
                    Close(client, staging);
                    File.Delete(staging);
                }
                var updated = JsonNode.Parse(File.ReadAllText(journalPath))!.AsObject();
                updated["status"] = "rolled-back";
                updated["completed_utc"] = DateTimeOffset.UtcNow;
                WriteJson(journalPath, updated);
                status = "rolled-back";
            }
            rows.Add(new
            {
                journal_path = journalPath,
                status,
                staging_path = staging,
                backup_path = backup,
                published,
                staging_exists = staging is not null && File.Exists(staging),
                backup_exists = backup is not null && File.Exists(backup)
            });
        }
        return new
        {
            status = "inspected",
            path,
            mode,
            transaction_count = rows.Count,
            transactions = rows,
            authority = "durable library transaction journals; staging is never inferred as published"
        };
    }

    private static object ConvergeCoreFrozen(IClient client, JsonElement parameters, bool requirePlan)
    {
        JsonFields.Only(parameters, requirePlan ? "library.state.apply params" : "library.converge params", "path", "desired_bundle_path", "prior_state_path", "plan_path", "summary_path", "approval_output_path", "state_path", "receipt_path", "approval_path", "attribution_ledger_path", "asset_directory", "allow_delete", "approvals", "approvals_path", "layer_profile", "require_layer_profile", "artifact_path", "approve_electrical_risks");
        var path = LibraryPath(parameters);
        if (!requirePlan && ServerConfig.Load().IsReleasePath(path))
            throw new ApiException(409, "RELEASE_ROOT_REQUIRES_PLAN", "This library is under a release root; use the audited chain (etch apply --plan).", new
            {
                path
            });
        if (requirePlan)
            ApprovalAttributionActions.Preflight(parameters);
        var suppliedPlan = requirePlan ? ApprovalInputGuard.Plan(() => SavedPlanInputs.Library(RequiredPath(parameters, "plan_path"))) : null;
        OutputFolders.Prepare(parameters, ServerConfig.Load(), "summary_path", "approval_output_path", "state_path", "receipt_path", "attribution_ledger_path", "artifact_path");
        using var stateLock = ProviderStateLock.Acquire(path, requirePlan ? "library.state.apply" : "library.converge");
        using var profApply = Prof.Span("library.apply");
        var timings = new JsonObject();
        JobPhases.Begin();
        var phase = Stopwatch.StartNew();
        _hashTicks = 0;
        _hashCalls = 0;
        // One profiler span per Mark-delimited stage; the job span closes a stage left open by an early return or error.
        var profStage = Prof.Span("library.apply.read_desired");
        void Mark(string name)
        {
            timings[name] = phase.ElapsedMilliseconds;
            phase.Restart();
            profStage.Dispose();
            profStage = default;
        }
        var desiredPath = RequiredPath(parameters, "desired_bundle_path");
        var desired = ReadCanonical(desiredPath, BundleSchema);
        RequireComplete(desired, "desired");
        Freeze(desired);
        Mark("read_desired");
        profStage = Prof.Span("library.apply.observe");
        var allowDelete = JsonFields.Bool(parameters, "allow_delete", false);
        var requireLayerProfile = JsonFields.Bool(parameters, "require_layer_profile", false);
        var receiptPath = OptionalPath(parameters, "receipt_path");
        var statePath = OptionalPath(parameters, "state_path");
        var priorPath = OptionalPath(parameters, "prior_state_path");
        var attribution = requirePlan ? ApprovalAttributionActions.Require(parameters, suppliedPlan!) : null;
        if (requirePlan && receiptPath is null)
            throw new ApiException(400, "RECEIPT_PATH_REQUIRED", "Attributed apply requires receipt_path.");
        if (receiptPath is not null && File.Exists(receiptPath))
        {
            var priorReceipt = ReadCanonical(receiptPath, ReceiptSchema);
            var receiptState = priorReceipt["state_hash"]?.GetValue<string>();
            bool StateMatches(string? candidate) => candidate is null || (File.Exists(candidate) && receiptState == "sha256:" + CanonicalHash(ReadCanonical(candidate, StateSchema)));
            var desiredMatches = priorReceipt["desired_hash"]?.GetValue<string>() == "sha256:" + CanonicalHash(desired);
            var planMatches = !requirePlan || priorReceipt["plan_hash"]?.GetValue<string>() == "sha256:" + CanonicalHash(suppliedPlan!);
            var nativeSha = HashFile(path);
            if (desiredMatches && planMatches && priorReceipt["native_sha256_after"]?.GetValue<string>() == nativeSha && StateMatches(statePath) && StateMatches(priorPath))
            {
                if (suppliedPlan is not null)
                    EmitPlanSidecars(parameters, suppliedPlan, "apply");
                return new
                {
                    status = "converged",
                    changed = false,
                    replayed = true,
                    path,
                    native_sha256 = nativeSha,
                    source_snapshot = desired["source_snapshot"]?.DeepClone(),
                    plan_hash = priorReceipt["plan_hash"]!.GetValue<string>(),
                    receipt_path = receiptPath,
                    state_path = statePath,
                    state_lineage = priorReceipt["state_lineage"]?.GetValue<string>(),
                    state_serial = priorReceipt["state_serial"]?.GetValue<int>(),
                    operation_count = 0,
                    altium_object_model_access = false,
                    authority = "hash-bound durable convergence receipt replay; Altium object model not touched"
                };
            }
        }
        var executionAssetDirectory = AssetDirectory(parameters, null, path);
        var initial = ObserveBundle(client, path, executionAssetDirectory, parameters.TryGetProperty("layer_profile", out var profile) ? profile : null, requireLayerProfile, allowCache: true);
        var observed = initial.Bundle ?? ReadCanonical(initial.CachePath, BundleSchema);
        RequireComplete(observed, "observed");
        Freeze(observed);
        Mark("observe");
        profStage = Prof.Span("library.apply.plan");
        JsonObject? prior = null;
        if (priorPath is not null && File.Exists(priorPath))
        {
            prior = ReadCanonical(priorPath, StateSchema);
            RequireStateKind(prior, desired, priorPath);
            Freeze(prior);
        }
        RequireLayerProfileMatch(desired, observed);
        var approvals = ParseApprovals(parameters);
        var calculated = CreatePlan(desired, observed, prior, allowDelete, approvals);
        // What library.state.plan would have returned (risk rows still blocked): the client shows it.
        var reviewedPlan = calculated;
        // Daily etch apply: approve exactly the electrical-risk tuples this fresh plan asks for, in the
        // same job (the client used to run library.state.plan first and send them back). Never for the
        // audited library.state.apply chain; release roots are refused above.
        var autoApproved = 0;
        if (!requirePlan && JsonFields.Bool(parameters, "approve_electrical_risks", false))
        {
            var required = calculated["operations"]!.AsArray().OfType<JsonObject>()
                .SelectMany(operation => operation["required_approvals"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Select(value => new Approval(value["address"]!.GetValue<string>(), value["risk"]!.GetValue<string>(), value["before_hash"]?.GetValue<string>(), value["after_hash"]?.GetValue<string>()))
                .Distinct()
                .ToArray();
            if (required.Length > 0)
            {
                approvals = approvals.Concat(required).Distinct().ToArray();
                autoApproved = required.Length;
                calculated = CreatePlan(desired, observed, prior, allowDelete, approvals);
            }
        }
        JsonObject plan;
        if (requirePlan)
        {
            if (CanonicalHash(suppliedPlan!) != CanonicalHash(calculated))
                throw new ApiException(409, "LIBRARY_PLAN_STALE", "The reviewed plan no longer matches fresh desired/native state.", new
                {
                    expected = "sha256:" + CanonicalHash(suppliedPlan!),
                    actual = "sha256:" + CanonicalHash(calculated)
                });
            plan = suppliedPlan!;
        }
        else
            plan = calculated;
        if (plan["blockers"]!.AsArray().Count > 0)
            throw new ApiException(409, "LIBRARY_PLAN_BLOCKED", "Plan contains conflicts or protected deletions.", plan["blockers"]);
        Mark("plan");
        profStage = Prof.Span("library.apply.journal_prepare");
        var changes = plan["operations"]!.AsArray().Where(value => value!["action"]!.GetValue<string>() is "create" or "update" or "move" or "delete").ToArray();
        if (changes.Length == 0)
        {
            var nextState = State(desired, observed, prior, true);
            var receipt = Receipt(path, desired, observed, observed, initial.NativeSha256, plan, nextState, Array.Empty<object>(), "converged", null);
            if (attribution is not null)
                ApprovalAttributionActions.Attach(receipt, attribution);
            if (receiptPath is not null)
                WriteCanonical(receiptPath, receipt);
            if (statePath is not null)
                WriteCanonical(statePath, nextState);
            EmitPlanSidecars(parameters, plan, "apply");
            if (attribution is not null)
                ApprovalAttributionActions.Commit(attribution, receiptPath!, receipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "converged",
                changed = false,
                path,
                native_sha256 = HashFile(path),
                source_snapshot = desired["source_snapshot"]?.DeepClone(),
                plan_hash = "sha256:" + CanonicalHash(plan),
                receipt_path = receiptPath,
                state_path = statePath,
                state_lineage = nextState["lineage"]!.GetValue<string>(),
                state_serial = nextState["serial"]!.GetValue<int>(),
                operation_count = 0,
                auto_approved = autoApproved,
                plan = reviewedPlan
            };
        }
        var transactionId = Guid.NewGuid().ToString("N");
        var journalPath = Path.Combine(JournalRoot(path), transactionId + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        var inPlaceSchLib = desired["library_kind"]!.GetValue<string>() == "SchLib";
        var stagingRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Staging);
        Directory.CreateDirectory(stagingRoot);
        var staging = inPlaceSchLib ? path : Path.Combine(stagingRoot, Path.GetFileNameWithoutExtension(path) + "." + transactionId + Path.GetExtension(path));
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + transactionId + ".library-state.bak");
        Mark("journal_prepare");
        profStage = Prof.Span("library.apply.close_backup_stage");
        var journal = new JsonObject { { "schema", "org.etch.library-transaction" }, { "version", Version }, { "transaction_id", transactionId }, { "path", path }, { "staging_path", inPlaceSchLib ? null : staging }, { "mutation_mode", inPlaceSchLib ? "hash-bound-in-place-schlib" : "staged-copy" }, { "backup_path", backup }, { "desired_hash", "sha256:" + CanonicalHash(desired) }, { "plan_hash", "sha256:" + CanonicalHash(plan) }, { "status", "starting" }, { "published", false }, { "created_utc", DateTimeOffset.UtcNow } };
        WriteJson(journalPath, journal);
        try
        {
            AutomationModule.ReportActivity("library.apply.stage", inPlaceSchLib ? "Creating hash-bound SchLib backup" : "Creating local transactional library copy", 0, changes.Length, new
            {
                path,
                staging = inPlaceSchLib ? null : staging,
                restart_safe = true
            });
            Close(client, path);
            File.Copy(path, backup, false);
            if (!inPlaceSchLib)
                File.Copy(path, staging, false);
            Mark("close_backup_stage");
            profStage = Prof.Span("library.apply.prepare_operations");
            journal["status"] = "applying";
            WriteJson(journalPath, journal);
            var desiredResources = desired["resources"]!.AsArray().ToDictionary(value => value!["address"]!.GetValue<string>(), value => value!.AsObject(), StringComparer.Ordinal);
            var observedResources = observed["resources"]!.AsArray().ToDictionary(value => value!["address"]!.GetValue<string>(), value => value!.AsObject(), StringComparer.Ordinal);
            var nativeOperations = new JsonArray();
            foreach (var change in changes)
            {
                var address = change!["address"]!.GetValue<string>();
                var action = change["action"]!.GetValue<string>();
                if (action == "delete")
                    nativeOperations.Add(new JsonObject { { "action", "delete" }, { "name", change["name"]!.GetValue<string>() } });
                else
                {
                    var resource = desiredResources[address];
                    var observedAddress = action == "move" ? change["from_address"]!.GetValue<string>() : address;
                    observedResources.TryGetValue(observedAddress, out var observedResource);
                    var operation = EffectiveSpec(resource, observedResource);
                    operation["action"] = action == "move" ? "update" : action;
                    operation["name"] = action == "move" ? change["from_name"]!.GetValue<string>() : resource["name"]!.GetValue<string>();
                    if (action == "move")
                        operation["target_name"] = resource["name"]!.GetValue<string>();
                    if (desired["library_kind"]!.GetValue<string>() == "PcbLib")
                    {
                        HydrateExecutionAssets(operation, desired, executionAssetDirectory);
                        if (action == "update" && observedResource is not null && DescriptionOnly(observedResource["spec"]!.AsObject(), operation))
                            operation["description_only"] = true;
                    }
                    nativeOperations.Add(operation);
                }
            }
            // The only delete that needs no allow_delete is Altium's new-SchLib placeholder (planned above).
            var deletes = changes.Where(value => value!["action"]!.GetValue<string>() == "delete").ToArray();
            var placeholderOnly = deletes.Length > 0 && deletes.All(value => value!["reason"]?.GetValue<string>() == SchLibPlaceholderCore.PlanReason);
            var nativeRequest = new JsonObject { { "path", staging }, { "expected_sha256", HashFile(staging) }, { "operations", nativeOperations }, { "allow_delete", allowDelete || placeholderOnly } };
            Mark("prepare_operations");
            profStage = Prof.Span("library.apply.native_mutation");
            var nativeResult = LibraryMutationActions.Apply(client, JsonSerializer.SerializeToElement(nativeRequest, JsonOptions.Default));
            Mark("native_mutation");
            profStage = Prof.Span("library.apply.readback");
            journal["status"] = "verifying-staging";
            WriteJson(journalPath, journal);
            var requiredAbsent = changes.Where(value => value!["action"]!.GetValue<string>() == "delete").Select(value => value!["address"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            AutomationModule.ReportActivity("library.apply.verify", "Receipt-patching staged library from apply readback", changes.Length, changes.Length, new
            {
                path = staging,
                restart_safe = true
            });
            var verifiedObservation = ObserveApplyReadback(client, staging, executionAssetDirectory, parameters.TryGetProperty("layer_profile", out profile) ? profile : null, requireLayerProfile, observed, changes);
            var verified = verifiedObservation.Bundle ?? ReadCanonical(verifiedObservation.CachePath, BundleSchema);
            RequireComplete(verified, "post-apply");
            Freeze(verified);
            Mark("readback");
            profStage = Prof.Span("library.apply.verify_close_publish");
            var drift = ResourceDiff(desired, verified, requiredAbsent);
            if (drift.Count > 0)
            {
                var failedObservedPath = journalPath + ".observed.json";
                WriteCanonical(failedObservedPath, verified);
                journal["failed_observed_path"] = failedObservedPath;
                WriteJson(journalPath, journal);
                throw new ApiException(422, "LIBRARY_STATE_DRIFT_REMAINS", "Staged library did not converge to desired managed state.", new
                {
                    drift,
                    failed_observed_path = failedObservedPath
                });
            }
            Close(client, staging);
            if (!inPlaceSchLib)
            {
                Close(client, path);
                File.Move(staging, path, true);
                LibraryActions.ForgetLoaded(staging);
            }
            EtchSelfWriteGuard.Note(path);
            Mark("verify_close_publish");
            profStage = Prof.Span("library.apply.publish_observed_cache");
            journal["published"] = true;
            journal["status"] = "verifying-published";
            WriteJson(journalPath, journal);
            PublishObservedCache(path, verifiedObservation.CachePath, executionAssetDirectory, parameters.TryGetProperty("layer_profile", out profile) ? profile : null, requireLayerProfile);
            Mark("publish_observed_cache");
            profStage = Prof.Span("library.apply.second_plan");
            var final = verified;
            var finalDrift = ResourceDiff(desired, final, requiredAbsent);
            if (finalDrift.Count > 0)
                throw new ApiException(422, "LIBRARY_PUBLISH_DRIFT", "Published library differs from desired managed state.", new
                {
                    drift = finalDrift
                });
            var second = CreatePlan(desired, final, State(desired, final, prior, false), allowDelete, approvals);
            if (second["operations"]!.AsArray().Any(value => value!["action"]!.GetValue<string>() is not ("no-op" or "preserve")))
                throw new ApiException(422, "LIBRARY_SECOND_PLAN_NOT_EMPTY", "Post-publish plan contains a mutation or blocker.", second);
            Mark("second_plan");
            profStage = Prof.Span("library.apply.receipt_state");
            var nextState = State(desired, final, prior, true);
            var receipt = Receipt(path, desired, observed, final, initial.NativeSha256, plan, nextState, nativeResult, "converged", journalPath);
            if (attribution is not null)
                ApprovalAttributionActions.Attach(receipt, attribution);
            if (receiptPath is not null)
                WriteCanonical(receiptPath, receipt);
            if (statePath is not null)
                WriteCanonical(statePath, nextState);
            EmitPlanSidecars(parameters, plan, "apply");
            journal["status"] = "complete";
            journal["completed_utc"] = DateTimeOffset.UtcNow;
            WriteJson(journalPath, journal);
            Mark("receipt_state");
            profStage = Prof.Span("library.apply.final_hash");
            if (attribution is not null)
                ApprovalAttributionActions.Commit(attribution, receiptPath!, receipt["content_hash"]!.GetValue<string>());
            AutomationModule.ReportActivity("library.apply.complete", "Library converged and published", changes.Length, changes.Length, new
            {
                path,
                restart_safe = true
            });
            var nativeSha256 = HashFile(path);
            Mark("final_hash");
            timings["canonical_hash_ms"] = _hashTicks * 1000 / Stopwatch.Frequency;
            timings["canonical_hash_calls"] = _hashCalls;
            return new
            {
                status = "converged",
                changed = true,
                path,
                native_sha256 = nativeSha256,
                source_snapshot = desired["source_snapshot"]?.DeepClone(),
                plan_hash = "sha256:" + CanonicalHash(plan),
                desired_hash = "sha256:" + CanonicalHash(desired),
                observed_hash_before = "sha256:" + CanonicalHash(observed),
                observed_hash_after = "sha256:" + CanonicalHash(final),
                state_lineage = nextState["lineage"]!.GetValue<string>(),
                state_serial = nextState["serial"]!.GetValue<int>(),
                operation_count = changes.Length,
                observed_assembly = verifiedObservation.Incremental ? "apply-receipt" : "full-export",
                components_exported = verifiedObservation.ComponentsExported,
                components_reused = verifiedObservation.ComponentsReused,
                receipt_path = receiptPath,
                state_path = statePath,
                journal_path = journalPath,
                backup,
                native_result = nativeResult,
                auto_approved = autoApproved,
                plan = reviewedPlan,
                timings_ms = timings,
                native_timings_ms = JobPhases.Take()
            };
        }
        catch (Exception error)
        {
            profStage.Dispose();
            profStage = default;
            using var profRollback = Prof.Span("library.apply.rollback");
            Exception? rollback = null;
            try
            {
                if (inPlaceSchLib)
                {
                    var owned = IClientHelper.GetDocumentByPath(client, path);
                    if (owned is not null)
                        owned.SetModified(false);
                }
                Close(client, staging);
                var originalChanged = !File.Exists(path) || !HashFile(path).Equals(initial.NativeSha256, StringComparison.OrdinalIgnoreCase);
                if (journal["published"]!.GetValue<bool>() || originalChanged)
                {
                    Close(client, path);
                    File.Copy(backup, path, true);
                }
                if (!inPlaceSchLib && File.Exists(staging))
                    File.Delete(staging);
                if (!HashFile(path).Equals(initial.NativeSha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                journal["status"] = "rolled-back";
                journal["completed_utc"] = DateTimeOffset.UtcNow;
                journal["error"] = error.Message;
                WriteJson(journalPath, journal);
            }
            catch (Exception failure) { rollback = failure; }
            if (rollback is not null)
                throw new ApiException(500, "LIBRARY_STATE_ROLLBACK_FAILED", "Autonomous library apply and rollback failed.", new
                {
                    journal_path = journalPath,
                    apply_error = error.Message,
                    rollback_error = rollback.Message
                });
            var (rootCode, rootField) = RootCause(error);
            throw new ApiException(422, "LIBRARY_STATE_APPLY_ROLLED_BACK",
                rootCode is null
                    ? "Autonomous library apply failed; published native state was restored."
                    : $"Autonomous library apply failed with {rootCode}: {error.Message} Published native state was restored.", new
            {
                journal_path = journalPath,
                error = error.Message,
                code = (error as ApiException)?.Code,
                apply_code = rootCode,
                field = rootField,
                details = (error as ApiException)?.Details
            });
        }
    }

    /// <summary>Whitespace Altium trims from a component description on save (the plan blocks a desired description
    /// that starts or ends with one; library_state.py uses the same set and reason).</summary>
    private static readonly char[] DescriptionTrim = [' ', '\t', '\r', '\n'];
    private const string DescriptionWhitespaceReason = "description starts or ends with whitespace, which Altium trims on save; remove it from the desired bundle";

    /// <summary>The innermost product code (and the field it names) of a failed apply: a native rollback wraps the
    /// readback mismatch in apply_code/apply_details, which a reader of the outer error would otherwise not see.</summary>
    private static (string? Code, string? Field) RootCause(Exception error)
    {
        if (error is not ApiException api)
            return (null, null);
        string? code = api.Code, field = null;
        if (api.Details is null)
            return (code, field);
        var details = JsonSerializer.SerializeToElement(api.Details);
        if (details.ValueKind != JsonValueKind.Object)
            return (code, field);
        if (details.TryGetProperty("apply_code", out var inner) && inner.ValueKind == JsonValueKind.String)
            code = inner.GetString();
        if (details.TryGetProperty("apply_details", out var innerDetails) && innerDetails.ValueKind == JsonValueKind.Object
            && innerDetails.TryGetProperty("field", out var innerField) && innerField.ValueKind == JsonValueKind.String)
            field = innerField.GetString();
        return (code, field);
    }

    private static JsonObject BuildBundle(IClient client, string path, string assetDirectory, JsonElement? layerProfile, bool requireLayerProfile = false)
    {
        var observation = ObserveBundle(client, path, assetDirectory, layerProfile, requireLayerProfile, allowCache: false);
        return observation.Bundle ?? ReadCanonical(observation.CachePath, BundleSchema);
    }

    private static Observation ObserveBundle(IClient client, string path, string assetDirectory, JsonElement? layerProfile, bool requireLayerProfile, bool allowCache, bool disableRawStepCache = false, bool disableIncrementalPull = false)
    {
        using var profObserve = Prof.Span("library.observe");
        var timer = Stopwatch.StartNew();
        var hashWatch = Stopwatch.StartNew();
        Directory.CreateDirectory(assetDirectory);
        var pcb = path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase);
        var kindFromPath = pcb ? "PcbLib" : "SchLib";
        var profile = ResolveLayerProfile(layerProfile, kindFromPath, requireLayerProfile);
        string nativeSha;
        using (Prof.Span("library.observe.hash"))
            nativeSha = HashFile(path);
        ObserveProfile.HashMs = hashWatch.ElapsedMilliseconds;
        var cachePath = ObservedCachePath(path, nativeSha, profile, assetDirectory);
        if (allowCache && !disableIncrementalPull && File.Exists(cachePath))
        {
            try
            {
                var cached = ReadCanonical(cachePath, BundleSchema);
                if (cached["library_kind"]?.GetValue<string>() == kindFromPath && CanonicalHash(cached["layer_profile"]!) == CanonicalHash(profile))
                {
                    timer.Stop();
                    Prof.Count("library.observe_cache_hit");
                    AutomationModule.ReportActivity("library.refresh.cache-hit", $"Using unchanged observed state for {Path.GetFileName(path)}", 1, 1, new
                    {
                        path,
                        native_sha256 = nativeSha,
                        cache_path = cachePath,
                        restart_safe = true
                    });
                    return new Observation(cached, nativeSha, true, timer.ElapsedMilliseconds, cachePath, cached["content_hash"]!.GetValue<string>(), cached["resources"]!.AsArray().Count, cached["loss_report"]!.AsObject(), ComponentsReused: cached["resources"]!.AsArray().Count, Incremental: true);
                }
            }
            catch (Exception) {/* Corrupt or stale cache entries are misses, never authority. */}
        }
        var profSetup = Prof.Span("library.observe.setup");
        var preexisting = OpenDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var setupWatch = Stopwatch.StartNew();
        if (pcb && preexisting is null)
        {
            Close(client, path);
            if (!LibraryActions.CanReuseVerifiedLoaded(path, nativeSha))
                LibraryActions.ReleasePcbLibrary(path);
        }
        else if (pcb)
        {
            // Open in Altium and unmodified, so its in-memory library equals the saved file: read that
            // library in place (FindOrLoadPcbLibraryForRead returns the registered object) and never
            // close, reload or destroy the operator's document.
            if (PCB.GlobalVars.PCBServer is not { } openServer || PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(openServer, path) is null)
                throw new ApiException(409, "PCBLIB_OPEN_NOT_READABLE",
                    "The PcbLib is open in Altium but its library object is not available under this path; close it and sync again.", new { path, open_as = preexisting!.GetFileName() });
            JobPhases.Count("pcblib.read_open_in_place");
        }
        try
        {
            ObserveProfile.Reset();
            ObserveProfile.HashMs = hashWatch.ElapsedMilliseconds;
            var kind = kindFromPath;
            var blockers = new JsonArray();
            var assets = new JsonArray();
            JsonObject? modelIndex = null;
            var stepExtracts = 0;
            var stepHits = 0;
            var bytesHashed = 0L;
            var shardRoot = Path.Combine(assetDirectory, ".provider-cache", "observed", "parts", Path.GetFileNameWithoutExtension(cachePath));
            if (Directory.Exists(shardRoot))
                Directory.Delete(shardRoot, true);
            Directory.CreateDirectory(shardRoot);
            var shards = new List<(string Address, string Path)>();
            ObserveProfile.SetupMs = setupWatch.ElapsedMilliseconds;
            profSetup.Dispose();
            profSetup = default;
            if (kind == "PcbLib")
            {
                if (!disableRawStepCache && ModelInspectCache.TryGet(assetDirectory, nativeSha, ObservationCodecFingerprint, out var cachedCount, out var cachedBytes) is { } cached)
                {
                    modelIndex = cached;
                    stepExtracts = 0;
                    stepHits = cachedCount;
                    bytesHashed = cachedBytes;
                }
                else
                {
                    var modelWatch = Stopwatch.StartNew();
                    using var profModels = Prof.Span("library.observe.models");
                    var models = ObjectNode(LibraryModelActions.Inspect(client, JsonElementOf(new
                    {
                        path,
                        output_directory = assetDirectory,
                        export_models = true,
                        disable_raw_step_cache = disableRawStepCache,
                        include_pads = false
                    })));
                    ObserveProfile.ModelsMs = modelWatch.ElapsedMilliseconds;
                    stepExtracts = models["models_extracted"]?.GetValue<int>() ?? models["step_extract_count"]?.GetValue<int>() ?? 0;
                    stepHits = models["models_skipped"]?.GetValue<int>() ?? models["step_cache_hits"]?.GetValue<int>() ?? 0;
                    bytesHashed = models["bytes_hashed"]?.GetValue<long>() ?? 0;
                    modelIndex = new JsonObject();
                    var rows = models["components"]!.AsArray();
                    while (rows.Count > 0)
                    {
                        var row = rows[0]!.AsObject();
                        rows.RemoveAt(0);
                        var footprint = row["footprint"]!.GetValue<string>();
                        row.Remove("pads");
                        row.Remove("assembly_bounds_mm");
                        row.Remove("courtyard_bounds_mm");
                        modelIndex[footprint] = row;
                    }
                    models.Clear();
                    if (!disableRawStepCache)
                        ModelInspectCache.Put(assetDirectory, nativeSha, ObservationCodecFingerprint, modelIndex, stepExtracts + stepHits, bytesHashed);
                }
            }
            if (kind == "PcbLib")
            {
                var inspectWatch = Stopwatch.StartNew();
                List<LibraryActions.CodecComponentPage> pages;
                using (Prof.Span("library.observe.inspect_codec"))
                    pages = LibraryActions.InspectPcbLibraryCodec(client, path);
                ObserveProfile.InspectMs = inspectWatch.ElapsedMilliseconds;
                for (var index = 0; index < pages.Count; index++)
                {
                    var page = pages[index];
                    var name = page.Component["pattern"]!.GetValue<string>();
                    AutomationModule.ReportActivity("library.refresh.component", $"Exporting {name}", index, pages.Count, new
                    {
                        component = name,
                        restart_safe = true
                    });
                    var local = new List<JsonObject>();
                    if (!page.Complete)
                        local.Add(Block("native-inspection-incomplete", $"Native inspection returned warnings for {name}", null));
                    var component = page.Component;
                    component["primitives"] = page.Primitives;
                    component["primitive_count"] = page.Primitives.Count;
                    ObserveProfile.Components++;
                    ObserveProfile.Primitives += page.Primitives.Count;
                    var specWatch = Stopwatch.StartNew();
                    var address = "pcblib.footprint." + Slug(name);
                    JsonObject spec;
                    using (Prof.Span("library.observe.spec"))
                        spec = PcbSpec(name, component, modelIndex?[name] as JsonObject, assets, local);
                    ObserveProfile.SpecMs += specWatch.ElapsedMilliseconds;
                    foreach (var blocker in local)
                    {
                        blocker["resource"] = address;
                        blocker["id"] = Slug(address + "-" + blocker["code"]!.GetValue<string>() + "-" + blockers.Count);
                        blockers.Add(blocker);
                    }
                    if (modelIndex is not null)
                        modelIndex.Remove(name);
                    var resource = new JsonObject { { "address", address }, { "kind", "footprint" }, { "name", name }, { "ownership", "managed" }, { "spec", spec } };
                    var shardPath = Path.Combine(shardRoot, index.ToString("D4", CultureInfo.InvariantCulture) + ".json");
                    var shardWatch = Stopwatch.StartNew();
                    using (Prof.Span("library.observe.shard_write"))
                        ProviderDocuments.Write(shardPath, resource);
                    ObserveProfile.ShardMs += shardWatch.ElapsedMilliseconds;
                    shards.Add((address, shardPath));
                }
            }
            else
            {
                var inspectWatch = Stopwatch.StartNew();
                List<LibraryActions.CodecComponentPage> pages;
                using (Prof.Span("library.observe.inspect_codec"))
                    pages = LibraryActions.InspectSchLibraryCodec(client, path);
                ObserveProfile.InspectMs = inspectWatch.ElapsedMilliseconds;
                for (var index = 0; index < pages.Count; index++)
                {
                    var page = pages[index];
                    var name = page.Component["name"]!.GetValue<string>();
                    AutomationModule.ReportActivity("library.refresh.component", $"Exporting {name}", index, pages.Count, new
                    {
                        component = name,
                        restart_safe = true
                    });
                    var local = new List<JsonObject>();
                    if (!page.Complete)
                        local.Add(Block("native-inspection-incomplete", $"Native inspection returned warnings for {name}", null));
                    var component = page.Component;
                    component["primitives"] = page.Primitives;
                    component["primitive_count"] = page.Primitives.Count;
                    ObserveProfile.Components++;
                    ObserveProfile.Primitives += page.Primitives.Count;
                    var specWatch = Stopwatch.StartNew();
                    var address = "schlib.symbol." + Slug(name);
                    JsonObject spec;
                    using (Prof.Span("library.observe.spec"))
                        spec = SchSpec(name, component, local);
                    ObserveProfile.SpecMs += specWatch.ElapsedMilliseconds;
                    foreach (var blocker in local)
                    {
                        blocker["resource"] = address;
                        blocker["id"] = Slug(address + "-" + blocker["code"]!.GetValue<string>() + "-" + blockers.Count);
                        blockers.Add(blocker);
                    }
                    var resource = new JsonObject { { "address", address }, { "kind", "symbol" }, { "name", name }, { "ownership", "managed" }, { "spec", spec } };
                    var shardPath = Path.Combine(shardRoot, index.ToString("D4", CultureInfo.InvariantCulture) + ".json");
                    var shardWatch = Stopwatch.StartNew();
                    using (Prof.Span("library.observe.shard_write"))
                        ProviderDocuments.Write(shardPath, resource);
                    ObserveProfile.ShardMs += shardWatch.ElapsedMilliseconds;
                    shards.Add((address, shardPath));
                }
            }
            var loss = new JsonObject { { "schema", LossSchema }, { "version", Version }, { "complete", blockers.Count == 0 }, { "blockers", blockers } };
            var fields = new JsonObject { { "schema", BundleSchema }, { "version", Version }, { "library_kind", kind }, { "library_name", Path.GetFileNameWithoutExtension(path) }, { "coordinate_system", new JsonObject { { "linear_unit", "pm" }, { "angle_encoding", "round-trip-decimal-string" }, { "native_tcoord_pm", 2540 }, { "native_envelope_unit", "tcoord" } } }, { "layer_profile", profile }, { "assets", assets }, { "generator_sources", new JsonArray() }, { "loss_report", loss } };
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var writeWatch = Stopwatch.StartNew();
            string contentHash;
            using (Prof.SpanN("library.observe.bundle_write", shards.Count))
                contentHash = "sha256:" + ProviderDocuments.HashAndWriteBundleFromParts(cachePath, fields, shards);
            ObserveProfile.WriteMs = writeWatch.ElapsedMilliseconds;
            timer.Stop();
            ObserveProfile.TotalMs = timer.ElapsedMilliseconds;
            return new Observation(null, nativeSha, false, timer.ElapsedMilliseconds, cachePath, contentHash, shards.Count, loss, stepExtracts, stepHits, bytesHashed, shards.Count);
        }
        finally
        {
            profSetup.Dispose();
            using var profRelease = Prof.Span("library.observe.release");
            if (pcb && preexisting is null)
                LibraryActions.ReleasePcbLibraryAfterObserve(client, path);
            else if (pcb)
            {
                LibraryActions.ReleaseComAndCollect();
                // A pure read must leave the operator's document as it was (it was unmodified on entry).
                if (preexisting!.GetModified())
                    preexisting.SetModified(false);
            }
            else if (preexisting is null)
            {
                // SchLib inspection opens a native document and AD may mark that
                // inspector-owned view modified while selecting components. No
                // native mutation occurred, so discard only that transient flag
                // and close the document. Never do this for a user-preopened view.
                var inspected = IClientHelper.GetDocumentByPath(client, path);
                if (inspected is not null)
                {
                    inspected.SetModified(false);
                    IClientHelper.CloseDocument(client, inspected);
                }
            }
        }
    }

    private static void MoveJsonArrayItems(JsonArray source, JsonArray destination)
    {
        var count = source.Count;
        if (count == 0)
            return;
        var items = new JsonNode[count];
        for (var i = 0; i < count; i++)
            items[i] = source[i]!;
        source.Clear();
        foreach (var item in items)
            destination.Add(item);
    }

    private static Observation ObserveApplyReadback(IClient client, string path, string assetDirectory, JsonElement? layerProfile, bool requireLayerProfile, JsonObject priorObserved, IReadOnlyList<JsonNode?> changes)
    {
        using var profReadback = Prof.SpanN("library.readback", changes.Count);
        try
        {
            if (priorObserved["loss_report"]?["complete"]?.GetValue<bool>() != true)
                throw new InvalidOperationException("prior observed bundle is incomplete");
            JobPhases.Restart();
            var timer = Stopwatch.StartNew();
            var pcb = path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase);
            var kind = pcb ? "PcbLib" : "SchLib";
            var profile = ResolveLayerProfile(layerProfile, kind, requireLayerProfile);
            var nativeSha = HashFile(path);
            var cachePath = ObservedCachePath(path, nativeSha, profile, assetDirectory);
            var remove = new HashSet<string>(StringComparer.Ordinal);
            var export = new List<string>();
            foreach (var change in changes)
            {
                var action = change!["action"]!.GetValue<string>();
                if (action == "delete")
                {
                    remove.Add(change["address"]!.GetValue<string>());
                    continue;
                }
                if (action == "move")
                    remove.Add(change["from_address"]!.GetValue<string>());
                export.Add(change["name"]!.GetValue<string>());
            }
            export = export.Distinct(StringComparer.Ordinal).ToList();
            // Incremental readback is ideal for a few edited components, but
            // each SchLib component lookup crosses the native iterator. A
            // large apply would therefore become quadratic (446 symbols took
            // nearly eight minutes on the workstation). One authoritative
            // full native census is faster and semantically identical.
            if (!pcb && export.Count > 16)
            {
                AutomationModule.ReportActivity("library.apply.readback-full",
                    "Large SchLib mutation uses one full native census", 0, export.Count,
                    new
                    {
                        path,
                        exported = export.Count,
                        threshold = 16,
                        restart_safe = true
                    });
                return ObserveBundle(client, path, assetDirectory, layerProfile, requireLayerProfile, allowCache: false);
            }
            var resources = priorObserved["resources"]!.AsArray().Where(value => !remove.Contains(value!["address"]!.GetValue<string>())).Select(value => value!.AsObject().DeepClone().AsObject()).ToList();
            var assets = new JsonArray(priorObserved["assets"]!.AsArray().Select(value => value!.DeepClone()).ToArray());
            var blockers = new JsonArray();
            JobPhases.Mark("readback.clone_prior");
            JsonObject? modelIndex = null;
            var stepExtracts = 0;
            var stepHits = 0;
            var bytesHashed = 0L;
            if (export.Count > 0)
            {
                var open = IClientHelper.GetDocumentByPath(client, path);
                if (open is not null && open.GetModified())
                    throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
                if (pcb)
                {
                    var profModels = Prof.Span("library.readback.models");
                    var models = ObjectNode(LibraryModelActions.Inspect(client, JsonElementOf(new
                    {
                        path,
                        output_directory = assetDirectory,
                        export_models = true,
                        include_pads = false,
                        components = export
                    })));
                    stepExtracts = models["models_extracted"]?.GetValue<int>() ?? 0;
                    stepHits = models["models_skipped"]?.GetValue<int>() ?? 0;
                    bytesHashed = models["bytes_hashed"]?.GetValue<long>() ?? 0;
                    modelIndex = new JsonObject();
                    var rows = models["components"]!.AsArray();
                    while (rows.Count > 0)
                    {
                        var row = rows[0]!.AsObject();
                        rows.RemoveAt(0);
                        var footprint = row["footprint"]!.GetValue<string>();
                        row.Remove("pads");
                        row.Remove("assembly_bounds_mm");
                        row.Remove("courtyard_bounds_mm");
                        modelIndex[footprint] = row;
                    }
                    models.Clear();
                    JobPhases.Mark("readback.model_pass");
                    profModels.Dispose();
                    // Model inspection and geometry inspection use independent
                    // native passes.  Do not retain AD's full PcbLib cache from
                    // the model pass while rebuilding every resource spec; a small
                    // apply (one geometry batch) keeps the verified library and
                    // skips the forced collections, whose memory bound it cannot reach.
                    if (export.Count > 8)
                    {
                        ReleaseObservedComponent();
                        LibraryActions.ReleasePcbLibrary(path);
                        ReleaseObservedComponent();
                    }
                    RequireApplyReadbackMemory(path, 0, export.Count, "model-pass");
                    JobPhases.Mark("readback.release");
                }
                for (var i = 0; i < export.Count; i++)
                {
                    var name = export[i];
                    AutomationModule.ReportActivity("library.apply.readback", $"Readback {name}", i, export.Count, new
                    {
                        component = name,
                        restart_safe = true
                    });
                    var local = new List<JsonObject>();
                    JsonObject component;
                    using (Prof.Span("library.readback.component"))
                        component = InspectComponent(client, path, name, local);
                    JobPhases.Mark("readback.inspect_component");
                    var address = (pcb ? "pcblib.footprint." : "schlib.symbol.") + Slug(name);
                    var spec = pcb ? PcbSpec(name, component, modelIndex?[name] as JsonObject, assets, local) : SchSpec(name, component, local);
                    foreach (var blocker in local)
                    {
                        blocker["resource"] = address;
                        blocker["id"] = Slug(address + "-" + blocker["code"]!.GetValue<string>() + "-" + blockers.Count);
                        blockers.Add(blocker);
                    }
                    var resource = new JsonObject { { "address", address }, { "kind", pcb ? "footprint" : "symbol" }, { "name", name }, { "ownership", "managed" }, { "spec", spec } };
                    var existing = resources.FindIndex(value => value["address"]!.GetValue<string>() == address);
                    if (existing >= 0)
                        resources[existing] = resource;
                    else
                        resources.Add(resource);
                    // No forced collection per component: two aggressive full collections cost ~5 s each on a large
                    // library (149 footprints: ~750 s of a 1,230 s apply). The batch boundary below still releases the
                    // library, collects and checks the memory ceiling (fail closed) every 8 components, as the mutation
                    // path does. SchLib readback keeps the per-component collection (no batch release there).
                    if (!pcb && export.Count > 8)
                        ReleaseObservedComponent();
                    if (pcb && ((i + 1) % 8 == 0 || i + 1 == export.Count))
                    {
                        // AD26 retains per-component PcbLib caches even after
                        // RCWs are collected.  Release/reload between bounded
                        // read-only batches, matching the proven mutation path.
                        LibraryActions.ReleasePcbLibrary(path);
                        if (export.Count > 8)
                            ReleaseObservedComponent();
                        RequireApplyReadbackMemory(path, i + 1, export.Count, "geometry-batch");
                    }
                }
            }
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var resource in resources)
                if (resource["spec"]?["primitives"] is JsonArray primitives)
                    foreach (var primitive in primitives)
                        if (primitive?["kind"]?.GetValue<string>() == "component-body" && primitive["model_sha256"] is JsonValue hash)
                            referenced.Add(hash.GetValue<string>());
            var filteredAssets = new JsonArray();
            foreach (var asset in assets)
                if (asset is JsonObject row && referenced.Contains(row["sha256"]?.GetValue<string>() ?? ""))
                    filteredAssets.Add(row.DeepClone());
            var loss = new JsonObject { { "schema", LossSchema }, { "version", Version }, { "complete", blockers.Count == 0 }, { "blockers", blockers } };
            var fields = new JsonObject { { "schema", BundleSchema }, { "version", Version }, { "library_kind", kind }, { "library_name", Path.GetFileNameWithoutExtension(path) }, { "coordinate_system", priorObserved["coordinate_system"]!.DeepClone() }, { "layer_profile", profile }, { "assets", filteredAssets }, { "generator_sources", new JsonArray() }, { "loss_report", loss } };
            var shardRoot = Path.Combine(assetDirectory, ".provider-cache", "observed", "parts", Path.GetFileNameWithoutExtension(cachePath));
            if (Directory.Exists(shardRoot))
                Directory.Delete(shardRoot, true);
            Directory.CreateDirectory(shardRoot);
            var shards = new List<(string Address, string Path)>();
            for (var i = 0; i < resources.Count; i++)
            {
                var resource = resources[i];
                var shardPath = Path.Combine(shardRoot, i.ToString("D4", CultureInfo.InvariantCulture) + ".json");
                ProviderDocuments.Write(shardPath, resource);
                shards.Add((resource["address"]!.GetValue<string>(), shardPath));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            string contentHash;
            using (Prof.SpanN("library.observe.bundle_write", shards.Count))
                contentHash = "sha256:" + ProviderDocuments.HashAndWriteBundleFromParts(cachePath, fields, shards);
            timer.Stop();
            AutomationModule.ReportActivity("library.apply.receipt-patch", "Patched observed bundle from apply readback", export.Count, resources.Count, new
            {
                path,
                native_sha256 = nativeSha,
                exported = export.Count,
                reused = resources.Count - export.Count,
                restart_safe = true
            });
            return new Observation(null, nativeSha, false, timer.ElapsedMilliseconds, cachePath, contentHash, shards.Count, loss, stepExtracts, stepHits, bytesHashed, export.Count, resources.Count - export.Count, remove.Count, true);
        }
        // A refusal or a MEMORY_BUDGET_* ceiling propagates: a full observe would need more memory than this pass.
        catch (Exception exception) when (Etch.ProviderData.PluginReliabilityCore.ApplyReadbackFallsBack((exception as ApiException)?.Code))
        {
            AutomationModule.ReportActivity("library.apply.readback-fail-closed", "Apply readback fell back to full observe: " + exception.Message, 0, 1, new
            {
                path,
                restart_safe = true
            });
            return ObserveBundle(client, path, assetDirectory, layerProfile, requireLayerProfile, allowCache: false);
        }
    }

    private static void PublishObservedCache(string path, string sourceCachePath, string assetDirectory, JsonElement? layerProfile, bool requireLayerProfile)
    {
        if (!File.Exists(sourceCachePath))
            return;
        var pcb = path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase);
        var profile = ResolveLayerProfile(layerProfile, pcb ? "PcbLib" : "SchLib", requireLayerProfile);
        var destination = ObservedCachePath(path, HashFile(path), profile, assetDirectory);
        if (string.Equals(Path.GetFullPath(sourceCachePath), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(sourceCachePath, destination, true);
    }

    private static string ObservedCachePath(string path, string nativeSha, JsonObject profile, string assetDirectory)
        => Path.Combine(assetDirectory, ".provider-cache", "observed", "v1", HashText(string.Join("\n", nativeSha, Path.GetFileName(path), ObservationCodecFingerprint, CanonicalHash(profile))) + ".json");

    private static string PlanBindingPath(string assetDirectory, string nativeSha, string desiredSha, string priorSha, bool allowDelete, string approvalHash, JsonObject profile, string path)
        => Path.Combine(assetDirectory, ".provider-cache", "plans", "v1", HashText(string.Join("\n", nativeSha, desiredSha, priorSha, allowDelete ? "1" : "0", approvalHash, CanonicalHash(profile), Path.GetFileName(path), ObservationCodecFingerprint)) + ".json");

    private static bool TryReplayPlan(string bindingPath, string nativeSha, string desiredSha, string priorSha, bool allowDelete, string? planPath, string? summaryPath, string? approvalPath, out JsonObject result)
    {
        result = new JsonObject();
        if (!File.Exists(bindingPath))
            return false;
        try
        {
            var envelope = JsonNode.Parse(File.ReadAllText(bindingPath, Encoding.UTF8))?.AsObject() ?? throw new InvalidDataException(bindingPath);
            if (envelope["schema"]?.GetValue<string>() != "org.etch.library-plan-binding")
                return false;
            if (envelope["native_sha256"]?.GetValue<string>() != nativeSha)
                return false;
            if (envelope["desired_file_sha256"]?.GetValue<string>() != desiredSha)
                return false;
            if ((envelope["prior_file_sha256"]?.GetValue<string>() ?? "") != priorSha)
                return false;
            if (envelope["allow_delete"]?.GetValue<bool>() != allowDelete)
                return false;
            var storedPlan = bindingPath + ".plan.json";
            if (!File.Exists(storedPlan) || HashFile(storedPlan) != envelope["plan_file_sha256"]?.GetValue<string>())
                return false;
            if (planPath is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
                File.Copy(storedPlan, planPath, true);
            }
            CopyIfPresent(bindingPath + ".summary.json", summaryPath);
            CopyIfPresent(bindingPath + ".approvals.json", approvalPath);
            result = new JsonObject
            {
                ["status"] = envelope["status"]!.DeepClone(),
                ["path"] = envelope["path"]!.DeepClone(),
                ["desired_bundle_path"] = envelope["desired_bundle_path"]!.DeepClone(),
                ["plan_path"] = planPath,
                ["summary_path"] = summaryPath,
                ["approval_output_path"] = approvalPath,
                ["source_snapshot"] = envelope["source_snapshot"]?.DeepClone(),
                ["plan_hash"] = envelope["plan_hash"]!.DeepClone(),
                ["desired_hash"] = envelope["desired_hash"]!.DeepClone(),
                ["observed_hash"] = envelope["observed_hash"]!.DeepClone(),
                ["native_sha256"] = nativeSha,
                ["cache_hit"] = true,
                ["plan_replayed"] = true,
                ["cache_path"] = envelope["observed_cache_path"]?.DeepClone(),
                ["timings_ms"] = new JsonObject { { "observed_bundle", 0 } },
                ["operation_count"] = envelope["operation_count"]!.DeepClone(),
                ["change_count"] = envelope["change_count"]!.DeepClone(),
                ["blocker_count"] = envelope["blocker_count"]!.DeepClone(),
                ["side_effect_free"] = true,
                ["authority"] = "hash-bound plan replay; desired and native file SHA match a stored binding; Altium object model not touched"
            };
            return true;
        }
        catch (Exception) { return false; }
    }

    private static void CopyIfPresent(string source, string? destination)
    {
        if (destination is null || !File.Exists(source))
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, true);
    }

    private static void StorePlanBinding(string bindingPath, JsonObject plan, string nativeSha, string desiredSha, string priorSha, bool allowDelete, string path, string desiredPath, string observedCachePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(bindingPath)!);
        var storedPlan = bindingPath + ".plan.json";
        WriteCanonical(storedPlan, plan);
        WriteCanonical(bindingPath + ".summary.json", ProviderDocuments.CreatePlanSummary(plan, "plan"));
        WriteCanonical(bindingPath + ".approvals.json", ProviderDocuments.CreateApprovalLedger(plan));
        var operations = plan["operations"]!.AsArray();
        var blockers = plan["blockers"]!.AsArray();
        WriteJson(bindingPath, new JsonObject
        {
            ["schema"] = "org.etch.library-plan-binding",
            ["version"] = Version,
            ["path"] = path,
            ["desired_bundle_path"] = desiredPath,
            ["native_sha256"] = nativeSha,
            ["desired_file_sha256"] = desiredSha,
            ["prior_file_sha256"] = priorSha,
            ["allow_delete"] = allowDelete,
            ["observed_cache_path"] = observedCachePath,
            ["plan_file_sha256"] = HashFile(storedPlan),
            ["plan_hash"] = "sha256:" + CanonicalHash(plan),
            ["desired_hash"] = plan["desired_hash"]!.DeepClone(),
            ["observed_hash"] = plan["observed_hash"]!.DeepClone(),
            ["source_snapshot"] = plan["source_snapshot"]?.DeepClone(),
            ["status"] = blockers.Count == 0 ? "planned" : "blocked",
            ["operation_count"] = operations.Count,
            ["change_count"] = operations.Count(value => value!["action"]!.GetValue<string>() is "create" or "update" or "move" or "delete" or "state-update"),
            ["blocker_count"] = blockers.Count
        });
    }

    private static JsonObject PlanResult(JsonElement parameters, string path, string desiredPath, string? planPath, PlanSidecars sidecars, JsonObject plan, string nativeSha, bool cacheHit, bool planReplayed, string? cachePath, long observedMs)
    {
        var operations = plan["operations"]!.AsArray();
        var blockers = plan["blockers"]!.AsArray();
        var authority = planReplayed ? "hash-bound plan replay; desired and native file SHA match a stored binding; Altium object model not touched"
            : cacheHit ? "native-file-hash-bound cached observed bundle plus semantic diff; Altium object model not touched"
            : "fresh serial native refresh plus hash-bound whole-library semantic plan";
        var result = new JsonObject { { "status", blockers.Count == 0 ? "planned" : "blocked" }, { "path", path }, { "desired_bundle_path", desiredPath }, { "plan_path", planPath }, { "summary_path", sidecars.SummaryPath }, { "approval_output_path", sidecars.ApprovalPath }, { "source_snapshot", plan["source_snapshot"]?.DeepClone() }, { "plan_hash", "sha256:" + CanonicalHash(plan) }, { "desired_hash", plan["desired_hash"]!.DeepClone() }, { "observed_hash", plan["observed_hash"]!.DeepClone() }, { "native_sha256", nativeSha }, { "cache_hit", cacheHit }, { "plan_replayed", planReplayed }, { "cache_path", cachePath }, { "timings_ms", new JsonObject { { "observed_bundle", observedMs } } }, { "operation_count", operations.Count }, { "change_count", operations.Count(value => value!["action"]!.GetValue<string>() is "create" or "update" or "move" or "delete" or "state-update") }, { "blocker_count", blockers.Count }, { "side_effect_free", true }, { "authority", authority } };
        if (!string.Equals(JsonFields.String(parameters, "response_mode", "full"), "summary", StringComparison.Ordinal))
        {
            result["operations"] = operations.DeepClone();
            result["blockers"] = blockers.DeepClone();
        }
        return result;
    }

    private static JsonObject InspectComponent(IClient client, string path, string name, List<JsonObject> blockers)
    {
        const int limit = 5000;
        var offset = 0;
        JsonObject? component = null;
        var primitives = new JsonArray();
        var pcb = path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase);
        while (true)
        {
            var page = pcb ? LibraryActions.InspectPcbComponentCodec(client, path, name, offset, limit) : LibraryActions.InspectSchComponentCodec(client, path, name, offset, limit);
            if (!page.Complete)
                blockers.Add(Block("native-inspection-incomplete", $"Native inspection returned warnings for {name}", null));
            if (component is null)
                component = page.Component;
            MoveJsonArrayItems(page.Primitives, primitives);
            if (page.NextOffset is not int next)
                break;
            offset = next;
        }
        component!["primitives"] = primitives;
        component["primitive_count"] = primitives.Count;
        return component;
    }

    private static JsonObject PcbSpec(string name, JsonObject component, JsonObject? modelComponent, JsonArray assets, List<JsonObject> blockers)
    {
        var originX = component["x_internal"]!.GetValue<int>();
        var originY = component["y_internal"]!.GetValue<int>();
        var primitives = new JsonArray();
        var modelRows = (modelComponent?["models"] as JsonArray)?.Select(value => value!.AsObject()).ToList() ?? [];
        var models = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var row in modelRows)
        {
            var key = row["body_unique_id"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(key))
                models.TryAdd(key, row);
        }
        var unusedModels = new List<JsonObject>(modelRows);
        var sourcePrimitives = component["primitives"]!.AsArray();
        for (var primitiveIndex = 0; primitiveIndex < sourcePrimitives.Count; primitiveIndex++)
        {
            var row = sourcePrimitives[primitiveIndex];
            var common = row!["common"]!.AsObject();
            var specific = row["specific"]!.AsObject();
            var kind = specific["kind"]!.GetValue<string>();
            JsonObject? item = kind switch
            {
                "pad" => Pad(common, specific, originX, originY, blockers),
                "via" => Via(common, specific, originX, originY, blockers),
                "track" => Track(common, specific, originX, originY),
                "arc" => Arc(common, specific, originX, originY),
                "fill" => Fill(common, specific, originX, originY),
                "text" => Text(common, specific, originX, originY, blockers),
                "region" => Region(common, specific, originX, originY),
                "component-body" => Body(common, specific, models, unusedModels, assets, blockers),
                _ => null
            };
            if (item is null)
                blockers.Add(Block("unsupported-pcb-primitive", $"Native PCB primitive kind {kind} has no lossless codec", row));
            else
            {
                item["unique_id"] = $"pcb-{primitiveIndex:D6}";
                primitives.Add(item);
            }
        }
        NormalizePrimitiveOrder(primitives, "pcb");
        var pcbSpec = new JsonObject { { "description", component["description"]?.GetValue<string>() ?? "" }, { "primitives", primitives } };
        ComponentKinds.CopyInto(component, pcbSpec);
        return pcbSpec;
    }

    private static JsonObject SchSpec(string name, JsonObject component, List<JsonObject> blockers)
    {
        var primitives = new JsonArray();
        var registrationSingletons = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var sourcePrimitives = component["primitives"]!.AsArray();
        for (var primitiveIndex = 0; primitiveIndex < sourcePrimitives.Count; primitiveIndex++)
        {
            var row = sourcePrimitives[primitiveIndex];
            var common = row!["common"]!.AsObject();
            var specific = row["specific"]!.AsObject();
            var kind = specific["kind"]!.GetValue<string>();
            var item = SchPrimitive(common, specific, kind);
            if (item is null)
                blockers.Add(Block("unsupported-sch-primitive", $"Native schematic primitive kind {kind} has no lossless codec", row));
            else
            {
                var singletonKind = kind == "designator" ? "Designator" : kind == "parameter" && string.Equals(item["name"]?.GetValue<string>(), "Comment", StringComparison.OrdinalIgnoreCase) ? "Comment" : null;
                if (singletonKind is not null)
                {
                    if (singletonKind == "Designator")
                        item["read_only_state"] = 1;
                    var projection = item.DeepClone().AsObject();
                    projection.Remove("unique_id");
                    if (registrationSingletons.TryGetValue(singletonKind, out var existing))
                    {
                        if (!JsonNode.DeepEquals(existing, projection))
                            blockers.Add(Block("sch-registration-singleton-projection-conflict", $"Native {singletonKind} projections disagree for {name}", new JsonArray(existing.DeepClone(), projection)));
                        continue;
                    }
                    registrationSingletons[singletonKind] = projection;
                }
                item["unique_id"] = $"sch-{primitiveIndex:D6}";
                primitives.Add(item);
            }
        }
        // Aliases (other names of the same symbol) are carried as a spec field, written with ISch_Component.Alias_Add;
        // the field is left out when there are none, so symbols without aliases hash as before.
        var aliases = component["aliases"]!.AsArray();
        var implementations = component["implementations"]!.AsArray();
        if (component["implementation_count"]!.GetValue<int>() != implementations.Count)
            blockers.Add(Block("symbol-implementation-write-not-covered", $"Symbol {name} contains non-footprint or multiple implementations outside the promoted binding codec", component));
        var normalizedImplementations = new JsonArray();
        foreach (var node in implementations)
        {
            var implementation = node!.DeepClone().AsObject();
            if (implementation["map_as_string"] is JsonValue map)
                implementation["map_as_string"] = NormalizeImplementationMap(map.GetValue<string>());
            normalizedImplementations.Add(implementation);
        }
        NormalizePrimitiveOrder(primitives, "sch");
        var schSpec = new JsonObject { { "description", component["description"]?.GetValue<string>() ?? "" }, { "part_count", component["part_count"]!.GetValue<int>() }, { "display_mode_count", component["display_mode_count"]!.GetValue<int>() }, { "show_hidden_pins", component["show_hidden_pins"]!.GetValue<bool>() }, { "implementations", normalizedImplementations }, { "primitives", primitives } };
        if (aliases.Count > 0)
            schSpec["aliases"] = aliases.DeepClone();
        ComponentKinds.CopyInto(component, schSpec);
        return schSpec;
    }

    internal static JsonObject ProjectNativeSchSymbol(string name, JsonObject component, List<JsonObject> blockers) => SchSpec(name, component, blockers);
    internal static string NativeSchSymbolAddress(string name) => "schlib.symbol." + Slug(name);

    private static JsonObject Common(JsonObject common, string kind)
    {
        var item = new JsonObject { { "kind", kind }, { "unique_id", common["unique_id"]?.GetValue<string>() ?? StableId(common) }, { "layer", Layer(common["layer_name"]!.GetValue<string>()) }, { "keepout", common["is_keepout"]!.GetValue<bool>() }, { "locked", common["locked"]!.GetValue<bool>() }, { "enabled", common["enabled"]!.GetValue<bool>() }, { "union_index", common["union_index"]!.GetValue<int>() }, { "paste_mask_enabled", common["paste_mask_enabled"]!.GetValue<bool>() }, { "paste_mask_expansion_mode", MaskMode(common["paste_mask_expansion_mode_name"]!.GetValue<string>()) }, { "paste_mask_expansion_internal", common["paste_mask_expansion_internal"]!.GetValue<int>() }, { "solder_mask_expansion_mode", MaskMode(common["solder_mask_expansion_mode_name"]!.GetValue<string>()) }, { "solder_mask_expansion_internal", common["solder_mask_expansion_internal"]!.GetValue<int>() }, { "tenting_top", common["tenting_top"]!.GetValue<bool>() }, { "tenting_bottom", common["tenting_bottom"]!.GetValue<bool>() }, { "testpoint_top", common["testpoint_top"]!.GetValue<bool>() }, { "testpoint_bottom", common["testpoint_bottom"]!.GetValue<bool>() }, { "assembly_testpoint_top", common["assembly_testpoint_top"]!.GetValue<bool>() }, { "assembly_testpoint_bottom", common["assembly_testpoint_bottom"]!.GetValue<bool>() } };
        return item;
    }
    private static JsonObject Pad(JsonObject c, JsonObject s, int ox, int oy, List<JsonObject> blockers)
    {
        var item = Common(c, "pad");
        Set(item, "designator", s, "name");
        item["x_internal"] = s["x_internal"]!.GetValue<int>() - ox;
        item["y_internal"] = s["y_internal"]!.GetValue<int>() - oy;
        foreach (var pair in new[] { ("x_size_internal", "top_x_internal"), ("y_size_internal", "top_y_internal"), ("mid_x_size_internal", "mid_x_internal"), ("mid_y_size_internal", "mid_y_internal"), ("bottom_x_size_internal", "bottom_x_internal"), ("bottom_y_size_internal", "bottom_y_internal"), ("hole_size_internal", "hole_size_internal"), ("hole_width_internal", "hole_width_internal"), ("hole_type", "hole_type"), ("drill_type", "drill_type"), ("corner_radius_internal", "corner_radius_internal"), ("hole_positive_tolerance_internal", "hole_positive_tolerance_internal"), ("hole_negative_tolerance_internal", "hole_negative_tolerance_internal"), ("jumper_id", "jumper_id"), ("pad_mode", "mode") })
            Set(item, pair.Item1, s, pair.Item2);
        item["shape"] = Shape(s["top_shape_name"]!.GetValue<string>());
        item["top_shape"] = Shape(s["top_shape_name"]!.GetValue<string>());
        item["mid_shape"] = Shape(s["mid_shape_name"]!.GetValue<string>());
        item["bottom_shape"] = Shape(s["bottom_shape_name"]!.GetValue<string>());
        item["rotation_deg"] = RoundTrip(s["rotation_deg"]!);
        item["hole_rotation_deg"] = RoundTrip(s["hole_rotation_deg"]!);
        Set(item, "plated", s, "plated");
        Set(item, "solder_mask_expansion_from_hole_edge", s, "solder_mask_expansion_from_hole_edge");
        return item;
    }
    private static JsonObject Via(JsonObject c, JsonObject s, int ox, int oy, List<JsonObject> blockers)
    {
        var item = Common(c, "via");
        item["x_internal"] = s["x_internal"]!.GetValue<int>() - ox;
        item["y_internal"] = s["y_internal"]!.GetValue<int>() - oy;
        foreach (var name in new[] { "size_internal", "hole_size_internal", "mode", "low_layer_id", "high_layer_id", "hole_positive_tolerance_internal", "hole_negative_tolerance_internal", "solder_mask_expansion_from_hole_edge" })
            Set(item, name, s, name);
        if (s["mode"]!.GetValue<int>() != 0)
            blockers.Add(Block("via-stack-mode-not-promoted", "Per-layer via stack geometry is not yet represented losslessly", s));
        return item;
    }
    private static JsonObject Track(JsonObject c, JsonObject s, int ox, int oy)
    {
        var i = Common(c, "track");
        i["x1_internal"] = s["x1_internal"]!.GetValue<int>() - ox;
        i["y1_internal"] = s["y1_internal"]!.GetValue<int>() - oy;
        i["x2_internal"] = s["x2_internal"]!.GetValue<int>() - ox;
        i["y2_internal"] = s["y2_internal"]!.GetValue<int>() - oy;
        Set(i, "width_internal", s, "width_internal");
        return i;
    }
    private static JsonObject Arc(JsonObject c, JsonObject s, int ox, int oy)
    {
        var i = Common(c, "arc");
        i["center_x_internal"] = s["center_x_internal"]!.GetValue<int>() - ox;
        i["center_y_internal"] = s["center_y_internal"]!.GetValue<int>() - oy;
        Set(i, "radius_internal", s, "radius_internal");
        Set(i, "width_internal", s, "width_internal");
        i["start_deg"] = RoundTrip(s["start_angle_deg"]!);
        i["end_deg"] = RoundTrip(s["end_angle_deg"]!);
        return i;
    }
    private static JsonObject Fill(JsonObject c, JsonObject s, int ox, int oy)
    {
        var i = Common(c, "fill");
        i["location_x_internal"] = s["location_x_internal"]!.GetValue<int>() - ox;
        i["location_y_internal"] = s["location_y_internal"]!.GetValue<int>() - oy;
        i["width_internal"] = Math.Abs(s["width_internal"]!.GetValue<int>());
        i["length_internal"] = Math.Abs(s["length_internal"]!.GetValue<int>());
        i["rotation_deg"] = RoundTrip(s["rotation_deg"]!);
        return i;
    }
    private static JsonObject Text(JsonObject c, JsonObject s, int ox, int oy, List<JsonObject> blockers)
    {
        var i = Common(c, "text");
        i["text"] = s["underlying"]?.GetValue<string>() ?? s["text"]?.GetValue<string>() ?? "";
        i["x_internal"] = s["x_internal"]!.GetValue<int>() - ox;
        i["y_internal"] = s["y_internal"]!.GetValue<int>() - oy;
        foreach (var name in new[] { "size_internal", "width_internal", "font_name", "font_id", "mirror", "bold", "italic", "multiline", "use_ttf", "inverted", "inverted_border_internal", "charset", "ttf_text_width_internal", "ttf_text_height_internal", "inverted_rect_width_internal", "inverted_rect_height_internal", "use_inverted_rectangle", "ttf_inverted_justify", "ttf_offset_internal", "text_kind", "word_wrap", "multiline_width_internal", "multiline_height_internal", "multiline_auto_position", "border_space_type", "disable_special_string_conversion" })
            Set(i, name, s, name);
        i["rotation_deg"] = RoundTrip(s["rotation_deg"]!);
        return i;
    }
    private static JsonObject Region(JsonObject c, JsonObject s, int ox, int oy)
    {
        var i = Common(c, "region");
        Set(i, "name", s, "name");
        Set(i, "region_kind", s, "region_kind");
        i["main_contour_internal"] = Points(s["main_contour"]!["points"]!.AsArray(), ox, oy);
        var holes = new JsonArray();
        foreach (var hole in s["holes"]!.AsArray())
            holes.Add(Points(hole!["points"]!.AsArray(), ox, oy));
        i["holes_internal"] = holes;
        return i;
    }
    private static JsonObject? Body(JsonObject c, JsonObject s, Dictionary<string, JsonObject> models, List<JsonObject> unusedModels, JsonArray assets, List<JsonObject> blockers)
    {
        var id = c["unique_id"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(id))
            id = "name:" + (s["unique_name"]?.GetValue<string>() ?? "");
        JsonObject? model = null;
        if (!string.IsNullOrWhiteSpace(id) && models.TryGetValue(id, out model))
            unusedModels.Remove(model);
        else if (unusedModels.Count > 0)
        {
            model = unusedModels[0];
            unusedModels.RemoveAt(0);
        }
        if (model is null)
        {
            blockers.Add(Block("component-body-model-not-exported", "Component body has no exact exported model", s));
            return null;
        }
        var exported = model["exported_path"]?.GetValue<string>();
        var rawHash = model["exported_sha256"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(exported) || string.IsNullOrWhiteSpace(rawHash))
        {
            blockers.Add(Block("component-body-model-not-exported", "Embedded STEP export failed", model));
            return null;
        }
        // Altium's model checksum is an import-instance implementation detail:
        // exporting and re-importing identical STEP geometry may change it.  The
        // normalized STEP payload is the portable semantic identity.
        var checksum = model["model_checksum"]?.ToString() ?? "";
        var semanticHash = model["exported_semantic_sha256"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(semanticHash) || semanticHash.Length != 64)
            semanticHash = StepSemanticIdentity.HashFileCached(exported, Path.Combine(Path.GetDirectoryName(exported)!, ".provider-cache"), rawHash);
        // Native model export filenames include a runtime object address.  Such a
        // name changes after every editor process and must never enter semantic
        // state.  Publish the payload under its content identity instead.
        var stableName = semanticHash + ".step";
        var stablePath = Path.Combine(Path.GetDirectoryName(exported)!, stableName);
        if (!string.Equals(exported, stablePath, StringComparison.OrdinalIgnoreCase))
            File.Copy(exported, stablePath, true);
        rawHash = HashFile(stablePath);
        if (!assets.Any(value => value!["sha256"]!.GetValue<string>() == semanticHash))
            assets.Add(new JsonObject { { "sha256", semanticHash }, { "raw_sha256", rawHash }, { "path", stableName }, { "native_path", stablePath }, { "kind", "step" } });
        var i = Common(c, "component-body");
        i["model_sha256"] = semanticHash;
        i["model_checksum"] = checksum;
        i["model_asset_sha256"] = rawHash;
        i["model_path"] = stablePath;
        var transform = model["transform"]!.AsObject();
        i["model_origin_internal"] = transform["origin_internal"]!.DeepClone();
        i["model_planar_rotation"] = RoundTrip(transform["rotation_deg"]!);
        i["model_rotation"] = new JsonArray(transform["model_rotation_deg"]!.AsArray().Select(value => RoundTrip(value!)).ToArray());
        Set(i, "model_dz_internal", transform, "model_dz_internal");
        Set(i, "standoff_height_internal", s, "standoff_height_internal");
        Set(i, "overall_height_internal", s, "overall_height_internal");
        Set(i, "projection", s, "projection");
        i["opacity"] = RoundTrip(s["opacity_3d"]!);
        Set(i, "embedded", model, "embedded");
        Set(i, "override_color", s, "override_color");
        Set(i, "color_3d", s, "color_3d");
        return i;
    }

    private static JsonObject? SchPrimitive(JsonObject c, JsonObject s, string kind)
    {
        if (kind is not ("pin" or "rectangle" or "line" or "arc" or "elliptical-arc" or "ellipse" or "polygon" or "polyline" or "text" or "label" or "parameter" or "designator" or "ieee-symbol"))
            return null;
        var i = new JsonObject { { "kind", kind }, { "unique_id", c["unique_id"]?.GetValue<string>() ?? StableId(c) }, { "part", c["owner_part_id"]?.GetValue<int>() ?? 1 }, { "display_mode", c["owner_display_mode"]?.GetValue<int>() ?? 0 } };
        if (c["x_internal"] is not null && c["y_internal"] is not null)
            i["at_internal"] = new JsonArray(c["x_internal"]!.GetValue<int>(), c["y_internal"]!.GetValue<int>());
        if (c["color"] is not null)
            i["color"] = c["color"]!.DeepClone();
        if (c["area_color"] is not null)
            i["area_color"] = c["area_color"]!.DeepClone();
        switch (kind)
        {
            case "pin":
                foreach (var name in new[] { "name", "designator", "orientation", "electrical", "length_internal", "show_name", "show_designator", "hidden", "hidden_net_name", "description", "swap_id_part", "swap_id_pin", "swap_id_part_pin", "swap_id_pair", "symbol_line_width", "designator_margin_internal" })
                    Set(i, name, s, name);
                break;
            case "rectangle":
            case "text":
                i["corner_internal"] = SchPoint(s["corner"]!);
                foreach (var name in new[] { "line_width", "solid", "transparent" })
                    Set(i, name, s, name);
                if (kind == "text")
                    foreach (var name in new[] { "text", "word_wrap", "show_border" })
                        Set(i, name, s, name);
                break;
            case "line":
                i["corner_internal"] = SchPoint(s["corner"]!);
                Set(i, "line_width", s, "line_width");
                Set(i, "line_style", s, "line_style");
                break;
            case "arc":
                foreach (var name in new[] { "radius_internal", "line_width" })
                    Set(i, name, s, name);
                i["start_angle_deg"] = RoundTrip(s["start_angle_deg"]!);
                i["end_angle_deg"] = RoundTrip(s["end_angle_deg"]!);
                break;
            case "elliptical-arc":
                foreach (var name in new[] { "radius_internal", "secondary_radius_internal", "line_width" })
                    Set(i, name, s, name);
                i["start_angle_deg"] = RoundTrip(s["start_angle_deg"]!);
                i["end_angle_deg"] = RoundTrip(s["end_angle_deg"]!);
                break;
            case "ellipse":
                foreach (var name in new[] { "radius_internal", "secondary_radius_internal", "line_width", "solid", "transparent" })
                    Set(i, name, s, name);
                break;
            case "polygon":
            case "polyline":
                var vertices = new JsonArray();
                foreach (var point in s["vertices"]!.AsArray())
                    vertices.Add(SchPoint(point!));
                i.Remove("at_internal");
                i["vertices_internal"] = vertices;
                foreach (var name in new[] { "line_width", "solid", "transparent" })
                    if (s[name] is not null)
                        Set(i, name, s, name);
                break;
            case "label":
                foreach (var name in new[] { "text", "orientation", "justification", "override_display_string", "mirrored" })
                    Set(i, name, s, name);
                SetPortableFont(i, s);
                break;
            case "ieee-symbol":
                foreach (var name in new[] { "symbol", "orientation", "mirrored", "line_width", "size_internal" })
                    Set(i, name, s, name);
                break;
            case "parameter":
            case "designator":
                foreach (var name in new[] { "name", "show_name", "orientation", "justification", "override_display_string", "mirrored", "autoposition", "hidden", "text_horz_anchor", "text_vert_anchor", "read_only_state", "description", "allow_library_synchronize", "allow_database_synchronize", "parameter_type" })
                    Set(i, name, s, name);
                SetPortableFont(i, s);
                i["value"] = s["value"]?.GetValue<string>() ?? "";
                if (s["autoposition"]?.GetValue<bool>() == true)
                    i.Remove("at_internal");
                break;
        }
        return i;
    }

    private static void SetPortableFont(JsonObject target, JsonObject source)
    {
        if (source["font_spec"] is not null)
            Set(target, "font_spec", source, "font_spec");
        else
            Set(target, "font_id", source, "font_id");
    }

    private static string NormalizeImplementationMap(string value)
    {
        var matches = Regex.Matches(value, @"\([^()]*\)").Select(match => match.Value).ToArray();
        if (matches.Length == 0)
            return value;
        var residue = Regex.Replace(value, @"\([^()]*\)|,|\s+", "");
        return residue.Length == 0 ? string.Join(",", matches.Order(StringComparer.Ordinal)) : value;
    }

    private static PlanSidecars EmitPlanSidecars(JsonElement parameters, JsonObject plan, string phase)
    {
        var summaryPath = OptionalPath(parameters, "summary_path");
        var approvalPath = OptionalPath(parameters, "approval_output_path");
        if (summaryPath is not null)
            ProviderDocuments.Write(summaryPath, ProviderDocuments.CreatePlanSummary(plan, phase));
        if (approvalPath is not null)
            ProviderDocuments.Write(approvalPath, ProviderDocuments.CreateApprovalLedger(plan));
        return new PlanSidecars(summaryPath, approvalPath);
    }

    private static JsonObject CreatePlan(JsonObject desired, JsonObject observed, JsonObject? prior, bool allowDelete, IReadOnlyList<Approval> approvals)
    {
        using var profPlan = Prof.Span("library.plan.create");
        var wanted = Resources(desired);
        var actual = Resources(observed);
        var old = prior is null ? new Dictionary<string, JsonObject>(StringComparer.Ordinal) : Resources(prior);
        var operations = new JsonArray();
        var blockers = new JsonArray();
        var movedFrom = new HashSet<string>(StringComparer.Ordinal);
        var movedTo = new HashSet<string>(StringComparer.Ordinal);
        var declaredFrom = new HashSet<string>(StringComparer.Ordinal);
        var declaredTo = new HashSet<string>(StringComparer.Ordinal);
        var approvalKeys = approvals.Select(value => (value.Address, value.Risk, value.BeforeHash, value.AfterHash)).ToHashSet();
        if (prior?["layer_profile"] is JsonObject priorProfile && CanonicalHash(priorProfile) != CanonicalHash(desired["layer_profile"]!))
        {
            var beforeHash = "sha256:" + CanonicalHash(priorProfile);
            var afterHash = "sha256:" + CanonicalHash(desired["layer_profile"]!);
            var approved = approvalKeys.Contains(("library.layer_profile", "layer-role", beforeHash, afterHash));
            var required = new JsonArray();
            if (!approved)
                required.Add(ApprovalNode("library.layer_profile", "layer-role", beforeHash, afterHash));
            var row = new JsonObject { { "address", "library.layer_profile" }, { "name", desired["layer_profile"]?["id"]?.GetValue<string>() ?? "layer-profile" }, { "action", approved ? "state-update" : "blocked" }, { "reason", approved ? "approved layer-role state change" : "electrical-risk approval required: layer-role" }, { "before_hash", beforeHash }, { "after_hash", afterHash }, { "risks", new JsonArray("layer-role") }, { "required_approvals", required }, { "property_changes", PropertyChanges(priorProfile, desired["layer_profile"]) } };
            operations.Add(row);
            if (!approved)
                blockers.Add(row.DeepClone());
        }
        foreach (var node in desired["moved"] as JsonArray ?? new JsonArray())
        {
            if (node is not JsonObject move || move["from"] is not JsonValue sourceValue || move["to"] is not JsonValue targetValue)
                throw new ApiException(400, "LIBRARY_MOVE_INVALID", "Every moved entry requires from and to addresses.");
            var source = sourceValue.GetValue<string>();
            var target = targetValue.GetValue<string>();
            string? failure = null;
            if (source.Length == 0 || target.Length == 0 || source == target || declaredFrom.Contains(source) || declaredTo.Contains(target))
                failure = "ambiguous moved mapping";
            else if (!wanted.ContainsKey(target))
                failure = "moved target missing from desired state";
            else if (wanted[target]["ownership"]?.GetValue<string>() != "managed")
                failure = "moved target is not managed";
            else if (wanted.ContainsKey(source) || (actual.ContainsKey(source) && actual.ContainsKey(target)))
                failure = "moved source/target address collision";
            else if (!actual.ContainsKey(source) && !actual.ContainsKey(target))
                failure = "moved source missing from native library";
            else if (actual.ContainsKey(source) && actual[source]["kind"]!.GetValue<string>() != wanted[target]["kind"]!.GetValue<string>())
                failure = "moved resource kind mismatch";
            declaredFrom.Add(source);
            declaredTo.Add(target);
            actual.TryGetValue(source, out var sourceResource);
            wanted.TryGetValue(target, out var targetResource);
            if (failure is null && sourceResource is null)
            {
                movedFrom.Add(source);
                continue;
            }
            var beforeHash = sourceResource is null ? null : "sha256:" + CanonicalHash(sourceResource["spec"]!);
            var effectiveTarget = targetResource is null ? null : EffectiveSpec(targetResource, sourceResource);
            var afterHash = effectiveTarget is null ? null : "sha256:" + CanonicalHash(effectiveTarget);
            var risks = targetResource is null || beforeHash == afterHash ? Array.Empty<string>() : ResourceRisks(targetResource["kind"]!.GetValue<string>(), sourceResource?["spec"] as JsonObject, targetResource["spec"]!.AsObject());
            var required = new JsonArray();
            foreach (var risk in risks)
                if (!approvalKeys.Contains((target, risk, beforeHash, afterHash)))
                    required.Add(ApprovalNode(target, risk, beforeHash, afterHash));
            if (failure is null && required.Count > 0)
                failure = "electrical-risk approval required: " + string.Join(", ", required.Select(value => value!["risk"]!.GetValue<string>()));
            var row = new JsonObject { { "address", target }, { "from_address", source }, { "name", targetResource?["name"]?.GetValue<string>() ?? target }, { "action", failure is null ? "move" : "blocked" }, { "reason", failure ?? "explicit moved declaration" }, { "before_hash", beforeHash }, { "after_hash", afterHash }, { "risks", new JsonArray(risks.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) }, { "required_approvals", required }, { "property_changes", PropertyChanges(sourceResource?["spec"], effectiveTarget) } };
            if (failure is null)
            {
                row["from_name"] = sourceResource!["name"]!.GetValue<string>();
                movedFrom.Add(source);
                movedTo.Add(target);
            }
            else
                blockers.Add(row.DeepClone());
            operations.Add(row);
        }
        // Altium's default symbol in a new SchLib (etch new) goes once the first real symbol is created.
        var desiredCreatesSymbol = wanted.Any(pair => pair.Key.StartsWith("schlib.symbol.", StringComparison.Ordinal) && !actual.ContainsKey(pair.Key) && (pair.Value["ownership"]?.GetValue<string>() ?? "managed") == "managed");
        foreach (var address in wanted.Keys.Union(actual.Keys).Union(old.Keys).Except(movedFrom).Except(movedTo).OrderBy(value => value, StringComparer.Ordinal))
        {
            wanted.TryGetValue(address, out var want);
            actual.TryGetValue(address, out var have);
            old.TryGetValue(address, out var before);
            var action = "no-op";
            var reason = "converged";
            var ownership = (want ?? before)?["ownership"]?.GetValue<string>() ?? "managed";
            var beforeHash = have is null ? null : "sha256:" + CanonicalHash(have["spec"]!);
            var afterHash = want is null ? null : "sha256:" + EffectiveSpecHash(want, have);
            var risks = want is null || beforeHash == afterHash ? Array.Empty<string>() : ResourceRisks(want["kind"]!.GetValue<string>(), (before ?? have)?["spec"] as JsonObject, want["spec"]!.AsObject());
            var required = new JsonArray();
            foreach (var risk in risks)
                if (!approvalKeys.Contains((address, risk, beforeHash, afterHash)))
                    required.Add(ApprovalNode(address, risk, beforeHash, afterHash));
            if (want is not null && have is null)
            {
                if (ownership == "managed")
                {
                    action = "create";
                    reason = "missing from native library";
                }
                else
                {
                    action = "blocked";
                    reason = $"ownership mode {ownership} requires an existing native resource";
                }
            }
            else if (want is null && have is not null)
            {
                if (SchLibPlaceholderCore.ReplaceOnApply(have, before, actual.Count, desiredCreatesSymbol))
                {
                    action = "delete";
                    reason = SchLibPlaceholderCore.PlanReason;
                }
                else if (before is null || before["ownership"]?.GetValue<string>() != "managed")
                {
                    action = "preserve";
                    reason = "unmanaged native resource";
                }
                else if ((before["lifecycle"] as JsonObject)?["prevent_destroy"]?.GetValue<bool>() ?? true)
                {
                    action = "blocked";
                    reason = "prevent_destroy";
                }
                else if (allowDelete)
                {
                    action = "delete";
                    reason = "removed from desired state";
                }
                else
                {
                    action = "blocked";
                    reason = "deletion requires allow_delete";
                }
            }
            else if (want is not null && have is not null && afterHash != beforeHash)
            {
                if (ownership is "imported" or "observe")
                {
                    action = "preserve";
                    reason = $"ownership mode {ownership}";
                }
                else
                {
                    var drifted = before is not null && CanonicalHash(before["spec"]!) != CanonicalHash(have["spec"]!);
                    var changed = before is null || CanonicalHash(before["spec"]!) != CanonicalHash(want["spec"]!);
                    if (drifted && changed)
                    {
                        action = "conflict";
                        reason = "desired and native state both changed";
                    }
                    else
                    {
                        action = "update";
                        reason = "semantic state differs";
                    }
                }
            }
            else if (risks.Length > 0 && required.Count == 0)
            {
                action = "state-update";
                reason = "approved lifecycle-only electrical change";
            }
            if (action is "create" or "update" && want?["spec"]?["description"] is JsonValue descriptionValue
                && descriptionValue.TryGetValue<string>(out var description) && description != description.Trim(DescriptionTrim)
                && !string.Equals(description, (have?["spec"]?["description"] as JsonValue)?.GetValue<string>(), StringComparison.Ordinal))
            {
                // Altium trims these on save, so the apply would read back a different description and roll back.
                action = "blocked";
                reason = DescriptionWhitespaceReason;
            }
            if (required.Count > 0 && ownership == "managed")
            {
                action = "blocked";
                reason = "electrical-risk approval required: " + string.Join(", ", required.Select(value => value!["risk"]!.GetValue<string>()));
            }
            var row = new JsonObject { { "address", address }, { "name", (want ?? have ?? before)!["name"]!.GetValue<string>() }, { "action", action }, { "reason", reason }, { "before_hash", beforeHash }, { "after_hash", afterHash }, { "risks", new JsonArray(risks.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) }, { "required_approvals", required }, { "property_changes", beforeHash == afterHash ? new JsonArray() : PropertyChanges(have?["spec"], want is null ? null : EffectiveSpec(want, have)) } };
            operations.Add(row);
            if (action is "blocked" or "conflict")
                blockers.Add(row.DeepClone());
        }
        var beforeTargets = operations.Where(value => value!["address"]!.GetValue<string>() != "library.layer_profile" && value["action"]!.GetValue<string>() is "update" or "move" or "delete" or "blocked" or "conflict").Select(value => value!["from_name"]?.GetValue<string>() ?? value["name"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var afterTargets = operations.Where(value => value!["action"]!.GetValue<string>() is "create" or "update" or "move").Select(value => value!["name"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        var summary = new JsonObject { { "operation_count", operations.Count }, { "change_count", operations.Count(value => value!["action"]!.GetValue<string>() is "create" or "update" or "move" or "delete" or "state-update") }, { "blocker_count", blockers.Count }, { "electrical_risk_count", operations.Sum(value => value!["risks"]!.AsArray().Count) }, { "property_change_count", operations.Sum(value => value!["property_changes"]!.AsArray().Count) }, { "render_targets", new JsonObject { { "before", new JsonArray(beforeTargets.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) }, { "after", new JsonArray(afterTargets.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) } } } };
        var approvalNodes = new JsonArray(approvals.Select(value => (JsonNode)ApprovalNode(value.Address, value.Risk, value.BeforeHash, value.AfterHash)).ToArray());
        var plan = new JsonObject { { "schema", PlanSchema }, { "version", Version }, { "library_kind", desired["library_kind"]!.GetValue<string>() }, { "source_snapshot", desired["source_snapshot"]?.DeepClone() }, { "desired_hash", "sha256:" + CanonicalHash(desired) }, { "observed_hash", "sha256:" + CanonicalHash(observed) }, { "prior_state_hash", prior is null ? null : "sha256:" + CanonicalHash(prior) }, { "policy_hash", ApprovalDecisionCore.LibraryPolicyHash }, { "provider_fingerprint", ApprovalDecisionCore.LibraryProviderFingerprint }, { "allow_delete", allowDelete }, { "approvals", approvalNodes }, { "operations", operations }, { "blockers", blockers }, { "summary", summary } };
        plan["content_hash"] = "sha256:" + CanonicalHash(plan);
        return plan;
    }

    private static IReadOnlyList<Approval> ParseApprovals(JsonElement parameters)
    {
        JsonElement value;
        if (parameters.TryGetProperty("approvals_path", out var pathValue))
        {
            var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString() ?? "");
            var array = ProviderDocuments.ReadApprovalLedger(path);
            value = JsonSerializer.SerializeToElement(array, JsonOptions.Default);
        }
        else if (!parameters.TryGetProperty("approvals", out value))
            return Array.Empty<Approval>();
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "LIBRARY_APPROVAL_INVALID", "approvals must be an array.");
        var result = new List<Approval>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.EnumerateArray())
        {
            JsonFields.Only(item, "library lifecycle approval", "address", "risk", "before_hash", "after_hash");
            var address = JsonFields.String(item, "address") ?? "";
            var risk = JsonFields.String(item, "risk") ?? "";
            var before = NullableApprovalHash(item, "before_hash");
            var after = NullableApprovalHash(item, "after_hash");
            if (address.Length == 0 || risk is not ("pin-number" or "pad-designator" or "pin-pad-map" or "drill" or "plating" or "layer-role") || !ValidApprovalHash(before) || !ValidApprovalHash(after))
                throw new ApiException(400, "LIBRARY_APPROVAL_INVALID", item.GetRawText());
            if (!seen.Add(string.Join("\n", address, risk, before ?? "", after ?? "")))
                throw new ApiException(400, "LIBRARY_APPROVAL_DUPLICATE", address + ":" + risk);
            result.Add(new Approval(address, risk, before, after));
        }
        return result;
    }
    private static string? NullableApprovalHash(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "INVALID_FIELD_TYPE", name + " must be a string or null.");
        return value.GetString();
    }
    private static bool ValidApprovalHash(string? value) => value is null || Regex.IsMatch(value, @"^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static JsonObject ApprovalNode(string address, string risk, string? before, string? after) => new() { { "address", address }, { "risk", risk }, { "before_hash", before }, { "after_hash", after } };
    private static void RequireLayerProfileMatch(JsonObject desired, JsonObject observed)
    {
        // Compare the layer-role mapping itself; the schema/version envelope and an
        // empty ambiguity list carry no mapping, so older desired bundles still match.
        static string Semantic(JsonNode? profile)
        {
            var value = profile as JsonObject;
            var ambiguities = value?["ambiguities"] as JsonArray;
            return CanonicalHash(new JsonObject { ["id"] = value?["id"]?.DeepClone(), ["roles"] = value?["roles"]?.DeepClone(), ["ambiguities"] = ambiguities is { Count: > 0 } ? ambiguities.DeepClone() : null });
        }
        if (Semantic(desired["layer_profile"]) != Semantic(observed["layer_profile"]))
            throw new ApiException(409, "LIBRARY_LAYER_PROFILE_MISMATCH", "Desired and observed libraries use different layer-role mappings.", new
            {
                desired = desired["layer_profile"],
                observed = observed["layer_profile"]
            });
    }
    /// <summary>CanonicalHash(EffectiveSpec(resource, observed)) without cloning when no
    /// ignore_changes apply (the effective spec is then an exact copy of the desired spec).</summary>
    private static string EffectiveSpecHash(JsonObject resource, JsonObject? observed)
        => observed is null || (resource["lifecycle"] as JsonObject)?["ignore_changes"] is not JsonArray
            ? CanonicalHash(resource["spec"]!)
            : CanonicalHash(EffectiveSpec(resource, observed));

    private static JsonObject EffectiveSpec(JsonObject resource, JsonObject? observed)
    {
        var result = resource["spec"]!.DeepClone().AsObject();
        if (observed is null)
            return result;
        var lifecycle = resource["lifecycle"] as JsonObject;
        if (lifecycle?["ignore_changes"] is not JsonArray ignored)
            return result;
        foreach (var node in ignored)
        {
            var pointer = node?.GetValue<string>() ?? throw new ApiException(400, "LIBRARY_IGNORE_PATH_INVALID", "ignore_changes entries must be strings.");
            ReplacePointer(result, observed["spec"]!, pointer);
        }
        return result;
    }
    private static void ReplacePointer(JsonNode target, JsonNode source, string pointer)
    {
        if (!pointer.StartsWith('/') || pointer == "/" || Regex.IsMatch(pointer, @"~(?![01])"))
            throw new ApiException(400, "LIBRARY_IGNORE_PATH_INVALID", pointer);
        var parts = pointer[1..].Split('/').Select(value => value.Replace("~1", "/").Replace("~0", "~")).ToArray();
        JsonNode? targetParent = target;
        JsonNode? sourceParent = source;
        for (var index = 0; index < parts.Length - 1; index++)
        {
            targetParent = Child(targetParent, parts[index]);
            sourceParent = Child(sourceParent, parts[index]);
            if (targetParent is null)
                throw new ApiException(400, "LIBRARY_IGNORE_PATH_INVALID", "Target parent is absent: " + pointer);
        }
        var leaf = parts[^1];
        var sourceValue = Child(sourceParent, leaf);
        if (targetParent is JsonObject targetObject)
        {
            if (sourceValue is null)
                targetObject.Remove(leaf);
            else
                targetObject[leaf] = sourceValue.DeepClone();
            return;
        }
        if (targetParent is JsonArray targetArray && int.TryParse(leaf, out var arrayIndex) && arrayIndex >= 0 && arrayIndex < targetArray.Count)
        {
            if (sourceValue is null)
                targetArray.RemoveAt(arrayIndex);
            else
                targetArray[arrayIndex] = sourceValue.DeepClone();
            return;
        }
        throw new ApiException(400, "LIBRARY_IGNORE_PATH_INVALID", "Target is not addressable: " + pointer);
    }
    private static JsonNode? Child(JsonNode? node, string part) => node switch { JsonObject value => value[part], JsonArray value when int.TryParse(part, out var index) && index >= 0 && index < value.Count => value[index], _ => null };
    private static string[] ResourceRisks(string kind, JsonObject? before, JsonObject? after)
    {
        var candidates = kind == "symbol" ? new[] { "pin-number", "pin-pad-map" } : new[] { "pad-designator", "drill", "plating" };
        return candidates.Where(risk => RiskSignature(before, risk) != RiskSignature(after, risk)).ToArray();
    }
    private static string RiskSignature(JsonObject? spec, string risk)
    {
        spec ??= new JsonObject();
        var primitives = spec["primitives"] as JsonArray ?? new JsonArray();
        var rows = new List<JsonNode>();
        if (risk == "pin-number")
            foreach (var item in primitives.Where(value => value?["kind"]?.GetValue<string>() == "pin"))
                rows.Add(JsonValue.Create(item!["designator"]?.GetValue<string>() ?? "")!);
        else if (risk == "pad-designator")
            foreach (var item in primitives.Where(value => value?["kind"]?.GetValue<string>() == "pad"))
                rows.Add(new JsonArray(JsonValue.Create(item!["designator"]?.GetValue<string>() ?? ""), item["x_internal"]?.DeepClone(), item["y_internal"]?.DeepClone()));
        else if (risk == "pin-pad-map")
            foreach (var item in spec["implementations"] as JsonArray ?? new JsonArray())
                rows.Add(JsonValue.Create(ProviderDocuments.NormalizePinMap(item?["map_as_string"]?.GetValue<string>() ?? ""))!);
        else
            foreach (var item in primitives.Where(value => value?["kind"]?.GetValue<string>() == "pad" && ((value?["hole_size_internal"]?.GetValue<int>() ?? 0) > 0 || (value?["hole_width_internal"]?.GetValue<int>() ?? 0) > 0)))
            {
                if (risk == "plating")
                    rows.Add(JsonValue.Create(item!["plated"]?.GetValue<bool>() ?? false)!);
                else
                    rows.Add(new JsonArray(item!["hole_size_internal"]?.DeepClone(), item["hole_width_internal"]?.DeepClone(), item["hole_type"]?.DeepClone(), item["drill_type"]?.DeepClone(), item["hole_rotation_deg"]?.DeepClone()));
            }
        var ordered = rows.OrderBy(value => CanonicalJson(CanonicalNode(value)), StringComparer.Ordinal).Select(value => value.DeepClone()).ToArray();
        return "sha256:" + CanonicalHash(new JsonArray(ordered));
    }

    private static JsonObject State(JsonObject desired, JsonObject observed, JsonObject? prior, bool advance)
    {
        var lineage = prior?["lineage"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
        var serial = (prior?["serial"]?.GetValue<int>() ?? 0) + (advance ? 1 : 0);
        var state = new JsonObject { { "schema", StateSchema }, { "version", Version }, { "lineage", lineage }, { "serial", serial }, { "previous_state_hash", advance && prior is not null ? "sha256:" + CanonicalHash(prior) : null }, { "library_kind", desired["library_kind"]!.GetValue<string>() }, { "source_snapshot", desired["source_snapshot"]?.DeepClone() }, { "source_observation_hash", "sha256:" + CanonicalHash(observed) }, { "layer_profile", desired["layer_profile"]?.DeepClone() }, { "resources", desired["resources"]!.DeepClone() } };
        state["content_hash"] = "sha256:" + CanonicalHash(state);
        return state;
    }
    private static void RequireOwnership(string mode, string field)
    {
        if (mode is not ("managed" or "imported" or "observe"))
            throw new ApiException(400, "LIBRARY_OWNERSHIP_INVALID", field, new
            {
                mode,
                supported = new[] { "managed", "imported", "observe" }
            });
    }
    private static JsonObject OwnershipCounts(JsonObject bundle)
    {
        var counts = new JsonObject { { "managed", 0 }, { "imported", 0 }, { "observe", 0 } };
        foreach (var resource in bundle["resources"]!.AsArray())
        {
            var mode = resource!["ownership"]!.GetValue<string>();
            counts[mode] = counts[mode]!.GetValue<int>() + 1;
        }
        return counts;
    }
    private static JsonObject AdoptionReport(string status, string path, string before, string after, JsonObject observed, JsonObject? desired, JsonObject? state, string defaultOwnership, IReadOnlyDictionary<string, string> overrides, string assetDirectory)
    {
        var report = new JsonObject { { "schema", AdoptionSchema }, { "version", Version }, { "status", status }, { "path", path }, { "native_sha256_before", before }, { "native_sha256_after", after }, { "native_mutations", 0 }, { "complete", observed["loss_report"]!["complete"]!.GetValue<bool>() }, { "loss_report", observed["loss_report"]!.DeepClone() }, { "observed_hash", "sha256:" + CanonicalHash(observed) }, { "desired_hash", desired is null ? null : "sha256:" + CanonicalHash(desired) }, { "state_hash", state is null ? null : "sha256:" + CanonicalHash(state) }, { "resource_count", observed["resources"]!.AsArray().Count }, { "asset_count", observed["assets"]!.AsArray().Count }, { "asset_directory", assetDirectory }, { "default_ownership", defaultOwnership }, { "ownership_overrides", JsonNode.Parse(JsonSerializer.Serialize(overrides, JsonOptions.Default)) }, { "ownership_counts", desired is null ? null : OwnershipCounts(desired) }, { "authority", "fresh native library refresh and byte-hash nonmutation proof" } };
        report["content_hash"] = "sha256:" + CanonicalHash(report);
        return report;
    }
    private static void HydrateExecutionAssets(JsonObject operation, JsonObject desired, string assetDirectory)
    {
        var assets = desired["assets"]!.AsArray().Where(value => value is JsonObject).Select(value => value!.AsObject())
            .Where(value => value["sha256"] is JsonValue).ToDictionary(value => value["sha256"]!.GetValue<string>().Replace("sha256:", "", StringComparison.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var root = Path.GetFullPath(assetDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var primitive in operation["primitives"]!.AsArray().Where(value => value?["kind"]?.GetValue<string>() == "component-body"))
        {
            var body = primitive!.AsObject();
            var semantic = body["model_sha256"]?.GetValue<string>()?.Replace("sha256:", "", StringComparison.OrdinalIgnoreCase) ?? throw new ApiException(400, "MODEL_ASSET_ID_REQUIRED", "component-body.model_sha256");
            if (!assets.TryGetValue(semantic, out var asset) || asset["kind"]?.GetValue<string>() != "step")
                throw new ApiException(422, "MODEL_ASSET_NOT_DECLARED", semantic);
            var relative = asset["path"]?.GetValue<string>() ?? throw new ApiException(422, "MODEL_ASSET_PATH_REQUIRED", semantic);
            if (Path.IsPathRooted(relative))
                throw new ApiException(422, "MODEL_ASSET_PATH_NOT_RELATIVE", relative);
            var resolved = Path.GetFullPath(Path.Combine(root, relative));
            if (!resolved.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(422, "MODEL_ASSET_PATH_ESCAPE", relative);
            if (!File.Exists(resolved))
                throw new ApiException(404, "MODEL_ASSET_NOT_FOUND", resolved);
            if (!StepSemanticIdentity.Matches(resolved, semantic, Path.Combine(assetDirectory, ".provider-cache")))
                throw new ApiException(409, "MODEL_ASSET_HASH_MISMATCH", relative, new
                {
                    expected = semantic,
                    actual = StepSemanticIdentity.HashFileCached(resolved, Path.Combine(assetDirectory, ".provider-cache"))
                });
            body["model_path"] = resolved;
        }
    }
    private static JsonObject Receipt(string path, JsonObject desired, JsonObject before, JsonObject after, string nativeBefore, JsonObject plan, JsonObject state, object nativeResult, string status, string? journal)
    {
        var value = new JsonObject { { "schema", ReceiptSchema }, { "version", Version }, { "status", status }, { "path", path }, { "source_snapshot", desired["source_snapshot"]?.DeepClone() }, { "desired_hash", "sha256:" + CanonicalHash(desired) }, { "observed_hash_before", "sha256:" + CanonicalHash(before) }, { "observed_hash_after", "sha256:" + CanonicalHash(after) }, { "native_sha256_before", nativeBefore }, { "native_sha256_after", HashFile(path) }, { "plan_hash", "sha256:" + CanonicalHash(plan) }, { "state_hash", "sha256:" + CanonicalHash(state) }, { "state_lineage", state["lineage"]!.DeepClone() }, { "state_serial", state["serial"]!.DeepClone() }, { "journal_path", journal }, { "native_result", JsonNode.Parse(JsonSerializer.Serialize(nativeResult, JsonOptions.Default)) }, { "applied_utc", DateTimeOffset.UtcNow } };
        value["content_hash"] = "sha256:" + CanonicalHash(value);
        return value;
    }
    private static JsonArray ResourceDiff(JsonObject desired, JsonObject observed, IReadOnlySet<string>? requiredAbsent = null)
    {
        var left = Resources(desired);
        var right = Resources(observed);
        var rows = new JsonArray();
        foreach (var address in left.Keys.Union(right.Keys).OrderBy(value => value, StringComparer.Ordinal))
        {
            left.TryGetValue(address, out var a);
            right.TryGetValue(address, out var b);
            if (a is null)
            {
                if (requiredAbsent?.Contains(address) != true)
                    continue;
            }
            else if (a["ownership"]?.GetValue<string>() != "managed")
                continue;
            var ah = a is null ? null : EffectiveSpecHash(a, b);
            var bh = b is null ? null : CanonicalHash(b["spec"]!);
            if (ah != bh)
                rows.Add(new JsonObject { { "address", address }, { "desired_hash", ah is null ? null : "sha256:" + ah }, { "observed_hash", bh is null ? null : "sha256:" + bh } });
        }
        return rows;
    }
    private static bool DescriptionOnly(JsonObject before, JsonObject after)
    {
        var left = before.DeepClone().AsObject();
        var right = after.DeepClone().AsObject();
        left["description"] = null;
        right["description"] = null;
        return CanonicalHash(left) == CanonicalHash(right);
    }
    private static Dictionary<string, JsonObject> Resources(JsonObject value) => value["resources"]!.AsArray().ToDictionary(item => item!["address"]!.GetValue<string>(), item => item!.AsObject(), StringComparer.Ordinal);

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject ReadCanonical(string path, string schema)
    {
        var value = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject() ?? throw new ApiException(400, "LIBRARY_BUNDLE_INVALID", path);
        if (!IrNamespace.Matches(Text(value["schema"]), schema) || Text(value["version"]) != Version)
        {
            var (message, details) = IrNamespace.Unsupported(path, value["schema"], value["version"], schema, Version);
            throw new ApiException(400, "LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED", message, details);
        }
        var supplied = value["content_hash"]?.GetValue<string>();
        var actual = "sha256:" + CanonicalHash(value);
        if (supplied != actual)
            throw new ApiException(409, "LIBRARY_BUNDLE_HASH_STALE", path, new
            {
                supplied,
                actual
            });
        return value;
    }
    private static JsonObject ResolveLayerProfile(JsonElement? supplied, string libraryKind, bool requireExplicit)
    {
        if (!supplied.HasValue)
        {
            if (requireExplicit && libraryKind == "PcbLib")
                throw new ApiException(422, "LAYER_PROFILE_REQUIRED", "PcbLib import requires an explicit layer-role profile.");
            return new JsonObject { { "schema", "org.etch.library-layer-profile" }, { "version", Version }, { "id", "native-layer-identities" }, { "roles", new JsonObject() }, { "ambiguities", new JsonArray() } };
        }
        var profile = JsonNode.Parse(supplied.Value.GetRawText())?.AsObject() ?? throw new ApiException(400, "LAYER_PROFILE_INVALID", "layer_profile must be an object.");
        if (!IrNamespace.Matches(profile["schema"]?.GetValue<string>(), "org.etch.library-layer-profile") || profile["version"]?.GetValue<string>() != Version)
            throw new ApiException(400, "LAYER_PROFILE_SCHEMA_UNSUPPORTED", "layer_profile schema/version is unsupported.");
        if (profile["id"] is not JsonValue id || string.IsNullOrWhiteSpace(id.GetValue<string>()) || profile["roles"] is not JsonObject roles)
            throw new ApiException(400, "LAYER_PROFILE_INVALID", "layer_profile requires nonempty id and roles.");
        if (requireExplicit && libraryKind == "PcbLib" && roles["assembly.top"] is not JsonValue)
            throw new ApiException(422, "LAYER_PROFILE_INCOMPLETE", "PcbLib import requires an explicit assembly.top role.");
        if (profile["ambiguities"] is JsonArray ambiguities)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in ambiguities)
            {
                if (node is not JsonObject ambiguity || ambiguity["role"] is not JsonValue roleValue || ambiguity["candidates"] is not JsonArray candidates || ambiguity["selected"] is not JsonValue selectedValue)
                    throw new ApiException(400, "LAYER_PROFILE_AMBIGUITY_INVALID", "Every ambiguity requires role, candidates and selected.");
                var role = roleValue.GetValue<string>();
                var selected = selectedValue.GetValue<string>();
                var values = candidates.Select(value => value?.GetValue<string>() ?? "").Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (!seen.Add(role) || values.Length < 2 || !values.Contains(selected, StringComparer.OrdinalIgnoreCase) || roles[role]?.GetValue<string>() != selected || string.IsNullOrWhiteSpace(ambiguity["rationale"]?.GetValue<string>()))
                    throw new ApiException(422, "LAYER_PROFILE_AMBIGUOUS", "Layer-role ambiguity is not explicitly and consistently resolved.", ambiguity);
            }
        }
        return profile.DeepClone().AsObject();
    }
    private static void RequireComplete(JsonObject value, string source)
    {
        if (value["loss_report"]?["complete"]?.GetValue<bool>() != true)
            throw new ApiException(422, "LIBRARY_BUNDLE_INCOMPLETE", $"{source} library bundle has loss blockers.", value["loss_report"]);
    }
    private static void RequireStateKind(JsonObject state, JsonObject desired, string path)
    {
        var actual = state["library_kind"]?.GetValue<string>();
        var expected = desired["library_kind"]?.GetValue<string>();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new ApiException(409, "LIBRARY_STATE_KIND_MISMATCH", "Prior state belongs to a different library kind.", new
            {
                path,
                expected,
                actual
            });
    }
    private static JsonObject ObjectNode(object value) => JsonNode.Parse(JsonSerializer.Serialize(value, JsonOptions.Default))!.AsObject();
    private static JsonElement JsonElementOf(object value) => JsonSerializer.SerializeToElement(value, JsonOptions.Default);
    private static string CanonicalJson(JsonNode value) => ProviderDocuments.Serialize(value);
    // Canonical-hash cost of the current converge, reported in its timings_ms.
    [ThreadStatic] private static long _hashTicks;
    [ThreadStatic] private static int _hashCalls;
    // Documents a converge only reads (desired, observed, prior, readback) are hashed many times
    // by plan/state/receipt; within one converge their hashes, and their resources' spec hashes,
    // are computed once. Only nodes registered with Freeze are memoized.
    [ThreadStatic] private static Dictionary<JsonNode, string?>? _frozenHashes;

    private static void Freeze(JsonObject? document)
    {
        if (_frozenHashes is null || document is null)
            return;
        _frozenHashes.TryAdd(document, null);
        foreach (var resource in document["resources"] as JsonArray ?? [])
            if (resource?["spec"] is JsonNode spec)
                _frozenHashes.TryAdd(spec, null);
    }

    private static string CanonicalHash(JsonNode value)
    {
        if (_frozenHashes is not null && _frozenHashes.TryGetValue(value, out var known) && known is not null)
            return known;
        using var profHash = Prof.Span("library.canonical_hash");
        var start = Stopwatch.GetTimestamp();
        try
        {
            var hash = ProviderDocuments.Hash(value);
            if (_frozenHashes is not null && _frozenHashes.ContainsKey(value))
                _frozenHashes[value] = hash;
            return hash;
        }
        finally { _hashTicks += Stopwatch.GetTimestamp() - start; _hashCalls++; }
    }
    private static JsonArray PropertyChanges(JsonNode? before, JsonNode? after)
    {
        var changes = new JsonArray();
        Walk(CanonicalNode(before), CanonicalNode(after), "$");
        return changes;
        void Walk(JsonNode? left, JsonNode? right, string path)
        {
            if (JsonNode.DeepEquals(left, right))
                return;
            if (left is JsonObject leftObject && right is JsonObject rightObject)
            {
                foreach (var key in leftObject.Select(value => value.Key).Union(rightObject.Select(value => value.Key)).OrderBy(value => value, StringComparer.Ordinal))
                    Walk(leftObject[key], rightObject[key], path + "/" + key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal));
                return;
            }
            if (left is JsonArray leftArray && right is JsonArray rightArray && leftArray.Count == rightArray.Count)
            {
                for (var index = 0; index < leftArray.Count; index++)
                    Walk(leftArray[index], rightArray[index], path + "/" + index.ToString(CultureInfo.InvariantCulture));
                return;
            }
            changes.Add(new JsonObject { { "path", path }, { "before", left?.DeepClone() }, { "after", right?.DeepClone() } });
        }
    }
    private static JsonNode CanonicalNode(JsonNode? node, string? key = null) => ProviderDocuments.Canonicalize(node, key);
    private static void WriteCanonical(string path, JsonObject value) => ProviderDocuments.StampAndWrite(path, value);
    private static void WriteJson(string path, JsonNode value)
    {
        OutputFolderCore.RefuseDesignFile(path, "path");                      // a JSON document never replaces a design file
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, value.ToJsonString(JsonOptions.Indented), new UTF8Encoding(false));
        File.Move(temporary, path, true);
    }
    internal static string WorkerRecycleMarkerPath => Path.Combine(InstanceConfiguration.WatchdogRoot, "recycle-after-job.requested");
    private static void ScheduleWorkerRecycle(string path, bool complete)
    {
        // Marker only. The existing watchdog recycles after /v1/ready is idle.
        // No new watcher: operator/agent triggered the pull that wrote this file.
        WriteJson(WorkerRecycleMarkerPath, new JsonObject{
            {"schema","org.etch.worker-recycle-request"},
            {"version","1.0.0"},
            {"utc",DateTimeOffset.UtcNow.ToString("o")},
            {"path",path},
            {"complete",complete},
            {"authority","session-end background pull; recycle after dispatcher idle; no watcher"}
        });
    }
    private static string LibraryPath(JsonElement value)
    {
        var path = RequiredPath(value, "path");
        if (!File.Exists(path) || !(path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(404, "LIBRARY_NOT_FOUND", path);
        return path;
    }
    private static string RequiredPath(JsonElement value, string name)
    {
        var supplied = JsonFields.String(value, name);
        if (string.IsNullOrWhiteSpace(supplied))
            throw new ApiException(400, "PATH_REQUIRED", name);
        return ServerConfig.Load().RequireAllowedPath(supplied);
    }
    private static string? OptionalPath(JsonElement value, string name)
    {
        var supplied = JsonFields.String(value, name);
        return string.IsNullOrWhiteSpace(supplied) ? null : ServerConfig.Load().RequireAllowedPath(supplied);
    }
    /// <summary>Per-component content hashes (name -> canonical spec hash) from the observed-state
    /// cache of this exact library file, or null when no cache exists (e.g. right after a GUI save).
    /// Lets renders key captures per footprint/symbol instead of per library file.</summary>
    internal static Dictionary<string, string>? CachedComponentHashes(string path, string nativeSha)
    {
        try
        {
            var kind = path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) ? "PcbLib"
                : path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase) ? "SchLib" : null;
            if (kind is null)
                return null;
            var profile = ResolveLayerProfile(null, kind, false);
            var directory = Path.GetDirectoryName(path)!;
            var stem = Path.GetFileNameWithoutExtension(path);
            foreach (var assets in new[] { Path.Combine(directory, stem + ".assets"), Path.Combine(directory, stem + ".observed.assets") })
            {
                var cachePath = ObservedCachePath(path, nativeSha, profile, assets);
                if (!File.Exists(cachePath))
                    continue;
                var bundle = ReadCanonical(cachePath, BundleSchema);
                var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var resource in bundle["resources"]!.AsArray().OfType<JsonObject>())
                    if (resource["name"]?.GetValue<string>() is { } name && resource["spec"] is { } spec)
                        result[name] = CanonicalHash(spec);
                return result;
            }
        }
        catch (Exception error)
        {
            AutomationModule.WriteDiagnostic("render-component-keys", error.ToString());
        }
        return null;
    }

    private static string AssetDirectory(JsonElement parameters, string? bundlePath, string libraryPath)
    {
        var supplied = JsonFields.String(parameters, "asset_directory");
        var path = supplied is null ? Path.Combine(Path.GetDirectoryName(bundlePath ?? libraryPath)!, Path.GetFileNameWithoutExtension(bundlePath ?? libraryPath) + ".assets") : ServerConfig.Load().RequireAllowedPath(supplied);
        return path;
    }
    private static bool CachedAssetsPresent(Observation observation, string assetDirectory)
    {
        var bundle = observation.Bundle ?? ReadCanonical(observation.CachePath, BundleSchema);
        foreach (var asset in bundle["assets"] as JsonArray ?? [])
        {
            var native = asset?["native_path"]?.GetValue<string>() ?? (asset?["path"]?.GetValue<string>() is { } relative ? Path.Combine(assetDirectory, relative) : null);
            if (native is null || !File.Exists(native))
                return false;
        }
        return true;
    }

    private static string JournalRoot(string path) => Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.LibraryTransactions);
    private static void ReleaseObservedComponent() => LibraryActions.ReleaseComAndCollect();

    private static void RequireApplyReadbackMemory(string path, int completed, int total, string stage)
    {
        var privateBytes = Process.GetCurrentProcess().PrivateMemorySize64;
        var ceiling = ServerConfig.Load().LifecycleMemoryCeilingBytes;
        if (privateBytes > ceiling)
            throw new ApiException(507, "MEMORY_BUDGET_EXCEEDED_DURING_STATE_READBACK", "Bounded PcbLib semantic readback exceeded the configured lifecycle memory ceiling.",
            new
            {
                path,
                stage,
                actual = privateBytes,
                maximum = ceiling,
                completed_operations = completed,
                total_operations = total
            });
        AutomationModule.ReportActivity("library.apply.readback-memory", "Released bounded native PcbLib semantic-readback batch", completed, total,
            new
            {
                path,
                stage,
                restart_safe = true,
                private_memory_bytes = privateBytes,
                memory_ceiling_bytes = ceiling
            });
    }
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private static string HashText(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    /// <summary>The open document for <paramref name="path"/> (Altium's lookup, then a case-insensitive full-path
    /// census over every server module, so a library open in another project or as a free document is found).</summary>
    internal static IServerDocument? OpenDocumentByPath(IClient client, string path)
    {
        using var profSpan = Prof.Span("document.open");
        var direct = IClientHelper.GetDocumentByPath(client, path);
        if (direct is not null)
            return direct;
        var full = Path.GetFullPath(path);
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
                if (module.GetDocuments(documentIndex) is { } document && !string.IsNullOrWhiteSpace(document.GetFileName())
                    && string.Equals(Path.GetFullPath(document.GetFileName()), full, StringComparison.OrdinalIgnoreCase))
                    return document;
        }
        return null;
    }

    private static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            if (document.GetModified())
                throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            throw new ApiException(422, "LIBRARY_CLOSE_FAILED", path);
    }
    private static string Slug(string value)
    {
        var text = new string(value.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '-').ToArray()).Trim('-', '.', '_');
        if (text.Length == 0 || !char.IsLetter(text[0]))
            text = "item-" + text;
        return text;
    }
    private static string StableId(JsonObject value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalJson(value))))[..8];
    private static void NormalizePrimitiveOrder(JsonArray primitives, string prefix)
    {
        var ordered = primitives.Select(value => value!.AsObject()).Select(item => new { item, key = CanonicalHash(item) })
            .OrderBy(value => value.key, StringComparer.Ordinal).ThenBy(value => CanonicalJson(value.item), StringComparer.Ordinal).ToArray();
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        primitives.Clear();
        foreach (var value in ordered)
        {
            var occurrence = occurrences.GetValueOrDefault(value.key);
            occurrences[value.key] = occurrence + 1;
            value.item["unique_id"] = $"{prefix}-{value.key[..16]}-{occurrence:D3}";
            primitives.Add(value.item);
        }
    }
    private static string Layer(string value) => value.Replace("eV6_", "").Replace(" ", "");
    private static string Shape(string value) => (value.StartsWith("e", StringComparison.OrdinalIgnoreCase) ? value[1..] : value).ToLowerInvariant();
    private static string MaskMode(string value) => value.Contains("NoMask", StringComparison.OrdinalIgnoreCase) ? "none" : value.Contains("Manual", StringComparison.OrdinalIgnoreCase) ? "manual" : "rule";
    private static JsonNode RoundTrip(JsonNode value) => JsonValue.Create(value.GetValue<double>().ToString("R", CultureInfo.InvariantCulture))!;
    private static JsonObject Block(string code, string message, JsonNode? native) => new() { { "id", "pending" }, { "code", code }, { "resource", "pending" }, { "message", message }, { "native", native?.DeepClone() } };
    private static void Set(JsonObject target, string targetName, JsonObject source, string sourceName)
    {
        if (source[sourceName] is JsonNode value)
            target[targetName] = value.DeepClone();
    }
    private static JsonArray Points(JsonArray source, int ox, int oy)
    {
        var result = new JsonArray();
        foreach (var point in source)
            result.Add(new JsonArray(point!["x_internal"]!.GetValue<int>() - ox, point["y_internal"]!.GetValue<int>() - oy));
        return result;
    }
    private static JsonArray SchPoint(JsonNode value)
    {
        if (value is JsonArray array)
            return new JsonArray(array[0]!.GetValue<int>(), array[1]!.GetValue<int>());
        var obj = value.AsObject();
        return new JsonArray((obj["X"] ?? obj["x"])!.GetValue<int>(), (obj["Y"] ?? obj["y"])!.GetValue<int>());
    }
}

internal sealed class CandidateLibraryDialogExpectation : IDisposable
{
    internal static string MarkerPath => Path.Combine(ServerConfig.Root, "candidate-library-copy-dialog.active");
    private bool _disposed;
    private CandidateLibraryDialogExpectation()
    {
    }

    internal static CandidateLibraryDialogExpectation Arm(string action, string path)
    {
        var full = Path.GetFullPath(path);
        var candidateRoot = Path.GetFullPath(EtchPaths.RootFor(full)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(candidateRoot, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(403, "REFERENCE_COPY_CONTEXT_REQUIRED", "Library dialog handling is restricted to candidate copies under C:\\Etch.");
        Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath)!);
        var marker = new JsonObject { { "schema", "org.etch.candidate-library-dialog-token" }, { "version", "1.0.0" }, { "action", action }, { "path", full }, { "native_sha256", Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(full))).ToLowerInvariant() }, { "process_id", Environment.ProcessId }, { "candidate_only", true }, { "armed_utc", DateTimeOffset.UtcNow }, { "expires_utc", DateTimeOffset.UtcNow.AddMinutes(2) } };
        var temporary = MarkerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, marker.ToJsonString(JsonOptions.Indented));
        File.Move(temporary, MarkerPath, true);
        return new CandidateLibraryDialogExpectation();
    }


    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            if (File.Exists(MarkerPath))
                File.Delete(MarkerPath);
        }
        catch (Exception error) { AutomationModule.WriteDiagnostic("candidate-library-dialog-marker-cleanup", error.ToString()); }
    }
}
