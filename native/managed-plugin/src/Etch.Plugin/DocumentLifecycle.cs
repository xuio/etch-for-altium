using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

internal sealed record JobResourceBudget(int ExpectedDocumentCount, long MemoryCeilingBytes, int RenderCount, int EstimatedNativePasses, bool LargeJob, string PolicySource, long HeadroomBytes = 0, long HardCapBytes = 0);

/// <summary>Owns one serial native job's complete editor-document and resource-budget lifecycle.</summary>
internal sealed class DocumentLifecycleSession
{
    // RECEIPT-OUTSIDE-PATHS: per-process salt for receipt paths of documents outside the work roots.
    private static readonly byte[] ReceiptSalt = RandomNumberGenerator.GetBytes(32);
    [ThreadStatic] private static DocumentLifecycleSession? _current;
    // QFAULT4: PcbDocs etch opened whose close is deferred while another PcbDoc is loaded (DocumentLifecycleCore.PlanPcbCloses).
    private static readonly HashSet<string> _deferredPcbCloses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ManagedJob _job;
    private readonly IClient _client;
    private readonly JobResourceBudget _budget;
    private readonly Dictionary<string, NativeDocumentState> _initial;
    private readonly HashSet<string> _declared;
    private readonly string? _retainedPath;
    private readonly CancellationTokenSource _memoryStop = new();
    private readonly Task _memorySampler;
    private readonly long _dialogSequenceBefore;
    private readonly long _blockingDialogSequenceBefore;
    private readonly HashSet<string> _retainedNativeDependencies = new(StringComparer.OrdinalIgnoreCase);
    private long _peakPrivateMemory;
    private long? _openBaseline;
    // PS-MEM-PEAK10 (c): highest live sample over the hard cap K (0 = none) and the sample a boundary aborted on.
    private long _hardCapSample;
    private long _hardCapAbort;
    // PS-MEM-PEAK10 (e): set at job end when private memory is over cfg; cleared only by an Altium restart.
    private static int _memoryRestartPending;
    private static long _memoryRestartEndBytes;
    internal static bool MemoryRestartPending => Volatile.Read(ref _memoryRestartPending) != 0;
    private bool _finished;

    private DocumentLifecycleSession(ManagedJob job, IClient client, JobResourceBudget budget, Dictionary<string, NativeDocumentState> initial, HashSet<string> declared, string? retainedPath)
    {
        _job = job;
        _client = client;
        _budget = budget;
        _initial = initial;
        _declared = declared;
        _retainedPath = retainedPath;
        _dialogSequenceBefore = DialogPolicyMonitor.IncidentSequence;
        _blockingDialogSequenceBefore = DialogPolicyMonitor.BlockingIncidentSequence;
        _peakPrivateMemory = PrivateMemory();
        _memorySampler = Task.Run(async () =>
        {
            while (!_memoryStop.IsCancellationRequested)
            {
                try
                {
                    LiveSample();
                    await Task.Delay(100, _memoryStop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(250).ConfigureAwait(false); }
            }
        });
    }

    /// <summary>DIRTYFIX6: the id of the job whose lifecycle session is active on this thread (the pending-release ledger
    /// records the rollback job), or null outside a session.</summary>
    internal static string? CurrentJobId => _current?._job.Id;

    internal static DocumentLifecycleSession Begin(ManagedJob job, IClient client)
    {
        Etch.ProviderData.HeldReleaseLedger.CurrentJobId = () => CurrentJobId;   // DIRTYFIX6B: Worker-linked rollback code reads it
        var timer = Stopwatch.StartNew();
        var budget = job.ResourceBudget;
        var config = ServerConfig.Load();
        var declared = DeclaredDocumentPaths(job.Params, job.Action);
        WarmDocuments.Refresh(client);
        DocumentHandoff.Refresh(client, job, declared);
        var initial = NativeDocuments(client);
        // DIRTYFIX6 (ruling 08:52): a sheet a closed-case rollback left held and modified is released here, before any
        // finding, only with a matching pending-release entry (same path, unchanged on-disk sha256): force close ->
        // project close -> reopen. Mismatch or no entry: nothing is discarded; the job is refused as before.
        // DIRTYFIX6C: the entries come from the shared ledger FILES (the Worker's rollback wrote them) and are walked
        // whatever the census says (the held sheet is census-unloaded/unmodified).
        var heldRelease = WorkspaceActions.ConsumeHeldReleases(client, initial.Values.Where(value => value.Modified).Select(value => value.Path), reopenProject: true, scope: declared);
        // DIRTYFIX6F (DIRTYFIXLIVE9B): after a release the snapshot is rebuilt from scratch, after the members the
        // release re-opened had their load-time flag re-checked (HeldReleaseReopened), so untouched sheets are not
        // carried as operator-inherited modified.
        var settled = HeldReleaseReopened.Settle(client);
        if (heldRelease.Completed.Count > 0 || heldRelease.Results.Count > 0 || settled > 0)
            initial = NativeDocuments(client);   // DIRTYFIX6D: a probe may have loaded a held sheet (refused case)
        // DIRTYFIX6E (ruling 10:06): every job reply whose preflight read or changed the ledger carries held_release
        // (ledger files + per-entry outcome), incl. workspace.inspect; a failed sha-matching release refuses (held code)
        // only a job that touches that sheet's project.
        job.HeldRelease = heldRelease.Reply();
        if (heldRelease.Failed.FirstOrDefault(item => LifecycleRecovery.HeldReleaseTouches(item.Path, item.Project, declared)) is { Path: not null } held)
            throw new ApiException(409, WorkspaceActions.HeldCode, "A held sheet in this job's project could not be released; its ledger entry is kept. Nothing was run.", new { path = held.Path, project = held.Project, held_release = job.HeldRelease });
        job.TimingsMs["lifecycle_initial_census"] = Math.Round(timer.Elapsed.TotalMilliseconds, 3);
        timer.Restart();
        var memory = PrivateMemory();
        var retained = PathField(job.Params, "retain_document_path");
        if (retained is null && job.Action == "workspace.show_document")
            retained = PathField(job.Params, "path");
        else if (retained is null && job.Action == "design.show")
            retained = PathField(job.Params, "document_path");
        var findings = new List<object>();
        if (initial.Count > config.LifecycleMaximumOpenDocuments)
            findings.Add(new
            {
                code = "OPEN_DOCUMENT_BUDGET_EXCEEDED",
                actual = initial.Count,
                maximum = config.LifecycleMaximumOpenDocuments
            });
        if (memory > budget.MemoryCeilingBytes)
            findings.Add(new
            {
                code = "MEMORY_BUDGET_EXCEEDED",
                actual = memory,
                maximum = budget.MemoryCeilingBytes
            });
        if (DocumentLifecycleSession.MemoryRestartPending)
            findings.Add(new
            {
                code = "MEMORY_RESTART_REQUIRED",
                end_private_memory_bytes = Interlocked.Read(ref _memoryRestartEndBytes),
                maximum = budget.HardCapBytes
            });
        if (ReloadableWorkerHost.RestartRequired)
            findings.Add(new
            {
                code = "WORKER_RELOAD_BUDGET_EXHAUSTED",
                retained = ReloadableWorkerHost.RetainedContexts,
                budget = ReloadableWorkerHost.ReloadBudget
            });
        var stale = initial.Values.Where(IsStale).Select(value => value.Path).ToArray();
        // Ping, census and close still run with stale documents open (the way out without a restart); reported only.
        var notices = new List<object>();
        if (stale.Length > 0)
            (LifecycleRecovery.Blocks(LifecycleRecovery.StaleFinding, job.Action) ? findings : notices).Add(new
            {
                code = "STALE_OPEN_DOCUMENTS",
                count = stale.Length,
                resource_hashes = stale.Select(path => ResourceHash(path, Path.GetExtension(path).TrimStart('.'))).ToArray()
            });
        if (DialogPolicyMonitor.HardStop)
            findings.Add(new
            {
                code = "DIALOG_OPERATOR_ATTENTION"
            });
        var preflight = new
        {
            job_id = job.Id,
            job.Action,
            budget,
            actual_open_document_count = initial.Count,
            private_memory_bytes = memory,
            retained_worker_generations = ReloadableWorkerHost.RetainedContexts,
            reload_budget = ReloadableWorkerHost.ReloadBudget,
            reload_enabled = ReloadableWorkerHost.ReloadEnabled,
            reload_ceiling_disabled = ReloadableWorkerHost.ReloadCeilingDisabled,
            findings,
            notices,
            held_release_completed = heldRelease.Completed.ToArray(),
            held_release = heldRelease.Results.ToArray(),
            held_release_ledger_files = heldRelease.LedgerFiles.ToArray()
        };
        job.LifecyclePreflight = preflight;
        DocumentLifecycle.Publish("health.lifecycle.preflight", job.Id, preflight);
        if (findings.Count > 0)
        {
            var leaseRows = new JsonArray(initial.Values.OrderBy(value => value.ResourceHash, StringComparer.Ordinal).Select(value => (JsonNode?)new JsonObject { { "kind", value.Kind }, { "resource_hash", value.ResourceHash }, { "ownership", IsStale(value) ? "stale" : "operator-inherited" }, { "modified", value.Modified } }).ToArray());
            DocumentLifecycle.WritePreflightFailure(job, budget, initial.Count, memory, leaseRows, findings);
            throw new ApiException(503, "LIFECYCLE_PREFLIGHT_FAILED", "Native job resource/lifecycle preflight failed before dispatch.", preflight);
        }
        if (_current is not null)
            throw new ApiException(500, "DOCUMENT_LIFECYCLE_NESTED", "A native document lifecycle session is already active on the Altium thread.");
        return _current = new(job, client, budget, initial, declared, retained) { HeldWalk = heldRelease };
    }

    /// <summary>
    /// Declares native documents discovered after project resolution but before
    /// an Altium engine is allowed to open them. This preserves fail-closed
    /// unexpected-document detection without requiring the host to parse
    /// Altium project files or enter the object model on an exact cache hit.
    /// </summary>
    // PS-MEM-PEAK9: open baseline B = private bytes at the job's first document lease/retention (declared project open,
    // before the first native mutation). Unsampled B gives no relief: C = cfg.
    private long LiveSample()
    {
        var sample = PrivateMemory();
        InterlockedExtensions.Max(ref _peakPrivateMemory, sample);
        if (DocumentLifecycleCore.HardCapExceeded(sample, _budget.HardCapBytes))
            InterlockedExtensions.Max(ref _hardCapSample, sample);
        return sample;
    }

    /// <summary>PS-MEM-PEAK10 (c): native-pass boundary of a mutating action (an empty lease; older hosts treat it as a
    /// no-op). Once a live sample passed K the action aborts here before its final save and rolls back itself. The
    /// exception is a BCL type so it crosses the host/worker load contexts; AutomationModule.MemoryBoundary maps it to 507.</summary>
    private void MemoryBoundary()
    {
        LiveSample();
        var over = Interlocked.Read(ref _hardCapSample);
        if (over == 0)
            return;
        Interlocked.Exchange(ref _hardCapAbort, over);
        var error = new InsufficientMemoryException($"Private memory {over} bytes passed the lifecycle hard cap {_budget.HardCapBytes} bytes before the final save; the action aborts at this native-pass boundary ({DocumentLifecycleCore.HardCapAbortCode}).");
        error.Data["actual"] = over;
        error.Data["maximum"] = _budget.HardCapBytes;
        throw error;
    }

    private void SampleOpenBaseline() { if (_openBaseline is null) _openBaseline = PrivateMemory(); }
    private long MemoryCeiling() => DocumentLifecycleCore.EffectiveMemoryCeiling(_budget.MemoryCeilingBytes, _openBaseline, _budget.HeadroomBytes, _budget.HardCapBytes);

    internal static void LeaseDocumentPaths(IEnumerable<string> paths)
    {
        var session = _current ?? throw new ApiException(500, "DOCUMENT_LIFECYCLE_NOT_ACTIVE", "Native document leases require an active lifecycle session.");
        var requested = paths as string[] ?? paths.ToArray();
        if (requested.Length == 0)
        {
            session.MemoryBoundary();
            return;
        }
        session.SampleOpenBaseline();
        foreach (var path in requested)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            session._declared.Add(ServerConfig.Load().RequireAllowedPath(path));
        }
    }

