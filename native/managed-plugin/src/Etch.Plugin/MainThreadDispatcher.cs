using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    // Pipelining: a finished job's result serialization (and spill file), terminal journal, events and access-log row
    // run on this ordered lane while the UI thread already starts the next job. Bounded: the UI thread waits when 4
    // completions are pending (back-pressure).
    private readonly OrderedWorkPipeline _completions = new(maxItems: 4);
    // Coalescing: queued read leaders by key; a write enqueue bumps the epoch so no read joins across it.
    private readonly Dictionary<string, ManagedJob> _coalesceLeaders = new(StringComparer.Ordinal);
    private long _documentEpoch;
    private const int MaxFollowersPerLeader = 64;
    private const int MaxRetainedJobs = 512;
    private const long MaxRetainedResultBytes = 64L * 1024 * 1024;
    private const long MaxSingleResultBytes = 16L * 1024 * 1024;

    internal bool IsReady
    {
        get
        {
            return Volatile.Read(ref _currentActivity) is null && _queue.IsEmpty && _completions.Pending == 0 && NativeDispatchReady && !DialogPolicyMonitor.HardStop;
        }
    }
    private bool NativeDispatchReady
    {
        get
        {
            var age = _lastUiHeartbeatUtc == DateTimeOffset.MinValue ? double.PositiveInfinity : (DateTimeOffset.UtcNow - _lastUiHeartbeatUtc).TotalMilliseconds;
            var sample = Volatile.Read(ref _uiSample);
            return age <= 1000 && sample.ProcessDepth == 0 && !sample.PopupVisible && !DialogPolicyMonitor.HardStop && AltiumStarted;
        }
    }

    // AltiumStartupCore: the listener opens while Altium still shows its start-up window. A job that ran then blocked
    // Altium's start on the UI thread (its document never got a visible editor: EDITOR_CANVAS_NOT_FOUND). Queued jobs wait
    // here, without holding the UI thread, until the main window is up (at most MainWindowTimeoutMs after the plugin loads).
    private readonly long _createdTicks = Environment.TickCount64;
    private volatile bool _altiumStarted;
    private bool AltiumStarted => _altiumStarted;
    private void SampleAltiumStarted()
    {
        if (_altiumStarted)
            return;
        bool ready;
        try { ready = AltiumStartupCore.MainWindowReady(NativeWindowProbe.VisibleTopWindows()); }
        catch (Exception) { ready = true; }                       // never let the probe itself block dispatch
        if (ready || Environment.TickCount64 - _createdTicks >= AltiumStartupCore.MainWindowTimeoutMs)
            _altiumStarted = true;
    }

    internal MainThreadDispatcher(IClient client)
    {
        _client = client;
        _maxQueueDepth = ServerConfig.Load().MaxQueueDepth;
        JobJournal.Initialize();
        DocumentLifecycle.Attach(this);
        DocumentHandoff.Queue = QueuedDocumentJobs;
        Publish("extension.loaded", null, new
        {
            process_id = Environment.ProcessId
        });
        Publish("recovery.completed", null, JobJournal.StartupRecovery);
    }

    internal ManagedJob Enqueue(JobRequest request, string? clientHeader = null, string? remoteAddress = null)
    {
        var capability = AdmitAction(request);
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
            var job = new ManagedJob(request) { ClientHeader = clientHeader, RemoteAddress = remoteAddress };
            if (capability.Mutating || request.SelfTest is not null)
                Interlocked.Increment(ref _documentEpoch);   // no read queued before this write may answer one after it
            var coalesceKey = JobCoalesceCore.Key(request.Action, request.Params, capability.Mutating, request.SelfTest is not null, clientHeader, Interlocked.Read(ref _documentEpoch));
            ManagedJob? leader = null;
            if (coalesceKey is not null && _coalesceLeaders.TryGetValue(coalesceKey, out var candidate) && candidate.Status == "queued" && !candidate.CancellationRequested)
                lock (candidate.Followers)
                    if (candidate.Followers.Count < MaxFollowersPerLeader)
                    {
                        var action = request.Action;   // a catalogue action name (no design data)
                        using var joinSpan = Prof.Span("dispatch.coalesce_join", action);
                        Prof.Count("dispatch.coalesced");
                        leader = candidate;
                        job.CoalescedWith = leader.Id;
                        leader.Followers.Add(job);
                    }
            _jobs[job.Id] = job;
            _jobOrder.Enqueue(job.Id);
            if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
                _idempotency[request.IdempotencyKey] = job.Id;
            if (leader is null)
            {
                if (coalesceKey is not null)
                {
                    job.CoalesceKey = coalesceKey;
                    _coalesceLeaders[coalesceKey] = job;
                }
                _queue.Enqueue(job);
            }
            JobJournal.Persist(job);
            TrimCompletedJobs();
            Publish("job.queued", job.Id, new
            {
                job.Action,
                resource_budget = job.ResourceBudget,
                coalesced_with = job.CoalescedWith
            });
            return job;
        }
    }

    /// <summary>State generation for coalescing: an Altium document notification (modified, saved, opened, closed)
    /// ends every open coalescing window, so no read joins across a document change.</summary>
    internal void NoteDocumentChange() => Interlocked.Increment(ref _documentEpoch);

    internal ManagedJob? Get(string id) => _jobs.TryGetValue(id, out var job) ? job : null;
    internal ManagedJob Cancel(string id)
    {
        var job = Get(id) ?? throw new ApiException(404, "JOB_NOT_FOUND", $"Job not found: {id}");
        if (job.Status == "queued")
        {
            lock (_enqueueGate)
            {
                job.CancellationRequested = true;
                job.Status = "canceled";
                job.CompletedUtc = DateTimeOffset.UtcNow;
                ReleaseLeadership(job, promote: true);
            }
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
    /// <summary>A leader leaves the coalescing map when it starts or is canceled. On cancel its first live follower
    /// takes its place in the queue (at the end) with the other followers attached. Call under _enqueueGate.</summary>
    private void ReleaseLeadership(ManagedJob job, bool promote)
    {
        if (job.CoalesceKey is { } key && _coalesceLeaders.TryGetValue(key, out var mapped) && ReferenceEquals(mapped, job))
            _coalesceLeaders.Remove(key);
        if (!promote)
            return;
        ManagedJob[] live;
        lock (job.Followers)
        {
            live = job.Followers.Where(item => item.Status == "queued" && !item.CancellationRequested).ToArray();
            job.Followers.Clear();
        }
        if (live.Length == 0)
            return;
        var heir = live[0];
        heir.CoalescedWith = null;
        lock (heir.Followers)
            foreach (var follower in live.Skip(1))
            {
                follower.CoalescedWith = heir.Id;
                heir.Followers.Add(follower);
            }
        if (job.CoalesceKey is { } heirKey)
        {
            heir.CoalesceKey = heirKey;
            _coalesceLeaders[heirKey] = heir;
        }
        _queue.Enqueue(heir);
    }

    /// <summary>Every admission check a new job passes, for Enqueue AND Replay (one method, so the routes cannot drift):
    /// dialog hard stop, native process policy, known action, etch pause, then the pure JobAdmission rules
    /// (multi-board writes switch, owner-approved actions, maturity / canary allowlist).</summary>
    private static ActionCapability AdmitAction(JobRequest request)
    {
        if (DialogPolicyMonitor.HardStop)
            throw new ApiException(503, "DIALOG_OPERATOR_ATTENTION", "A blocking dialog requires operator attention before native jobs may be accepted.", DialogPolicyMonitor.HealthSummary());
        NativeProcessPolicy.RequireActionAllowed(request.Action);
        var capability = ReloadableWorkerHost.FindCapability(request.Action)
            ?? throw new ApiException(404, "UNKNOWN_ACTION", $"Unknown action: {request.Action}");
        // The user paused changes in the etch panel: refuse writes and self-test jobs (reads still run).
        EtchPause.RequireJobAllowed(request.Action, capability.Mutating, request.SelfTest is not null);
        var config = ServerConfig.Load();
        if (JobAdmission.Check(request.Action, capability.Mutating, capability.Maturity, config.MultiboardWritesEnabled,
                config.CanaryActionAllowlist, config.OwnerApprovedActions) is { } refusal)
            throw new ApiException(refusal.Status, refusal.Code, refusal.Message, refusal.Code switch
            {
                "CAPABILITY_NOT_PROMOTED" => capability,
                "OWNER_APPROVAL_REQUIRED" => new { action = request.Action, host_key = OwnerApprovedActions.HostKey },
                _ => new { action = request.Action }
            });
        return capability;
    }

    internal ManagedJob Replay(string sourceJobId, JobRequest request, string? clientHeader = null, string? remoteAddress = null)
    {
        var capability = AdmitAction(request);   // a replay passes every admission check a new job does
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
            var job = new ManagedJob(request, sourceJobId) { ClientHeader = clientHeader, RemoteAddress = remoteAddress };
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

    internal void SampleUiState(bool force = false)
    {
        var now = _lastUiHeartbeatUtc = DateTimeOffset.UtcNow;
        if (!force && (now - _lastNativeSampleUtc).TotalMilliseconds < 100)
            return;
        _lastNativeSampleUtc = now;
        SampleAltiumStarted();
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
                popupVisible, popupVisible ? DialogPrivacy.PublicText(popupTitle) : null, popupVisible ? popupClass : null);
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

    /// <summary>One UI-thread visit: runs the next queued job, then more queued reads while the visit is inside its
    /// time budget (DrainBudget: about 50 ms, at most 16 jobs). A write always runs alone; a long job ends the visit.
    /// Before every further job the native UI state is sampled again (no popup, depth zero, no hard stop).</summary>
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
            var visit = Stopwatch.StartNew();
            var ran = 0;
            var lastWasRead = false;
            Prof.Scope visitSpan = default;   // "dispatch.visit": one UI-thread visit (its jobs nest inside)
            try
            {
            while (true)
            {
                if (ran > 0)
                {
                    if (!_queue.TryPeek(out var next))
                        break;
                    if (!DrainBudget.Continue(ran, visit.Elapsed, lastWasRead, IsRead(next), DrainBudget.Default))
                        break;
                    SampleUiState(force: true);
                    if (AutomationModule.HasExclusiveOperation || ReloadableWorkerHost.HasExclusiveOperation || !NativeDispatchReady)
                        break;
                }
                if (!_queue.TryDequeue(out var job))
                    break;
                if (job.CancellationRequested || job.Status != "queued")
                    continue;
                lastWasRead = IsRead(job);
                if (ran == 0)
                    visitSpan = Prof.Span("dispatch.visit");
                RunJob(job, ran);
                ran++;
            }
            }
            finally
            {
                if (ran > 0)
                    Prof.Count("dispatch.visit_jobs", ran);
                visitSpan.Dispose();
            }
            // A document kept open for a queued job is closed once no queued job names it (cancelled, refused or done).
            try { DocumentHandoff.Sweep(_client); }
            catch (Exception error) { JobErrorLog.Write("handoff-sweep", "lifecycle-error", error.ToString()); }
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    /// <summary>The queued jobs in queue order, as the document hand-off rule sees them (DocumentHandoffCore).</summary>
    private IReadOnlyList<QueuedDocumentJob> QueuedDocumentJobs() => _queue.ToArray()
        .Where(job => job.Status == "queued" && !job.CancellationRequested)
        .Select(job => new QueuedDocumentJob(job.Action, job.SelfTest is not null || ReloadableWorkerHost.FindCapability(job.Action)?.Mutating != false,
            DocumentHandoff.Drc(job.Params), DocumentHandoff.Paths(job.Params, job.Action)))
        .ToArray();

    /// <summary>Batchable: a read that is not judged by its native Messages errors (those keep a visit of their own).</summary>
    private static bool IsRead(ManagedJob job) => job.SelfTest is null && !FailsOnNativeMessageErrors(job.Action) && ReloadableWorkerHost.FindCapability(job.Action)?.Mutating == false;

    private void RunJob(ManagedJob job, int batchIndex)
    {
        {
            lock (_enqueueGate)
                ReleaseLeadership(job, promote: false);   // followers that arrive from now on start a new run
            job.Status = "running";
            job.StartedUtc = DateTimeOffset.UtcNow;
            JobJournal.Persist(job);
            ManagedJob[] followers;
            lock (job.Followers)
                followers = job.Followers.ToArray();
            Volatile.Write(ref _currentActivity, new RunningActivity(job.Id, job.Action, job.StartedUtc.Value));
            // Progress: the action reports through JobProgress (host and worker copies); the panel repaints on publish.
            job.Progress = new JobProgressTracker
            {
                Trail = JobActivityLog.Start(job.Id),   // logs\jobs\job-<id>-activity.jsonl: every step, survives restarts
                Published = () =>
                {
                    job.Changes.Bump();
                    foreach (var follower in followers)
                        follower.Changes.Bump();
                    JobProgressPublished?.Invoke();
                }
            };
            JobProgress.Attach(job.Progress.Sink);
            JobJournal.AttachRollback(job.Id);
            job.TimingsMs["queue_wait"] = Math.Round((job.StartedUtc.Value - job.CreatedUtc).TotalMilliseconds, 3);
            if (batchIndex > 0)
                job.TimingsMs["batch_index"] = batchIndex;
            foreach (var follower in followers.Where(item => item.Status == "queued" && !item.CancellationRequested))
            {
                follower.StartedUtc = job.StartedUtc;
                follower.Progress = job.Progress;
                follower.Status = "running";
                JobJournal.Persist(follower);
            }
            // Profiler (off by default): the job span with one child per dispatcher stage; action spans nest in "job.action".
            using var profJob = Profiler.BeginJob(job.Id, job.Action, job.TimingsMs["queue_wait"]);
            profJob?.Stage("messages_before");
            Publish("job.started", job.Id, new
            {
                job.Action
            });
            var elapsed = Stopwatch.StartNew();
            var outcome = "succeeded";
            string? validationRun = null;
            object? nativeResult = null;      // the action's own result (lifecycle reads its resource_actuals)
            var stage = Stopwatch.StartNew();
            // Host-only actions never call into Altium: no Messages read. Messages-judged actions read the whole panel;
            // every other job reads it incrementally (the same snapshot a full read gives, see MessageCaptureCore).
            var hostOnlyMessages = MessageCaptureCore.IsHostOnly(job.Action);
            var fullMessages = FailsOnNativeMessageErrors(job.Action);
            var messagesBefore = hostOnlyMessages ? null : AltiumMessageCapture.CaptureForJob(fullMessages);
            job.TimingsMs["messages_before"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
            stage.Restart();
            profJob?.Stage("preflight");
            Mutex? writerMutex = null;
            var writerAcquired = false;
            ActionCapability? capability = null;
            IDisposable? selfWriteLease = null;
            DocumentLifecycleSession? lifecycle = null;
            // Set once the action's own call returned: a later failure (lifecycle, Messages) is a post-job failure and,
            // for a writing action, keeps the action's result (PostJobOutcomeCore: committed_unverified, never success).
            var actionReturned = false;
            Etch.ProviderData.PostJobOutcomeCore.FileAtStart[] filesAtStart = [];
            try
            {
                capability = ReloadableWorkerHost.FindCapability(job.Action)!;
                // Paused after this job was queued: refuse it before any lease (a job already running finishes).
                EtchPause.RequireJobAllowed(job.Action, capability.Mutating, job.SelfTest is not null);
                // Per-feature Altium compatibility before any lease: the action's API must exist on this Altium
                // (reads and writes); a write needs a qualified family (record) or a self-test job inside its work dir.
                AltiumCompat.Preflight(job.Action, capability, job.SelfTest);
                if (AltiumCompat.Warning(capability) is { } compatWarning)
                    job.Warnings = [compatWarning];
                if (capability.Mutating)
                    UpgradeGateState.RequireCurrent(job.Action);
                job.DocumentLease = DocumentLease.Acquire(job, capability.Mutating);
                if (capability.Mutating)
                    filesAtStart = PostJobEvidence.Snapshot(job.Params, job.Action);
                lifecycle = DocumentLifecycleSession.Begin(job, _client);
                job.TimingsMs["dispatch_preflight"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
                stage.Restart();
                profJob?.Stage("writer_lease");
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
                profJob?.Stage("action");
                // A self-test job inside the self-test root is the live validation run of self-discovered native data.
                validationRun = job.SelfTest is { Allowed: true } ? job.Id : null;
                if (validationRun is not null) NativeBindings.BeginValidation(validationRun);
                var result = job.Action switch
                {
                    "system.worker.status" => ReloadableWorkerHost.Status(job.Params),
                    "system.worker.reload" => ReloadableWorkerHost.Reload(job.Params),
                    "sync.mutation_guard.probe" => DocumentSyncActions.ProbeMutationGuard(job.Params),
                    _ => ReloadableWorkerHost.Execute(job.Action, SelfTestCanary.WithGrant(job.Action, job.Params, job.SelfTest), job.Id)
                };
                RenderOutputWrites.Flush();   // host-side render writes (the worker flushes its own before it answers)
                job.TimingsMs["native_action"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
                stage.Restart();
                nativeResult = result;   // serialized on the completion lane ("job.serialize" span there)
                actionReturned = true;
                if (validationRun is not null) NativeBindings.EndValidation(validationRun, true);
            }
            catch (Exception ex)
            {
                outcome = "failed";
                // F31: book the time of the stage that threw (preflight or native_action) and restart the stage
                // timer, so lifecycle_finish counts only the lifecycle close and a failed job shows where its time went.
                if (JobStageTiming.RecordFailure(job.TimingsMs, stage.Elapsed.TotalMilliseconds) is not null)
                    stage.Restart();
                if (validationRun is not null)
                    try { NativeBindings.EndValidation(validationRun, false); }
                    catch (Exception end) when (end is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { JobErrorLog.Write(job.Id, "validation", end.ToString()); }
                // A renamed or removed Altium enum member (AltiumEnum lookup by name) means this action does not fit the
                // running Altium: report it like the surface probe does, not as a generic operation failure.
                job.Error = ex is ApiException api
                    ? new ApiError(api.Code, api.Message, WithPreflightHeldRelease(job, api.Details), api.HttpStatus)
                    : AltiumEnum.FindMissing(ex) is { } missing
                        ? new ApiError(AltiumEnumMemberMissingException.Code, missing.Message, missing.Details)
                        : new ApiError("ALTIUM_OPERATION_FAILED", ex.Message);
                JobErrorLog.Write(job.Id, "error", ex.ToString());
            }
            finally
            {
                try
                {
                    try
                    {
                        profJob?.Stage("lifecycle_finish");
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
                    profJob?.Stage("messages_after");
                    job.Messages = messagesBefore is null ? AltiumMessageCapture.Skipped() : AltiumMessageCapture.Diff(messagesBefore, AltiumMessageCapture.CaptureForJob(fullMessages), job.Id);
                    job.TimingsMs["messages_after_and_diff"] = Math.Round(stage.Elapsed.TotalMilliseconds, 3);
                    stage.Restart();
                    profJob?.Stage("finalize");
                    if (outcome == "succeeded" && FailsOnNativeMessageErrors(job.Action) && job.Messages.Delta.NewErrorCount > 0
                        && !TryReportValidationFindings(job, ref nativeResult, out var findingsRefusal))
                    {
                        outcome = "failed";
                        job.Error = new ApiError("NATIVE_MESSAGES_ERROR", "Altium reported one or more new native errors while the action was running.", new
                        {
                            action = job.Action,
                            new_error_count = job.Messages.Delta.NewErrorCount,
                            message_artifact = job.Messages.Artifact?.Path,
                            result_preserved = Etch.ProviderData.PostJobOutcomeCore.Applies(capability?.Mutating, actionReturned),
                            validation_findings_refused = job.Action == "outjob.run" ? findingsRefusal : null
                        });
                    }
                    if (capability?.Mutating == true && outcome == "succeeded")
                        EtchLibrarySync.NoteManagedWrites(job.Params);
                }
                finally { JobProgress.Attach(null); JobJournal.AttachRollback(null); DocumentLifecycleSession.End(lifecycle); selfWriteLease?.Dispose(); ForegroundLease.Release(); }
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
                // Pipelining: the rest needs no Altium; it runs in order on the completion lane while this thread
                // returns to Altium (or starts the next job of the visit).
                var mutating = capability?.Mutating == true;
                var finalOutcome = outcome;
                job.Progress?.Trail?.End(finalOutcome);
                var result = finalOutcome == "succeeded" ? WithPreflightHeldRelease(job, nativeResult) : null;
                // A post-job check failed after a writing action returned: the result is kept in the error, not dropped.
                var preserved = finalOutcome != "succeeded" && Etch.ProviderData.PostJobOutcomeCore.Applies(capability?.Mutating, actionReturned) ? nativeResult : null;
                var starts = filesAtStart;
                var milliseconds = elapsed.Elapsed.TotalMilliseconds;
                _completions.Enqueue(() => Complete(job, followers, finalOutcome, result, mutating, milliseconds, preserved, starts));
                Volatile.Write(ref _currentActivity, null);
            }
        }
    }

    /// <summary>Completion lane (one ordered background consumer): result bytes and spill file, terminal journal before
    /// the terminal state, the event, the access-log row, then the coalesced followers. Output bytes are the ones the
    /// UI thread produced before 1.8 (same serializer, same object).</summary>
    /// <summary>HELDREPLY1 (DIRTYFIXLIVE11 Flag 1): workspace.close_project's reply (result and error.details) carries
    /// the held_release walk its own job preflight ran, merged with the close's own walk; never null when the
    /// preflight read or changed the ledger. Other actions and a failed merge: unchanged.</summary>
    internal static object? WithPreflightHeldRelease(ManagedJob job, object? value)
    {
        if (job.Action != "workspace.close_project" || job.HeldRelease is null || value is null)
            return value;
        try
        {
            if ((value as JsonNode ?? JsonSerializer.SerializeToNode(value)) is not JsonObject reply)
                return value;
            return Etch.ProviderData.LifecycleRecovery.MergeHeldReleaseReply(reply, JsonSerializer.SerializeToNode(job.HeldRelease));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or JsonException)
        {
            return value;
        }
    }

    private void Complete(ManagedJob job, ManagedJob[] followers, string outcome, object? result, bool mutating, double milliseconds, object? preserved = null, Etch.ProviderData.PostJobOutcomeCore.FileAtStart[]? filesAtStart = null)
    {
        // "job.complete" (completion lane): what used to be the end of the UI thread's "job.finalize";
        // "job.serialize" keeps its meaning (the result's JSON bytes and spill file), now off the UI thread.
        var action = job.Action;   // a catalogue action name (no design data)
        using var completeSpan = Prof.Span("job.complete", action);
        if (outcome == "succeeded" && result is not null)
        {
            using var serializeSpan = Prof.Span("job.serialize", action);
            try
            {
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
                job.Error = new ApiError("RESULT_SERIALIZATION_FAILED", ex.Message, new
                {
                    action = job.Action,
                    action_ran = true
                });
                JobErrorLog.Write(job.Id, "error", ex.ToString());
            }
        }
        if (outcome != "succeeded" && preserved is not null && job.Error is { } postJobError)
        {
            // The action returned and may have written; a post-job check failed. The job stays failed, and its error
            // keeps the action's own result, evidence paths, declared files (hash, change) and the rollback decision.
            using var preserveSpan = Prof.Span("job.preserve_result", action);
            try { job.Error = postJobError with { Details = PostJobEvidence.Details(job, postJobError, preserved, filesAtStart ?? [], MaxSingleResultBytes) }; }
            catch (Exception ex)
            {
                JobErrorLog.Write(job.Id, "post-job-evidence", ex.ToString());
                job.Error = postJobError with { Details = PostJobEvidence.Minimal(postJobError, ex.GetType().Name) };
            }
        }
        job.CompletedUtc = DateTimeOffset.UtcNow;
        // Commit the terminal journal before publishing the terminal
        // in-memory state. An immediate replay must never observe a
        // succeeded job whose durable receipt still says running.
        JobJournal.Persist(job, outcome);
        JobJournal.ClearRollback(job.Id);   // terminal: the action's own rollback (if any) has run; nothing to restore at restart
        job.Status = outcome;
        PublishTerminal(job, outcome, null);
        AccessLog.RecordJob(job, mutating, outcome, milliseconds);
        foreach (var follower in followers)
        {
            if (follower.CancellationRequested || follower.Status is not ("running" or "queued"))
                continue;
            follower.Result = job.Result;
            follower.ResultBytes = job.ResultBytes;
            follower.Error = job.Error;
            follower.Messages = job.Messages;
            follower.Warnings = job.Warnings;
            follower.LifecyclePreflight = job.LifecyclePreflight;
            follower.HeldRelease = job.HeldRelease;
            follower.LifecycleReport = job.LifecycleReport;
            foreach (var timing in job.TimingsMs)
                follower.TimingsMs[timing.Key] = timing.Value;
            follower.TimingsMs["queue_wait"] = Math.Round(((follower.StartedUtc ?? job.StartedUtc ?? follower.CreatedUtc) - follower.CreatedUtc).TotalMilliseconds, 3);
            follower.CompletedUtc = job.CompletedUtc;
            Interlocked.Add(ref _retainedResultBytes, follower.ResultBytes);
            JobJournal.Persist(follower, outcome);
            follower.Status = outcome;
            PublishTerminal(follower, outcome, job.Id);
            AccessLog.RecordJob(follower, false, outcome, milliseconds);
        }
        TrimCompletedJobs();
    }

    private void PublishTerminal(ManagedJob job, string outcome, string? coalescedWith)
    {
        if (outcome == "succeeded")
            Publish("job.succeeded", job.Id, new
            {
                job.Action,
                messages_require_attention = job.Messages?.Delta.RequiresAttention ?? false,
                new_message_errors = job.Messages?.Delta.NewErrorCount ?? 0,
                coalesced_with = coalescedWith
            });
        else
            Publish("job.failed", job.Id, new
            {
                job.Action,
                job.Error!.Code,
                job.Error.Message,
                coalesced_with = coalescedWith
            });
    }

    /// <summary>Called (on the reporting thread, at most ~4 per second) after a running job's progress changed. The etch
    /// panel sets it to repaint its Running rows while the action holds Altium's UI thread.</summary>
    internal static Action? JobProgressPublished { get; set; }

    /// <summary>The running job and the queued jobs in queue order, for the panel's Running section.</summary>
    internal (ManagedJob? Running, ManagedJob[] Queued) ProgressJobs()
    {
        var running = Volatile.Read(ref _currentActivity) is { } activity && _jobs.TryGetValue(activity.JobId, out var job) ? job : null;
        var queued = _queue.Where(item => item.Status == "queued" && !item.CancellationRequested).ToArray();
        return (running, queued);
    }

    /// <summary>How many queued jobs run before this one (0 = next); null when the job is not queued.</summary>
    internal int? QueueAhead(ManagedJob job)
    {
        if (job.Status != "queued")
            return null;
        if (job.CoalescedWith is { } leaderId && _jobs.TryGetValue(leaderId, out var leader))
            job = leader;   // a coalesced follower waits exactly as long as its leader
        var ahead = 0;
        foreach (var item in _queue)
        {
            if (ReferenceEquals(item, job))
                return ahead;
            if (item.Status == "queued" && !item.CancellationRequested)
                ahead++;
        }
        return null;
    }

    /// <summary>outjob.run whose new native errors are proven findings of its one validation output
    /// (ValidationFindingsCore): the run stays succeeded and the result carries <c>validation_findings</c>.
    /// Otherwise the run fails and <paramref name="refusal"/> says why.</summary>
    private static bool TryReportValidationFindings(ManagedJob job, ref object? nativeResult, out string? refusal)
    {
        refusal = job.Action != "outjob.run" ? "not_outjob_run" : nativeResult is null ? "no_native_result" : "messages_not_captured";
        if (job.Action != "outjob.run" || nativeResult is null || job.Messages is null)
            return false;
        refusal = null;
        try
        {
            var node = nativeResult as System.Text.Json.Nodes.JsonObject ?? JsonSerializer.SerializeToNode(nativeResult) as System.Text.Json.Nodes.JsonObject;
            var delta = job.Messages.Delta;
            var capture = new ValidationFindingsCore.Capture(delta.NewErrorCount,
                MessageCaptureCore.CaptureIncomplete(delta),
                delta.CapturedNewErrors.Select(row => new ValidationFindingsCore.NativeError(row.MessageClass ?? "", row.Source ?? "", row.Text ?? "", FullDocumentPath(row), row.CallbackProcess ?? "")).ToArray());
            var project = node?["project"]?.GetValue<string>();
            var documents = project is not null && System.IO.File.Exists(project) ? ValidationFindingsCore.ProjectDocuments(System.IO.File.ReadAllText(project), project) : [];
            refusal = ValidationFindingsCore.Apply(job.Action, node, capture, documents);
            if (refusal is not null)
                return false;
            nativeResult = node;
            return true;
        }
        // Any non-fatal exception fails the run here: one escaping would leave the completion block before Complete
        // and the writer-mutex release, so the job would hang instead of failing.
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException or ThreadAbortException))
        {
            JobErrorLog.Write(job.Id, "validation-findings", error.ToString());
            refusal = "classification_failed";
            return false;
        }
    }

    /// <summary>A Messages row's document as a full path (its callback's FullDocumentPath), else the panel's document
    /// text, which is usually a bare file name and then never matches a project document.</summary>
    private static string FullDocumentPath(NativeMessage row) =>
        row.ParsedCallbackParameters?.GetValueOrDefault("FullDocumentPath") is { Length: > 0 } path ? path : row.Document ?? "";

    private static bool FailsOnNativeMessageErrors(string action) => action is "outjob.run" or "release.run" or "library.package.compile";

    private readonly object _trimGate = new();

    private void TrimCompletedJobs()
    {
        // HTTP threads (enqueue, cancel) and the completion lane trim concurrently: one at a time.
        lock (_trimGate)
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

internal sealed class ApiException(int httpStatus, string code, string message, object? details = null, Exception? inner = null) : Exception(message, inner)
{
    internal int HttpStatus { get; } = httpStatus;
    internal string Code { get; } = code;
    internal object? Details { get; } = details;
}
