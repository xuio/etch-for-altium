using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using System.Diagnostics;
using System.Reflection;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>Fail-closed provider compatibility gate for every native mutation.</summary>
internal static class UpgradeGateState
{
    private const string FingerprintSchema = "org.etch.provider-surface-fingerprint";
    private const string ReceiptSchema = "org.etch.upgrade-gate-receipt";
    private const string Version = "1.0.0";
    private static readonly string[] NativeModules =
    [
        "Altium.SDK.dll", "Altium.SDK.Interfaces.dll", "Altium.Edp.Interfaces.dll",
        "Altium.Dxf.dll", "Altium.Dxp.Interfaces.dll", "Altium.Dxp.Classes.dll",
        "Altium.Sch.Interfaces.dll", "Altium.WorkspaceManager.Core.dll",
        "Altium.WorkspaceManager.DataModel.dll", "Altium.WorkspaceManager.Differences.dll",
        "Altium.WorkspaceManager.Changes.dll"
    ];
    private static string StatusPath => Path.Combine(ServerConfig.Root, "upgrade-gate", "status.json");

    private const string BuildStampResource = "Etch.NativeBuildStamp.txt";
    private static string CanaryPath => Path.Combine(ServerConfig.Root, "upgrade-gate", "canary.json");

    // Daily policy (2026-09-27): writes run when (1) the loaded host and the active worker were
    // both built against the installed Altium modules (build stamp; C# bakes enum values and
    // member bindings in at compile time) and (2) the behavioral canary passed on these Altium
    // modules, whatever the etch build. An Altium update therefore costs `etch dev install` plus
    // `etch upgrade check`; hot reloads cost nothing. The exact-fingerprint `upgrade-gate-run`
    // stays the release-level gate and also authorizes writes.
    internal static void RequireCurrent(string action)
    {
        var problem = DailyProblem();
        if (problem is null || Unconfirmed(problem))
            return;
        if (File.Exists(StatusPath))
        {
            try
            {
                // A fingerprint that cannot be computed cannot match; report the daily problem instead.
                var current = Fingerprint();
                var status = ProviderDocuments.Read(StatusPath);
                if (status["passed"]?.GetValue<bool>() == true && status["provider_fingerprint"]?.GetValue<string>() == current["content_hash"]?.GetValue<string>())
                    return;
            }
            catch { }
        }
        throw new ApiException(409, problem.Value.Code, problem.Value.Message, new { action, detail = problem.Value.Detail, recovery = problem.Value.Recovery });
    }

    // Owner 2026-09-27: an Altium version the canary has not confirmed may still be used; every
    // job then carries this warning. A build compiled against another Altium stays blocked.
    private static bool Unconfirmed((string Code, string Message, object? Detail, string Recovery)? problem) =>
        problem?.Code is "UPGRADE_GATE_CANARY_NOT_RUN" or "UPGRADE_GATE_CANARY_STALE";

    internal static string? Warning()
    {
        try
        {
            return Unconfirmed(DailyProblem())
                ? "Altium version not confirmed by the behavioral canary (run `etch upgrade check`); check this result."
                : null;
        }
        catch { return null; }
    }