    internal static void RetainNativeDependencyPaths(IEnumerable<string> paths)
    {
        var session = _current ?? throw new ApiException(500, "DOCUMENT_LIFECYCLE_NOT_ACTIVE", "Native dependency retention requires an active lifecycle session.");
        session.SampleOpenBaseline();
        var retained = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;
            var allowed = ServerConfig.Load().RequireAllowedPath(path);
            session._declared.Add(allowed);
            session._retainedNativeDependencies.Add(allowed);
            retained.Add(allowed);
        }
        LifecycleFileHashCache.Warm(retained);
    }

    internal static void End(DocumentLifecycleSession? session)
    {
        if (session is not null && ReferenceEquals(_current, session))
            _current = null;
    }

    /// <summary>LOADMOD1: the preflight held-release walk (its hash-mismatch entries may be dropped by a saving write).</summary>
    internal WorkspaceActions.HeldReleaseWalk? HeldWalk { get => _heldWalk; init => _heldWalk = value; }
    private readonly WorkspaceActions.HeldReleaseWalk? _heldWalk;

    /// <summary>LOADMOD1 (ruling main 11:19): after a successful mutating job, a hash-mismatch entry whose sheet this job
    /// saved (disk sha256 changed since preflight, sheet not modified now) is removed from the ledger and listed in the
    /// job's held_release with outcome dropped-saved-by-write. Never throws.</summary>
    private void DropSavedMismatches(string actionOutcome)
    {
        if (_heldWalk is not { Mismatched.Count: > 0 })
            return;
        try
        {
            var mutating = ReloadableWorkerHost.FindCapability(_job.Action)?.Mutating;
            var dropped = 0;
            foreach (var item in _heldWalk.Mismatched)
            {
                var shaNow = DocumentLifecycleCore.TryFileSha256(item.Path)?.ToLowerInvariant();
                var modifiedNow = IClientHelper.GetDocumentByPath(_client, item.Path)?.GetModified();
                if (!LifecycleRecovery.MismatchDropOnWrite(actionOutcome == "succeeded", mutating, item.DiskSha, shaNow, modifiedNow))
                    continue;
                _heldWalk.Results.Add(new { path = item.Path, rollback_job_id = item.JobId, outcome = LifecycleRecovery.DroppedSavedByWrite, reason = "hash-mismatch", project = item.Project, removed = HeldReleaseLedger.Shared.Remove(item.Path, [item.Project, item.Path]) });
                dropped++;
            }
            if (dropped > 0)
                _job.HeldRelease = _heldWalk.Reply();
        }
        catch (Exception) { /* the entry stays; next close_project drops it */ }
    }

    internal void Finish(object? result, string actionOutcome)
    {
        var timer = Stopwatch.StartNew();
        if (_finished)
            return;
        _finished = true;
        _memoryStop.Cancel();
        try
        {
            _memorySampler.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { }
        LiveSample();
        var beforeClose = NativeDocuments(_client);
        var resourceActuals = Actuals(result);
        DropSavedMismatches(actionOutcome);   // LOADMOD1
        var leases = new List<LeaseResult>();
        var findings = new List<JsonObject>();
        var closed = 0;
        var unexpected = 0;
        var modifiedOwned = 0;
        var openedModifiedDiscarded = 0;
        var openedModifiedRefusals = new JsonArray();
        var warm = new List<string>();
        _job.TimingsMs["lifecycle_finish_census_before_close"] = Math.Round(timer.Elapsed.TotalMilliseconds, 3);
        timer.Restart();
        var handoffQueue = DocumentHandoff.Store.Count > 0 || DocumentHandoff.JobEligible(_job) ? DocumentHandoff.Queued() : [];
        var handoffViolations = DocumentHandoff.LeavesViolations(_job);
        // QFAULT4C: declared before the _initial loop: a PcbDoc an earlier job kept for this one (handoff) is a
        // job-opened PcbDoc too, so its close also goes through PlanPcbCloses (no direct Close bypass).
        var pendingPcbCloses = new List<(NativeDocumentState State, bool Owned)>();
        foreach (var initial in _initial.Values.OrderBy(value => value.Path, StringComparer.OrdinalIgnoreCase))
        {
            var stale = IsStale(initial);
            var present = beforeClose.ContainsKey(initial.Key);
            // Kept open by an earlier job for a queued job (DocumentHandoffCore): keep it for the next one, or close it
            // now that no queued job names it (or this job failed). Never closes a modified document.
            if (present && !stale && DocumentHandoff.Store.Find(initial.Path) is { } kept)
            {
                var current = beforeClose[initial.Key];
                var named = _declared.Contains(initial.Path) || resourceActuals.DocumentPaths.Contains(initial.Path);
                var violationsNow = named ? DocumentHandoffCore.ViolationsAfter(kept.Violations, _job.Action, DocumentHandoff.Drc(_job.Params)) : kept.Violations;
                if (DocumentHandoffCore.Keep(actionOutcome == "succeeded", current.Modified, !named || DocumentHandoff.JobEligible(_job), violationsNow, initial.Path, handoffQueue)
                    && DocumentHandoff.Store.Keep(initial.Path, violationsNow, DateTimeOffset.UtcNow))
                {
                    leases.Add(new(initial, DocumentHandoffCore.KeptOwnership));
                    continue;
                }
                DocumentHandoff.Store.Forget(initial.Path);
                if (current.Modified)
                {
                    leases.Add(new(current, "unexpected-blocked"));
                    modifiedOwned++;
                    findings.Add(Finding("MODIFIED_JOB_DOCUMENT_NOT_CLOSED", initial.Path));
                    continue;
                }
                if (DocumentLifecycleCore.IsPcbDoc(initial.Path))
                {
                    pendingPcbCloses.Add((current, true));
                    continue;
                }
                if (Close(initial.Path))
                {
                    closed++;
                    leases.Add(new(initial, "job-owned-closed"));
                }
                else
                {
                    leases.Add(new(initial, "unexpected-blocked"));
                    findings.Add(Finding("DOCUMENT_CLOSE_FAILED", initial.Path));
                }
                continue;
            }
            var intentionalRelease = !present && (((_job.Action is "workspace.close_document" or "workspace.close_documents" or "workspace.close_project") && (_declared.Contains(initial.Path) || resourceActuals.DocumentPaths.Contains(initial.Path) || resourceActuals.ReleasedHashes.Contains(initial.ResourceHash)))
                || DocumentLifecycleCore.WorkspaceSwitchExpected(_job.Action, initial.Path, resourceActuals.DocumentPaths)
                || DocumentLifecycleCore.WorkspaceSwitchReleased(_job.Action, initial.Path, resourceActuals.SwitchReleasedPaths));
            var ownership = stale ? "stale" : present ? (IsRetained(initial.Path) ? "operator-retained" : "operator-inherited") : intentionalRelease ? "operator-released-closed" : "unexpected-closed";
            leases.Add(new(initial, ownership));
            // Already warm and still open: a successful job of the same project (e.g. an ECO that
            // saved the PCB) refreshes its record, so the next job does not see a "changed" file.
            if (present && actionOutcome == "succeeded" && _retainedNativeDependencies.Contains(initial.Path)
                && WarmDocuments.Eligible(_job.Action, initial.Path) && !beforeClose[initial.Key].Modified)
                warm.Add(initial.Path);
            if (stale)
                findings.Add(Finding("STALE_OPEN_DOCUMENT", initial.Path));
            if (!present)
            {
                closed++;
                if (!intentionalRelease)
                {
                    unexpected++;
                    findings.Add(Finding("OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED", initial.Path));
                }
            }
        }
        foreach (var state in beforeClose.Values.Where(value => !_initial.ContainsKey(value.Key)).OrderBy(value => value.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (IsRetained(state.Path))
            {
                leases.Add(new(state, "operator-retained"));
                continue;
            }
            // P10-WSOPEN3: the project group a workspace.project_group.import/export switched to stays the live workspace.
            if (DocumentLifecycleCore.WorkspaceSwitchExpected(_job.Action, state.Path, resourceActuals.DocumentPaths))
            {
                leases.Add(new(state, "job-retained-workspace"));
                continue;
            }
            if (_retainedNativeDependencies.Contains(state.Path))
            {
                // A warm-eligible job keeps its project documents open only when it succeeded.
                if (!WarmDocuments.Eligible(_job.Action, state.Path) || actionOutcome == "succeeded")
                {
                    leases.Add(new(state, "job-retained-native-dependency"));
                    if (WarmDocuments.Eligible(_job.Action, state.Path) && !state.Modified)
                        warm.Add(state.Path);
                    continue;
                }
            }
            var openedModified = IsFileBackedPath(state.Path) && resourceActuals.OpenedModified.ContainsKey(Path.GetFullPath(state.Path));
            var owned = _declared.Contains(state.Path) || resourceActuals.DocumentPaths.Contains(state.Path) || openedModified;
            // Another job for this document is already queued: keep it open for that job (owner's condition), with
            // the SHA-256 of its file; otherwise it is closed below exactly as before.
            // A recorded job open that is still unmodified may be kept like any other owned document.
            if (DocumentLifecycleCore.HandoffCandidate(owned, openedModified, state.Modified, IsFileBackedPath(state.Path))
                && DocumentHandoffCore.Keep(actionOutcome == "succeeded", state.Modified, DocumentHandoff.JobEligible(_job), handoffViolations, state.Path, handoffQueue)
                && DocumentHandoff.Store.Keep(state.Path, handoffViolations, DateTimeOffset.UtcNow))
            {
                leases.Add(new(state, DocumentHandoffCore.KeptOwnership));
                continue;
            }
            if (DocumentLifecycleCore.ToOpenedModifiedRule(openedModified, state.Modified))
            {
                // SCH-REFRESH-TITLE: modified by the job's own open call only (DocumentLifecycleCore.OpenedModifiedRefusal).
                var recorded = resourceActuals.OpenedModified[Path.GetFullPath(state.Path)];
                // Locked/unreadable file -> null -> file-hash-changed refusal; the loop continues for the other documents.
                // B8: a project file the job brought up has its own rule (Altium's load-time upgrade flag; any action).
                var refusal = state.Path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)
                    ? DocumentLifecycleCore.ProjectOpenedModifiedRefusal(recorded.Sha256BeforeOpen, DocumentLifecycleCore.TryFileSha256(state.Path), recorded.FingerprintAtOpen, ProjectLoadTransient.Fingerprint(state.Path))
                    : DocumentLifecycleCore.OpenedModifiedRefusal(false, ReloadableWorkerHost.FindCapability(_job.Action)?.Mutating,
                        recorded.Sha256BeforeOpen, DocumentLifecycleCore.TryFileSha256(state.Path), recorded.FingerprintAtOpen, OpenedModifiedDocuments.InMemoryFingerprint(state.Path));
                if (refusal is null && DiscardOpenedModified(state.Path))
                {
                    closed++;
                    openedModifiedDiscarded++;
                    leases.Add(new(state, DocumentLifecycleCore.OpenedModifiedDiscarded));
                    continue;
                }
                openedModifiedRefusals.Add(new JsonObject { { "resource_hash", state.ResourceHash }, { "reason", refusal ?? "close-failed" } });
            }
            if (state.Modified)
            {
                modifiedOwned += owned ? 1 : 0;
                unexpected += owned ? 0 : 1;
                leases.Add(new(state, "unexpected-blocked"));
                findings.Add(Finding(owned ? "MODIFIED_JOB_DOCUMENT_NOT_CLOSED" : "UNEXPECTED_MODIFIED_DOCUMENT", state.Path));
                continue;
            }
            // QFAULT4: a PcbDoc closes only after the loop, once it is known whether another PcbDoc stays loaded.
            if (DocumentLifecycleCore.IsPcbDoc(state.Path))
            {
                pendingPcbCloses.Add((state, owned));
                continue;
            }
            if (!Close(state.Path))
            {
                leases.Add(new(state, "unexpected-blocked"));
                unexpected += owned ? 0 : 1;
                findings.Add(Finding("DOCUMENT_CLOSE_FAILED", state.Path));
                continue;
            }
            closed++;
            leases.Add(new(state, owned ? "job-owned-closed" : "unexpected-closed"));
            if (!owned)
            {
                unexpected++;
                findings.Add(Finding("UNEXPECTED_DOCUMENT_OPENED", state.Path));
            }
        }
        WarmDocuments.Keep(_client, warm);
        // QFAULT4 (QFAULTDIAG2 trigger): closing a PcbDoc while another PcbDoc stays loaded leaves that other board
        // stale (validate 0x8000FFFF on every later job). A PcbDoc this job opened therefore stays loaded while any
        // other PcbDoc does (ownership job-deferred-pcb-close, advisory finding + job warning) and is closed by the
        // first later job that ends with no other PcbDoc loaded. A modified document is never closed or reopened here.
        // The QFAULT3 retry (PcbBoardLookup.ProjectReopen) stays as the safety net.
        // QFAULT4C: this file is compiled into the host Plugin only (Etch.Worker.csproj does not link it), so a dev
        // reload (worker) does not deploy a change here; a live proof needs a host install of the commit.
        var pcbPlan = DocumentLifecycleCore.PlanPcbCloses(pendingPcbCloses.Select(value => value.State.Path), _deferredPcbCloses.ToArray(),
            NativeDocuments(_client).Values.Select(value => (value.Path, value.Modified)));
        _deferredPcbCloses.Clear();
        _deferredPcbCloses.UnionWith(pcbPlan.KeepDeferred);
        foreach (var (state, owned) in pendingPcbCloses)
        {
            var deferClose = pcbPlan.Defer.Contains(state.Path, StringComparer.OrdinalIgnoreCase);
            if (deferClose)
            {
                _deferredPcbCloses.Add(state.Path);
                leases.Add(new(state, DocumentLifecycleCore.PcbCloseDeferredOwnership));
                var deferred = Finding(DocumentLifecycleCore.PcbCloseDeferredCode, state.Path);
                deferred["loaded_pcb_count"] = pcbPlan.Staying.Length;
                findings.Add(deferred);
            }
            else if (!Close(state.Path))
            {
                leases.Add(new(state, "unexpected-blocked"));
                unexpected += owned ? 0 : 1;
                findings.Add(Finding("DOCUMENT_CLOSE_FAILED", state.Path));
                continue;
            }
            else
            {
                closed++;
                leases.Add(new(state, owned ? "job-owned-closed" : "unexpected-closed"));
            }
            if (!owned)
            {
                unexpected++;
                findings.Add(Finding("UNEXPECTED_DOCUMENT_OPENED", state.Path));
            }
        }
        var pcbWarnings = new List<string>();
        foreach (var path in pcbPlan.Close.Where(path => !pendingPcbCloses.Any(value => PathEquals(value.State.Path, path))))
        {
            // An earlier job's deferred close: no other PcbDoc is loaded now.
            if (Close(path))
                closed++;
            else
            {
                _deferredPcbCloses.Add(path);
                pcbWarnings.Add($"{DocumentLifecycleCore.PcbCloseDeferredCode}: a deferred PcbDoc close failed; it stays deferred.");
            }
        }
        if (pcbPlan.Defer.Length > 0)
            pcbWarnings.Add($"{DocumentLifecycleCore.PcbCloseDeferredCode}: {pcbPlan.Defer.Length} PcbDoc(s) this job opened stay loaded because {pcbPlan.Staying.Length} other PcbDoc(s) are loaded (closing would leave them stale); etch closes them when no other PcbDoc is loaded.");
        if (pcbPlan.DropModified.Length > 0)
            pcbWarnings.Add($"{DocumentLifecycleCore.PcbCloseDeferredCode}: {pcbPlan.DropModified.Length} deferred PcbDoc(s) were modified since; etch no longer closes them (save or close them yourself).");
        if (pcbWarnings.Count > 0)
            _job.Warnings = [.. _job.Warnings ?? [], .. pcbWarnings];
        if (_retainedPath is not null)
        {
            var retained = IClientHelper.GetDocumentByPath(_client, _retainedPath);
            if (retained is null)
                retained = WorkspaceActions.OpenShownDocument(_client, DocumentKind(_retainedPath), _retainedPath);
            else
            {
                retained.SetIsShown(true);
                ForegroundLease.ShowDocument(_client, retained);
            }
            if (!string.Equals(Path.GetFullPath(WorkspaceActions.CurrentViewDocumentPath(_client) ?? ""), Path.GetFullPath(_retainedPath), StringComparison.OrdinalIgnoreCase))
                findings.Add(Finding("RETAINED_DOCUMENT_NOT_VISIBLE", _retainedPath));
            var state = State(retained, "retained");
            if (!leases.Any(value => PathEquals(value.State.Path, _retainedPath)))
                leases.Add(new(state, "operator-retained"));
        }
        var final = NativeDocuments(_client);
        var remainingOwned = final.Values.Where(value => !_initial.ContainsKey(value.Key) && !IsRetained(value.Path) && !_deferredPcbCloses.Contains(value.Path) && !_retainedNativeDependencies.Contains(value.Path) && !DocumentHandoff.Store.Holds(value.Path)
            && !DocumentLifecycleCore.WorkspaceSwitchExpected(_job.Action, value.Path, resourceActuals.DocumentPaths)).ToArray();
        _job.TimingsMs["lifecycle_finish_reconcile_and_final_census"] = Math.Round(timer.Elapsed.TotalMilliseconds, 3);
        timer.Restart();
        foreach (var value in remainingOwned)
            findings.Add(Finding("JOB_DOCUMENT_REMAINED_OPEN", value.Path));
        var openedByJob = beforeClose.Values.Concat(final.Values).Where(value => !_initial.ContainsKey(value.Key)).Select(value => value.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        // Memory census only, no forced collect: measured on repeated annotation_swap.inspect runs (SWAPPERF6), a forced
        // collect after the closes freed 1.2-1.7 GB of idle memory but the floor still rose ~0.34 GB per run and the next
        // job's peak was not lower (Altium holds the rest). The advisory block records private memory and managed heap.
        JsonObject? memoryCensus = null;
        var endPrivateMemory = PrivateMemory();
        if (openedByJob > 0)
            memoryCensus = new JsonObject { { "private_memory_after_close_bytes", endPrivateMemory }, { "managed_heap_bytes", GC.GetTotalMemory(false) } };
        // PS-MEM-PEAK11 (e): over cfg after the closes -> advisory memory_restart_required only; over the hard cap K ->
        // sticky: restart_required and the next preflight refuses (MEMORY_RESTART_REQUIRED) until Altium restarts.
        var memoryRestart = DocumentLifecycleCore.MemoryRestartRequired(endPrivateMemory, _budget.MemoryCeilingBytes);
        var memoryRestartArmed = DocumentLifecycleCore.MemoryRestartArmed(endPrivateMemory, _budget.HardCapBytes);
        if (memoryRestartArmed)
        {
            Interlocked.Exchange(ref _memoryRestartEndBytes, endPrivateMemory);
            Interlocked.Exchange(ref _memoryRestartPending, 1);
        }
        var modalIncidents = (int)Math.Max(0, DialogPolicyMonitor.IncidentSequence - _dialogSequenceBefore);
        var blockingModalIncidents = (int)Math.Max(0, DialogPolicyMonitor.BlockingIncidentSequence - _blockingDialogSequenceBefore);
        if (_budget.LargeJob && openedByJob > _budget.ExpectedDocumentCount)
            findings.Add(new JsonObject { { "code", "DOCUMENT_BUDGET_EXCEEDED" }, { "actual", openedByJob }, { "maximum", _budget.ExpectedDocumentCount } });
        if (_budget.LargeJob && resourceActuals.RenderCount != _budget.RenderCount)
            findings.Add(new JsonObject { { "code", "RENDER_BUDGET_MISMATCH" }, { "actual", resourceActuals.RenderCount }, { "expected", _budget.RenderCount } });
        if (_budget.LargeJob && resourceActuals.NativePasses != _budget.EstimatedNativePasses)
            findings.Add(new JsonObject { { "code", "NATIVE_PASS_BUDGET_MISMATCH" }, { "actual", resourceActuals.NativePasses }, { "expected", _budget.EstimatedNativePasses } });
        if (blockingModalIncidents > 0)
            findings.Add(new JsonObject { { "code", "BLOCKING_MODAL_INCIDENT_DURING_JOB" }, { "count", blockingModalIncidents } });
        // PS-MEM-PEAK9: one rule with DocumentLifecycleCore.Verify: over C = min(K, max(cfg, B + H)) the report is "failed".
        var memoryCeiling = MemoryCeiling();
        var memoryExceeded = DocumentLifecycleCore.MemoryBudgetExceeded(_peakPrivateMemory, memoryCeiling);
        if (memoryExceeded)
            findings.Add(new JsonObject { { "code", "MEMORY_BUDGET_EXCEEDED" }, { "actual", _peakPrivateMemory }, { "maximum", memoryCeiling } });
        var hardCapAbort = Interlocked.Read(ref _hardCapAbort);
        if (hardCapAbort > 0)
            findings.Add(new JsonObject { { "code", DocumentLifecycleCore.HardCapAbortCode }, { "actual", hardCapAbort }, { "maximum", _budget.HardCapBytes } });
        // F37: a close that threw but left its document closed (MbaDoc E_UNEXPECTED) is advisory: one finding per
        // incident plus a job warning, so the marker is readable from the job status and the journal without the profiler.
        var closeIncidents = ForegroundLease.DrainCloseIncidents();
        foreach (var incident in closeIncidents)
        {
            var finding = Finding("DOCUMENT_CLOSE_THREW", incident.Path);
            finding["stage"] = incident.Stage;
            finding["first_hresult"] = incident.FirstHResult;
            finding["retry_hresult"] = incident.RetryHResult;
            findings.Add(finding);
        }
        if (closeIncidents.Length > 0)
            _job.Warnings = [.. _job.Warnings ?? [], $"DOCUMENT_CLOSE_THREW: {closeIncidents.Length} close(s) threw but left the document closed ({string.Join(", ", closeIncidents.Select(value => value.Stage + " " + value.FirstHResult))})."];
        // Budget/estimate mismatches are recorded but advisory: an estimate is not a safety
        // property. Documents left open and blocking dialogs still fail the job.
        var failed = actionOutcome != "succeeded" || findings.Any(value => value["code"]?.GetValue<string>() is not ("DOCUMENT_BUDGET_EXCEEDED" or "RENDER_BUDGET_MISMATCH" or "NATIVE_PASS_BUDGET_MISMATCH" or "DOCUMENT_CLOSE_THREW" or DocumentLifecycleCore.PcbCloseDeferredCode));
        var report = new JsonObject
        {
            ["status"] = failed ? "failed" : "passed",
            ["action"] = _job.Action,
            ["worker"] = WorkerIdentity(),
            ["budget"] = new JsonObject { { "expected_document_count", _budget.ExpectedDocumentCount }, { "memory_ceiling_bytes", memoryCeiling }, { "config_ceiling_bytes", _budget.MemoryCeilingBytes }, { "open_baseline_bytes", _openBaseline }, { "headroom_bytes", _budget.HeadroomBytes }, { "hard_cap_bytes", _budget.HardCapBytes }, { "render_count", _budget.RenderCount }, { "estimated_native_passes", _budget.EstimatedNativePasses }, { "large_job", _budget.LargeJob }, { "policy_source", _budget.PolicySource } },
            ["actual"] = new JsonObject { { "initial_open_document_count", _initial.Count }, { "job_opened_document_count", openedByJob }, { "peak_open_document_count_observed", Math.Max(Math.Max(_initial.Count, beforeClose.Count), final.Count) }, { "final_open_document_count", final.Count }, { "peak_private_memory_bytes", _peakPrivateMemory }, { "render_count", resourceActuals.RenderCount }, { "native_passes", resourceActuals.NativePasses }, { "closed_document_count", closed }, { "close_incident_count", closeIncidents.Length }, { "retained_document_count", leases.Count(value => value.Ownership is "operator-retained" or "job-retained-native-dependency" or DocumentHandoffCore.KeptOwnership) }, { "unexpected_document_count", unexpected }, { "modified_job_owned_count", modifiedOwned }, { "opened_modified_unsaved_closed_count", openedModifiedDiscarded }, { "modal_incident_count", modalIncidents }, { "blocking_modal_incident_count", blockingModalIncidents } },
            ["leases"] = new JsonArray(leases.OrderBy(value => value.State.ResourceHash, StringComparer.Ordinal).ThenBy(value => value.Ownership, StringComparer.Ordinal).Select(value => (JsonNode?)new JsonObject { { "kind", value.State.Kind }, { "resource_hash", value.State.ResourceHash }, { "ownership", value.Ownership }, { "modified", value.State.Modified } }).ToArray()),
            ["findings"] = new JsonArray(findings.Select(value => (JsonNode?)value).ToArray()),
            ["restart_policy"] = new JsonObject { { "restart_required", ReloadableWorkerHost.RestartRequired || memoryRestartArmed }, { "memory_restart_required", memoryRestart }, { "memory_restart_armed", memoryRestartArmed }, { "end_private_memory_bytes", endPrivateMemory }, { "retained_worker_generations", ReloadableWorkerHost.RetainedContexts }, { "reload_budget", ReloadableWorkerHost.ReloadBudget }, { "reload_enabled", ReloadableWorkerHost.ReloadEnabled }, { "reload_ceiling_disabled", ReloadableWorkerHost.ReloadCeilingDisabled }, { "memory_budget_exceeded", memoryExceeded }, { "permitted_causes", new JsonArray("configured-memory-budget", "configured-reload-budget", "receipted-native-instability") }, { "watchdog_maximum_restarts", ServerConfig.Load().WatchdogMaximumRestarts }, { "watchdog_window_minutes", ServerConfig.Load().WatchdogRestartWindowMinutes } },
            ["advisory"] = new JsonObject { { "job_id", _job.Id }, { "request_sha256", _job.RequestSha256 }, { "process_id", Environment.ProcessId }, { "started_utc", _job.StartedUtc?.ToString("O") }, { "completed_utc", DateTimeOffset.UtcNow.ToString("O") }, { "receipt_path", DocumentLifecycle.ReceiptPath(_job.Id) }, { "retained_document_path", _retainedPath }, { "opened_modified_refusals", openedModifiedRefusals }, { "leases", new JsonArray(leases.Select(value => (JsonNode?)new JsonObject { { "path", OutsideProjectHandle.ReceiptPath(value.State.Path, null, ReceiptSalt) }, { "server", value.State.Server }, { "ownership", value.Ownership } }).ToArray()) } }
        };
        if (memoryCensus is not null)
            report["advisory"]!.AsObject()["memory_census"] = memoryCensus;
        // PS-MEM-PEAK2: a report that Verify rejects (memory ceiling, budgets) used to vanish behind
        // DOCUMENT_LIFECYCLE_FAILED; keep it on the job payload so peak private bytes and managed heap stay visible.
        try { DocumentLifecycleCore.Stamp(report); }
        catch (InvalidDataException)
        {
            _job.LifecycleReport = report;
            throw;
        }
        ProviderDocuments.Write(DocumentLifecycle.ReceiptPath(_job.Id), report);
        _job.LifecycleReport = report;
        _job.TimingsMs["lifecycle_finish_receipt"] = Math.Round(timer.Elapsed.TotalMilliseconds, 3);
        DocumentLifecycle.Publish(failed ? "health.lifecycle.failed" : "health.lifecycle.completed", _job.Id, new
        {
            receipt_path = DocumentLifecycle.ReceiptPath(_job.Id),
            content_hash = report["content_hash"]?.GetValue<string>(),
            status = report["status"]?.GetValue<string>(),
            actual = report["actual"]
        });
        if (failed && actionOutcome == "succeeded")
            throw new ApiException(422, "DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED", "The native action completed but its document/resource lifecycle did not converge.", new
            {
                receipt_path = DocumentLifecycle.ReceiptPath(_job.Id),
                findings
            });
    }

    private bool IsRetained(string path) => _retainedPath is not null && PathEquals(path, _retainedPath);
    /// <summary>Close a document whose modified flag came only from its own open (rule checked by the caller): clear the
    /// flag so Altium shows no save prompt, close, and confirm it is gone. Never saves.</summary>
    private bool DiscardOpenedModified(string path)
    {
        var document = IClientHelper.GetDocumentByPath(_client, path);
        if (document is null)
            return true;
        document.SetModified(false);
        if (document.GetModified())
            return false;
        using (Prof.Span("document.close")) ForegroundLease.CloseDocument(_client, document);
        if (IClientHelper.GetDocumentByPath(_client, path) is not { } still)
            return true;
        still.SetModified(true); // close failed: restore the flag so the document stays visibly modified
        return false;
    }
    private bool Close(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var document = IClientHelper.GetDocumentByPath(_client, path);
        if (document is null)
            return true;
        using (Prof.Span("document.close")) ForegroundLease.CloseDocument(_client, document);
        return IClientHelper.GetDocumentByPath(_client, path) is null;
    }
    private static ResourceActuals Actuals(object? result)
    {
        try
        {
            var node = JsonSerializer.SerializeToNode(result, JsonOptions.Default) as JsonObject;
            var actual = node?["resource_actuals"] as JsonObject;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (actual?["document_paths"] is JsonArray documents)
                foreach (var value in documents)
                    if (value?.GetValue<string>() is { Length: > 0 } path)
                        paths.Add(path);
            // workspace.close_project { project_handle } names the released documents of a project outside the work
            // roots by resource hash only (OUTSIDE-ROOT-NO-CLOSE: their paths never enter the result).
            var released = new HashSet<string>(StringComparer.Ordinal);
            if (actual?["released_resource_hashes"] is JsonArray hashes)
                foreach (var value in hashes)
                    if (value?.GetValue<string>() is { Length: > 0 } hash)
                        released.Add(hash);
            var openedModified = new Dictionary<string, OpenedModifiedDocuments.Entry>(StringComparer.OrdinalIgnoreCase);
            if (actual?[OpenedModifiedDocuments.ResultKey] is JsonArray opened)
                foreach (var value in opened)
                    if (value?["path"]?.GetValue<string>() is { Length: > 0 } path && Path.IsPathFullyQualified(path) && value["sha256_before_open"]?.GetValue<string>() is { Length: > 0 } hash)
                        openedModified[Path.GetFullPath(path)] = new(hash, value["fingerprint_at_open"]?.GetValue<string>());
            // workspace.project_group.import/export: the documents their Import_FromFile switch closed (F17).
            var switchReleased = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (actual?["workspace_switch_released_paths"] is JsonArray switched)
                foreach (var value in switched)
                    if (value?.GetValue<string>() is { Length: > 0 } path)
                        switchReleased.Add(path);
            return new(actual?["render_count"]?.GetValue<int>() ?? 0, actual?["native_passes"]?.GetValue<int>() ?? 1, paths, openedModified, released, switchReleased);
        }
        catch { return new(0, 1, new HashSet<string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, OpenedModifiedDocuments.Entry>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.OrdinalIgnoreCase)); }
    }
    private static JsonObject WorkerIdentity()
    {
        var worker = ReloadableWorkerHost.BriefStatus();
        var hash = worker.sha256;
        return new JsonObject { { "sha256", string.IsNullOrWhiteSpace(hash) ? null : hash.StartsWith("sha256:", StringComparison.Ordinal) ? hash : "sha256:" + hash }, { "version", worker.version } };
    }
    private static JsonObject Finding(string code, string path) => new() { { "code", code }, { "resource_hash", ResourceHash(path, Path.GetExtension(path).TrimStart('.')) } };
    private static string DocumentKind(string path) => Path.GetExtension(path).ToLowerInvariant() switch { ".schdoc" => "SCH", ".schlib" => "SCHLIB", ".pcbdoc" => "PCB", ".pcblib" => "PCBLIB", ".outjob" => "OUTPUTJOB", _ => throw new ApiException(409, "UNSUPPORTED_DOCUMENT_KIND", path) };
    private static string? PathField(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? ServerConfig.Load().RequireAllowedPath(field.GetString()!) : null;
    /// <summary>The documents a job declares (start snapshot, lease of kept documents), each through the allowed-roots
    /// guard. A value the action resolves itself (<see cref="Etch.ProviderData.OutputFolderCore.LeftToAction"/>, e.g.
    /// the sheet book's template_path under etch's template root) is left to <paramref name="action"/>.</summary>
    internal static HashSet<string> DeclaredDocumentPaths(JsonElement value, string? action) =>
        new(Etch.ProviderData.DeclaredPathKeys.LifecycleDocumentPaths(value, action, null, supplied => ServerConfig.Load().RequireAllowedPath(supplied)),
            StringComparer.OrdinalIgnoreCase);
    private static Dictionary<string, NativeDocumentState> NativeDocuments(IClient client)
    {
        var result = new Dictionary<string, NativeDocumentState>(StringComparer.OrdinalIgnoreCase);
        foreach (var (document, server) in ServerModuleDocuments(client))
        {
            var state = State(document, server);
            result.TryAdd(state.Key, state);
        }
        return result;
    }

    /// <summary>Every document Altium's server modules hold, with its module name: the walk the lifecycle probe reads
    /// (NativeDocuments). DIRTYFIX2: it also lists a project-held document the client no longer shows.</summary>
    internal static IEnumerable<(IServerDocument Document, string Server)> ServerModuleDocuments(IClient client) =>
        ServerModuleDocumentWalk.All(client);

    /// <summary>DIRTYFIX2: the server-module documents at one file path, keyed as the probe keys them (full path,
    /// case-insensitive). A rollback reads these, not the client lookup, to prove that no held copy stays modified.
    /// DIRTYFIX2B: forwards to ServerModuleDocumentWalk (compiled by the Worker too).</summary>
    internal static List<IServerDocument> ServerDocumentsAt(IClient client, string path) =>
        ServerModuleDocumentWalk.At(client, path);
    private static NativeDocumentState State(IServerDocument document, string server)
    {
        var path = document.GetFileName() ?? "";
        var kind = Path.GetExtension(path).TrimStart('.');
        if (string.IsNullOrWhiteSpace(kind))
            kind = server;
        var key = IsFileBackedPath(path) ? Path.GetFullPath(path) : !string.IsNullOrWhiteSpace(path) ? $"named:{server}:{path}" : $"transient:{server}:{document.GetHashCode()}";
        return new(key, path, server, kind, document.GetModified(), ResourceHash(path, kind));
    }
    private static string ResourceHash(string path, string kind)
    {
        byte[] payload;
        if (IsFileBackedPath(path) && File.Exists(path))
            return LifecycleFileHashCache.Hash(path);
        payload = Encoding.UTF8.GetBytes("transient-document\n" + kind.ToLowerInvariant());
        return "sha256:" + Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }
    private static bool IsFileBackedPath(string path) => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path);
    private static bool IsStale(NativeDocumentState state) => IsFileBackedPath(state.Path) && !File.Exists(state.Path);
    private static bool PathEquals(string left, string right) => IsFileBackedPath(left) && IsFileBackedPath(right) && Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    private static long PrivateMemory()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return process.PrivateMemorySize64;
    }
    private sealed record NativeDocumentState(string Key, string Path, string Server, string Kind, bool Modified, string ResourceHash);
    private sealed record LeaseResult(NativeDocumentState State, string Ownership);
    private sealed record ResourceActuals(int RenderCount, int NativePasses, HashSet<string> DocumentPaths, Dictionary<string, OpenedModifiedDocuments.Entry> OpenedModified, HashSet<string> ReleasedHashes, HashSet<string> SwitchReleasedPaths);
}

