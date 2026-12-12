using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary><c>generation</c> (OBS1): a per-Altium-process counter of worker load attempts, 1 for the first load at
/// startup, +1 per hot reload (a candidate that fails validation consumes a number too). It is a static of the host
/// plugin, so an Altium restart (instance restart, host install) starts again at 1: a lower number than an earlier
/// reply means Altium restarted in between, not a lost reload.</summary>
internal sealed record WorkerBriefStatus(bool ready, long generation, string? sha256, string? version, bool restart_required, int retained_context_count, int reload_budget, bool reload_ceiling_disabled, bool reload_enabled, WorkerBuild? build = null);

/// <summary>Which build the loaded worker is (/v1/health <c>worker.build</c>): its version, the host plugin's
/// (installed release) version, where it was loaded from (<c>release</c>: next to the host plugin;
/// <c>instance-dev</c>: a per-instance <c>worker\current</c> staged by <c>etch dev reload</c>) and whether that
/// dev worker is older than the release. <c>etch doctor</c> fails on <c>older_than_host</c>; <c>etch setup</c>
/// retires (renames) such dev workers. The installer also copies the release worker into the default instance's
/// <c>worker\current</c>: a staged worker whose SHA-256 equals the release worker's next to the host plugin is the
/// release, not a dev build.</summary>
/// <c>commit</c>/<c>dirty</c>/<c>kind</c>/<c>built_at</c>/<c>sdk</c>/<c>ref_packs</c>: the loaded worker's build identity (<see cref="BuildIdentity"/>).
internal sealed record WorkerBuild(string? worker_version, string? host_version, string source, bool older_than_host,
    string? commit = null, bool? dirty = null, string kind = "unknown", string? built_at = null,
    string? sdk = null, string? ref_packs = null)
{
    internal static WorkerBuild Describe(string? workerVersion, string? hostVersion, string? sourcePath, string stagedPath,
        string? workerSha256 = null, string? releaseSha256 = null, BuildIdentity? identity = null)
    {
        var staged = sourcePath is not null && string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(stagedPath), StringComparison.OrdinalIgnoreCase);
        var sameAsRelease = !string.IsNullOrEmpty(workerSha256) && string.Equals(workerSha256, releaseSha256, StringComparison.OrdinalIgnoreCase);
        var dev = staged && !sameAsRelease;
        var older = dev && System.Version.TryParse(workerVersion, out var worker) && System.Version.TryParse(hostVersion, out var host) && worker < host;
        return new(workerVersion, hostVersion, dev ? "instance-dev" : "release", older,
            identity?.commit, identity?.dirty, identity?.kind ?? "unknown", identity?.built_at,
            identity?.sdk, identity?.ref_packs);
    }
}

/// <summary>
/// Stable extension-side owner of the collectible action assembly.  Altium only
/// loads this host DLL; action builds are shadow-copied before being loaded so
/// the source DLL can be replaced while X2 remains open.
/// </summary>
internal static class ReloadableWorkerHost
{
    private const string WorkerFileName = "Etch.Worker.dll";
    private const string ProviderDataFileName = "Etch.ProviderData.dll";
    private const string EntryTypeName = "Etch.Worker.WorkerEntry";
    // Measured live on AD26 26.12 (46 retained generations with a compile/inspect/render/native-write/doctor mix
    // between reloads, no fault): the old "eight" was never a native limit. 32 keeps a wide margin below the measured
    // run; the configured memory ceiling (LifecycleMemoryCeilingBytes) is the guard that ends a reload chain earlier.
    private const int MaxRetainedContexts = ServerConfig.MaxWorkerReloadBudget;
    private static readonly object Gate = new();
    private static IClient? _client;
    private static Dispatcher? _dispatcher;
    private static WorkerGeneration? _active;
    private static long _generation;
    private static DateTimeOffset? _lastReloadUtc;
    private static string? _lastReloadError;
    private static bool? _lastUnloadVerified;
    // AD26 SDK objects can outlive the managed entry point that obtained them.
    // Forcing AssemblyLoadContext.Unload after such calls caused a reproducible
    // coreclr access violation. Retain old contexts deliberately, bound their
    // count and the process memory, and require a clean X2 restart when either
    // budget is exhausted (dev hosts: etch dev reload recycles X2 through the watchdog).
    private static readonly List<RetiredContext> RetiredContexts = [];
    private static int _inflightInvocations;

