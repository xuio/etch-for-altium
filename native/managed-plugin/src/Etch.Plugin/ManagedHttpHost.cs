using System.Net;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Etch.ProviderData;

namespace Etch.Plugin;

internal sealed class ManagedHttpHost : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly MainThreadDispatcher _dispatcher;
    // Listener prefixes and the route base come from the startup config (a change needs an Altium restart);
    // everything else (allowedRoots, client allowlist, credentials, limits) follows server.json edits.
    private readonly ServerConfig _startup;
    private ServerConfig Config => ServerConfig.Current(_startup);
    private readonly CancellationTokenSource _stopping = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _nonces = new(StringComparer.Ordinal);

    private ManagedHttpHost(MainThreadDispatcher dispatcher, ServerConfig config)
    {
        _dispatcher = dispatcher;
        _startup = config;
        foreach (var prefix in config.Prefixes)
            _listener.Prefixes.Add(prefix);
    }

    internal static ManagedHttpHost Start(MainThreadDispatcher dispatcher)
    {
        var host = new ManagedHttpHost(dispatcher, ServerConfig.StartupConfig());
        Profiler.Install();
        host._listener.Start();
        _ = Task.Run(host.AcceptLoop);
        AutomationModule.WriteDiagnostic("http-listening", JsonSerializer.Serialize(new
        {
            prefixes = host._startup.Prefixes,
            process_id = Environment.ProcessId,
            instance_id = ServerConfig.InstanceId,
            started_utc = DateTimeOffset.UtcNow
        }, JsonOptions.Indented));
        return host;
    }

    private async Task AcceptLoop()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync().WaitAsync(_stopping.Token).ConfigureAwait(false);
                _ = Task.Run(() => Handle(context));
            }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException) when (_stopping.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                AutomationModule.WriteDiagnostic("http-accept-error", ex.ToString());
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    private async Task Handle(HttpListenerContext context)
    {
        // Access log (AccessLog): one row per changing route call and per refused request; an accepted job gets its row
        // when it finishes (MainThreadDispatcher). The token and parameter values other than file paths are never logged.
        var requestStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var clientHeader = context.Request.Headers["X-Etch-Client"];
        string? remoteAddress = null;
        try { remoteAddress = context.Request.RemoteEndPoint?.Address?.ToString(); } catch (Exception) { }
        var routeForLog = context.Request.Url?.AbsolutePath ?? "?";
        string? logAction = null;
        var logChange = false;
        string[] logTargets = [];
        var logOnSuccess = false;
        string? refusedCode = null;
        var refusedStatus = 0;
        try
        {
            AddSecurityHeaders(context.Response);
            if (context.Request.Url is null)
                throw new ApiException(400, "INVALID_URL", "Request URL is unavailable.");
            ValidateTransport(context.Request);
            var expectedInstance = context.Request.Headers["X-Etch-Instance"];
            if (expectedInstance is not null && expectedInstance != ServerConfig.InstanceId)
                throw new ApiException(409, "INSTANCE_MISMATCH", "Request targets a different etch instance; no job was accepted.");
            if (ServerConfig.InstanceId != "default" && context.Request.HttpMethod != "GET" && expectedInstance is null)
                throw new ApiException(409, "INSTANCE_SELECTOR_REQUIRED", "Mutating named-instance requests require X-Etch-Instance.");
            var absolutePath = context.Request.Url.AbsolutePath;
            var routeBase = _startup.RouteBasePath;
            var path = RequestSignatureCore.RoutePath(absolutePath, routeBase)
                ?? throw new ApiException(404, "INSTANCE_ROUTE_NOT_FOUND", "Request is outside the instance prefix.");
            routeForLog = path;
            using var profRequest = Prof.Span("http.request", Prof.On ? RouteTemplate(context.Request.HttpMethod, path) : null);
            if (context.Request.HttpMethod == "POST" && path != "/v1/jobs" && !(path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && path.EndsWith("/replay", StringComparison.Ordinal)))
            {
                logAction = "POST " + path;
                logChange = Array.IndexOf(EtchPauseCore.ChangingRoutes, path) >= 0;
                logOnSuccess = true;
                if (context.Request.QueryString["path"] is { Length: > 0 } routeTarget)
                    logTargets = [routeTarget.Length > AccessLogCore.MaxTargetLength ? routeTarget[..AccessLogCore.MaxTargetLength] : routeTarget];
            }
            if (path == "/v1/health" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, new
                {
                    status = "ok",
                    instance_id = ServerConfig.InstanceId,
                    configuration_root = ServerConfig.Root,
                    work_root = ServerConfig.DailyWorkRoot,
                    process_id = Environment.ProcessId,
                    worker = ReloadableWorkerHost.BriefStatus(),
                    host_build = HostPin.Health(),
                    dialog_policy = DialogPolicyMonitor.HealthSummary(),
                    lifecycle = DocumentLifecycle.HealthSummary(),
                    notifications = AltiumNotifications.Health(),
                    idle_recycle = IdleRecycle.Health(),
                    warm_up = EngineWarmUp.Health(),
                    config = ServerConfig.HealthSummary(),
                    etch_pause = EtchPause.Health(),
                    server_proof = ServerProof(context.Request.QueryString["proof_nonce"]),
                    timestamp_utc = DateTimeOffset.UtcNow
                });
                return;
            }
            if (path == "/v1/ready" && context.Request.HttpMethod == "GET")
            {
                var worker = ReloadableWorkerHost.BriefStatus();
                var ready = worker.ready && _dispatcher.IsReady && !DialogPolicyMonitor.HardStop && !ServerConfig.IsInvalid;
                await Write(context, ready ? 200 : 503, new
                {
                    status = ready ? "ready" : "not-ready",
                    instance_id = ServerConfig.InstanceId,
                    process_id = Environment.ProcessId,
                    ui_dispatcher = "wpf-dispatcher-timer",
                    worker,
                    dialog_policy = DialogPolicyMonitor.HealthSummary(),
                    lifecycle = DocumentLifecycle.HealthSummary(),
                    config = ServerConfig.HealthSummary(),
                    activity = _dispatcher.ActivitySnapshot()
                });
                return;
            }
            Authenticate(context.Request);
            // Paused in the etch panel: changing routes are refused (jobs are checked by action in the dispatcher).
            EtchPause.RequireRouteAllowed(context.Request.HttpMethod, path);
            if (path == "/v1/access-log" && context.Request.HttpMethod == "GET")
            {
                DateTimeOffset? since = null;
                if (context.Request.QueryString["since"] is { Length: > 0 } sinceText)
                    since = DateTimeOffset.TryParse(sinceText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
                        ? parsed : throw new ApiException(400, "INVALID_SINCE", "since must be an ISO 8601 time.");
                await Write(context, 200, AccessLog.Payload(BoundedQueryInt(context.Request, "limit", 100, 1, AccessLogCore.MaxReadLimit), since));
                return;
            }
            // JSON-bodied route POSTs: the body is read once (bounded) so the route signature and the handler see the same bytes.
            byte[]? routeBody = null;
            if (context.Request.HttpMethod == "POST" && path is "/v1/altium-compat/records" or "/v1/upgrade-check/cleanup" or "/v1/profile/start"
                    or "/v1/artifacts/batch/hashes" or "/v1/artifacts/batch/read" or "/v1/artifacts/batch/write")
                routeBody = await ReadBoundedBody(context.Request).ConfigureAwait(false);
            if (RequestSignatureCore.Needed(Config.RequireSignedRequests, context.Request.HttpMethod, path) == RequestSignatureCore.Kind.Route)
                await ValidateRouteSignature(context.Request, path, routeBody).ConfigureAwait(false);
            // Batched artifact routes: one signed request (one replay-cache nonce) moves many small content-addressed
            // files; every item keeps its own sha256 check, exactly like the single-file routes.
            if (context.Request.HttpMethod == "POST" && path.StartsWith("/v1/artifacts/batch/", StringComparison.Ordinal))
            {
                var batch = ParseBody(routeBody ?? throw new ApiException(404, "ROUTE_NOT_FOUND", $"No route for POST {path}."));
                switch (path)
                {
                    case "/v1/artifacts/batch/hashes": await Write(context, 200, await BatchHashes(batch).ConfigureAwait(false)); return;
                    case "/v1/artifacts/batch/read": await Write(context, 200, await BatchRead(batch).ConfigureAwait(false)); return;
                    case "/v1/artifacts/batch/write": await Write(context, 201, await BatchWrite(batch).ConfigureAwait(false)); return;
                }
            }
            if (path == "/v1/altium-compat" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, AltiumCompat.Summary(ReloadableWorkerHost.Capabilities()));
                return;
            }
            if (path == "/v1/altium-compat/records" && context.Request.HttpMethod == "POST")
            {
                await Write(context, 200, AltiumCompat.AcceptRecord(ParseBody(routeBody!), ReloadableWorkerHost.Capabilities()));
                return;
            }
            if (path == "/v1/upgrade-check/cleanup" && context.Request.HttpMethod == "POST")
            {
                await Write(context, 200, AltiumCompat.RemoveSelfTestWorkDir(ParseBody(routeBody!)));
                return;
            }
            // Profiling (docs/PROFILING.md): never a design write, never paused; served even on an incompatible host.
            if (Profiler.IsRoute(path))
            {
                if (context.Request.HttpMethod == "DELETE")
                {
                    logAction = "DELETE " + path;
                    logOnSuccess = true;
                }
                var (profileStatus, profileJson, profileTrace) = Profiler.Handle(context.Request.HttpMethod, path, context.Request.QueryString, routeBody);
                if (profileTrace is not null)
                    await WriteBytes(context, profileStatus, "application/json; charset=utf-8", profileTrace);
                else
                    await Write(context, profileStatus, profileJson!);
                return;
            }
            // Host floor: an etch whose plugin class or implemented Altium interfaces do not fit this Altium serves nothing else.
            if (AltiumCompat.HostIncompatible && path != "/v1/openapi.json")
                throw new ApiException(409, "ALTIUM_HOST_INCOMPATIBLE", AltiumCompatCore.HostIncompatibleMessage, new
                {
                    hint = AltiumCompatCore.HostIncompatibleMessage + " (`etch update check`)",
                    altium_version = AltiumCompat.Current().AltiumVersion
                });
            if (path == "/v1/dialog-policy" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, DialogPolicyMonitor.HealthSummary(true));
                return;
            }
            if (path == "/v1/artifacts/content" && context.Request.HttpMethod == "GET")
            {
                var supplied = context.Request.QueryString["path"] ?? throw new ApiException(400, "ARTIFACT_PATH_REQUIRED", "path is required.");
                var expected = context.Request.QueryString["sha256"] ?? throw new ApiException(400, "ARTIFACT_HASH_REQUIRED", "sha256 is required.");
                if (expected.Length != 64 || expected.Any(value => !Uri.IsHexDigit(value)))
                    throw new ApiException(400, "ARTIFACT_HASH_INVALID", "sha256 must be 64 hexadecimal characters.");
                var artifact = Config.RequireAllowedPath(supplied);
                if (!File.Exists(artifact))
                    throw new ApiException(404, "ARTIFACT_NOT_FOUND", artifact);
                await WriteArtifact(context, artifact, expected).ConfigureAwait(false);
                return;
            }
            if (path == "/v1/artifacts/content" && context.Request.HttpMethod == "POST")
            {
                var supplied = context.Request.QueryString["path"] ?? throw new ApiException(400, "ARTIFACT_PATH_REQUIRED", "path is required.");
                var expected = context.Request.QueryString["sha256"] ?? throw new ApiException(400, "ARTIFACT_HASH_REQUIRED", "sha256 is required.");
                if (expected.Length != 64 || expected.Any(value => !Uri.IsHexDigit(value)))
                    throw new ApiException(400, "ARTIFACT_HASH_INVALID", "sha256 must be 64 hexadecimal characters.");
                var artifact = Config.RequireAllowedPath(supplied);
                var overwrite = string.Equals(context.Request.QueryString["overwrite"], "true", StringComparison.OrdinalIgnoreCase);
                var expectedCurrent = context.Request.QueryString["expected_current_sha256"];
                await ReceiveArtifact(context, artifact, expected, expectedCurrent, overwrite).ConfigureAwait(false);
                SelfTestCanary.Ledger.Record(artifact, expected, ServerConfig.InstanceId);   // etch-staged self-test scratch file
                return;
            }
            if (path == "/v1/ui/snapshot.png" && context.Request.HttpMethod == "GET")
            {
                var target = context.Request.QueryString["target"] ?? "window";
                var width = BoundedQueryInt(context.Request, "width", 1920, 640, 4096);
                var height = BoundedQueryInt(context.Request, "height", 1200, 480, 4096);
                var snapshot = NativeUiSnapshot.Capture(target, width, height);
                context.Response.Headers["X-Etch-Capture-Target"] = snapshot.Target;
                context.Response.Headers["X-Etch-Capture-Title"] = Uri.EscapeDataString(snapshot.Title);
                context.Response.Headers["X-Etch-SHA256"] = snapshot.Sha256;
                await WriteBytes(context, 200, "image/png", snapshot.Png).ConfigureAwait(false);
                return;
            }
            if (path == "/v1/activity" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, new
                {
                    altium = _dispatcher.ActivitySnapshot(),
                    worker = ReloadableWorkerHost.ActivityStatus(),
                    dialog_policy = DialogPolicyMonitor.HealthSummary(),
                    lifecycle = DocumentLifecycle.HealthSummary()
                });
                return;
            }
            if (path == "/v1/activity/wait" && context.Request.HttpMethod == "GET")
            {
                var timeout = BoundedQueryInt(context.Request, "timeout_ms", 30000, 0, 60000);
                var stable = BoundedQueryInt(context.Request, "stable_ms", 250, 0, 5000);
                var started = DateTimeOffset.UtcNow;
                DateTimeOffset? idleSince = null;
                while ((DateTimeOffset.UtcNow - started).TotalMilliseconds <= timeout)
                {
                    if (ReloadableWorkerHost.BriefStatus().ready && _dispatcher.IsReady)
                    {
                        idleSince ??= DateTimeOffset.UtcNow;
                        if ((DateTimeOffset.UtcNow - idleSince.Value).TotalMilliseconds >= stable)
                        {
                            await Write(context, 200, new
                            {
                                status = "idle",
                                waited_ms = Math.Round((DateTimeOffset.UtcNow - started).TotalMilliseconds, 3),
                                stable_ms = stable,
                                altium = _dispatcher.ActivitySnapshot(),
                                worker = ReloadableWorkerHost.ActivityStatus()
                            });
                            return;
                        }
                    }
                    else
                        idleSince = null;
                    await Task.Delay(50, _stopping.Token).ConfigureAwait(false);
                }
                await Write(context, 202, new
                {
                    status = "busy",
                    timed_out = true,
                    waited_ms = Math.Round((DateTimeOffset.UtcNow - started).TotalMilliseconds, 3),
                    altium = _dispatcher.ActivitySnapshot(),
                    worker = ReloadableWorkerHost.ActivityStatus()
                });
                return;
            }
            if (path == "/v1/openapi.json" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, OpenApiDocument.Create());
                return;
            }
            if (path == "/v1/capabilities" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, new
                {
                    version = "1.0.0",
                    actions = ReloadableWorkerHost.Capabilities()
                });
                return;
            }
            if (path == "/v1/events" && context.Request.HttpMethod == "GET")
            {
                var afterText = context.Request.QueryString["after"];
                var after = 0L;
                if (afterText is not null && (!long.TryParse(afterText, out after) || after < 0))
                    throw new ApiException(400, "INVALID_EVENT_CURSOR", "after must be a non-negative 64-bit integer.");
                await Write(context, 200, new
                {
                    events = _dispatcher.EventsAfter(after)
                });
                return;
            }
            if (path == "/v1/recovery" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, new
                {
                    startup = JobJournal.StartupRecovery,
                    authority = "host job journals and document lease manifests"
                });
                return;
            }
            if (path.StartsWith("/v1/ipc-sessions/", StringComparison.Ordinal) && context.Request.HttpMethod == "GET")
            {
                var id = path["/v1/ipc-sessions/".Length..];
                ValidateOpaqueId(id, "IPC_SESSION_ID_INVALID");
                await Write(context, 200, ReloadableWorkerHost.SessionSummary(id));
                return;
            }
            if (path.StartsWith("/v1/ipc-sessions/", StringComparison.Ordinal) && path.EndsWith("/cancel", StringComparison.Ordinal) && context.Request.HttpMethod == "POST")
            {
                var id = path["/v1/ipc-sessions/".Length..^"/cancel".Length];
                ValidateOpaqueId(id, "IPC_SESSION_ID_INVALID");
                await Write(context, 200, ReloadableWorkerHost.CancelSession(id));
                return;
            }
            if (path == "/v1/etch/status" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, EtchLibrarySync.StatusPayload());
                return;
            }
            if (path == "/v1/etch/sync" && context.Request.HttpMethod == "POST")
            {
                var supplied = context.Request.QueryString["path"];
                if (!string.IsNullOrWhiteSpace(supplied))
                    EtchLibrarySync.SyncPath(supplied);
                else
                    EtchLibrarySync.QueueFocused();             // never DXPWorkSpace from an HTTP thread
                await Write(context, 202, EtchLibrarySync.StatusPayload());
                return;
            }
            if (path == "/v1/etch/user-save" && context.Request.HttpMethod == "POST")
            {
                var supplied = context.Request.QueryString["path"] ?? throw new ApiException(400, "PATH_REQUIRED", "path is required.");
                EtchLibrarySync.UserSave(supplied);
                await Write(context, 200, new
                {
                    status = "saved",
                    path = supplied
                });
                return;
            }
            if (path == "/v1/jobs" && context.Request.HttpMethod == "POST")
            {
                var request = await ReadRequest(context.Request);
                logAction = request.Action;
                logTargets = AccessLog.TargetsOf(request.Params);
                logChange = request.SelfTest is not null || ReloadableWorkerHost.FindCapability(request.Action)?.Mutating == true;
                var headerKey = context.Request.Headers["Idempotency-Key"];
                if (headerKey?.Length > 256)
                    throw new ApiException(400, "IDEMPOTENCY_KEY_TOO_LONG", "Idempotency-Key must not exceed 256 characters.");
                if (!string.IsNullOrWhiteSpace(headerKey))
                    request = request with
                    {
                        IdempotencyKey = headerKey
                    };
                ValidateSignedRequest(context.Request, request);
                var capability = ReloadableWorkerHost.FindCapability(request.Action) ?? throw new ApiException(404, "UNKNOWN_ACTION", request.Action);
                if (Config.RequireIdempotencyForMutations && capability.Mutating && string.IsNullOrWhiteSpace(request.IdempotencyKey))
                    throw new ApiException(400, "IDEMPOTENCY_KEY_REQUIRED", "Mutating actions require Idempotency-Key under the active server policy.");
                var job = _dispatcher.Enqueue(request, clientHeader, remoteAddress);
                context.Response.Headers["Location"] = $"/v1/jobs/{job.Id}";
                await Write(context, job.Status == "queued" ? 202 : 200, PublicJob(job));
                return;
            }
            if (path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && path.EndsWith("/artifacts", StringComparison.Ordinal) && context.Request.HttpMethod == "GET")
            {
                var id = path["/v1/jobs/".Length..^"/artifacts".Length];
                ValidateOpaqueId(id, "JOB_ID_INVALID");
                var job = _dispatcher.Get(id);
                var artifacts = job is null ? JobJournal.Artifacts(id) : JobArtifacts.List(job);
                await Write(context, 200, new
                {
                    job_id = id,
                    count = artifacts.Length,
                    artifacts = artifacts.Select(value => new { value.Id, value.Name, value.Bytes, value.Sha256, value.MediaType, value.Exists }).ToArray()
                });
                return;
            }
            if (path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && path.Contains("/artifacts/", StringComparison.Ordinal) && context.Request.HttpMethod == "GET")
            {
                var suffix = path["/v1/jobs/".Length..];
                var split = suffix.IndexOf("/artifacts/", StringComparison.Ordinal);
                var id = suffix[..split];
                var artifactId = suffix[(split + "/artifacts/".Length)..];
                ValidateOpaqueId(id, "JOB_ID_INVALID");
                ValidateOpaqueId(artifactId, "JOB_ARTIFACT_ID_INVALID");
                var job = _dispatcher.Get(id);
                var artifact = job is null ? JobArtifacts.Resolve(JobJournal.Artifacts(id), id, artifactId) : JobArtifacts.Resolve(job, artifactId);
                await WriteArtifact(context, artifact.Path, artifact.Sha256).ConfigureAwait(false);
                return;
            }
            if (path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && path.EndsWith("/stream", StringComparison.Ordinal) && context.Request.HttpMethod == "GET")
            {
                var id = path["/v1/jobs/".Length..^"/stream".Length];
                ValidateOpaqueId(id, "JOB_ID_INVALID");
                var compact = string.Equals(context.Request.QueryString["compact"], "true", StringComparison.OrdinalIgnoreCase);
                await StreamJob(context, id, _dispatcher.Get(id), compact).ConfigureAwait(false);
                return;
            }
            if (path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && context.Request.HttpMethod == "GET")
            {
                var id = path["/v1/jobs/".Length..];
                ValidateOpaqueId(id, "JOB_ID_INVALID");
                var job = _dispatcher.Get(id);
                // Long poll: ?wait_ms=N (<= 25 s) answers as soon as the job is terminal (or, with
                // ?progress_after=V, as soon as its change version passes V) instead of the client sleeping
                // between polls; the listener thread waits on the job's change signal, no timer polling.
                if (job is not null && int.TryParse(context.Request.QueryString["wait_ms"], out var waitMs) && waitMs > 0)
                {
                    var until = Environment.TickCount64 + Math.Min(waitMs, 25_000);
                    long? progressAfter = long.TryParse(context.Request.QueryString["progress_after"], out var after) ? after : null;
                    while (!IsTerminal(job.Status) && Environment.TickCount64 < until)
                    {
                        var seen = job.Changes.Version;
                        if (progressAfter is { } floor && seen > floor)
                            break;
                        if (IsTerminal(job.Status))
                            break;
                        await job.Changes.WaitAsync(seen, TimeSpan.FromMilliseconds(Math.Max(1, until - Environment.TickCount64)), _stopping.Token).ConfigureAwait(false);
                    }
                }
                if (job is not null)
                    context.Response.Headers["X-Etch-Change-Version"] = job.Changes.Version.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var compact = string.Equals(context.Request.QueryString["compact"], "true", StringComparison.OrdinalIgnoreCase);
                await Write(context, 200, job is null ? JobJournal.PublicJob(id) : compact ? CompactJob(job) : PublicJob(job));
                return;
            }
            if (path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && path.EndsWith("/replay", StringComparison.Ordinal) && context.Request.HttpMethod == "POST")
            {
                var id = path["/v1/jobs/".Length..^"/replay".Length];
                ValidateOpaqueId(id, "JOB_ID_INVALID");
                var key = context.Request.Headers["Idempotency-Key"] ?? "";
                if (string.IsNullOrWhiteSpace(key))
                    throw new ApiException(400, "IDEMPOTENCY_KEY_REQUIRED", "Replay requires a fresh Idempotency-Key.");
                if (key.Length > 256)
                    throw new ApiException(400, "IDEMPOTENCY_KEY_TOO_LONG", "Idempotency-Key must not exceed 256 characters.");
                var request = JobJournal.ReplayRequest(id, key);
                logAction = request.Action;
                logTargets = AccessLog.TargetsOf(request.Params);
                logChange = request.SelfTest is not null || ReloadableWorkerHost.FindCapability(request.Action)?.Mutating == true;
                ValidateSignedRequest(context.Request, request);
                var job = _dispatcher.Replay(id, request, clientHeader, remoteAddress);
                context.Response.Headers["Location"] = $"/v1/jobs/{job.Id}";
                await Write(context, 202, PublicJob(job));
                return;
            }
            if (path == "/v1/notifications" && context.Request.HttpMethod == "GET")
            {
                await Write(context, 200, AltiumNotifications.Recent(int.TryParse(context.Request.QueryString["limit"], out var limit) ? limit : 200));
                return;
            }
            if (path == "/v1/dialog-policy/dismiss" && context.Request.HttpMethod == "POST")
            {
                // Served on this thread-pool thread (never the UI thread) and before the job queue, so it works
                // while a blocking modal holds the dialog latch; signed like a job request.
                var request = await ReadRequest(context.Request);
                if (request.Action != DialogRecovery.Action)
                    throw new ApiException(400, "INVALID_REQUEST", $"This route accepts only {DialogRecovery.Action}.");
                ValidateSignedRequest(context.Request, request);
                await Write(context, 200, await DialogRecovery.RunAsync(request.Params, _stopping.Token).ConfigureAwait(false));
                return;
            }
            if (path == "/v1/dialog-policy/clear" && context.Request.HttpMethod == "POST")
            {
                await Write(context, 200, DialogPolicyMonitor.Clear());
                return;
            }
            if (path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && path.EndsWith("/cancel", StringComparison.Ordinal) && context.Request.HttpMethod == "POST")
            {
                var id = path["/v1/jobs/".Length..^"/cancel".Length];
                ValidateOpaqueId(id, "JOB_ID_INVALID");
                await Write(context, 200, PublicJob(_dispatcher.Cancel(id)));
                return;
            }
            throw new ApiException(404, "ROUTE_NOT_FOUND", $"No route for {context.Request.HttpMethod} {path}.");
        }
        catch (ApiException ex)
        {
            refusedCode = ex.Code;
            refusedStatus = ex.HttpStatus;
            await Write(context, ex.HttpStatus, new
            {
                error = new ApiError(ex.Code, ex.Message, ex.Details, ex.HttpStatus)
            });
        }
        catch (Exception ex)
        {
            refusedCode = "INTERNAL_ERROR";
            refusedStatus = 500;
            AutomationModule.WriteDiagnostic("http-request-error", ex.ToString());
            await Write(context, 500, new
            {
                error = new ApiError("INTERNAL_ERROR", "The request failed inside the extension.", null, 500)
            });
        }
        finally
        {
            try { context.Response.Close(); } catch { }
            // The panel's "Connected clients" table: every request counts; a 401/403 is a separate "refused" row.
            EtchClients.Seen(remoteAddress, clientHeader, refusedStatus is 401 or 403, refusedCode);
            if ((refusedCode is not null && !AccessLogCore.IsExpectedProbe(context.Request.HttpMethod, refusedCode)) || logOnSuccess)
                AccessLog.RecordRequest(clientHeader, logAction ?? context.Request.HttpMethod + " " + routeForLog, logChange, logTargets,
                    refusedCode ?? "ok", refusedCode is null ? 200 : refusedStatus, System.Diagnostics.Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds,
                    remote: remoteAddress);
        }
    }

    /// <summary>
    /// Server identity proof on the unauthenticated /v1/health (F4): before a client sends its bearer token over plain
    /// http it sends a random nonce and checks mac = HMAC-SHA256(key = bearer token, "etch-server-proof-v1\n" + nonce
    /// + "\n" + instance id), lowercase hex (managed_bridge.server_proof_mac computes the same). Another program bound
    /// to the port cannot answer, so it never receives the token. The tag keeps this MAC apart from request signatures
    /// (those start with digits or "etch-route-v1"). Null without a well-formed nonce or while server.json is invalid;
    /// the token and the MAC are never logged.
    /// </summary>
    private object? ServerProof(string? nonce)
    {
        if (nonce is null || nonce.Length is < 32 or > 128 || nonce.Any(character => !Uri.IsHexDigit(character)))
            return null;
        string token;
        try { token = Config.BearerToken; }
        catch (ApiException) { return null; }
        if (string.IsNullOrEmpty(token))
            return null;
        var message = Encoding.UTF8.GetBytes("etch-server-proof-v1\n" + nonce + "\n" + ServerConfig.InstanceId);
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(token), message);
        return new { version = 1, mac = Convert.ToHexString(mac).ToLowerInvariant() };
    }

    private void Authenticate(HttpListenerRequest request)
    {
        const string prefix = "Bearer ";
        var authorization = request.Headers["Authorization"];
        if (authorization is null || !authorization.StartsWith(prefix, StringComparison.Ordinal))
            throw new ApiException(401, "UNAUTHORIZED", "A bearer token is required.");
        var supplied = Encoding.UTF8.GetBytes(authorization[prefix.Length..]);
        var expected = Encoding.UTF8.GetBytes(Config.BearerToken);
        if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected))
            throw new ApiException(401, "UNAUTHORIZED", "Bearer token is invalid.");
    }

    private void ValidateTransport(HttpListenerRequest request)
    {
        var remote = request.RemoteEndPoint?.Address ?? throw new ApiException(403, "REMOTE_ADDRESS_UNAVAILABLE", "The client address is unavailable.");
        // The last VALID config guards transport, so health/ready still answer while a broken server.json fails
        // every authenticated request closed (ServerConfig.Current).
        var config = ServerConfig.LastGood(_startup);
        if (!config.AllowsClient(remote))
            throw new ApiException(403, "CLIENT_ADDRESS_NOT_ALLOWED", remote.ToString());
        if (config.RequireHttpsForRemote && !IPAddress.IsLoopback(remote) && !request.IsSecureConnection)
            throw new ApiException(403, "HTTPS_REQUIRED", "Remote API access requires TLS.");
    }

    private void ValidateSignedRequest(HttpListenerRequest request, JobRequest job)
    {
        var config = Config;
        if (!config.RequireSignedRequests)
            return;
        var (unix, nonce, signature) = ClaimNonce(request, config);
        // Version 2 (etch-job-v2) covers every top-level field, self_test included; version 1 only without self_test.
        if (RequestSignatureCore.JobSignatureProblem(config.HmacSecret!, unix, nonce, job.Action, job.IdempotencyKey,
                job.Params.GetRawText(), job.SelfTest?.Raw, signature, out _) is not { } problem)
            return;
        _nonces.TryRemove(nonce, out _);
        throw new ApiException(401, problem.Code, problem.Message);
    }

    /// <summary>Route signature (etch-route-v1) for every authenticated POST outside the job form and for the raw
    /// artifact/snapshot reads. An upload's body is bound by its signed sha256 query value, which ReceiveArtifact
    /// verifies against the received bytes; any other body is read (bounded) and hashed here.</summary>
    private async Task ValidateRouteSignature(HttpListenerRequest request, string path, byte[]? body = null)
    {
        var config = Config;
        if (!config.RequireSignedRequests)
            return;
        string bodySha256;
        if (body is not null)
            bodySha256 = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        else if (request.HttpMethod == "POST" && path == "/v1/artifacts/content")
            bodySha256 = (request.QueryString["sha256"] ?? "").ToLowerInvariant();
        else
        {
            if (request.ContentLength64 > config.MaxRequestBytes)
                throw new ApiException(413, "REQUEST_TOO_LARGE", "Request body exceeds the configured limit.");
            using var limited = new LimitedReadStream(request.InputStream, config.MaxRequestBytes);
            bodySha256 = Convert.ToHexString(await SHA256.HashDataAsync(limited, _stopping.Token).ConfigureAwait(false)).ToLowerInvariant();
        }
        var (unix, nonce, signature) = ClaimNonce(request, config);
        VerifySignature(config, nonce, signature, RequestSignatureCore.RouteCanonical(unix, nonce, request.Headers["X-Etch-Instance"] ?? "",
            request.HttpMethod, path, RequestSignatureCore.RawQuery(request.RawUrl), bodySha256));
    }

    private (long Unix, string Nonce, string Signature) ClaimNonce(HttpListenerRequest request, ServerConfig config)
    {
        var timestamp = request.Headers["X-Etch-Timestamp"];
        var nonce = request.Headers["X-Etch-Nonce"];
        var signature = request.Headers["X-Etch-Signature"];
        if (RequestSignatureCore.HeaderProblem(timestamp, nonce, signature, out var unix) is { } problem)
            throw new ApiException(401, "REQUEST_SIGNATURE_REQUIRED", problem);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - unix) > config.ReplayWindowSeconds)
            throw new ApiException(401, "REQUEST_TIMESTAMP_OUTSIDE_WINDOW", "Request timestamp is outside the replay window.");
        foreach (var pair in _nonces)
            if (now - pair.Value > config.ReplayWindowSeconds)
                _nonces.TryRemove(pair.Key, out _);
        if (_nonces.Count > 4096)
            throw new ApiException(503, "REPLAY_CACHE_FULL", "Replay cache is at capacity.");
        if (!_nonces.TryAdd(nonce!, unix))
            throw new ApiException(409, "REQUEST_REPLAYED", "The request nonce was already used.");
        return (unix, nonce!, signature!);
    }

    private void VerifySignature(ServerConfig config, string nonce, string signature, string canonical)
    {
        if (RequestSignatureCore.SignatureMatches(config.HmacSecret!, canonical, signature))
            return;
        _nonces.TryRemove(nonce, out _);
        throw new ApiException(401, "REQUEST_SIGNATURE_INVALID", "Request signature is invalid.");
    }

    private static void ValidateOpaqueId(string value, string code)
    {
        if (value.Length != 32 || value.Any(character => !Uri.IsHexDigit(character)))
            throw new ApiException(400, code, "Identifier must be a 32-character hexadecimal value.");
    }

    private static int BoundedQueryInt(HttpListenerRequest request, string name, int fallback, int minimum, int maximum)
    {
        var raw = request.QueryString[name];
        if (raw is null)
            return fallback;
        if (!int.TryParse(raw, out var value) || value < minimum || value > maximum)
            throw new ApiException(400, "INVALID_QUERY_PARAMETER", $"{name} must be an integer from {minimum} through {maximum}.");
        return value;
    }

    private async Task<byte[]> ReadBoundedBody(HttpListenerRequest request)
    {
        if (request.ContentLength64 > Config.MaxRequestBytes)
            throw new ApiException(413, "REQUEST_TOO_LARGE", "Request body exceeds the configured limit.");
        using var limited = new LimitedReadStream(request.InputStream, Config.MaxRequestBytes);
        using var copy = new MemoryStream();
        await limited.CopyToAsync(copy, _stopping.Token).ConfigureAwait(false);
        return copy.ToArray();
    }

    private static JsonElement ParseBody(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body.Length == 0 ? "{}"u8.ToArray() : body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_REQUEST", "The request body must be a JSON object.");
            return document.RootElement.Clone();
        }
        catch (JsonException ex) { throw new ApiException(400, "INVALID_JSON", "Request body is not valid JSON.", new { ex.LineNumber, ex.BytePositionInLine }); }
    }

    private async Task<JobRequest> ReadRequest(HttpListenerRequest request)
    {
        if (request.ContentLength64 > Config.MaxRequestBytes)
            throw new ApiException(413, "REQUEST_TOO_LARGE", "Request body exceeds the configured limit.");
        using var limited = new LimitedReadStream(request.InputStream, Config.MaxRequestBytes);
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(limited, cancellationToken: _stopping.Token).ConfigureAwait(false);
        }
        catch (JsonException ex) { throw new ApiException(400, "INVALID_JSON", "Request body is not valid JSON.", new { ex.LineNumber, ex.BytePositionInLine }); }
        using (document)
        {
            var root = document.RootElement;
            // "self_test" ({"work_dir", "run"}): `etch upgrade check` marks its throwaway writes; the dispatcher lets such a
            // job past an unqualified family only when every target path is inside that work dir under the canary root.
            // The version-2 job signature covers its raw text (SelfTestMarker.Raw).
            JsonFields.Only(root, "job request", "action", "params", "self_test");
            if (!root.TryGetProperty("action", out var actionValue) || actionValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(actionValue.GetString()))
                throw new ApiException(400, "INVALID_REQUEST", "Action is required.");
            var action = actionValue.GetString()!;
            if (action.Length > 128)
                throw new ApiException(400, "ACTION_TOO_LONG", "Action must not exceed 128 characters.");
            JsonElement parameters;
            if (root.TryGetProperty("params", out var paramsValue))
            {
                if (paramsValue.ValueKind != JsonValueKind.Object)
                    throw new ApiException(400, "INVALID_REQUEST", "params must be an object.");
                parameters = paramsValue.Clone();
            }
            else
                parameters = JsonDocument.Parse("{}").RootElement.Clone();
            if (SelfTestCanaryCore.HasReserved(parameters))
                throw new ApiException(400, "RESERVED_PARAM", $"params.{SelfTestCanaryCore.ReservedParam} is set only by the plugin itself.");
            SelfTestMarker? selfTest = null;
            if (root.TryGetProperty("self_test", out var selfTestValue))
                selfTest = selfTestValue.ValueKind == JsonValueKind.Object ? SelfTestMarker.From(selfTestValue, parameters)
                    : throw new ApiException(400, "INVALID_REQUEST", "self_test must be an object.");
            return new JobRequest(action, parameters, null, selfTest);
        }
    }

    private static object PublicJob(ManagedJob job) => new
    {
        instance_id = ServerConfig.InstanceId,
        process_id = Environment.ProcessId,
        job.Id,
        job.Action,
        job.Params,
        job.IdempotencyKey,
        job.SourceJobId,
        job.RequestSha256,
        job.Status,
        job.CreatedUtc,
        job.StartedUtc,
        job.CompletedUtc,
        job.Result,
        job.ResultBytes,
        job.Error,
        job.Warnings,
        job.Messages,
        job.ResourceBudget,
        job.LifecyclePreflight,
        job.LifecycleReport,
        held_release = job.HeldRelease,
        job.CancellationRequested,
        job.TimingsMs,
        progress = ProgressView(job),
        coalesced_with = job.CoalescedWith,
        stream = StreamPath(job)
    };

    private static object CompactJob(ManagedJob job) => new
    {
        instance_id = ServerConfig.InstanceId,
        process_id = Environment.ProcessId,
        job.Id,
        job.Action,
        job.Status,
        job.StartedUtc,
        job.CompletedUtc,
        job.Result,
        job.ResultBytes,
        job.Error,
        job.Warnings,
        lifecycleReport = IsTerminal(job.Status) ? job.LifecycleReport : null,
        held_release = job.HeldRelease,   // DIRTYFIX6E: compact replies carry the ledger walk too
        job.CancellationRequested,
        job.TimingsMs,
        progress = ProgressView(job),
        coalesced_with = job.CoalescedWith,
        stream = StreamPath(job)
    };

    private static bool IsTerminal(string status) => status is "succeeded" or "failed" or "canceled" or "interrupted";

    /// <summary>Push offer: while a job is not finished its reply names the server-sent-events route.</summary>
    private static string? StreamPath(ManagedJob job) => IsTerminal(job.Status) ? null : $"/v1/jobs/{job.Id}/stream";

    /// <summary>
    /// GET /v1/jobs/{id}/stream: server-sent events for one job. "progress" (compact job) on every status or progress
    /// change, a comment heartbeat every 2 s, "done" (full job, or compact with ?compact=true) when it finishes and the
    /// stream ends. A stream lasts at most 10 minutes ("timeout" event; the client reconnects). A finished or archived
    /// job answers "done" at once. No timer polling: the handler waits on the job's change signal.
    /// </summary>
    private async Task StreamJob(HttpListenerContext context, string id, ManagedJob? job, bool compact)
    {
        var archived = job is null ? JobJournal.PublicJob(id) : null;   // 404 before any event is written
        var response = context.Response;
        response.StatusCode = 200;
        response.ContentType = "text/event-stream; charset=utf-8";
        response.SendChunked = true;
        var output = response.OutputStream;
        async Task Send(byte[] bytes)
        {
            await output.WriteAsync(bytes, _stopping.Token).ConfigureAwait(false);
            await output.FlushAsync(_stopping.Token).ConfigureAwait(false);
        }
        string Json(object value) => JsonSerializer.Serialize(value, JsonOptions.Default);
        try
        {
            await Send(SseFormat.Retry(1000)).ConfigureAwait(false);
            if (job is null)
            {
                await Send(SseFormat.Event("done", 0, Json(archived!))).ConfigureAwait(false);
                return;
            }
            var deadline = Environment.TickCount64 + 10 * 60_000;
            long sent = -1;
            while (true)
            {
                var version = job.Changes.Version;
                if (IsTerminal(job.Status))
                {
                    await Send(SseFormat.Event("done", job.Changes.Version, Json(compact ? CompactJob(job) : PublicJob(job)))).ConfigureAwait(false);
                    return;
                }
                if (version != sent)
                {
                    sent = version;
                    await Send(SseFormat.Event("progress", version, Json(CompactJob(job)))).ConfigureAwait(false);
                }
                if (Environment.TickCount64 >= deadline)
                {
                    await Send(SseFormat.Event("timeout", version, "{}")).ConfigureAwait(false);
                    return;
                }
                if (!await job.Changes.WaitAsync(sent, TimeSpan.FromSeconds(2), _stopping.Token).ConfigureAwait(false))
                    await Send(SseFormat.Heartbeat()).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    /// <summary>The job's progress object while it is queued or running; null once it has finished.</summary>
    private static System.Text.Json.Nodes.JsonObject? ProgressView(ManagedJob job)
    {
        try
        {
            var status = job.Status;
            return JobProgressApi.View(status, job.Progress?.Snapshot(),
                status == "queued" ? AutomationModule.JobDispatcher?.QueueAhead(job) : null);
        }
        catch (Exception) { return null; }   // progress must never break the job status route
    }

    private static void AddSecurityHeaders(HttpListenerResponse response)
    {
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["X-Etch-Instance"] = ServerConfig.InstanceId;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "DENY";
    }

    private static async Task Write(HttpListenerContext context, int status, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions.Default);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    /// <summary>Route template for the profiler's http.request span (ids replaced, no query).</summary>
    private static string RouteTemplate(string method, string path)
    {
        var parts = path.Split('/');
        for (var i = 0; i < parts.Length; i++)
            if (i > 0 && parts[i - 1] is "jobs" or "ipc-sessions" or "artifacts" && parts[i] is not ("content" or ""))
                parts[i] = "{id}";
        return method + " " + string.Join('/', parts);
    }

    private static async Task WriteBytes(HttpListenerContext context, int status, string mediaType, byte[] bytes)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = mediaType;
        context.Response.ContentLength64 = bytes.LongLength;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    private static async Task WriteArtifact(HttpListenerContext context, string path, string expectedSha256)
    {
        // Streamed from disk (never buffered); job result files under <work root>\_results\ get a higher bound, for
        // every work root the path guard accepts (a client's own host_work_root inside an allowed root included).
        using var profSpan = Prof.Span("artifact.download");
        var maximum = ArtifactDownloadLimitCore.MaximumFor(Path.GetFullPath(path), ServerConfig.Load().ResultFileRoots);
        var info = new FileInfo(path);
        if (info.Length > maximum)
            throw new ApiException(413, "ARTIFACT_TOO_LARGE", $"Artifact exceeds the {maximum / (1024 * 1024)} MiB download limit.", new
            {
                bytes = info.Length,
                maximum
            });
        await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(false)).ToLowerInvariant();
        if (!FileSha256.Matches(expectedSha256, actual))
            throw new ApiException(409, "ARTIFACT_HASH_MISMATCH", "Artifact hash changed before download.", new
            {
                expected = expectedSha256,
                actual
            });
        stream.Position = 0;
        context.Response.StatusCode = 200;
        context.Response.ContentType = MediaType(path);
        context.Response.ContentLength64 = stream.Length;
        context.Response.Headers["X-Etch-SHA256"] = actual;
        context.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{Path.GetFileName(path).Replace("\"", "")}\"";
        await stream.CopyToAsync(context.Response.OutputStream).ConfigureAwait(false);
    }

    internal const int ArtifactBatchMaxItems = 512;
    internal const long ArtifactBatchMaxBytes = 8L * 1024 * 1024;

    private static async Task CheckOverwrite(string path, string? expectedCurrentSha256, bool overwrite)
    {
        if (!File.Exists(path))
            return;
        if (!overwrite)
            throw new ApiException(409, "ARTIFACT_EXISTS", "Destination exists; set overwrite=true and bind expected_current_sha256.");
        if (string.IsNullOrWhiteSpace(expectedCurrentSha256) || expectedCurrentSha256.Length != 64 || expectedCurrentSha256.Any(value => !Uri.IsHexDigit(value)))
            throw new ApiException(400, "EXPECTED_CURRENT_HASH_REQUIRED", "Overwriting requires expected_current_sha256.");
        using var current = File.OpenRead(path);
        var currentHash = Convert.ToHexString(await SHA256.HashDataAsync(current).ConfigureAwait(false)).ToLowerInvariant();
        if (!FileSha256.Matches(expectedCurrentSha256, currentHash))
            throw new ApiException(409, "ARTIFACT_STATE_STALE", "Destination changed before upload.", new
            {
                expected = expectedCurrentSha256,
                actual = currentHash
            });
    }

    private static List<JsonElement> BatchItems(JsonElement body)
    {
        JsonFields.Only(body, "artifact batch", "items");
        if (!body.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "ARTIFACT_BATCH_ITEMS_REQUIRED", "items must be an array.");
        var list = items.EnumerateArray().ToList();
        if (list.Count is 0 or > ArtifactBatchMaxItems)
            throw new ApiException(413, "ARTIFACT_BATCH_TOO_LARGE", $"items must hold 1 to {ArtifactBatchMaxItems} entries.", new { count = list.Count, maximum = ArtifactBatchMaxItems });
        if (list.Any(item => item.ValueKind != JsonValueKind.Object))
            throw new ApiException(400, "ARTIFACT_BATCH_ITEM_INVALID", "Every item must be a JSON object.");
        return list;
    }

    private static string BatchText(JsonElement item, string name, string code) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text : throw new ApiException(400, code, $"{name} is required.");

    private static string BatchHash(JsonElement item, string name)
    {
        var value = BatchText(item, name, "ARTIFACT_HASH_REQUIRED");
        if (value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
            throw new ApiException(400, "ARTIFACT_HASH_INVALID", $"{name} must be 64 hexadecimal characters.");
        return value.ToLowerInvariant();
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>POST /v1/artifacts/batch/hashes {items:[{path}]}: the sha256 of each allowlisted file, null when absent.</summary>
    private async Task<object> BatchHashes(JsonElement body)
    {
        var result = new List<object>();
        foreach (var item in BatchItems(body))
        {
            var supplied = BatchText(item, "path", "ARTIFACT_PATH_REQUIRED");
            var artifact = Config.RequireAllowedPath(supplied);
            string? sha256 = null;
            if (File.Exists(artifact))
            {
                await using var stream = File.Open(artifact, FileMode.Open, FileAccess.Read, FileShare.Read);
                sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream).ConfigureAwait(false)).ToLowerInvariant();
            }
            result.Add(new { path = supplied, sha256 });
        }
        return new { items = result };
    }

    /// <summary>POST /v1/artifacts/batch/read {items:[{path, sha256}]}: every file hash-checked (409 on the first
    /// mismatch, 404 on the first missing file), returned base64; at most ArtifactBatchMaxBytes in total.</summary>
    private async Task<object> BatchRead(JsonElement body)
    {
        using var profSpan = Prof.Span("artifact.batch.read");
        var result = new List<object>();
        long total = 0;
        foreach (var item in BatchItems(body))
        {
            var supplied = BatchText(item, "path", "ARTIFACT_PATH_REQUIRED");
            var expected = BatchHash(item, "sha256");
            var artifact = Config.RequireAllowedPath(supplied);
            if (!File.Exists(artifact))
                throw new ApiException(404, "ARTIFACT_NOT_FOUND", artifact, new { path = supplied });
            total += new FileInfo(artifact).Length;
            if (total > ArtifactBatchMaxBytes)
                throw new ApiException(413, "ARTIFACT_BATCH_TOO_LARGE", "Batch exceeds the read byte limit; send fewer items.", new { maximum = ArtifactBatchMaxBytes });
            var bytes = await File.ReadAllBytesAsync(artifact).ConfigureAwait(false);
            var actual = Sha256Hex(bytes);
            if (actual != expected)
                throw new ApiException(409, "ARTIFACT_HASH_MISMATCH", "Artifact hash changed before download.", new { path = supplied, expected, actual });
            result.Add(new { path = supplied, sha256 = actual, content_base64 = Convert.ToBase64String(bytes) });
        }
        return new { items = result };
    }

    /// <summary>POST /v1/artifacts/batch/write {items:[{path, sha256, content_base64, overwrite?, expected_current_sha256?}]}:
    /// every item is checked first (declared sha256 = decoded bytes, overwrite/current-hash binding as the single route),
    /// then each file is written atomically (temp + move). Nothing is written when any check fails.</summary>
    private async Task<object> BatchWrite(JsonElement body)
    {
        using var profSpan = Prof.Span("artifact.batch.write");
        var staged = new List<(string Supplied, string Artifact, string Sha256, byte[] Bytes)>();
        foreach (var item in BatchItems(body))
        {
            var supplied = BatchText(item, "path", "ARTIFACT_PATH_REQUIRED");
            var expected = BatchHash(item, "sha256");
            var artifact = Config.RequireAllowedPath(supplied);
            byte[] bytes;
            try { bytes = Convert.FromBase64String(BatchText(item, "content_base64", "ARTIFACT_CONTENT_REQUIRED")); }
            catch (FormatException) { throw new ApiException(400, "ARTIFACT_CONTENT_INVALID", "content_base64 is not base64.", new { path = supplied }); }
            var actual = Sha256Hex(bytes);
            if (actual != expected)
                throw new ApiException(409, "ARTIFACT_UPLOAD_HASH_MISMATCH", "Uploaded artifact did not match its declared SHA-256.", new { path = supplied, expected, actual });
            var overwrite = item.TryGetProperty("overwrite", out var flag) && flag.ValueKind == JsonValueKind.True;
            var current = item.TryGetProperty("expected_current_sha256", out var currentValue) && currentValue.ValueKind == JsonValueKind.String ? currentValue.GetString() : null;
            await CheckOverwrite(artifact, current, overwrite).ConfigureAwait(false);
            staged.Add((supplied, artifact, expected, bytes));
        }
        var result = new List<object>();
        foreach (var (supplied, artifact, sha256, bytes) in staged)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(artifact)!);
            var temporary = artifact + "." + Guid.NewGuid().ToString("N") + ".upload";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes).ConfigureAwait(false);
                File.Move(temporary, artifact, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            SelfTestCanary.Ledger.Record(artifact, sha256, ServerConfig.InstanceId);
            result.Add(new { path = supplied, sha256, bytes = bytes.LongLength });
        }
        return new { status = "uploaded", items = result, atomic = "per_item" };
    }

    private static async Task ReceiveArtifact(HttpListenerContext context, string path, string expectedSha256, string? expectedCurrentSha256, bool overwrite)
    {
        using var profSpan = Prof.Span("artifact.upload");
        const long maximum = 256L * 1024 * 1024;
        if (context.Request.ContentLength64 < 0)
            throw new ApiException(411, "CONTENT_LENGTH_REQUIRED", "Artifact upload requires Content-Length.");
        if (context.Request.ContentLength64 > maximum)
            throw new ApiException(413, "ARTIFACT_TOO_LARGE", "Artifact exceeds the 256 MiB upload limit.", new
            {
                bytes = context.Request.ContentLength64,
                maximum
            });
        await CheckOverwrite(path, expectedCurrentSha256, overwrite).ConfigureAwait(false);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".upload";
        try
        {
            await using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await context.Request.InputStream.CopyToAsync(output).ConfigureAwait(false);
            await using (var verify = File.OpenRead(temporary))
            {
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(verify).ConfigureAwait(false)).ToLowerInvariant();
                if (!FileSha256.Matches(expectedSha256, actual))
                    throw new ApiException(409, "ARTIFACT_UPLOAD_HASH_MISMATCH", "Uploaded artifact did not match its declared SHA-256.", new
                    {
                        expected = expectedSha256,
                        actual
                    });
            }
            File.Move(temporary, path, overwrite);
            await Write(context, 201, new
            {
                status = "uploaded",
                path,
                sha256 = expectedSha256,
                bytes = new FileInfo(path).Length,
                atomic = true
            });
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string MediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".json" => "application/json",
        ".html" => "text/html; charset=utf-8",
        ".pdf" => "application/pdf",
        ".txt" or ".log" => "text/plain; charset=utf-8",
        _ => "application/octet-stream"
    };

    public void Dispose()
    {
        _stopping.Cancel();
        _listener.Close();
        _stopping.Dispose();
    }
}