/// <summary>
/// Keeps lifecycle identity content-addressed while avoiding repeated reads of
/// large, unchanged native documents. File metadata is only an invalidation
/// key; it is never serialized or included in the returned content hash.
/// </summary>
internal static class LifecycleFileHashCache
{
    private sealed record Entry(long Length, long LastWriteTicks, string ContentHash);
    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task> Warmers = new(StringComparer.OrdinalIgnoreCase);

    internal static void Warm(IEnumerable<string> paths)
    {
        foreach (var path in paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
            Warmers.GetOrAdd(path, value => Task.Run(() => { try { HashCore(value); } catch { } finally { Warmers.TryRemove(value, out _); } }));
    }

    internal static string Hash(string path)
    {
        path = Path.GetFullPath(path);
        if (Warmers.TryGetValue(path, out var warmer))
            try
            {
                warmer.GetAwaiter().GetResult();
            }
            catch { }
        return HashCore(path);
    }

    private static string HashCore(string path)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var before = new FileInfo(path);
            var length = before.Length;
            var ticks = before.LastWriteTimeUtc.Ticks;
            if (Entries.TryGetValue(path, out var cached) && cached.Length == length && cached.LastWriteTicks == ticks)
                return cached.ContentHash;
            string hash;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan))
                hash = "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            var after = new FileInfo(path);
            if (after.Length == length && after.LastWriteTimeUtc.Ticks == ticks)
            {
                Entries[path] = new(length, ticks, hash);
                return hash;
            }
        }
        throw new IOException($"File changed while lifecycle content identity was being computed: {path}");
    }
}