    internal static void Initialize(IClient client, Dispatcher dispatcher)
    {
        lock (Gate)
        {
            _client = client;
            _dispatcher = dispatcher;
            if (_active is not null)
                return;
            try
            {
                CleanupStaleShadows();
                _active = LoadCandidate(SourcePath(), null);
                _lastReloadUtc = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) { _lastReloadError = ex.ToString(); AutomationModule.WriteDiagnostic("worker-load-error", ex.ToString()); }
        }
    }

    internal static bool HasExclusiveOperation
    {
        get
        {
            lock (Gate)
            {
                if (_active is null)
                    return false;
                try
                {
                    return (bool)_active.Invoke("get_HasExclusiveOperation")!;
                }
                catch { return true; }
            }
        }
    }

    internal static object Execute(string action, JsonElement parameters, string? jobId = null)
    {
        WorkerGeneration worker;
        IClient client;
        Dispatcher dispatcher;
        lock (Gate)
        {
            worker = _active ?? throw new ApiException(503, "ACTION_WORKER_UNAVAILABLE", "The reloadable Altium action worker is not loaded.", StatusObject());
            client = _client!;
            dispatcher = _dispatcher!;
            _inflightInvocations++;
        }
        try
        {
            // The running job's progress sink into the worker's own JobProgress copy (a missing method on an older
            // worker is a no-op: Invoke returns null).
            try { worker.Invoke("AttachProgress", (object?)JobProgress.Current); }
            catch (Exception) { }
            try { worker.Invoke("AttachRollback", (object?)Etch.ProviderData.RestartRollbackCore.Current); }
            catch (Exception) { }
            // DIRTYFIX6C: the job id the worker's pending-release ledger records (the session runs on this thread).
            try { worker.Invoke("AttachJobId", (object?)DocumentLifecycleSession.CurrentJobId); }
            catch (Exception) { }
            return Decode(worker.Invoke("Execute", client, dispatcher, (Action<string[]>)DocumentLifecycleSession.LeaseDocumentPaths, (Action<string[]>)DocumentLifecycleSession.RetainNativeDependencyPaths, action,
                // DIRTYFIX6D: the job id also travels in the params JSON (no callback needed; AttachJobId stays the fallback).
                Etch.ProviderData.HeldReleaseLedger.WithJobId(parameters.GetRawText(), jobId ?? DocumentLifecycleSession.CurrentJobId)), action);
        }
        finally
        {
            try { worker.Invoke("AttachProgress", (object?)null); }
            catch (Exception) { }
            try { worker.Invoke("AttachJobId", (object?)null); }
            catch (Exception) { }
            try { worker.Invoke("AttachRollback", (object?)null); }
            catch (Exception) { }
            InvocationComplete();
        }
    }

    internal static object ActivityStatus()
    {
        WorkerGeneration? worker;
        lock (Gate)
            worker = _active;
        if (worker is null)
            return new
            {
                phase = "unavailable",
                updated_utc = (DateTimeOffset?)null
            };
        try
        {
            var raw = worker.Invoke("ActivityStatus") as string ?? throw new InvalidDataException("Worker activity response is not JSON.");
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.Clone();
        }
        catch (Exception ex) { return new { phase = "unavailable", error = ex.Message, updated_utc = DateTimeOffset.UtcNow }; }
    }

    internal static object SessionSummary(string id)
    {
        var worker = AcquireWorker();
        try
        {
            return Decode(worker.Invoke("SessionSummary", id), "ipc_footprint.status");
        }
        finally { InvocationComplete(); }
    }

    internal static object CancelSession(string id)
    {
        var worker = AcquireWorker();
        try
        {
            return Decode(worker.Invoke("CancelSession", id), "ipc_footprint.cancel");
        }
        finally { InvocationComplete(); }
    }

    internal static object Status(JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.worker.status params");
        lock (Gate)
        {
            VerifyPendingUnloads();
            return StatusObject();
        }
    }

