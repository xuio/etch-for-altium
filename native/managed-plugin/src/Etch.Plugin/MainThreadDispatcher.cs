using System.Collections.Concurrent;
using System.Text.Json;
using DXP;
using EDP;
using System.Diagnostics;
using Etch.ProviderData;

namespace Etch.Plugin;

internal sealed class MainThreadDispatcher
{
    private readonly IClient _client;
    private readonly ConcurrentQueue<ManagedJob> _queue = new();
    private readonly ConcurrentDictionary<string, ManagedJob> _jobs = new();
    private readonly ConcurrentDictionary<string, string> _idempotency = new();
    private readonly ConcurrentQueue<string> _jobOrder = new();
    private readonly ConcurrentQueue<EventRecord> _events = new();
    private readonly object _enqueueGate = new();
    private long _sequence;
    private long _retainedResultBytes;
    private int _running;
    private RunningActivity? _currentActivity;
    private UiActivitySample _uiSample = new(DateTimeOffset.MinValue, 0, [], null, null, 0, 0, false, null, null);
    private DateTimeOffset _lastUiHeartbeatUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastNativeSampleUtc = DateTimeOffset.MinValue;
    private readonly int _maxQueueDepth;
    private const int MaxRetainedJobs = 512;
    private const long MaxRetainedResultBytes = 64L * 1024 * 1024;
    private const long MaxSingleResultBytes = 16L * 1024 * 1024;

    internal bool IsReady
    {
        get
        {
            return Volatile.Read(ref _currentActivity) is null && _queue.IsEmpty && NativeDispatchReady && !DialogPolicyMonitor.HardStop;
        }
    }
    private bool NativeDispatchReady
    {
        get
        {
            var age = _lastUiHeartbeatUtc == DateTimeOffset.MinValue ? double.PositiveInfinity : (DateTimeOffset.UtcNow - _lastUiHeartbeatUtc).TotalMilliseconds;
            var sample = Volatile.Read(ref _uiSample);
            return age <= 1000 && sample.ProcessDepth == 0 && !sample.PopupVisible && !DialogPolicyMonitor.HardStop;
        }
    }

    internal MainThreadDispatcher(IClient client)
    {
        _client = client;
        _maxQueueDepth = ServerConfig.Load().MaxQueueDepth;
        JobJournal.Initialize();
        DocumentLifecycle.Attach(this);
        Publish("extension.loaded", null, new
        {
            process_id = Environment.ProcessId
        });
        Publish("recovery.completed", null, JobJournal.StartupRecovery);
    }