    private static (string Code, string Message, object? Detail, string Recovery)? DailyProblem()
    {
        var installed = InstalledModules.Value;
        foreach (var (who, stamp) in new[] { ("host", ReadStamp(ResourceBytes(typeof(UpgradeGateState).Assembly))), ("worker", ReadStamp(ActiveWorkerStamp())) })
        {
            if (stamp is null)
                return ("UPGRADE_GATE_BUILD_UNSTAMPED", $"The loaded etch {who} carries no Altium build stamp.", null, "etch dev install");
            var changed = stamp.Where(pair => !installed.TryGetValue(pair.Key, out var hash) || hash != pair.Value).Select(pair => pair.Key).ToArray();
            if (changed.Length > 0)
                return ("UPGRADE_GATE_BUILD_STALE", $"Altium changed since the loaded etch {who} was built; rebuild against the installed Altium.", new { changed }, "etch dev install");
        }
        var modules = NativeModulesSha256(installed);
        if (!File.Exists(CanaryPath))
            return ("UPGRADE_GATE_CANARY_NOT_RUN", "The behavioral canary has not passed on the installed Altium.", new { native_modules_sha256 = modules }, "etch upgrade check");
        try
        {
            BehavioralCanaryCore.ValidateForNativeModules(ProviderDocuments.Read(CanaryPath), modules);
        }
        catch (Exception error)
        {
            return ("UPGRADE_GATE_CANARY_STALE", "The behavioral canary receipt does not cover the installed Altium.", new { native_modules_sha256 = modules, error = error.Message }, "etch upgrade check");
        }
        return null;
    }

    // Altium's System modules cannot change while X2.exe runs, so hash them once per process.
    private static readonly Lazy<SortedDictionary<string, string>> InstalledModules = new(() =>
    {
        var system = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "System");
        var names = ReadStamp(ResourceBytes(typeof(UpgradeGateState).Assembly))?.Keys ?? NativeModules.AsEnumerable();
        return new SortedDictionary<string, string>(names.ToDictionary(name => name, name =>
        {
            var path = Path.Combine(system, name);
            return File.Exists(path) ? Hash(path) : "missing";
        }, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
    });

    private static string NativeModulesSha256(SortedDictionary<string, string> modules) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Concat(modules.Select(pair => $"{pair.Key.ToLowerInvariant()} {pair.Value}\n"))))).ToLowerInvariant();

#if ETCH_WORKER
    private static byte[]? ActiveWorkerStamp() => ResourceBytes(typeof(UpgradeGateState).Assembly);
    // The worker runs from its shadow copy, which also holds the provider-data bytes it loaded.
    private static string WorkerDirectory() => Path.GetDirectoryName(typeof(UpgradeGateState).Assembly.Location)!;
#else
    private static byte[]? ActiveWorkerStamp() => ReloadableWorkerHost.ActiveWorkerResource(BuildStampResource);
    // Plugin instances have no worker\current of their own, so never assume ServerConfig.Root holds it.
    private static string WorkerDirectory() => ReloadableWorkerHost.ActiveWorkerDirectory();