    internal static WorkerBriefStatus BriefStatus()
    {
        lock (Gate)
        {
            VerifyPendingUnloads();
            var retained = RetainedContextCount();
            var budget = EffectiveReloadBudget();
            return new(_active is not null, _active?.Generation ?? 0, _active?.Sha256, _active?.Version, !ReloadCeilingDisabled && retained >= budget, retained, budget, ReloadCeilingDisabled, ReloadEnabled,
                WorkerBuild.Describe(_active?.Version, typeof(ReloadableWorkerHost).Assembly.GetName().Version?.ToString(), _active?.SourcePath ?? SourcePath(), StagedWorkerPath(),
                    _active?.Sha256, ReleaseWorkerSha256(), _active?.Identity));
        }
    }

    /// <summary>An embedded resource of the active worker generation; caller holds <c>Gate</c>.</summary>
    private static byte[]? ActiveWorkerResourceUnlocked(string name)
    {
        using var stream = _active?.Resource(name);
        if (stream is null)
            return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Directory holding the worker and provider-data bytes in use: the active shadow copy, else the staged or bundled source.</summary>
    internal static string ActiveWorkerDirectory()
    {
        lock (Gate)
            return _active?.ShadowRoot ?? Path.GetDirectoryName(SourcePath())!;
    }

    /// <summary>An embedded resource of the active worker generation (null when no worker is loaded).</summary>
    internal static byte[]? ActiveWorkerResource(string name)
    {
        lock (Gate)
        {
            using var stream = _active?.Resource(name);
            if (stream is null)
                return null;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }

    internal static ActionCapability[] Capabilities()
    {
        ActionCapability[] list;
        lock (Gate)
            // Parsed once per loaded worker generation (a reload, i.e. a new worker file, brings a new generation).
            list = _active is null ? CapabilityCatalog.All : _active.CapabilityList;
        // Actions the running Altium's API no longer supports are marked unavailable-altium-incompatible (cached probe).
        return AltiumCompat.Apply(list);
    }

    internal static ActionCapability? FindCapability(string action) => Capabilities().FirstOrDefault(item => item.Action == action);

    internal static object Reload(JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.worker.reload params", "expected_sha256");
        var expected = JsonFields.String(parameters, "expected_sha256");
        if (expected is not null && (expected.Length != 64 || expected.Any(value => !Uri.IsHexDigit(value))))
            throw new ApiException(400, "WORKER_SHA256_INVALID", "expected_sha256 must be 64 hexadecimal characters.");
        lock (Gate)
        {
            // The first load at plugin start (Initialize) never comes through here. With no active worker
            // (that load failed) a reload is still a first load, so it stays allowed as recovery.
            if (_active is not null && !ReloadEnabled)
                throw new ApiException(409, "WORKER_RELOAD_DISABLED", "Hot reload of the action worker is off on this install.", new
                {
                    generation = _active.Generation,
                    reload_enabled = false,
                    policy_source = "server.json developmentWorkerReload",
                    hint = "Release install: update by reinstalling etch (etch setup) and restarting Altium. Dev hosts set developmentWorkerReload=true in server.json (etch dev install does this)."
                });
            VerifyPendingUnloads();
            var retained = RetainedContextCount();
            var budget = EffectiveReloadBudget();
            if (!ReloadCeilingDisabled && retained >= budget)
                throw new ApiException(409, "WORKER_RESTART_REQUIRED", "AD26 retained the configured maximum number of SDK worker generations; restart Altium before another reload.", new
                {
                    reason = "reload-budget",
                    retained,
                    max_retained = budget,
                    native_hard_limit = MaxRetainedContexts,
                    policy_source = "server.json",
                    hint = RestartHint
                });
            // Every retained generation keeps its assemblies and SDK objects: the memory ceiling ends a chain before
            // the count does when the worker is large (also with the ceiling lifted for development).
            var ceiling = ServerConfig.LastGood(null!)?.LifecycleMemoryCeilingBytes;
            var privateMemory = CurrentPrivateMemory();
            if (retained > 0 && ceiling is long limit && privateMemory > limit)
                throw new ApiException(409, "WORKER_RESTART_REQUIRED", "X2 private memory is over the configured lifecycle memory ceiling with retained worker generations; restart Altium before another reload.", new
                {
                    reason = "memory-ceiling",
                    retained,
                    private_memory_bytes = privateMemory,
                    memory_ceiling_bytes = limit,
                    policy_source = "server.json lifecycleMemoryCeilingBytes",
                    hint = RestartHint
                });
            if (_inflightInvocations > 0 || (_active is not null && (bool)_active.Invoke("get_HasExclusiveOperation")!))
                throw new ApiException(409, "WORKER_BUSY", "The action worker owns an asynchronous Altium operation and cannot be reloaded yet.");
            var source = SourcePath();
            WorkerGeneration? candidate = null;
            try
            {
                candidate = LoadCandidate(source, expected);
                if (candidate.Invoke("ProtocolProbe") is not string probe || probe != "ok")
                    throw new InvalidDataException("Candidate worker protocol probe failed.");
                var previous = _active;
                _active = candidate;
                candidate = null;
                _lastReloadUtc = DateTimeOffset.UtcNow;
                _lastReloadError = null;
                if (previous is null)
                    _lastUnloadVerified = true;
                else
                {
                    RetiredContexts.Add(previous.PrepareRetire());
                    _lastUnloadVerified = false;
                }
                var result = StatusObject();
                try { _ = AltiumCompat.Current(); }   // probe the new generation's surface manifest once, now
                catch (Exception ex) { AutomationModule.WriteDiagnostic("altium-surface-probe-error", ex.ToString()); }
                AutomationModule.WriteDiagnostic("worker-reloaded", JsonSerializer.Serialize(result, JsonOptions.Indented));
                return result;
            }
            catch (Exception ex)
            {
                if (candidate is not null)
                    RetiredContexts.Add(candidate.PrepareRetire());
                _lastReloadError = ex.ToString();
                AutomationModule.WriteDiagnostic("worker-reload-error", ex.ToString());
                if (ex is ApiException)
                    throw;
                throw new ApiException(422, "WORKER_RELOAD_FAILED", "The candidate worker failed validation; the prior generation remains active.", new
                {
                    error = ex.Message,
                    source
                });
            }
        }
    }

    private static WorkerGeneration LoadCandidate(string source, string? expected)
    {
        if (_client is null || _dispatcher is null)
            throw new InvalidOperationException("Worker host has not been initialized.");
        if (!File.Exists(source))
            throw new FileNotFoundException("Reloadable worker DLL was not found.", source);
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source))).ToLowerInvariant();
        if (expected is not null && !FileSha256.Matches(expected, hash))
            throw new ApiException(409, "WORKER_HASH_MISMATCH", "The staged worker does not match expected_sha256.", new
            {
                expected,
                actual = hash,
                source
            });
        var generation = Interlocked.Increment(ref _generation);
        var shadowRoot = Path.Combine(ServerConfig.Root, "worker", "shadow", $"{generation:D8}-{hash[..12]}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(shadowRoot);
        var shadow = Path.Combine(shadowRoot, WorkerFileName);
        File.Copy(source, shadow, false);
        var providerSource = Path.Combine(Path.GetDirectoryName(source)!, ProviderDataFileName);
        if (!File.Exists(providerSource))
            throw new FileNotFoundException("Provider data-plane DLL was not found beside the worker.", providerSource);
        var providerShadow = Path.Combine(shadowRoot, ProviderDataFileName);
        var providerHash = SHA256.HashData(File.ReadAllBytes(providerSource));
        File.Copy(providerSource, providerShadow, false);
        if (!CryptographicOperations.FixedTimeEquals(providerHash, SHA256.HashData(File.ReadAllBytes(providerShadow))))
            throw new InvalidDataException("Shadow provider data-plane hash changed during copy.");
        var pdb = Path.ChangeExtension(source, ".pdb");
        if (File.Exists(pdb))
            File.Copy(pdb, Path.ChangeExtension(shadow, ".pdb"), false);
        var context = new WorkerLoadContext($"etch-worker-{generation}", shadowRoot);
        try
        {
            var assembly = context.LoadFromAssemblyPath(shadow);
            var type = assembly.GetType(EntryTypeName, true) ?? throw new TypeLoadException(EntryTypeName);
            var entry = Activator.CreateInstance(type) ?? throw new InvalidOperationException("Worker entry construction returned null.");
            var capabilities = type.GetMethod("Capabilities", BindingFlags.Instance | BindingFlags.Public)?.Invoke(entry, null) as string // etch-self-reflection
                ?? throw new MissingMethodException(type.FullName, "Capabilities");
            var parsed = ParseCapabilities(capabilities);
            return new WorkerGeneration(generation, hash, assembly.GetName().Version?.ToString() ?? "unknown", source, shadowRoot, context, entry, type, capabilities, parsed, DateTimeOffset.UtcNow);
        }
        catch { context.Unload(); throw; }
    }