    internal ManagedJob Enqueue(JobRequest request)
    {
        if (DialogPolicyMonitor.HardStop)
            throw new ApiException(503, "DIALOG_OPERATOR_ATTENTION", "A blocking dialog requires operator attention before native jobs may be accepted.", DialogPolicyMonitor.HealthSummary());
        NativeProcessPolicy.RequireActionAllowed(request.Action);
        var capability = ReloadableWorkerHost.FindCapability(request.Action)
            ?? throw new ApiException(404, "UNKNOWN_ACTION", $"Unknown action: {request.Action}");
        // Multi-board writes go through the SystemDesigner serializer, so they are off by default
        // and stay off unless server.json turns them on.
        if (capability.Mutating && request.Action.StartsWith("multiboard.", StringComparison.Ordinal) && !ServerConfig.Load().MultiboardWritesEnabled)
            throw new ApiException(409, "MULTIBOARD_WRITES_DISABLED", "Multi-board write actions are off on this host (set multiboardWritesEnabled in server.json to turn them on).", new
            {
                action = request.Action
            });
        if (!capability.Maturity.StartsWith("available", StringComparison.Ordinal) &&
            !(capability.Maturity == "canary-required" && ServerConfig.Load().AllowsCanaryAction(request.Action)))
            throw new ApiException(409, "CAPABILITY_NOT_PROMOTED",
                $"{request.Action} is {capability.Maturity}; its native AD26 canary has not been promoted.", capability);
        lock (_enqueueGate)
        {
            if (_queue.Count >= _maxQueueDepth)
                throw new ApiException(429, "QUEUE_FULL", "The bounded Altium main-thread queue is full.");
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey) &&
                _idempotency.TryGetValue(request.IdempotencyKey, out var existingId) && _jobs.TryGetValue(existingId, out var existing))
            {
                if (!string.Equals(existing.Action, request.Action, StringComparison.Ordinal) || existing.Params.GetRawText() != request.Params.GetRawText())
                    throw new ApiException(409, "IDEMPOTENCY_KEY_REUSED", "The idempotency key is already bound to a different action or parameter payload.");
                return existing;
            }
            var job = new ManagedJob(request);
            _jobs[job.Id] = job;
            _jobOrder.Enqueue(job.Id);
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
                _idempotency[request.IdempotencyKey] = job.Id;
            _queue.Enqueue(job);
            JobJournal.Persist(job);
            TrimCompletedJobs();
            Publish("job.queued", job.Id, new
            {
                job.Action,
                resource_budget = job.ResourceBudget
            });
            return job;
        }
    }

    internal ManagedJob? Get(string id) => _jobs.TryGetValue(id, out var job) ? job : null;
    internal ManagedJob Cancel(string id)
    {
        var job = Get(id) ?? throw new ApiException(404, "JOB_NOT_FOUND", $"Job not found: {id}");
        if (job.Status == "queued")
        {
            job.CancellationRequested = true;
            job.Status = "canceled";
            job.CompletedUtc = DateTimeOffset.UtcNow;
            JobJournal.Persist(job);
            Publish("job.canceled", job.Id, new
            {
                job.Action
            });
            TrimCompletedJobs();
        }
        else if (job.Status == "running")
            throw new ApiException(409, "JOB_NOT_CANCELLABLE", "An Altium main-thread operation cannot be interrupted safely after it starts.");
        return job;
    }
    internal ManagedJob Replay(string sourceJobId, JobRequest request)
    {
        var capability = ReloadableWorkerHost.FindCapability(request.Action) ?? throw new ApiException(404, "UNKNOWN_ACTION", request.Action);
        if (capability.Mutating && string.IsNullOrWhiteSpace(request.IdempotencyKey))
            throw new ApiException(400, "IDEMPOTENCY_KEY_REQUIRED", "Mutating job replay requires a fresh Idempotency-Key.");
        lock (_enqueueGate)
        {
            if (_queue.Count >= _maxQueueDepth)
                throw new ApiException(429, "QUEUE_FULL", "The bounded Altium main-thread queue is full.");
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey) && _idempotency.TryGetValue(request.IdempotencyKey, out var existingId) && _jobs.TryGetValue(existingId, out var existing))
            {
                if (existing.SourceJobId == sourceJobId && existing.Action == request.Action && existing.Params.GetRawText() == request.Params.GetRawText())
                    return existing;
                throw new ApiException(409, "IDEMPOTENCY_KEY_REUSED", "The replay idempotency key is already bound to another request.");
            }
            var job = new ManagedJob(request, sourceJobId);
            _jobs[job.Id] = job;
            _jobOrder.Enqueue(job.Id);
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
                _idempotency[request.IdempotencyKey] = job.Id;
            _queue.Enqueue(job);
            JobJournal.Persist(job);
            Publish("job.replayed", job.Id, new
            {
                source_job_id = sourceJobId,
                job.Action,
                resource_budget = job.ResourceBudget
            });
            return job;
        }
    }
    internal EventRecord[] EventsAfter(long after) => _events.Where(item => item.Sequence > after).Take(256).ToArray();

    internal object DialogTaskContext()
    {
        var running = Volatile.Read(ref _currentActivity);
        return new
        {
            running_job = running,
            queued_jobs = _jobs.Values.Where(value => value.Status == "queued").Select(value => new { value.Id, value.Action }).OrderBy(value => value.Id, StringComparer.Ordinal).ToArray()
        };
    }
    internal string? DialogRunningAction => Volatile.Read(ref _currentActivity)?.Action;
    internal bool DialogIsIdle => Volatile.Read(ref _currentActivity) is null && _queue.IsEmpty;

    internal void PublishHealthEvent(string kind, object payload) => Publish(kind, null, payload);

    internal void EnterDialogHardStop(string code, string reason, string? receiptPath, string? dialogClass, string? dialogTitle)
    {
        Publish("health.dialog.operator_attention", null, new
        {
            code,
            reason,
            receipt_path = receiptPath,
            dialog_class = dialogClass,
            dialog_title = dialogTitle
        });
        foreach (var job in _jobs.Values.Where(value => value.Status == "queued"))
        {
            job.Error = new ApiError(code, reason, new
            {
                receipt_path = receiptPath,
                dialog_class = dialogClass,
                dialog_title = dialogTitle
            });
            job.CompletedUtc = DateTimeOffset.UtcNow;
            JobJournal.Persist(job, "failed");
            job.Status = "failed";
            Publish("job.failed", job.Id, new
            {
                job.Action,
                code,
                message = reason
            });
        }
    }

    internal void SampleUiState()
    {
        var now = _lastUiHeartbeatUtc = DateTimeOffset.UtcNow;
        if ((now - _lastNativeSampleUtc).TotalMilliseconds < 100)
            return;
        _lastNativeSampleUtc = now;
        try
        {
            var processControl = IClientHelper.GetProcessControl(_client);
            var processDepth = processControl?.GetProcessDepth() ?? 0;
            var gui = IClientHelper.GetGUIManager(_client);
            var status = new List<string>();
            double? progress = null;
            bool? marquee = null;
            if (gui is not null)
            {
                for (var index = 1; index <= 4; index++)
                {
                    var value = gui.StatusBar_GetState(index);
                    if (!string.IsNullOrWhiteSpace(value))
                        status.Add(value);
                }
                var manager = IGUIManagerHelper.StatusBarManager(gui);
                var percent = manager is null ? null : IStatusBarManagerHelper.PercentStack_Top(manager);
                if (percent is not null)
                {
                    var total = percent.GetTotalPercentCount();
                    progress = total > 0 ? Math.Clamp((double)percent.GetCurrentPercentCount() / total, 0, 1) : null;
                    marquee = percent.GetMarquee();
                }
            }
            var messageCount = 0;
            var maxErrorLevel = 0;
            var workspace = (IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace;
            var messages = workspace is null ? null : IWorkspaceHelper.DM_MessagesManager(workspace);
            if (messages is not null)
            {
                messageCount = messages.MessagesCount();
                maxErrorLevel = (int)IDXPMessagesManagerHelper.GetMaxErrorLevel(messages);
            }
            var main = IClientHelper.GetRealMainWindowHandle(_client);
            var popup = main == UIntPtr.Zero ? UIntPtr.Zero : NativeWindowProbe.GetLastActivePopup(main);
            var popupTitle = popup == UIntPtr.Zero ? string.Empty : NativeWindowProbe.Title(popup);
            var popupClass = popup == UIntPtr.Zero ? string.Empty : NativeWindowProbe.ClassName(popup);
            var popupVisible = popup != UIntPtr.Zero && popup != main && NativeWindowProbe.IsWindowVisible(popup) &&
                !string.IsNullOrWhiteSpace(popupTitle) && !popupClass.Equals("TClientBarControl", StringComparison.Ordinal);
            _uiSample = new(now, processDepth, status.Distinct().ToArray(), progress, marquee, messageCount, maxErrorLevel,
                popupVisible, popupVisible ? popupTitle : null, popupVisible ? popupClass : null);
        }
        catch (Exception ex) { _uiSample = _uiSample with { SampledUtc = now, SampleError = ex.Message }; }
    }

    internal object ActivitySnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        var age = _lastUiHeartbeatUtc == DateTimeOffset.MinValue ? double.PositiveInfinity : Math.Max(0, (now - _lastUiHeartbeatUtc).TotalMilliseconds);
        var running = Volatile.Read(ref _currentActivity);
        var sample = Volatile.Read(ref _uiSample);
        var busy = running is not null || _queue.Count > 0 || age > 1000 || sample.ProcessDepth > 0 || sample.PopupVisible;
        var nativeSampleAge = sample.SampledUtc == DateTimeOffset.MinValue ? double.PositiveInfinity : Math.Max(0, (now - sample.SampledUtc).TotalMilliseconds);
        return new
        {
            status = busy ? "busy" : "idle",
            ready = !busy,
            observed_utc = now,
            queue_depth = _queue.Count,
            running_job = running,
            operation = running is null ? null : new
            {
                state = age <= 1000 ? "active-native-responsive" : "active-native-call",
                elapsed_ms = Math.Round((now - running.StartedUtc).TotalMilliseconds, 3),
                native_sample_stale = nativeSampleAge > 1000,
                native_sample_age_ms = double.IsPositiveInfinity(nativeSampleAge) ? (double?)null : Math.Round(nativeSampleAge, 3),
                restart_safe = false
            },
            ui_thread = new
            {
                last_heartbeat_utc = _lastUiHeartbeatUtc,
                heartbeat_age_ms = double.IsPositiveInfinity(age) ? (double?)null : Math.Round(age, 3),
                responsive = age <= 1000
            },
            native = sample
        };
    }

    internal void DrainOne()
    {
        // A queued job may be accepted while Altium is loading or showing a
        // modal, but it must never enter an SDK action until the native status
        // sampler proves a responsive, depth-zero, popup-free UI state.
        if (AutomationModule.HasExclusiveOperation || ReloadableWorkerHost.HasExclusiveOperation || !NativeDispatchReady)
            return;
        if (Interlocked.Exchange(ref _running, 1) != 0)
            return;
        try
        {
            if (!_queue.TryDequeue(out var job))
                return;
            if (job.CancellationRequested || job.Status != "queued")
                return;
            job.Status = "running";
            job.StartedUtc = DateTimeOffset.UtcNow;
            JobJournal.Persist(job);
            Volatile.Write(ref _currentActivity, new RunningActivity(job.Id, job.Action, job.StartedUtc.Value));
            job.TimingsMs["queue_wait"] = Math.Round((job.StartedUtc.Value - job.CreatedUtc).TotalMilliseconds, 3);
            Publish("job.started", job.Id, new
            {
                job.Action
            });
            var elapsed = Stopwatch.StartNew();
            var outcome = "succeeded";
            object? nativeResult = null;      // the action's own result (lifecycle reads its resource_actuals)
            var stage = Stopwatch.StartNew();
            var messagesBefore = AltiumMessageCapture.Capture();
            job.TimingsMs["messages_before"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
            stage.Restart();
            Mutex? writerMutex = null;
            var writerAcquired = false;
            ActionCapability? capability = null;
            IDisposable? selfWriteLease = null;
            DocumentLifecycleSession? lifecycle = null;
            try
            {
                capability = ReloadableWorkerHost.FindCapability(job.Action)!;
                if (UpgradeGateState.Warning() is { } gateWarning)
                    job.Warnings = [gateWarning];
                if (capability.Mutating)
                    UpgradeGateState.RequireCurrent(job.Action);
                job.DocumentLease = DocumentLease.Acquire(job, capability.Mutating);
                lifecycle = DocumentLifecycleSession.Begin(job, _client);
                job.TimingsMs["dispatch_preflight"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
                stage.Restart();
                if (capability.Mutating)
                {
                    writerMutex = new Mutex(false, "Local\\Etch.NativeWriter." + ServerConfig.InstanceId);
                    try
                    {
                        writerAcquired = writerMutex.WaitOne(0);
                    }
                    catch (AbandonedMutexException) { writerAcquired = true; }
                    if (!writerAcquired)
                        throw new ApiException(409, "NATIVE_WRITER_BUSY", "Another worker owns this instance's native mutation lease.");
                    selfWriteLease = EtchSelfWriteGuard.BeginSelfSave();
                }
                var result = job.Action switch
                {
                    "system.worker.status" => ReloadableWorkerHost.Status(job.Params),
                    "system.worker.reload" => ReloadableWorkerHost.Reload(job.Params),
                    "sync.mutation_guard.probe" => DocumentSyncActions.ProbeMutationGuard(job.Params),
                    _ => ReloadableWorkerHost.Execute(job.Action, job.Params)
                };
                job.TimingsMs["native_action"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
                stage.Restart();
                nativeResult = result;
                var serialized = JsonSerializer.SerializeToUtf8Bytes(result);
                var resultBytes = serialized.LongLength;
                if (resultBytes > MaxSingleResultBytes)
                {
                    // Over the in-memory job limit: the action already ran (a converge has committed its write), so it
                    // must not be reported as failed. The result goes to a job result file under <work root>\_results\
                    // and the reply names it; the client downloads it with its sha256.
                    result = InspectionArtifacts.SpillJobResult(job.Id, serialized);
                    resultBytes = JsonSerializer.SerializeToUtf8Bytes(result).LongLength;
                }
                job.Result = result;
                job.ResultBytes = resultBytes;
                Interlocked.Add(ref _retainedResultBytes, resultBytes);
            }
            catch (Exception ex)
            {
                outcome = "failed";
                job.Error = ex is ApiException api
                    ? new ApiError(api.Code, api.Message, api.Details)
                    : new ApiError("ALTIUM_OPERATION_FAILED", ex.Message);
                JobErrorLog.Write(job.Id, "error", ex.ToString());
            }
            finally
            {
                try
                {
                    try
                    {
                        lifecycle?.Finish(nativeResult, outcome);
                    }
                    catch (Exception lifecycleError)
                    {
                        JobErrorLog.Write(job.Id, "lifecycle-error", lifecycleError.ToString());
                        if (outcome == "succeeded")
                        {
                            outcome = "failed";
                            job.Error = lifecycleError is ApiException lifecycleApi ? new ApiError(lifecycleApi.Code, lifecycleApi.Message, lifecycleApi.Details) : new ApiError("DOCUMENT_LIFECYCLE_FAILED", lifecycleError.Message);
                        }
                    }
                    job.TimingsMs["lifecycle_finish"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
                    stage.Restart();
                    job.Messages = AltiumMessageCapture.Diff(messagesBefore, AltiumMessageCapture.Capture(), job.Id);
                    job.TimingsMs["messages_after_and_diff"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
                    stage.Restart();
                    if (outcome == "succeeded" && FailsOnNativeMessageErrors(job.Action) && job.Messages.Delta.NewErrorCount > 0)
                    {
                        outcome = "failed";
                        job.Error = new ApiError("NATIVE_MESSAGES_ERROR", "Altium reported one or more new native errors while the action was running.", new
                        {
                            action = job.Action,
                            new_error_count = job.Messages.Delta.NewErrorCount,
                            message_artifact = job.Messages.Artifact?.Path,
                            result_preserved = true
                        });
                    }
                    if (capability?.Mutating == true && outcome == "succeeded")
                        EtchLibrarySync.NoteManagedWrites(job.Params);
                }
                finally { DocumentLifecycleSession.End(lifecycle); selfWriteLease?.Dispose(); ForegroundLease.Release(); }
                job.DocumentLease?.Dispose();
                job.DocumentLease = null;
                if (writerAcquired)
                    try
                    {
                        writerMutex!.ReleaseMutex();
                    }
                    catch { }
                writerMutex?.Dispose();
                elapsed.Stop();
                job.TimingsMs["main_thread_total"] = Math.Round(elapsed.Elapsed.TotalMilliseconds, 3);
                job.TimingsMs["action_total"] = job.TimingsMs["main_thread_total"];
                job.CompletedUtc = DateTimeOffset.UtcNow;
                // Commit the terminal journal before publishing the terminal
                // in-memory state. An immediate replay must never observe a
                // succeeded job whose durable receipt still says running.
                JobJournal.Persist(job, outcome);
                job.Status = outcome;
                if (outcome == "succeeded")
                    Publish("job.succeeded", job.Id, new
                    {
                        job.Action,
                        messages_require_attention = job.Messages.Delta.RequiresAttention,
                        new_message_errors = job.Messages.Delta.NewErrorCount
                    });
                else
                    Publish("job.failed", job.Id, new
                    {
                        job.Action,
                        job.Error!.Code,
                        job.Error.Message
                    });
                TrimCompletedJobs();
                Volatile.Write(ref _currentActivity, null);
            }
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private static bool FailsOnNativeMessageErrors(string action) => action is "outjob.run" or "release.run" or "library.package.compile";

    private void TrimCompletedJobs()
    {
        while ((_jobs.Count > MaxRetainedJobs || Interlocked.Read(ref _retainedResultBytes) > MaxRetainedResultBytes) && _jobOrder.TryPeek(out var id))
        {
            if (!_jobs.TryGetValue(id, out var job))
            {
                _jobOrder.TryDequeue(out _);
                continue;
            }
            if (job.CompletedUtc is null)
                return;
            _jobOrder.TryDequeue(out _);
            _jobs.TryRemove(id, out _);
            Interlocked.Add(ref _retainedResultBytes, -job.ResultBytes);
            if (!string.IsNullOrWhiteSpace(job.IdempotencyKey) && _idempotency.TryGetValue(job.IdempotencyKey, out var mapped) && mapped == id)
                _idempotency.TryRemove(job.IdempotencyKey, out _);
        }
    }

    private void Publish(string kind, string? jobId, object payload)
    {
        _events.Enqueue(new EventRecord(Interlocked.Increment(ref _sequence), DateTimeOffset.UtcNow, kind, jobId, payload));
        while (_events.Count > 2048)
            _events.TryDequeue(out _);
    }
}

internal sealed class ApiException(int httpStatus, string code, string message, object? details = null) : Exception(message)
{
    internal int HttpStatus { get; } = httpStatus;
    internal string Code { get; } = code;
    internal object? Details { get; } = details;
}