#endif

    private static byte[]? ResourceBytes(Assembly assembly)
    {
        using var stream = assembly.GetManifestResourceStream(BuildStampResource);
        if (stream is null)
            return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static SortedDictionary<string, string>? ReadStamp(byte[]? bytes)
    {
        if (bytes is null)
            return null;
        var stamp = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in System.Text.Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var space = line.LastIndexOf(' ');
            if (space > 0)
                stamp[line[..space]] = line[(space + 1)..].ToLowerInvariant();
        }
        return stamp.Count > 0 ? stamp : null;
    }

    /// <summary>Record a behavioral canary receipt produced on the installed Altium (etch upgrade check).</summary>
    internal static object AcceptCanary(JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.upgrade_gate.accept_canary params", "receipt");
        if (!parameters.TryGetProperty("receipt", out var value) || value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", "receipt");
        var receipt = JsonNode.Parse(value.GetRawText())!.AsObject();
        var modules = NativeModulesSha256(InstalledModules.Value);
        receipt["native_modules_sha256"] = modules;
        receipt["provider_fingerprint"] = Fingerprint()["content_hash"]!.DeepClone();
        receipt.Remove("content_hash");
        receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
        JsonObject checks;
        try { checks = BehavioralCanaryCore.ValidateForNativeModules(receipt, modules); }
        catch (Exception error) { throw new ApiException(422, "UPGRADE_GATE_CANARY_FAILED", error.Message); }
        Directory.CreateDirectory(Path.GetDirectoryName(CanaryPath)!);
        var stage = CanaryPath + ".stage-" + Guid.NewGuid().ToString("N");
        ProviderDocuments.Write(stage, receipt);
        File.Move(stage, CanaryPath, true);
        return new { status = "accepted", canary_path = CanaryPath, checks };
    }

    internal static object FingerprintAction(JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.upgrade_gate.fingerprint params", "artifact_path");
        return InspectionArtifacts.Complete(parameters, Fingerprint());
    }

    internal static object Status(JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.upgrade_gate.status params");
        var problem = DailyProblem();
        var daily = new
        {
            status = problem is null ? "ready" : Unconfirmed(problem) ? "unconfirmed" : "blocked",
            code = problem?.Code,
            message = problem?.Message,
            detail = problem?.Detail,
            recovery = problem?.Recovery,
            native_modules_sha256 = NativeModulesSha256(InstalledModules.Value),
            canary_path = CanaryPath
        };
        object release;
        try
        {
            var worker = Fingerprint();
            var current = DispatcherFingerprint(worker);
            JsonObject? accepted = null;
            try
            {
                if (File.Exists(StatusPath))
                    accepted = ProviderDocuments.Read(StatusPath);
            }
            catch { }
            var ready = accepted?["passed"]?.GetValue<bool>() == true && accepted["provider_fingerprint"]?.GetValue<string>() == current["content_hash"]?.GetValue<string>();
            release = new
            {
                status = ready ? "ready" : "not-run-for-this-build",
                current_fingerprint = current["content_hash"]?.GetValue<string>(),
                accepted_fingerprint = accepted?["provider_fingerprint"]?.GetValue<string>(),
                status_path = StatusPath
            };
        }
        catch (ApiException error) { release = new { status = "error", code = error.Code, message = error.Message }; }
        return new
        {
            status = daily.status,
            warning = Warning(),
            daily,
            release,
            authority = "daily: host+worker build stamps equal the installed Altium modules and a behavioral canary passed on them; release: exact provider fingerprint bound to upgrade-gate-run"
        };
    }

    internal static object Run(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.upgrade_gate.run params", "baseline_path", "fixture_path", "behavioral_receipt_path", "project_path", "pcb_path", "pcblib_path", "schlib_path", "artifact_path");
        JsonFields.Require(parameters, "baseline_path", "fixture_path", "behavioral_receipt_path", "project_path", "pcb_path", "pcblib_path", "schlib_path");
        var config = ServerConfig.Load();
        var baselinePath = config.RequireAllowedPath(Required(parameters, "baseline_path"));
        var fixturePath = config.RequireAllowedPath(Required(parameters, "fixture_path"));
        var behavioralReceiptPath = config.RequireAllowedPath(Required(parameters, "behavioral_receipt_path"));
        var projectPath = config.RequireAllowedPath(Required(parameters, "project_path"));
        var pcbPath = config.RequireAllowedPath(Required(parameters, "pcb_path"));
        var pcbLibPath = config.RequireAllowedPath(Required(parameters, "pcblib_path"));
        var schLibPath = config.RequireAllowedPath(Required(parameters, "schlib_path"));
        var current = Fingerprint();
        var dispatcher = DispatcherFingerprint(current);
        var baseline = ProviderDocuments.Read(baselinePath);
        RequireOnly(baseline, "upgrade baseline", "schema", "version", "provider_fingerprint", "fingerprint");
        if (baseline["schema"]?.GetValue<string>() != "org.etch.upgrade-gate-baseline" || baseline["version"]?.GetValue<string>() != Version)
            throw new ApiException(409, "UPGRADE_GATE_BASELINE_SCHEMA_UNSUPPORTED", baselinePath);
        var expected = baseline["provider_fingerprint"]?.GetValue<string>();
        if (expected != current["content_hash"]?.GetValue<string>())
            throw new ApiException(409, "UPGRADE_GATE_PROVIDER_MISMATCH", "Installed provider surface does not match the reviewed baseline.", new
            {
                expected,
                actual = current["content_hash"]?.GetValue<string>()
            });
        if (!JsonNode.DeepEquals(baseline["fingerprint"], current))
            throw new ApiException(409, "UPGRADE_GATE_FINGERPRINT_BODY_MISMATCH", "Baseline fingerprint body does not reproduce exactly.");
        JsonObject behavioralReceipt;
        JsonObject behavioralChecks;
        try
        {
            behavioralReceipt = ProviderDocuments.Read(behavioralReceiptPath);
            behavioralChecks = BehavioralCanaryCore.Validate(behavioralReceipt, current["content_hash"]!.GetValue<string>());
        }
        catch (Exception error) { throw new ApiException(409, "UPGRADE_GATE_BEHAVIORAL_CANARY_FAILED", error.Message, new { behavioral_receipt_path = behavioralReceiptPath }); }

        var fixture = ProviderDocuments.Read(fixturePath);
        RequireOnly(fixture, "upgrade fixture", "schema", "version", "actions", "required_families", "candidate_contract");
        if (fixture["schema"]?.GetValue<string>() != "org.etch.upgrade-gate-fixture" || fixture["version"]?.GetValue<string>() != Version)
            throw new ApiException(409, "UPGRADE_GATE_FIXTURE_SCHEMA_UNSUPPORTED", fixturePath);
        // Runtime availability: a build without the overlay neither expects nor accepts overlay-only actions.
        var expectedActions = CapabilityCatalog.Runtime.Where(value => CapabilityMaturityCore.Promoted(value.Maturity))
            .Select(value => value.Action).Order(StringComparer.Ordinal).ToArray();
        var fixtureActions = fixture["actions"]!.AsArray().Select(value => value!.GetValue<string>()).Where(action => ReOverlay.Present || !ReOverlay.OverlayOnlyActions.ContainsKey(action)).Order(StringComparer.Ordinal).ToArray();
        if (!expectedActions.SequenceEqual(fixtureActions, StringComparer.Ordinal))
            throw new ApiException(409, "UPGRADE_GATE_ACTION_COVERAGE_INCOMPLETE", "Fixture action set must equal the complete promoted catalog.", new
            {
                expected = expectedActions,
                actual = fixtureActions
            });
        var expectedFamilies = CapabilityCatalog.All.Where(value => CapabilityMaturityCore.Promoted(value.Maturity))
            .Select(value => value.Family).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var fixtureFamilies = fixture["required_families"]!.AsArray().Select(value => value!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
        if (!expectedFamilies.SequenceEqual(fixtureFamilies, StringComparer.Ordinal))
            throw new ApiException(409, "UPGRADE_GATE_FAMILY_COVERAGE_INCOMPLETE", "Fixture family set must equal the complete promoted catalog.", new
            {
                expected = expectedFamilies,
                actual = fixtureFamilies
            });

        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new
        {
            project_path = projectPath
        }, JsonOptions.Default));
        project.DM_ClearViolations();
        if (!project.DM_Compile())
            throw new ApiException(422, "UPGRADE_GATE_PROJECT_COMPILE_FAILED", projectPath, new
            {
                violation_count = project.DM_ViolationCount()
            });
        var before = SourceHashes(project, projectPath, pcbPath, pcbLibPath, schLibPath);
        var pcbDocument = IClientHelper.GetDocumentByPath(client, pcbPath) ?? IClientHelper.OpenDocument(client, "PCB", pcbPath)
            ?? throw new ApiException(422, "UPGRADE_GATE_PCBDOC_OPEN_FAILED", pcbPath);
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, pcbPath)
            ?? throw new ApiException(422, "UPGRADE_GATE_PCB_NATIVE_UNAVAILABLE", pcbPath);
        var pcbCounts = PcbCounts(board);
        var pcbLibrary = LibraryActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path = pcbLibPath
        }, JsonOptions.Default));
        var schLibrary = LibraryActions.Inspect(client, JsonSerializer.SerializeToElement(new
        {
            path = schLibPath
        }, JsonOptions.Default));
        var compiled = EDP.IProjectHelper.DM_DocumentFlattened(project)
            ?? throw new ApiException(422, "UPGRADE_GATE_FLATTENED_DOCUMENT_UNAVAILABLE", "Compile did not expose a flattened schematic document.");
        var nativeChecks = new JsonObject
        {
            ["project_compiled"] = true,
            ["violation_count"] = project.DM_ViolationCount(),
            ["compiled_net_count"] = compiled.DM_NetCount(),
            ["compiled_component_count"] = compiled.DM_ComponentCount(),
            ["pcb_object_counts"] = pcbCounts,
            ["pcblib_summary"] = LibrarySummary(pcbLibrary),
            ["schlib_summary"] = LibrarySummary(schLibrary)
        };
        var contract = fixture["candidate_contract"]!.AsObject();
        RequireMinimum(nativeChecks, contract, "compiled_net_count");
        RequireMinimum(nativeChecks, contract, "compiled_component_count");
        var after = SourceHashes(project, projectPath, pcbPath, pcbLibPath, schLibPath);
        if (!JsonNode.DeepEquals(before, after))
            throw new ApiException(422, "UPGRADE_GATE_MUTATED_FIXTURE", "Compatibility fixture bytes changed during the read-only gate.", new
            {
                before,
                after
            });
        _ = pcbDocument;
        var receipt = new JsonObject
        {
            ["schema"] = ReceiptSchema,
            ["version"] = Version,
            ["passed"] = true,
            ["provider_fingerprint"] = dispatcher["content_hash"]!.DeepClone(),
            ["worker_fingerprint"] = current["content_hash"]!.DeepClone(),
            ["hot_reload_dispatcher_catalog_delta"] = !JsonNode.DeepEquals(dispatcher, current)
                ? new JsonArray("workspace.save_manually_edited_sheet") : new JsonArray(),
            ["baseline_sha256"] = "sha256:" + Hash(baselinePath),
            ["fixture_sha256"] = "sha256:" + Hash(fixturePath),
            ["behavioral_receipt_sha256"] = "sha256:" + Hash(behavioralReceiptPath),
            ["behavioral_checks"] = behavioralChecks,
            ["promoted_action_count"] = expectedActions.Length,
            ["promoted_family_count"] = expectedFamilies.Length,
            ["native_checks"] = nativeChecks,
            ["source_hashes"] = after,
            ["contract"] = new JsonArray("exact provider/API/action surface", "complete promoted action and family coverage", "provider-fingerprint-bound semantic canary suite", "compact candidate compile + PCB/SCH/library native readback", "no native byte mutation", "all applies blocked when either ABI or behavioral receipt is absent or stale")
        };
        receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
        WriteStatus(receipt);
        return InspectionArtifacts.Complete(parameters, receipt);
    }

    private static JsonArray NativeModuleFingerprints()
    {
        var system = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", "System");
        return new JsonArray(NativeModules.Order(StringComparer.Ordinal).Select(name =>
        {
            var path = Path.Combine(system, name);
            return (JsonNode?)new JsonObject { ["name"] = name, ["present"] = File.Exists(path), ["sha256"] = File.Exists(path) ? "sha256:" + Hash(path) : null };
        }).ToArray());
    }

    internal static JsonObject Fingerprint()
    {
        var modules = NativeModuleFingerprints();
        var capabilities = new JsonArray(CapabilityCatalog.All.OrderBy(value => value.Action, StringComparer.Ordinal).Select(value =>
            (JsonNode?)new JsonObject { ["action"] = value.Action, ["family"] = value.Family, ["maturity"] = value.Maturity, ["mutating"] = value.Mutating, ["description"] = value.Description }).ToArray());
        var worker = Path.Combine(WorkerDirectory(), "Etch.Worker.dll");
        if (!File.Exists(worker))
            throw new ApiException(503, "UPGRADE_GATE_WORKER_BINARY_MISSING", worker);
        var providerData = Path.Combine(WorkerDirectory(), "Etch.ProviderData.dll");
        if (!File.Exists(providerData))
            throw new ApiException(503, "UPGRADE_GATE_PROVIDER_DATA_BINARY_MISSING", providerData);
        var host = LoadedHostPath();
        var canonical = new JsonObject
        {
            ["schema"] = FingerprintSchema,
            ["version"] = Version,
            ["native_modules"] = modules,
            ["capabilities"] = capabilities,
            ["host_sha256"] = "sha256:" + Hash(host),
            ["worker_sha256"] = "sha256:" + Hash(worker),
            ["provider_data_sha256"] = "sha256:" + Hash(providerData),
            ["binding_authority"] = "exact native module bytes cover every compiled SDK type/member/property binding; complete action catalog plus loaded host, worker, and provider-data bytes cover every promoted handler and canonical data-plane operation"
        };
        canonical["content_hash"] = ProviderDocuments.QualifiedHash(canonical);
        return canonical;
    }

    // The resident dispatcher cannot unload its host assembly when only the
    // action worker is hot-reloaded. Bind a successful gate to BOTH exact
    // surfaces, permitting only the one candidate-only save action added to
    // the worker catalog. Any other catalog or binary difference fails closed.
    private static JsonObject DispatcherFingerprint(JsonObject worker)
    {
        var hostAssembly = AppDomain.CurrentDomain.GetAssemblies().SingleOrDefault(value =>
            string.Equals(value.GetName().Name, "Etch.Plugin", StringComparison.Ordinal));
        if (hostAssembly is null)
            return worker;
        var type = hostAssembly.GetType("Etch.Plugin.UpgradeGateState", throwOnError: true)!; // etch-self-reflection
        var method = type.GetMethod("Fingerprint", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public) // etch-self-reflection
            ?? throw new ApiException(503, "UPGRADE_GATE_HOST_FINGERPRINT_UNAVAILABLE", "Resident dispatcher fingerprint method is missing.");
        var dispatch = method.Invoke(null, null) as JsonObject
            ?? throw new ApiException(503, "UPGRADE_GATE_HOST_FINGERPRINT_INVALID", "Resident dispatcher fingerprint is not a JSON object.");
        if (JsonNode.DeepEquals(dispatch, worker))
            return worker;
        foreach (var key in new[] { "native_modules", "host_sha256", "worker_sha256", "provider_data_sha256", "binding_authority", "schema", "version" })
            if (!JsonNode.DeepEquals(dispatch[key], worker[key]))
                throw new ApiException(409, "UPGRADE_GATE_HOT_RELOAD_BINARY_DRIFT", "Dispatcher and worker disagree on a provider binary or native API module.", new
                {
                    key
                });
        var hostCapabilities = dispatch["capabilities"]?.AsArray().ToDictionary(value => value!["action"]!.GetValue<string>(), value => value!, StringComparer.Ordinal)
            ?? throw new ApiException(409, "UPGRADE_GATE_HOST_CATALOG_INVALID", "Resident dispatcher catalog is missing.");
        var workerCapabilities = worker["capabilities"]?.AsArray().ToDictionary(value => value!["action"]!.GetValue<string>(), value => value!, StringComparer.Ordinal)
            ?? throw new ApiException(409, "UPGRADE_GATE_WORKER_CATALOG_INVALID", "Reloaded worker catalog is missing.");
        var added = workerCapabilities.Keys.Except(hostCapabilities.Keys, StringComparer.Ordinal).ToArray();
        if (added.Length != 1 || added[0] != "workspace.save_manually_edited_sheet" ||
           hostCapabilities.Keys.Except(workerCapabilities.Keys, StringComparer.Ordinal).Any() ||
           hostCapabilities.Any(pair => !JsonNode.DeepEquals(pair.Value, workerCapabilities[pair.Key])) ||
           workerCapabilities[added[0]]["mutating"]?.GetValue<bool>() != true)
            throw new ApiException(409, "UPGRADE_GATE_HOT_RELOAD_CATALOG_DRIFT", "Only the exact candidate-only manual-sheet-save action may differ between resident dispatcher and reloaded worker.", new
            {
                added
            });
        return dispatch;
    }

    private static string LoadedHostPath()
    {
        using var process = Process.GetCurrentProcess();
        foreach (ProcessModule module in process.Modules)
            if (module.ModuleName.Equals("Etch.Plugin.dll", StringComparison.OrdinalIgnoreCase))
                return module.FileName;
        throw new ApiException(503, "UPGRADE_GATE_HOST_BINARY_MISSING", "The loaded host plugin module was not found in the Altium process.");
    }

    private static JsonObject PcbCounts(PCB.IPCB_Board board)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "UPGRADE_GATE_PCB_ITERATOR_UNAVAILABLE", "");
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var key = ((PCB.TObjectId)value.Internal_GetState_ObjectID()).ToString();
                counts.TryGetValue(key, out var count);
                counts[key] = count + 1;
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return new JsonObject(counts.Select(value => KeyValuePair.Create<string, JsonNode?>(value.Key, value.Value)).ToArray());
    }
    private static JsonObject LibrarySummary(object value)
    {
        var element = JsonSerializer.SerializeToElement(value, JsonOptions.Default);
        return new JsonObject
        {
            ["path"] = element.GetProperty("path").GetString(),
            ["kind"] = element.GetProperty("kind").GetString(),
            ["sha256"] = element.GetProperty("sha256").GetString(),
            ["component_count"] = element.GetProperty("component_count").GetInt32()
        };
    }
    private static JsonObject SourceHashes(EDP.IProject project, params string[] paths) => new()
    {
        ["files"] = new JsonArray(paths.Select(path => (JsonNode?)new JsonObject { ["name"] = Path.GetFileName(path), ["sha256"] = "sha256:" + Hash(path) }).ToArray()),
        ["schematics"] = new JsonArray(PcbEcoActions.SchematicDocumentHashes(project).Order(StringComparer.Ordinal).Select(value => (JsonNode?)("sha256:" + value)).ToArray())
    };
    private static void RequireMinimum(JsonObject checks, JsonObject contract, string key)
    {
        var minimum = contract[key]?.GetValue<int>() ?? 0;
        var actual = checks[key]?.GetValue<int>() ?? 0;
        if (actual < minimum)
            throw new ApiException(422, "UPGRADE_GATE_FIXTURE_CONTRACT_FAILED", key, new
            {
                minimum,
                actual
            });
    }
    private static void WriteStatus(JsonObject receipt)
    {
        var directory = Path.GetDirectoryName(StatusPath)!;
        Directory.CreateDirectory(directory);
        var stage = StatusPath + ".stage-" + Guid.NewGuid().ToString("N");
        ProviderDocuments.Write(stage, receipt);
        File.Move(stage, StatusPath, true);
    }
    private static ApiException Blocked(string action, JsonObject current, string? accepted, string code, string? detail = null) => new(409, code, "Native mutation is blocked until the exact provider compatibility fixture passes.", new { action, current = current["content_hash"]?.GetValue<string>(), accepted, detail, recovery = "run etch upgrade-gate-run against the reviewed baseline and disposable compatibility fixture" });
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) is { Length: > 0 } result ? result : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static void RequireOnly(JsonObject value, string label, params string[] names)
    {
        var allowed = names.ToHashSet(StringComparer.Ordinal);
        var extra = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).ToArray();
        if (extra.Length > 0 || names.Any(name => !value.ContainsKey(name)))
            throw new ApiException(400, "UPGRADE_GATE_DOCUMENT_INVALID", label, new
            {
                extra,
                missing = names.Where(name => !value.ContainsKey(name)).ToArray()
            });
    }
}