    private static void VerifyPendingUnloads()
    {
        _lastUnloadVerified = RetiredContexts.Count == 0;
    }

    private static object Decode(object? raw, string action)
    {
        if (raw is not string json)
            throw new ApiException(500, "WORKER_PROTOCOL_ERROR", $"Worker returned a non-string response for {action}.");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ApiException(500, "WORKER_PROTOCOL_ERROR", $"Worker returned an invalid envelope for {action}.");
        if (ok.GetBoolean())
            return root.GetProperty("result").Clone();
        var error = root.GetProperty("error");
        var status = error.TryGetProperty("http_status", out var statusValue) ? statusValue.GetInt32() : 500;
        var code = error.TryGetProperty("code", out var codeValue) ? codeValue.GetString() ?? "ALTIUM_OPERATION_FAILED" : "ALTIUM_OPERATION_FAILED";
        var message = error.TryGetProperty("message", out var messageValue) ? messageValue.GetString() ?? code : code;
        object? details = error.TryGetProperty("details", out var detailsValue) ? detailsValue.Clone() : null;
        if (error.TryGetProperty("exception_type", out var typeValue) && typeValue.ValueKind == JsonValueKind.String)
            details = WithExceptionType(details, typeValue.GetString()!);
        // A worker action that reports the instance unsafe (an Altium exception left live state poisoned, e.g.
        // PCB_EXPLODE_INSTANCE_UNSAFE) latches the hard-stop: health 503, queued jobs refused, restart before the next job.
        if (code.EndsWith("_INSTANCE_UNSAFE", StringComparison.Ordinal))
            DialogPolicyMonitor.BlockInstanceUnsafe(code, $"{action}: {message}");
        throw new ApiException(status, code, message, details);
    }