internal static class DocumentLifecycle
{
    private static MainThreadDispatcher? _dispatcher;
    private static object? _lastEvent;
    internal static void Attach(MainThreadDispatcher dispatcher) => _dispatcher = dispatcher;
    internal static JobResourceBudget Estimate(JobRequest request)
    {
        var config = ServerConfig.Load();
        // PS-MEM-PEAK9: K = server.json cap or max(cfg, 18 GiB); H = 1.25 x measured (peak - open baseline) per action, 0 otherwise.
        var hardCap = config.LifecycleMemoryHardCapBytes ?? Math.Max(config.LifecycleMemoryCeilingBytes, 19_327_352_832L);
        var headroom = MeasuredHeadroomBytes(request.Action);
        if (request.Action == "project.review")
        {
            var views = request.Params.TryGetProperty("views", out var value) && value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 6;
            var retained = request.Params.TryGetProperty("retain_document_path", out var retain) && retain.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(retain.GetString());
            var expected = request.Params.TryGetProperty("expected_document_count", out var count) && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var supplied) ? supplied : 32;
            if (expected is < 1 or > 64)
                throw new ApiException(400, "DOCUMENT_BUDGET_INVALID", "project.review expected_document_count must be 1..64.");
            return new(expected, config.LifecycleMemoryCeilingBytes, views, 6, true, "project.review-v1 request/default + server.json", headroom, hardCap);
        }
        return new(DeclaredDocumentCount(request.Params), config.LifecycleMemoryCeilingBytes, 0, 1, false, "generic-native-action-v1 + server.json", headroom, hardCap);
    }
    /// <summary>Measured headroom: design.annotation_swap.apply peak - open baseline 10,803 MiB (par3 m1/m2/m5, max) x 1.25.</summary>
    internal static long MeasuredHeadroomBytes(string action) => action == "design.annotation_swap.apply" ? 13_504L * 1_048_576L : 0L;
    internal static object HealthSummary() => new { schema = "org.etch.document-lifecycle-health", version = "1.0.0", memory_ceiling_bytes = ServerConfig.LastGood(null!)?.LifecycleMemoryCeilingBytes, maximum_open_documents = ServerConfig.LastGood(null!)?.LifecycleMaximumOpenDocuments, worker_reload_budget = ReloadableWorkerHost.ReloadBudget, retained_worker_generations = ReloadableWorkerHost.RetainedContexts, reload_enabled = ReloadableWorkerHost.ReloadEnabled, reload_ceiling_disabled = ReloadableWorkerHost.ReloadCeilingDisabled, restart_required = ReloadableWorkerHost.RestartRequired, last_event = _lastEvent, startup_recovery = JobJournal.StartupRecovery, watchdog = WatchdogHealth(), authority = "native IClient server-module document census, atomic job journal, watchdog event ledger and config-bound resource/reload policy" };
    internal static void Publish(string kind, string jobId, object payload)
    {
        _lastEvent = new
        {
            kind,
            job_id = jobId,
            payload,
            observed_utc = DateTimeOffset.UtcNow
        };
        _dispatcher?.PublishHealthEvent(kind, payload);
    }
    internal static string ReceiptPath(string id)
    {
        var root = Path.Combine(ServerConfig.Root, "lifecycle");
        Directory.CreateDirectory(root);
        return Path.Combine(root, id + ".json");
    }
    internal static void WritePreflightFailure(ManagedJob job, JobResourceBudget budget, int openDocuments, long memory, JsonArray leases, List<object> findings)
    {
        var worker = ReloadableWorkerHost.BriefStatus();
        var report = new JsonObject
        {
            ["status"] = "failed",
            ["action"] = job.Action,
            ["worker"] = new JsonObject { { "sha256", string.IsNullOrWhiteSpace(worker.sha256) ? null : "sha256:" + worker.sha256 }, { "version", worker.version } },
            ["budget"] = new JsonObject { { "expected_document_count", budget.ExpectedDocumentCount }, { "memory_ceiling_bytes", budget.MemoryCeilingBytes }, { "config_ceiling_bytes", budget.MemoryCeilingBytes }, { "open_baseline_bytes", (long?)null }, { "headroom_bytes", budget.HeadroomBytes }, { "hard_cap_bytes", budget.HardCapBytes }, { "render_count", budget.RenderCount }, { "estimated_native_passes", budget.EstimatedNativePasses }, { "large_job", budget.LargeJob }, { "policy_source", budget.PolicySource } },
            ["actual"] = new JsonObject { { "initial_open_document_count", openDocuments }, { "job_opened_document_count", 0 }, { "peak_open_document_count_observed", openDocuments }, { "final_open_document_count", openDocuments }, { "peak_private_memory_bytes", memory }, { "render_count", 0 }, { "native_passes", 0 }, { "closed_document_count", 0 }, { "retained_document_count", 0 }, { "unexpected_document_count", 0 }, { "modified_job_owned_count", 0 }, { "modal_incident_count", DialogPolicyMonitor.HardStop ? 1 : 0 }, { "blocking_modal_incident_count", DialogPolicyMonitor.HardStop ? 1 : 0 } },
            ["leases"] = leases,
            ["findings"] = JsonSerializer.SerializeToNode(findings, JsonOptions.Default),
            ["restart_policy"] = new JsonObject { { "restart_required", ReloadableWorkerHost.RestartRequired || DocumentLifecycleSession.MemoryRestartPending || DocumentLifecycleCore.MemoryRestartArmed(memory, budget.HardCapBytes) }, { "memory_restart_required", DocumentLifecycleCore.MemoryRestartRequired(memory, budget.MemoryCeilingBytes) }, { "memory_restart_armed", DocumentLifecycleCore.MemoryRestartArmed(memory, budget.HardCapBytes) }, { "end_private_memory_bytes", memory }, { "retained_worker_generations", ReloadableWorkerHost.RetainedContexts }, { "reload_budget", ReloadableWorkerHost.ReloadBudget }, { "reload_enabled", ReloadableWorkerHost.ReloadEnabled }, { "reload_ceiling_disabled", ReloadableWorkerHost.ReloadCeilingDisabled }, { "memory_budget_exceeded", memory > budget.MemoryCeilingBytes }, { "permitted_causes", new JsonArray("configured-memory-budget", "configured-reload-budget", "receipted-native-instability") }, { "watchdog_maximum_restarts", ServerConfig.Load().WatchdogMaximumRestarts }, { "watchdog_window_minutes", ServerConfig.Load().WatchdogRestartWindowMinutes } },
            ["advisory"] = new JsonObject { { "job_id", job.Id }, { "request_sha256", job.RequestSha256 }, { "process_id", Environment.ProcessId }, { "completed_utc", DateTimeOffset.UtcNow.ToString("O") }, { "receipt_path", ReceiptPath(job.Id) } }
        };
        DocumentLifecycleCore.Stamp(report);
        ProviderDocuments.Write(ReceiptPath(job.Id), report);
        job.LifecycleReport = report;
        Publish("health.lifecycle.failed", job.Id, new
        {
            receipt_path = ReceiptPath(job.Id),
            content_hash = report["content_hash"]?.GetValue<string>(),
            phase = "preflight"
        });
    }
    private static int DeclaredDocumentCount(JsonElement value)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Walk(value, null);
        return paths.Count;
        void Walk(JsonElement node, string? key)
        {
            if (node.ValueKind == JsonValueKind.Object)
                foreach (var property in node.EnumerateObject())
                    Walk(property.Value, property.Name);
            else if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray())
                    Walk(item, key);
            else if (node.ValueKind == JsonValueKind.String && key?.Contains("path", StringComparison.OrdinalIgnoreCase) == true && (Path.GetExtension(node.GetString() ?? "").ToLowerInvariant() is ".schdoc" or ".schlib" or ".pcbdoc" or ".pcblib" or ".prjpcb" or ".prjhar" or ".outjob" or ".cam" or ".camdoc" or ".pcbdwf" or ".mbsdoc"))
                paths.Add(node.GetString()!);
        }
    }
    private static object WatchdogHealth()
    {
        var path = Path.Combine(InstanceConfiguration.WatchdogRoot, "state.json");
        try
        {
            if (!File.Exists(path))
                return new
                {
                    available = false,
                    path
                };
            var bytes = File.ReadAllBytes(path);
            var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            using var document = JsonDocument.Parse(bytes.AsMemory(offset));
            var root = document.RootElement;
            var events = root.TryGetProperty("events", out var values) && values.ValueKind == JsonValueKind.Array ? values.EnumerateArray().ToArray() : [];
            var restarts = events.Count(value => value.TryGetProperty("kind", out var kind) && kind.GetString() is "unexpected-exit" or "planned-recycle");
            var latest = events.Length == 0 ? default(JsonElement?) : events[^1].Clone();
            return new
            {
                available = true,
                path,
                event_count = events.Length,
                restart_event_count = restarts,
                latest_event = latest,
                policy = root.TryGetProperty("restart_policy", out var policy) ? policy.Clone() : default(JsonElement?)
            };
        }
        catch (Exception error) { return new { available = false, path, error = error.Message }; }
    }
}