internal static class OpenApiDocument
{
    internal static object Create() => new
    {
        openapi = "3.1.0",
        info = new
        {
            title = "etch in-process API for Altium Designer",
            version = typeof(OpenApiDocument).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"
        },
        paths = new Dictionary<string, object>
        {
            ["/v1/health"] = new { get = new { summary = "Process health" } },
            ["/v1/ready"] = new { get = new { summary = "UI dispatcher readiness" } },
            ["/v1/activity"] = new { get = new { summary = "Observe Altium and worker activity" } },
            ["/v1/dialog-policy/clear"] = new { post = new { summary = "Clear the dialog hard-stop latch once no blocking dialog is open (route-signed)" } },
            ["/v1/dialog-policy/dismiss"] = new { post = new { summary = "system.dialog.dismiss: run the plugin's shipped dismiss helper on the latched dialog (signed; no latch clear)" } },
            ["/v1/activity/wait"] = new { get = new { summary = "Wait for stable Altium idle state" } },
            ["/v1/artifacts/content"] = new { get = new { summary = "Download one allowlisted hash-bound artifact" }, post = new { summary = "Atomically upload one allowlisted hash-bound artifact" } },
            ["/v1/artifacts/batch/hashes"] = new { post = new { summary = "SHA-256 of up to 512 allowlisted files (null when absent) in one signed request" } },
            ["/v1/artifacts/batch/read"] = new { post = new { summary = "Download up to 512 hash-bound artifacts (8 MiB total, base64) in one signed request" } },
            ["/v1/artifacts/batch/write"] = new { post = new { summary = "Upload up to 512 hash-bound artifacts (base64, request size limit) in one signed request; all checked before any write" } },
            ["/v1/ui/snapshot.png"] = new { get = new { summary = "Capture the live Altium window or active dialog without UI-thread dispatch" } },
            ["/v1/capabilities"] = new { get = new { summary = "Typed action maturity" } },
            ["/v1/access-log"] = new { get = new { summary = "Read the access log (newest first; ?limit=1..1000&since=ISO time); read-only, nothing writes or clears it over HTTP" } },
            ["/v1/altium-compat"] = new { get = new { summary = "Per-action Altium API compatibility (surface probe) and per-family write qualification of the running Altium build" } },
            ["/v1/altium-compat/records"] = new { post = new { summary = "Append (or revoke own manual) qualification records for the running Altium build; maintainer records need the signed list (route-signed)" } },
            ["/v1/upgrade-check/cleanup"] = new { post = new { summary = "Delete one finished self-test work dir under C:\\Etch\\canaries (route-signed)" } },
            ["/v1/jobs"] = new { post = new { summary = "Submit a typed Altium job" } },
            ["/v1/jobs/{id}"] = new { get = new { summary = "Read job state; while queued or running it carries progress {label, done, total, rate, eta_s, elapsed_s, stalled, queue_ahead} (also with ?compact=true)" } },
            ["/v1/jobs/{id}/artifacts"] = new { get = new { summary = "List hash-bound artifacts attached to one job" } },
            ["/v1/jobs/{id}/artifacts/{artifactId}"] = new { get = new { summary = "Download one opaque job-bound artifact" } },
            ["/v1/jobs/{id}/cancel"] = new { post = new { summary = "Cancel a queued job" } },
            ["/v1/jobs/{id}/stream"] = new { get = new { summary = "Server-sent events for one job: progress on every change, heartbeat every 2 s, done with the finished job (?compact=true)" } },
            ["/v1/jobs/{id}/replay"] = new { post = new { summary = "Replay an immutable journaled request with a fresh idempotency key" } },
            ["/v1/recovery"] = new { get = new { summary = "Inspect startup job and stale document-lease recovery" } },
            ["/v1/events"] = new { get = new { summary = "Read ordered lifecycle events" } }
            ,
            ["/v1/ipc-sessions/{id}"] = new { get = new { summary = "Read IPC generation state without Altium main-thread dispatch" } }
            ,
            ["/v1/ipc-sessions/{id}/cancel"] = new { post = new { summary = "Request cancellation of an active IPC generation session" } },
            ["/v1/profile"] = new { get = new { summary = "Profiler status and aggregate table (?top=1..500&job=id,id); read-only" }, delete = new { summary = "Stop profiling and clear every event and aggregate (route-signed)" } },
            ["/v1/profile/start"] = new { post = new { summary = "Start profiling (off by default): {scope: \"all\" | [actions], max_events, include_details} (route-signed; never paused, never a design write)" } },
            ["/v1/profile/stop"] = new { post = new { summary = "Stop profiling; events and aggregates stay readable (route-signed)" } },
            ["/v1/profile/trace"] = new { get = new { summary = "Chrome trace-event JSON of the retained events (?job=id,id); opens in Perfetto or speedscope" } }
        },
        components = new
        {
            schemas = new Dictionary<string, object>
            {
                ["JobProgress"] = new
                {
                    type = new[] { "object", "null" },
                    description = "Present while the job is queued or running; null once it has finished. Updated at most ~4 times per second.",
                    properties = new Dictionary<string, object>
                    {
                        ["label"] = new { type = "string", description = "What the job is doing now (phase or item); \"queued (n ahead)\" while queued" },
                        ["done"] = new { type = new[] { "number", "null" }, description = "Items done; null for a step without a count" },
                        ["total"] = new { type = new[] { "number", "null" }, description = "Items in the step; null when unknown (indeterminate)" },
                        ["rate"] = new { type = new[] { "number", "null" }, description = "Smoothed items per second" },
                        ["eta_s"] = new { type = new[] { "number", "null" }, description = "Seconds left; null until >= 3 samples over >= 2 s, with an unknown total, or while stalled" },
                        ["elapsed_s"] = new { type = "number", description = "Seconds since the job started" },
                        ["stalled"] = new { type = "boolean", description = "The count has not moved for much longer than the rate predicts" },
                        ["queue_ahead"] = new { type = new[] { "integer", "null" }, description = "Queued jobs that run before this one (queued jobs only)" }
                    }
                }
            },
            securitySchemes = new Dictionary<string, object>
            {
                ["bearerAuth"] = new { type = "http", scheme = "bearer" }
            }
        },
        security = new[] { new Dictionary<string, string[]> { ["bearerAuth"] = [] } },
        actions = ReloadableWorkerHost.Capabilities()
    };
}

internal sealed class LimitedReadStream(Stream inner, long limit) : Stream
{
    private long _read;
    public override int Read(byte[] buffer, int offset, int count)
    {
        var value = inner.Read(buffer, offset, count);
        _read += value;
        Check();
        return value;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var value = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _read += value;
        Check();
        return value;
    }
    private void Check()
    {
        if (_read > limit)
            throw new ApiException(413, "REQUEST_TOO_LARGE", "Request body exceeds the configured limit.");
    }
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException(); set => throw new NotSupportedException();
    }
    public override void Flush() => inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