    /// <summary>A foreign (native or runtime) exception is diagnosable only by its type, so the Worker's
    /// <c>exception_type</c> goes into the error details; etch's own <see cref="ApiException"/> is typed by its code.
    /// Object or missing details get the field; other details stay as they are.</summary>
    private static object? WithExceptionType(object? details, string exceptionType)
    {
        if (exceptionType == "Etch.Plugin.ApiException")
            return details;
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (details is JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return details;
            foreach (var property in element.EnumerateObject())
                merged[property.Name] = property.Value.Clone();
        }
        else if (details is not null)
            return details;
        merged.TryAdd("exception_type", exceptionType);
        return merged;
    }

    private static ActionCapability[] ParseCapabilities(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Worker capability payload is not an array.");
        var result = new List<ActionCapability>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string Required(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()! : throw new InvalidDataException($"Worker capability has no {name}.");
            var mutating = item.TryGetProperty("mutating", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean() : throw new InvalidDataException("Worker capability has no boolean mutating field.");
            result.Add(new(Required("action"), Required("family"), Required("maturity"), mutating, Required("description")));
        }
        if (result.Count == 0 || result.Select(value => value.Action).Distinct(StringComparer.Ordinal).Count() != result.Count)
            throw new InvalidDataException("Worker capability payload is empty or contains duplicate actions.");
        return result.ToArray();
    }

    private static string StagedWorkerPath() => Path.Combine(ServerConfig.Root, "worker", "current", WorkerFileName);

    private static string ReleaseWorkerPath() => Path.Combine(Path.GetDirectoryName(typeof(ReloadableWorkerHost).Assembly.Location)!, WorkerFileName);

    private static string SourcePath()
    {
        var staged = StagedWorkerPath();
        return File.Exists(staged) ? staged : ReleaseWorkerPath();
    }

    private static (long Length, DateTime WriteUtc, string Sha256)? _releaseWorkerHash;

    /// <summary>SHA-256 of the release worker next to the host plugin (cached by size and write time); null when it
    /// cannot be read. Caller holds <c>Gate</c>.</summary>
    private static string? ReleaseWorkerSha256()
    {
        try
        {
            var info = new FileInfo(ReleaseWorkerPath());
            if (!info.Exists)
                return null;
            if (_releaseWorkerHash is { } cached && cached.Length == info.Length && cached.WriteUtc == info.LastWriteTimeUtc)
                return cached.Sha256;
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(info.FullName))).ToLowerInvariant();
            _releaseWorkerHash = (info.Length, info.LastWriteTimeUtc, hash);
            return hash;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static object StatusObject()
    {
        var retained = RetainedContextCount();
        var budget = EffectiveReloadBudget();
        var ceilingDisabled = ReloadCeilingDisabled;
        var reloadEnabled = ReloadEnabled;
        return new
        {
            ready = _active is not null,
            generation = _active?.Generation ?? 0,
            re_overlay = ReOverlayStamp.Describe(ActiveWorkerResourceUnlocked(ReOverlayStamp.Resource)),
            sha256 = _active?.Sha256,
            version = _active?.Version,
            source_path = _active?.SourcePath ?? SourcePath(),
            shadow_directory = _active?.ShadowRoot,
            loaded_utc = _active?.LoadedUtc,
            last_reload_utc = _lastReloadUtc,
            last_reload_error = _lastReloadError,
            last_unload_verified = _lastUnloadVerified,
            collectible = true,
            unload_behavior = retained > 0 ? "ad26-sdk-context-retained-safe" : "no-retired-contexts",
            retired_context_count = retained,
            retained_context_budget = ceilingDisabled ? (int?)null : budget,
            native_retained_context_hard_limit = ceilingDisabled ? (int?)null : MaxRetainedContexts,
            reloads_remaining = ceilingDisabled || !reloadEnabled ? (int?)null : Math.Max(0, budget - retained),
            reload_enabled = reloadEnabled,
            reload_ceiling_disabled = ceilingDisabled,
            restart_required = !ceilingDisabled && retained >= budget,
            process_id = Environment.ProcessId,
            instance_id = ServerConfig.InstanceId,
            configuration_root = ServerConfig.Root,
            inflight_invocations = _inflightInvocations
        };
    }

    private static WorkerGeneration AcquireWorker()
    {
        lock (Gate)
        {
            var worker = _active ?? throw new ApiException(503, "ACTION_WORKER_UNAVAILABLE", "The reloadable Altium action worker is not loaded.", StatusObject());
            _inflightInvocations++;
            return worker;
        }
    }

    private static void InvocationComplete()
    {
        lock (Gate)
        {
            _inflightInvocations--;
            Monitor.PulseAll(Gate);
        }
    }

    private const string RestartHint = "Dev hosts: etch dev reload recycles this instance's Altium through its watchdog and loads the staged build. Otherwise restart Altium.";

    private static long CurrentPrivateMemory()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return process.PrivateMemorySize64;
    }