internal static class InterlockedExtensions
{
    internal static void Max(ref long location, long value)
    {
        long current;
        while (value > (current = Interlocked.Read(ref location)) && Interlocked.CompareExchange(ref location, value, current) != current)
        {
        }
    }
}

/// <summary>
/// Daily work-root project documents kept open between jobs, so the next ECO or output run does
/// not reload them (Altium's comparator spent ~3 s per job re-reading the PCB).
/// Only one project stays warm. A warm document is closed at the start of the next job when its
/// file changed on disk (e.g. a newer staged copy), it has not been used for 30 minutes, or another
/// project warms up; a document with unsaved changes is never closed here.
/// </summary>
internal static class WarmDocuments
{
    private sealed record Entry(string Path, long Length, long LastWriteTicks, DateTimeOffset Since);
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(30);
    private static readonly string[] Actions = ["pcb.eco.plan", "pcb.eco_from_schematic", "outjob.run", "release.run"];

    internal static bool Eligible(string action, string path) => Actions.Contains(action) && ServerConfig.IsDailyWorkPath(path);

    internal static void Refresh(IClient client)
    {
        foreach (var entry in Entries.Values.ToArray())
        {
            var file = new FileInfo(entry.Path);
            var changed = !file.Exists || file.Length != entry.Length || file.LastWriteTimeUtc.Ticks != entry.LastWriteTicks;
            if (!changed && DateTimeOffset.UtcNow - entry.Since < MaximumAge)
                continue;
            Release(client, entry.Path);
        }
    }

