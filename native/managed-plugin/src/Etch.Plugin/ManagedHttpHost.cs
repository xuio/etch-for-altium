using System.Net;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
                    dialog_policy = DialogPolicyMonitor.HealthSummary(),
                    lifecycle = DocumentLifecycle.HealthSummary(),
                    notifications = AltiumNotifications.Health(),
                    idle_recycle = IdleRecycle.Health(),
                    config = ServerConfig.HealthSummary(),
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
            if (RequestSignatureCore.Needed(Config.RequireSignedRequests, context.Request.HttpMethod, path) == RequestSignatureCore.Kind.Route)
                await ValidateRouteSignature(context.Request, path).ConfigureAwait(false);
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
                var job = _dispatcher.Enqueue(request);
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
            if (path.StartsWith("/v1/jobs/", StringComparison.Ordinal) && context.Request.HttpMethod == "GET")
            {
                var id = path["/v1/jobs/".Length..];
                ValidateOpaqueId(id, "JOB_ID_INVALID");
                var job = _dispatcher.Get(id);
                // Long poll: ?wait_ms=N (<= 25 s) answers as soon as the job is terminal instead of
                // the client sleeping between polls; the listener thread just waits asynchronously.
                if (job is not null && int.TryParse(context.Request.QueryString["wait_ms"], out var waitMs) && waitMs > 0)
                {
                    var until = Environment.TickCount64 + Math.Min(waitMs, 25_000);
                    while (job.Status is not ("succeeded" or "failed" or "canceled" or "interrupted") && Environment.TickCount64 < until)
                        await Task.Delay(20).ConfigureAwait(false);
                }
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
                ValidateSignedRequest(context.Request, request);
                var job = _dispatcher.Replay(id, request);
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
            await Write(context, ex.HttpStatus, new
            {
                error = new ApiError(ex.Code, ex.Message, ex.Details)
            });
        }
        catch (Exception ex)
        {
            AutomationModule.WriteDiagnostic("http-request-error", ex.ToString());
            await Write(context, 500, new
            {
                error = new ApiError("INTERNAL_ERROR", "The request failed inside the extension.")
            });
        }
        finally { try { context.Response.Close(); } catch { } }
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
        VerifySignature(config, nonce, signature, RequestSignatureCore.JobCanonical(unix, nonce, job.Action, job.IdempotencyKey, job.Params.GetRawText()));
    }

    /// <summary>Route signature (etch-route-v1) for every authenticated POST outside the job form and for the raw
    /// artifact/snapshot reads. An upload's body is bound by its signed sha256 query value, which ReceiveArtifact
    /// verifies against the received bytes; any other body is read (bounded) and hashed here.</summary>
    private async Task ValidateRouteSignature(HttpListenerRequest request, string path)
    {
        var config = Config;
        if (!config.RequireSignedRequests)
            return;
        string bodySha256;
        if (request.HttpMethod == "POST" && path == "/v1/artifacts/content")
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
            JsonFields.Only(root, "job request", "action", "params");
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
            return new JobRequest(action, parameters, null);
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
        job.CancellationRequested,
        job.TimingsMs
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
        job.CancellationRequested,
        job.TimingsMs
    };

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
        if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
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

    private static async Task ReceiveArtifact(HttpListenerContext context, string path, string expectedSha256, string? expectedCurrentSha256, bool overwrite)
    {
        const long maximum = 256L * 1024 * 1024;
        if (context.Request.ContentLength64 < 0)
            throw new ApiException(411, "CONTENT_LENGTH_REQUIRED", "Artifact upload requires Content-Length.");
        if (context.Request.ContentLength64 > maximum)
            throw new ApiException(413, "ARTIFACT_TOO_LARGE", "Artifact exceeds the 256 MiB upload limit.", new
            {
                bytes = context.Request.ContentLength64,
                maximum
            });
        if (File.Exists(path))
        {
            if (!overwrite)
                throw new ApiException(409, "ARTIFACT_EXISTS", "Destination exists; set overwrite=true and bind expected_current_sha256.");
            if (string.IsNullOrWhiteSpace(expectedCurrentSha256) || expectedCurrentSha256.Length != 64 || expectedCurrentSha256.Any(value => !Uri.IsHexDigit(value)))
                throw new ApiException(400, "EXPECTED_CURRENT_HASH_REQUIRED", "Overwriting requires expected_current_sha256.");
            using var current = File.OpenRead(path);
            var currentHash = Convert.ToHexString(await SHA256.HashDataAsync(current).ConfigureAwait(false)).ToLowerInvariant();
            if (!currentHash.Equals(expectedCurrentSha256, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(409, "ARTIFACT_STATE_STALE", "Destination changed before upload.", new
                {
                    expected = expectedCurrentSha256,
                    actual = currentHash
                });
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".upload";
        try
        {
            await using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await context.Request.InputStream.CopyToAsync(output).ConfigureAwait(false);
            await using (var verify = File.OpenRead(temporary))
            {
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(verify).ConfigureAwait(false)).ToLowerInvariant();
                if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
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
            ["/v1/ui/snapshot.png"] = new { get = new { summary = "Capture the live Altium window or active dialog without UI-thread dispatch" } },
            ["/v1/capabilities"] = new { get = new { summary = "Typed action maturity" } },
            ["/v1/jobs"] = new { post = new { summary = "Submit a typed Altium job" } },
            ["/v1/jobs/{id}"] = new { get = new { summary = "Read job state" } },
            ["/v1/jobs/{id}/artifacts"] = new { get = new { summary = "List hash-bound artifacts attached to one job" } },
            ["/v1/jobs/{id}/artifacts/{artifactId}"] = new { get = new { summary = "Download one opaque job-bound artifact" } },
            ["/v1/jobs/{id}/cancel"] = new { post = new { summary = "Cancel a queued job" } },
            ["/v1/jobs/{id}/replay"] = new { post = new { summary = "Replay an immutable journaled request with a fresh idempotency key" } },
            ["/v1/recovery"] = new { get = new { summary = "Inspect startup job and stale document-lease recovery" } },
            ["/v1/events"] = new { get = new { summary = "Read ordered lifecycle events" } }
            ,
            ["/v1/ipc-sessions/{id}"] = new { get = new { summary = "Read IPC generation state without Altium main-thread dispatch" } }
            ,
            ["/v1/ipc-sessions/{id}/cancel"] = new { post = new { summary = "Request cancellation of an active IPC generation session" } }
        },
        components = new
        {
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