    private static int RetainedContextCount() => RetiredContexts.Count;
    internal static int RetainedContexts => RetainedContextCount();
    internal static int ReloadBudget => EffectiveReloadBudget();
    internal static bool ReloadEnabled => ServerConfig.LastGood(null!)?.DevelopmentWorkerReload ?? false;
    // developmentUnlimitedWorkerReloads only counts on an install where hot reload is on at all.
    internal static bool ReloadCeilingDisabled => ServerConfig.LastGood(null!) is { DevelopmentWorkerReload: true, DevelopmentUnlimitedWorkerReloads: true };
    internal static bool RestartRequired => !ReloadCeilingDisabled && RetainedContextCount() >= EffectiveReloadBudget();
    // Last valid config: this runs inside /v1/health (BriefStatus), which must answer while server.json is invalid.
    private static int EffectiveReloadBudget() => Math.Min(MaxRetainedContexts, ServerConfig.LastGood(null!)?.WorkerReloadBudget ?? MaxRetainedContexts);
    private static void CleanupStaleShadows()
    {
        // Host initialization holds the OS-enforced per-instance owner lease.
        // Named roots are disjoint; duplicate same-id processes never reach here.
        var root = Path.Combine(ServerConfig.Root, "worker", "shadow");
        if (!Directory.Exists(root))
            return;
        foreach (var directory in Directory.EnumerateDirectories(root))
            try
            {
                Directory.Delete(directory, true);
            }
            catch { }
    }
    private sealed record RetiredContext(AssemblyLoadContext Context, string ShadowRoot);