    internal static void Keep(IClient client, IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0)
            return;
        var project = Path.GetDirectoryName(Path.GetFullPath(paths.First()));
        foreach (var entry in Entries.Values.ToArray())
            if (!string.Equals(Path.GetDirectoryName(entry.Path), project, StringComparison.OrdinalIgnoreCase))
                Release(client, entry.Path);
        foreach (var path in paths)
        {
            var file = new FileInfo(path);
            if (file.Exists)
                Entries[Path.GetFullPath(path)] = new(Path.GetFullPath(path), file.Length, file.LastWriteTimeUtc.Ticks, DateTimeOffset.UtcNow);
        }
    }

    private static void Release(IClient client, string path)
    {
        Entries.Remove(path);
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null && !document.GetModified())
            using (Prof.Span("document.close")) ForegroundLease.CloseDocument(client, document);
    }
}

/// <summary>
/// Altium side of DocumentHandoffCore: the documents a finished job kept open because another job for the same
/// document was already queued. A kept document is closed at the start of a job when it is stale (file content
/// changed, 30 minutes), when the job naming it is not a read that may use it, and on every dispatcher visit once no
/// queued job names it any more. A modified document is never closed here.
/// </summary>
internal static class DocumentHandoff
{
    internal static readonly DocumentHandoffStore Store = new();

