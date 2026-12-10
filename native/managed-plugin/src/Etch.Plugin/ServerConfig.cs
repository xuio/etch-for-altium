using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Net;

namespace Etch.Plugin;

internal sealed record ServerConfig(string[] Prefixes, string BearerToken, int MaxQueueDepth, int MaxRequestBytes, string[] AllowedRoots,
    string[]? AllowedClientAddresses = null, bool RequireHttpsForRemote = true, bool RequireSignedRequests = false, string? HmacSecret = null,
    int ReplayWindowSeconds = 60, bool RequireIdempotencyForMutations = false, string[]? ApprovalAssertionHashes = null,
    string[]? CanaryActionAllowlist = null, long LifecycleMemoryCeilingBytes = 4_294_967_296L, int LifecycleMaximumOpenDocuments = 64,
    int WorkerReloadBudget = 16, int WatchdogMaximumRestarts = 3, int WatchdogRestartWindowMinutes = 10, string[]? ReleaseRoots = null,
    bool IdleRecycleEnabled = false, string IdleRecycleWindow = "02:00-05:00", int IdleRecycleMinimumUptimeHours = 12, int IdleRecycleIdleMinutes = 30,
    bool MultiboardWritesEnabled = false, bool DevelopmentUnlimitedWorkerReloads = false,
    // server.json "developmentWorkerReload": hot reload of the action worker (system.worker.reload) is a
    // dev-host feature (`etch dev install` sets it). Release installs keep it off and update by reinstalling.
    bool DevelopmentWorkerReload = false,
    // server.json "governedCandidateRoots": root segment names under the automation root (C:\Etch\<name>\...)
    // where governed candidate-only interactions may run; null = DefaultGovernedCandidateRoots.
    string[]? GovernedCandidateRoots = null,
    // server.json "lifecycleMemoryHardCapBytes" (PS-MEM-PEAK9): absolute cap K on the baseline-relative lifecycle ceiling
    // C = min(K, max(LifecycleMemoryCeilingBytes, open baseline + action headroom)); 512 MiB..64 GiB and K >= cfg;
    // null = max(LifecycleMemoryCeilingBytes, 18 GiB) (DocumentLifecycle.HardCap).
    long? LifecycleMemoryHardCapBytes = null,
    // server.json "protectedPathFragments": path fragments (e.g. "\\projects\\mine") that candidate-only
    // actions always refuse, even under a candidate root; null/empty = none.
    string[]? ProtectedPathFragments = null,
    // server.json "additionalWorkRoots": extra absolute work roots (e.g. "D:\\Work") that canaries, candidates
    // and governed candidate roots are anchored at, besides C:\Etch. Each must lie inside an allowed root.
    string[]? AdditionalWorkRoots = null,
    // TEST-ONLY (server.json "testOnlyHostApprovals"): host-set by the integration session/owner on a scratch
    // test-machine instance only. Never honoured on the primary; no request can set it. Honoured only
    // by monorepo builds (ETCH_TEST_HOST_APPROVALS); a public build ignores it with one diagnostic.
    bool TestOnlyHostApprovals = false,
    // server.json "warmUpAtStart": start the PCB, schematic and 3D engines once Altium is idle after start (no document
    // is opened), so the first job of the day does not pay for it.
    bool WarmUpAtStart = true,
    // server.json "quietBatchWrites": mutating batch jobs (bulk, change sets, applies) run with Altium's screen updates
    // suspended (never jobs that render or capture); always restored when the job ends.
    bool QuietBatchWrites = true,
    // server.json "ownerApprovedActions": exact names of the host-changing actions the owner turned on for this
    // instance (OwnerApprovedActions.Actions); null/empty = all refused with OWNER_APPROVAL_REQUIRED.
    string[]? OwnerApprovedActions = null)
{
    /// <summary>Hard limit of retained worker generations (workerReloadBudget 1..this). Measured live on AD26 26.12: 46
    /// retained generations ran a full job mix without fault; the lifecycle memory ceiling ends a chain earlier.</summary>
    internal const int MaxWorkerReloadBudget = 32;

    /// <summary>"HH:mm-HH:mm" local time; may wrap past midnight.</summary>
    internal static (TimeSpan Start, TimeSpan End) ParseWindow(string? window)
    {
        var parts = (window ?? "").Split('-');
        if (parts.Length != 2 || !TimeSpan.TryParseExact(parts[0].Trim(), @"hh\:mm", null, out var start) || !TimeSpan.TryParseExact(parts[1].Trim(), @"hh\:mm", null, out var end))
            throw new InvalidDataException("IdleRecycleWindow must look like 02:00-05:00.");
        return (start, end);
    }

    internal static string InstanceId => InstanceConfiguration.Id;
    internal static string Root => InstanceConfiguration.Root;
    internal string RouteBasePath => new Uri(Prefixes[0]).AbsolutePath.TrimEnd('/');

    internal static ServerConfig Load()
    {
        // Once the HTTP host started, every caller (actions, worker budget) gets the live cached config: no re-parse
        // per call, and an invalid file is the same 503 CONFIG_INVALID as for the request itself (never a 500).
        if (_live)
            return Current(null!) ?? throw new ApiException(503, "CONFIG_INVALID", "server.json is not loaded; authenticated requests are refused until it is fixed.");
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, "server.json");
        if (!File.Exists(path))
        {
            if (InstanceId != "default") throw new InvalidDataException("Named etch instances require their own preconfigured server.json; credentials/listener are never inherited from default.");
            if (_running) throw new InvalidDataException("server.json is missing; the running plugin never regenerates it (credentials would change).");
            var generated = new ServerConfig(
                ["http://127.0.0.1:8766/"],
                Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
                128,
                1_048_576,
                ["C:\\Etch"],
                ["127.0.0.1", "::1"], true, false, null, 60, false);
            WriteReplacing(path, JsonSerializer.Serialize(generated, JsonOptions.Indented));
            EtchPaths.SetAdditionalWorkRoots(null);
            return generated;
        }
        return FromText(File.ReadAllText(path));
    }

    /// <summary>Parse and validate one server.json text; side effects (work roots) only after every check passed.</summary>
    internal static ServerConfig FromText(string text)
    {
        var config = JsonSerializer.Deserialize<ServerConfig>(text, JsonOptions.Default)
            ?? throw new InvalidDataException("Managed server configuration is empty.");
        if (config.Prefixes is null || config.Prefixes.Length == 0 || config.Prefixes.Any(prefix =>
            !Uri.TryCreate(prefix, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
            throw new InvalidDataException("Every listener prefix must be an absolute http:// or https:// URI.");
        if (string.IsNullOrWhiteSpace(config.BearerToken) || config.BearerToken.Length < 32)
            throw new InvalidDataException("Bearer token must contain at least 32 characters.");
        if (config.MaxQueueDepth is < 1 or > 1024 || config.MaxRequestBytes is < 1024 or > 16_777_216)
            throw new InvalidDataException("Server limits are outside the allowed range.");
        if (config.AllowedRoots is null || config.AllowedRoots.Length == 0 ||
            config.AllowedRoots.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("At least one canonical allowed root is required.");
        var protectedFolders = AllowedRootRules.DefaultProtectedFolders();
        foreach (var root in config.AllowedRoots)
            if (AllowedRootRules.Problem(root, protectedFolders) is { } rootProblem)
                throw new InvalidDataException(rootProblem);
        if (config.ReplayWindowSeconds is < 15 or > 600)
            throw new InvalidDataException("ReplayWindowSeconds must be 15..600.");
        if (config.RequireSignedRequests && (string.IsNullOrWhiteSpace(config.HmacSecret) || config.HmacSecret.Length < 32))
            throw new InvalidDataException("HmacSecret must contain at least 32 characters when signed requests are required.");
        if (RequestSignatureCore.RemoteWithoutSigningProblem(config.AllowedClientAddresses, config.RequireSignedRequests) is { } unsignedRemote)
            throw new InvalidDataException(unsignedRemote);
        if ((config.CanaryActionAllowlist ?? []).Any(string.IsNullOrWhiteSpace) ||
           (config.CanaryActionAllowlist ?? []).Distinct(StringComparer.Ordinal).Count() != (config.CanaryActionAllowlist ?? []).Length)
            throw new InvalidDataException("CanaryActionAllowlist must contain unique non-empty exact action names.");
        if (Etch.ProviderData.OwnerApprovedActions.ConfigProblem(config.OwnerApprovedActions) is { } ownerProblem)
            throw new InvalidDataException(ownerProblem);
        if (config.LifecycleMemoryCeilingBytes is < 536_870_912L or > 68_719_476_736L)
            throw new InvalidDataException("LifecycleMemoryCeilingBytes must be between 512 MiB and 64 GiB.");
        if (config.LifecycleMemoryHardCapBytes is { } hardCap && (hardCap is < 536_870_912L or > 68_719_476_736L || hardCap < config.LifecycleMemoryCeilingBytes))
            throw new InvalidDataException("LifecycleMemoryHardCapBytes must be between 512 MiB and 64 GiB and not below LifecycleMemoryCeilingBytes.");
        if (config.LifecycleMaximumOpenDocuments is < 1 or > 1024)
            throw new InvalidDataException("LifecycleMaximumOpenDocuments must be 1..1024.");
        if ((config.GovernedCandidateRoots ?? []).Any(value => string.IsNullOrWhiteSpace(value) || value.IndexOfAny(['\\', '/', ':']) >= 0 || value.Trim('.').Length == 0))
            throw new InvalidDataException("GovernedCandidateRoots must be plain folder names under the automation root (no separators, drive or dot segments).");
        if ((config.ProtectedPathFragments ?? []).Any(value => string.IsNullOrWhiteSpace(value) || value.Trim('\\', '/').Length == 0))
            throw new InvalidDataException("ProtectedPathFragments must be non-empty path fragments.");
        // An additionalWorkRoots entry that is not a plain folder inside an allowed root is ignored (never granted) and
        // named in the server-config-ignored-work-roots diagnostic; the server starts with the remaining roots.
        var (keptWorkRoots, ignoredWorkRoots) = EtchPaths.PartitionWorkRoots(config.AdditionalWorkRoots, config.AllowedRoots);
        if (config.AdditionalWorkRoots is not null)
            config = config with { AdditionalWorkRoots = keptWorkRoots };
        if (config.WorkerReloadBudget < 1 || config.WorkerReloadBudget > MaxWorkerReloadBudget)
            throw new InvalidDataException($"WorkerReloadBudget must be 1..{MaxWorkerReloadBudget} (the retained worker-generation hard limit).");
        if (config.WatchdogMaximumRestarts is < 0 or > 32 || config.WatchdogRestartWindowMinutes is < 1 or > 1440)
            throw new InvalidDataException("Watchdog restart policy is outside its bounded range.");
        _ = ParseWindow(config.IdleRecycleWindow);
        if (config.IdleRecycleMinimumUptimeHours is < 1 or > 720 || config.IdleRecycleIdleMinutes is < 5 or > 1440)
            throw new InvalidDataException("IdleRecycleMinimumUptimeHours must be 1..720 and IdleRecycleIdleMinutes 5..1440.");
        foreach (var prefix in config.Prefixes)
        {
            var uri = new Uri(prefix);
            var loopback = IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address);
            if (config.RequireHttpsForRemote && !loopback && uri.Scheme != "https")
                throw new InvalidDataException("Remote listener prefixes must use https:// when RequireHttpsForRemote is enabled.");
        }
        if (config.Prefixes.Select(prefix => new Uri(prefix).AbsolutePath.TrimEnd('/')).Distinct(StringComparer.Ordinal).Count() != 1)
            throw new InvalidDataException("All prefixes for one instance must use the same route base path.");
#if !ETCH_TEST_HOST_APPROVALS
        if (config.TestOnlyHostApprovals)
            NoteIgnoredTestHostApprovals();
#endif
        EtchPaths.SetAdditionalWorkRoots(config.AdditionalWorkRoots);
        NoteIgnoredWorkRoots(ignoredWorkRoots);
        return config;
    }

    private static int _ignoredWorkRootCount;

    /// <summary>Number of additionalWorkRoots entries the last applied server.json named but that were ignored
    /// (/v1/health config.ignored_work_roots; the diagnostic names them).</summary>
    internal static int IgnoredWorkRootCount => Volatile.Read(ref _ignoredWorkRootCount);

    private static void NoteIgnoredWorkRoots((string Root, string Reason)[] ignored)
    {
        Volatile.Write(ref _ignoredWorkRootCount, ignored.Length);
        if (ignored.Length == 0)
            return;
        try
        {
            AutomationModule.WriteDiagnostic("server-config-ignored-work-roots",
                "additionalWorkRoots entries ignored (never granted): " + string.Join("; ", ignored.Select(item => $"{item.Root} ({item.Reason})")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static readonly ConfigFileCache<ServerConfig> Cache = new(
        () => { var info = new FileInfo(Path.Combine(Root, "server.json")); return (info.Exists, info.Exists ? info.LastWriteTimeUtc : default, info.Exists ? info.Length : -1); },
        () => File.ReadAllBytes(Path.Combine(Root, "server.json")),
        FromText,
        message => { try { AutomationModule.WriteDiagnostic("server-config", message); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } });
    private static volatile bool _running;
    private static volatile bool _live;

    /// <summary>
    /// The live server.json (ConfigFileCache): edits apply without an Altium restart. Fails closed: while the file is
    /// missing, unreadable or invalid, every authenticated request gets 503 CONFIG_INVALID (the previous configuration
    /// is NOT used); /v1/health and /v1/ready keep answering with a code and short message (<see cref="HealthSummary"/>).
    /// </summary>
    internal static ServerConfig Current(ServerConfig fallback)
    {
        var state = Cache.Refresh();
        if (state?.ErrorCode is { } code)
            throw new ApiException(503, "CONFIG_INVALID", $"{state.ErrorMessage} ({code}); authenticated requests are refused until it is fixed.");
        return state?.Config ?? fallback;
    }

    /// <summary>Last configuration that passed validation; only for the transport check that also guards health/ready.</summary>
    internal static ServerConfig LastGood(ServerConfig fallback)
    {
        Cache.Refresh();
        return Cache.LastGood ?? fallback;
    }

    /// <summary>Applied-config facts for /v1/health and /v1/ready, unauthenticated: a code and short message (no paths),
    /// the secret-free fingerprint `etch setup` compares with the file it wrote, and the generation counter.</summary>
    internal static object HealthSummary()
    {
        var state = Cache.Refresh();
        return new
        {
            status = state is null ? "unknown" : state.ErrorCode is null ? "ok" : "invalid",
            fingerprint = state?.Fingerprint,
            generation = state?.Generation ?? 0,
            applied_utc = state?.AppliedUtc,
            error_code = state?.ErrorCode,
            error = state?.ErrorMessage,
            ignored_work_roots = state?.ErrorCode is null ? IgnoredWorkRootCount : 0
        };
    }

    internal static bool IsInvalid => Cache.Refresh()?.ErrorCode is not null;

    /// <summary>
    /// The config the HTTP host starts with. A valid server.json seeds the live cache and from then on Load() never
    /// regenerates a missing file. An invalid one (e.g. an allowedRoots entry AllowedRootRules refuses) does not stop
    /// the plugin: it listens on the file's prefixes with a closed fallback (loopback transport, no usable token), so
    /// health/ready report CONFIG_INVALID and authenticated requests get 503 until the file is fixed.
    /// </summary>
    internal static ServerConfig StartupConfig()
    {
        _running = true;
        try
        {
            var config = Load();
            Cache.Seed(config, File.ReadAllBytes(Path.Combine(Root, "server.json")));
            _live = true;
            return config;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            var text = File.ReadAllText(Path.Combine(Root, "server.json"));
            var prefixes = ListenerPrefixes(text) ?? throw new InvalidDataException("server.json names no valid listener prefixes: " + ex.Message, ex);
            Cache.Refresh();   // records the failure for health/ready
            _live = true;
            return new ServerConfig(prefixes, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), 1, 1024, [Root], []);
        }
    }

    private static string[]? ListenerPrefixes(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (!document.RootElement.TryGetProperty("prefixes", out var value) || value.ValueKind != JsonValueKind.Array)
                return null;
            var prefixes = value.EnumerateArray().Select(item => item.GetString() ?? "").ToArray();
            return prefixes.Length > 0 && prefixes.All(prefix => Uri.TryCreate(prefix, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") &&
                   prefixes.Select(prefix => new Uri(prefix).AbsolutePath.TrimEnd('/')).Distinct(StringComparer.Ordinal).Count() == 1 ? prefixes : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Write via a temporary file in the same folder, then replace: the result inherits the folder's
    /// restricted ACL (install-plugin.ps1) instead of carrying a stale or broader one.</summary>
    private static void WriteReplacing(string path, string text)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

#if !ETCH_TEST_HOST_APPROVALS
    private static int _testHostApprovalsNoted;

    /// <summary>Public build: a server.json carrying testOnlyHostApprovals gets one diagnostic per process; the key does nothing.</summary>
    private static void NoteIgnoredTestHostApprovals()
    {
        if (Interlocked.Exchange(ref _testHostApprovalsNoted, 1) != 0)
            return;
        try { AutomationModule.WriteDiagnostic("server-config-ignored-keys", "testOnlyHostApprovals is ignored: this public etch build has no test-only host approval channel."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
#endif

    internal static readonly string[] DefaultGovernedCandidateRoots = ["canaries", "candidates"];

    /// <summary>Under a configured governed-candidate root (anchored at the automation root) and not protected.</summary>
    internal bool IsGovernedCandidatePath(string normalized) =>
        ((GovernedCandidateRoots ?? DefaultGovernedCandidateRoots).Any(root => EtchPaths.HasRootSegment(normalized, root))
         || EtchPaths.IsOwnInstanceCanary(normalized, InstanceConfiguration.WorkRoot, LinkAttributes)) && !IsProtectedPath(normalized);

    /// <summary>Contains a configured protected fragment (case-insensitive, either slash); candidate-only actions refuse it.</summary>
    internal bool IsProtectedPath(string normalized)
    {
        var path = normalized.Replace('/', '\\');
        return (ProtectedPathFragments ?? []).Any(fragment => path.Contains(fragment.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase));
    }

    internal bool AllowsCanaryAction(string action) =>
        (CanaryActionAllowlist ?? []).Contains(action, StringComparer.Ordinal);

    internal IReadOnlySet<string> ApprovalAssertionAllowlist()
    {
        var values = (ApprovalAssertionHashes ?? []).ToHashSet(StringComparer.Ordinal);
        if (values.Count == 0)
            throw new ApiException(409, "APPROVAL_ASSERTION_ALLOWLIST_REQUIRED", "Server configuration has no pinned approval principal assertions.");
        if (values.Any(value => !System.Text.RegularExpressions.Regex.IsMatch(value, "^sha256:[0-9a-f]{64}$")))
            throw new ApiException(500, "APPROVAL_ASSERTION_ALLOWLIST_INVALID", "Every approval assertion pin must be a qualified lowercase SHA-256 hash.");
        return values;
    }

    internal bool AllowsClient(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return true;
        var candidate = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return (AllowedClientAddresses ?? []).Any(value => AllowedEntryMatches(value, candidate));
    }

    /// <summary>An allowlist entry is an exact IP address or a CIDR block (etch setup --allow-remote 192.0.2.0/24).</summary>
    internal static bool AllowedEntryMatches(string? value, IPAddress address) =>
        string.IsNullOrWhiteSpace(value) ? false : RequestSignatureCore.ClientEntryMatches(value, address);

    internal static string DailyWorkRoot => InstanceConfiguration.WorkRoot;
    internal static IEnumerable<string> DailyWorkRoots => [DailyWorkRoot];

    /// <summary>Roots below which a <c>_results</c> folder holds job result files (2 GiB download limit): the same roots
    /// the path guard (<see cref="RequireAllowedPath"/>) accepts, plus the host's own work roots.</summary>
    internal IEnumerable<string> ResultFileRoots => [.. AllowedRoots ?? [], .. DailyWorkRoots, .. EtchPaths.WorkRoots];

    /// <summary>Anchored prefix match against the release roots; the daily work root never counts.</summary>
    internal bool IsReleasePath(string supplied)
    {
        static bool Under(string full, string root)
        {
            var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        var full = Path.GetFullPath(supplied);
        if (DailyWorkRoots.Any(root => Under(full, root)))
            return false;
        return (ReleaseRoots ?? EtchPaths.DefaultReleaseRoots).Any(root => !string.IsNullOrWhiteSpace(root) && Under(full, root));
    }

    /// <summary>Under the daily work root (C:\Etch\work), which is never a release root.</summary>
    internal static bool IsDailyWorkPath(string supplied)
    {
        var full = Path.GetFullPath(supplied).Replace('/', '\\');
        return DailyWorkRoots.Any(root => full.StartsWith(Path.GetFullPath(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Candidate (canaries) or daily work-root path, never a release root: where generated sheet books and
    /// design.pcb.apply may be applied without a separate promotion. The rule is the pure <see cref="EtchPaths.IsCandidateTarget"/>,
    /// plus no-follow: no existing segment from the drive root to the target may be a reparse point (a junction under the
    /// work root could lead into a release root); an attribute read that fails refuses. Callers keep using the same path string.</summary>
    internal static bool IsCandidateOrDaily(string supplied)
    {
        var full = Path.GetFullPath(supplied);
        return EtchPaths.IsCandidateTarget(full, DailyWorkRoot, Load().ReleaseRoots)
            && !EtchPaths.HasReparseSegment(full, LinkAttributes);
    }

    /// <summary>The segment's own attributes (GetFileAttributesEx does not follow a final link); null when it does not
    /// exist. Any other failure propagates, and <see cref="EtchPaths.HasReparseSegment"/> then refuses.</summary>
    private static FileAttributes? LinkAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal string RequireAllowedPath(string supplied)
    {
        if (string.IsNullOrWhiteSpace(supplied))
            throw new ApiException(400, "PATH_REQUIRED", "A path is required.");
        var full = Path.GetFullPath(supplied);
        if (full.Length > 2 && full[2..].Contains(':'))
            throw new ApiException(403, "PATH_ALTERNATE_DATA_STREAM_NOT_ALLOWED", "Allowed paths may not address an NTFS alternate data stream.");
        foreach (var root in AllowedRoots)
        {
            var allowed = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, allowed.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                RejectReparseTraversal(full, allowed.TrimEnd(Path.DirectorySeparatorChar));
                return full;
            }
        }
        throw new ApiException(403, "PATH_NOT_ALLOWED", $"Path is outside configured allowed roots: {full}");
    }

    private static void RejectReparseTraversal(string full, string allowedRoot)
    {
        if ((File.Exists(allowedRoot) || Directory.Exists(allowedRoot)) && (File.GetAttributes(allowedRoot) & FileAttributes.ReparsePoint) != 0)
            throw new ApiException(403, "PATH_REPARSE_POINT_NOT_ALLOWED", $"The configured allowed root is a reparse point: {allowedRoot}");
        var relative = Path.GetRelativePath(allowedRoot, full);
        var current = allowedRoot;
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current))
                continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ApiException(403, "PATH_REPARSE_POINT_NOT_ALLOWED", $"Allowed paths may not traverse a reparse point: {current}");
        }
    }
}

internal static class JsonOptions
{
    internal static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false
    };
    internal static readonly JsonSerializerOptions Indented = new(Default) { WriteIndented = true };
}