    private sealed class WorkerLoadContext(string name, string shadowRoot) : AssemblyLoadContext(name, isCollectible: true)
    {
        // Framework assemblies must resolve from the default context. Loading a
        // private System.Text.Json per retained AD26 worker generation eventually
        // cross-wires generic anonymous-type metadata (JsonTypeInfo<T>) after hot
        // reloads. Only the worker assembly itself is shadow-loaded here.
        // A host outside the default context (registered build in a plugin context, or the etch-host-pin copy) resolves
        // everything else through its own context, so the worker binds the same Etch.Plugin/Altium/DXP copies as the host.
        private static readonly AssemblyLoadContext HostContext =
            AssemblyLoadContext.GetLoadContext(typeof(ReloadableWorkerHost).Assembly) ?? Default;

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            switch (HostPinCore.WorkerResolve(assemblyName.Name, HostContext == Default))
            {
                case "shadow":
                    return LoadFromAssemblyPath(Path.Combine(shadowRoot, ProviderDataFileName));
                case "host":
                    try { return HostContext.LoadFromAssemblyName(assemblyName); }
                    catch (FileNotFoundException) { return null; }   // not resolvable there: fall back to Default
                default:
                    return null;
            }
        }
    }

    private sealed class WorkerGeneration(long generation, string sha256, string version, string sourcePath, string shadowRoot,
        WorkerLoadContext context, object entry, Type entryType, string capabilitiesJson, ActionCapability[] capabilityList, DateTimeOffset loadedUtc)
    {
        private WorkerLoadContext? _context = context;
        private object? _entry = entry;
        private Type? _entryType = entryType;
        internal long Generation { get; } = generation;
        internal string Sha256 { get; } = sha256;
        internal string Version { get; } = version;
        internal string SourcePath { get; } = sourcePath;
        internal string ShadowRoot { get; } = shadowRoot;
        internal string CapabilitiesJson { get; } = capabilitiesJson;
        internal ActionCapability[] CapabilityList { get; } = capabilityList;
        internal DateTimeOffset LoadedUtc { get; } = loadedUtc;
        internal Stream? Resource(string name) => _entryType?.Assembly.GetManifestResourceStream(name);
        internal BuildIdentity? Identity => _entryType is null ? null : BuildIdentity.Read(_entryType.Assembly);
        internal object? Invoke(string method, params object?[] arguments)
        {
            var type = _entryType ?? throw new ObjectDisposedException(nameof(WorkerGeneration));
            var target = _entry ?? throw new ObjectDisposedException(nameof(WorkerGeneration));
            try
            {
                return type.GetMethod(method, BindingFlags.Instance | BindingFlags.Public)?.Invoke(target, arguments)
                ?? throw new MissingMethodException(type.FullName, method);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null) { throw ex.InnerException; }
        }
        internal RetiredContext PrepareRetire()
        {
            var context = _context ?? throw new ObjectDisposedException(nameof(WorkerGeneration));
            _entryType?.GetMethod("Shutdown", BindingFlags.Instance | BindingFlags.Public)?.Invoke(_entry, null); // etch-self-reflection
            _entry = null;
            _entryType = null;
            _context = null;
            return new(context, ShadowRoot);
        }
    }
}