    /// <summary>The queued jobs in queue order (set by the dispatcher).</summary>
    internal static Func<IReadOnlyList<QueuedDocumentJob>>? Queue;

    internal static IReadOnlyList<QueuedDocumentJob> Queued()
    {
        try { return Queue?.Invoke() ?? []; }
        catch { return []; }   // unknown queue: nothing is kept (fail closed)
    }

    internal static bool JobEligible(ManagedJob job) => job.SelfTest is null && DocumentHandoffCore.Eligible(job.Action, ReloadableWorkerHost.FindCapability(job.Action)?.Mutating != false);

    internal static bool LeavesViolations(ManagedJob job) => DocumentHandoffCore.ViolationsAfter(false, job.Action, Drc(job.Params));

    internal static bool Drc(JsonElement parameters) => parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("drc", out var value) && value.ValueKind == JsonValueKind.True;

    internal static IReadOnlyCollection<string> Paths(JsonElement parameters, string? action)
    {
        try { return DocumentLifecycleSession.DeclaredDocumentPaths(parameters, action); }
        catch { return []; }
    }

    /// <summary>Before a job's census: close kept documents that are stale, that this job names although it may not
    /// use a kept document (a write keeps its normal lease and lifecycle rules), or that nothing names any more.</summary>
    internal static void Refresh(IClient client, ManagedJob job, IReadOnlyCollection<string> jobPaths)
    {
        if (Store.Count == 0)
            return;
        var queue = Queued();
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in Store.Entries)
        {
            var namedByJob = jobPaths.Any(path => string.Equals(DocumentHandoffCore.Normalize(path), entry.Path, StringComparison.OrdinalIgnoreCase));
            var reason = Store.Stale(entry.Path, now) ? "stale"
                : namedByJob && (!JobEligible(job) || entry.Violations && !DocumentHandoffCore.ClearsViolationsFirst(job.Action, Drc(job.Params))) ? "next-job-not-a-read"
                : !namedByJob && DocumentHandoffCore.NextFor(entry.Path, queue) is null ? "queue-drained"
                : null;
            if (reason is not null)
                Release(client, entry.Path, reason);
        }
    }

    /// <summary>Dispatcher visit end: close every kept document no queued job names any more.</summary>
    internal static void Sweep(IClient client)
    {
        if (Store.Count == 0)
            return;
        var queue = Queued();
        foreach (var entry in Store.Entries)
            if (DocumentHandoffCore.NextFor(entry.Path, queue) is null)
                Release(client, entry.Path, "queue-drained");
    }

    private static void Release(IClient client, string path, string reason)
    {
        Store.Forget(path);
        var document = IClientHelper.GetDocumentByPath(client, path);
        var closed = false;
        if (document is not null && !document.GetModified())
        {
            using (Prof.Span("document.close")) ForegroundLease.CloseDocument(client, document);
            closed = IClientHelper.GetDocumentByPath(client, path) is null;
        }
        DocumentLifecycle.Publish("health.lifecycle.handoff_released", "", new
        {
            resource_hash = DocumentHandoffCore.ContentHash(path),
            reason,
            closed,
            was_open = document is not null
        });
    }
}
