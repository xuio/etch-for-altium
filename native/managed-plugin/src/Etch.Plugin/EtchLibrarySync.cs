using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// In-Altium document sync: save hooks and "Sync to etch" share one debounced
/// background pull. Failures go to receipts and the panel/status error state, never a
/// dialog. Self-writes are ignored. Export-on-save (server.json "exportOnSave", default
/// on) decides whether a GUI save pulls or only marks the document stale.
/// </summary>
internal static class EtchLibrarySync
{
    internal const string SyncCommand = "SyncToEtch";
    internal const string StatusCommand = "ShowEtchStatus";
    internal const int DebounceMs = ExportOnSaveCore.DebounceMs;
    /// <summary>A save-triggered pull starts only after this long without keyboard/mouse input.</summary>
    internal static readonly TimeSpan InputQuiet = TimeSpan.FromMilliseconds(1500);
    private static readonly HashSet<string> RuntimeKinds = new(
        ["schlib", "pcblib", "schdoc", "pcbdoc", "project", "draftsman", "workspace"], StringComparer.Ordinal);
    private static readonly SyncDebounceQueue<PendingPull> Pending = new();
    private static readonly ConcurrentDictionary<string, string> Running = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, LibraryStatus> Status = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, OpenSample> OpenSamples = new(StringComparer.OrdinalIgnoreCase);
    private static MainThreadDispatcher? _dispatcher;
    private static IClient? _client;
    private static EtchStatusPanel? _panel;

    internal static string ReceiptRoot => Path.Combine(ServerConfig.Root, "etch-sync");

    internal static void Attach(MainThreadDispatcher dispatcher, IClient client)
    {
        _dispatcher = dispatcher;
        _client = client;
    }

    /// <summary>Altium's cDocumentSaved notification (not raised by an etch job): mark the document stale.</summary>
    internal static void OnDocumentSaved(string path)
    {
        try
        {
            if (!IsManagedDocument(path))
                return;
            var full = Path.GetFullPath(path);
            var info = new FileInfo(full);
            var sha = HashFile(full);
            if (OpenSamples.TryGetValue(full, out var prior) && string.Equals(prior.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                return;                                     // same bytes as last seen: nothing new
            OpenSamples[full] = new OpenSample(false, sha, info.Length, info.LastWriteTimeUtc.Ticks);
            RequestPull(full, "save-notification", recycleAfter: false);
        }
        catch (Exception exception)
        {
            WriteReceipt(null, "notification-failed", exception.Message, null);
        }
    }

    // With the notification subscription live, the census poll is only a backstop (e.g. for a
    // project file written outside Altium); without it, it stays the primary save detector.
    private static readonly TimeSpan BackstopInterval = TimeSpan.FromSeconds(5);
    private static DateTimeOffset _lastPoll;

    // Altium's object model is single-threaded: HTTP threads (GET /v1/etch/status, POST /v1/etch/sync without
    // ?path=) read the focused document as the UI tick last saw it instead of asking DXPWorkSpace themselves.
    private static readonly TimeSpan FocusRefreshInterval = TimeSpan.FromMilliseconds(250);
    private static volatile string? _focusedPath;
    private static DateTimeOffset _lastFocusRefresh;

    /// <summary>UI thread only (dispatcher tick): refresh the focused-document cache the HTTP threads read.</summary>
    private static void RefreshFocusedPath()
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastFocusRefresh < FocusRefreshInterval)
            return;
        _lastFocusRefresh = now;
        _focusedPath = FocusedManagedDocumentPath();
    }

    internal static void PollOpenLibrarySaves()
    {
        try
        {
            RefreshFocusedPath();
            DrainDebounce();
            var client = _client;
            if (client is null || EtchSelfWriteGuard.IsActive)
                return;
            if (AltiumNotifications.Subscribed && DateTimeOffset.UtcNow - _lastPoll < BackstopInterval)
                return;
            _lastPoll = DateTimeOffset.UtcNow;
            foreach (var path in OpenManagedDocumentPaths(client))
            {
                if (!File.Exists(path))
                    continue;
                var modified = DocumentModified(client, path);
                var info = new FileInfo(path);
                var hasPrior = OpenSamples.TryGetValue(path, out var prior);
                var metadataChanged = !hasPrior || prior!.Length != info.Length || prior.LastWriteTicks != info.LastWriteTimeUtc.Ticks;
                var sha = metadataChanged || (hasPrior && prior!.Modified && !modified) ? HashFile(path) : prior!.Sha256;
                var sample = new OpenSample(modified, sha, info.Length, info.LastWriteTimeUtc.Ticks);
                if (hasPrior && sha.Length == 64 && !string.Equals(prior!.Sha256, sha, StringComparison.OrdinalIgnoreCase))
                {
                    var fileBackedEdge = (path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)
                        || path.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase)) && metadataChanged;
                    var documentEdge = prior.Modified && !modified;
                    if (fileBackedEdge || documentEdge)
                        RequestPull(path, fileBackedEdge ? "file-save-edge" : "save-edge", recycleAfter: false);
                }
                OpenSamples[path] = sample;
            }
        }
        catch (Exception exception)
        {
            WriteReceipt(null, "poll-failed", exception.Message, null);
        }
    }

    internal static void SyncFocused() => SyncFromUi(null);

    /// <summary>HTTP thread: queue the focused document as the UI tick last saw it (no Altium call here);
    /// the dispatcher tick drains the queue within 50 ms.</summary>
    internal static void QueueFocused()
    {
        var path = _focusedPath;
        if (path is null)
        {
            WriteReceipt(null, "sync-command-no-document", "Focused document or project is not enabled for managed sync.", null);
            return;
        }
        RequestPull(path, "command", recycleAfter: false, immediate: true);
    }

    /// <summary>UI-thread Sync (menu command, panel button): the selected panel row, else the focused document.
    /// Never an arbitrary tracked document.</summary>
    internal static void SyncFromUi(string? selectedPath)
    {
        try
        {
            var path = selectedPath ?? FocusedManagedDocumentPath();
            if (path is null)
            {
                WriteReceipt(null, "sync-command-no-document", "Focused document or project is not enabled for managed sync.", null);
                return;
            }
            RequestPull(path, "command", recycleAfter: false, immediate: true);
            DrainDebounce();
        }
        catch (Exception exception)
        {
            WriteReceipt(null, "sync-command-failed", exception.Message, null);
        }
    }

    // HTTP threads only queue: the dispatcher tick (UI thread) drains within 50 ms, so every Altium read
    // (document modified checks) stays on the UI thread.
    internal static void SyncPath(string path) =>
        RequestPull(ServerConfig.Load().RequireAllowedPath(path), "command", recycleAfter: false, immediate: true);   // F10: refuse outside the roots first

    internal static void ShowPanel()
    {
        try
        {
            _panel ??= new EtchStatusPanel();
            if (_panel.IsDisposed)
                _panel = new EtchStatusPanel();
            _panel.RefreshStatus();
            _panel.Show();
            _panel.BringToFront();
        }
        catch (Exception exception)
        {
            WriteReceipt(null, "panel-failed", exception.Message, null);
        }
    }

    internal static object StatusPayload()
    {
        var rows = Snapshot().Select(value => new
        {
            path = value.Path,
            kind = value.Kind,
            pull_action = value.PullAction,
            native_sha256 = value.NativeSha256,
            debounce_key = value.DebounceKey,
            state = value.State,
            source = value.Source,
            job_id = value.JobId,
            output_path = value.OutputPath,
            receipt_path = value.ReceiptPath,
            error = value.Error,
            note = value.Note,
            updated_utc = value.UpdatedUtc
        }).ToArray();
        var exportOnSave = ExportOnSave();
        return new
        {
            documents = rows,
            libraries = rows.Where(value => value.kind is "schlib" or "pcblib").ToArray(),
            focused = _focusedPath,                         // UI-tick cache: this runs on HTTP threads
            receipt_root = ReceiptRoot,
            export_on_save = new
            {
                enabled = exportOnSave.Enabled,
                source = exportOnSave.Source,
                key = ExportOnSaveCore.Key,
                config_path = SettingsPath,
                pending = Pending.Count,
                waiting_reason = _waitingReason
            }
        };
    }

    internal static IReadOnlyList<LibraryStatus> Snapshot() =>
        Status.Values.OrderBy(value => value.Path, StringComparer.OrdinalIgnoreCase).ToArray();

    internal static void UserSave(string path)
    {
        path = ServerConfig.Load().RequireAllowedPath(path);   // F10: refuse outside the roots before any file access
        if (!IsManagedDocument(path))
            throw new ApiException(404, "DOCUMENT_SYNC_NOT_ENABLED", path);
        var full = Path.GetFullPath(path);
        // This endpoint models an already-completed native save callback. It must
        // never reopen, focus, or resave the document; it only queues the pull.
        // Native notifications remain debounced, while this settled edge can run now.
        RequestPull(full, "save-edge", recycleAfter: false, immediate: true);
    }

    internal static void RequestPull(string path, string source, bool recycleAfter, bool immediate = false)
    {
        if (!IsManagedDocument(path))
            return;
        var full = Path.GetFullPath(path);
        var classification = ManagedDocumentSyncContract.Classify(full);
        var kind = classification["kind"]!.GetValue<string>();
        var pullAction = classification["pull_action"]!.GetValue<string>();
        var nativeSha256 = classification["native_sha256"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Managed save event has no native hash.");
        var debounceKey = classification["debounce_key"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Managed save event has no native-hash-bound debounce key.");
        var route = ExportOnSaveCore.Route(EtchSelfWriteGuard.IsSelfWrite(full), !immediate && ExportOnSave().Enabled, immediate);
        if (route == ExportOnSaveCore.Suppress)
        {
            var receipt = WriteReceipt(full, "self-write-suppressed", null, new JsonObject
            {
                ["kind"] = kind,
                ["pull_action"] = pullAction,
                ["native_sha256"] = nativeSha256,
                ["debounce_key"] = debounceKey,
                ["source"] = source
            });
            Status[full] = new LibraryStatus(full, kind, pullAction, nativeSha256, debounceKey,
                "self-write-suppressed", source, null, null, receipt, DateTimeOffset.UtcNow);
            return;
        }
        if (Status.TryGetValue(full, out var current)
            && current.DebounceKey == debounceKey
            && current.State is "queued" or "running" or "fresh")
            return;
        var note = "export-on-save is off: Sync to etch or the next etch pull exports it";
        if (route == ExportOnSaveCore.MarkStale)
        {
            // Export-on-save off: a GUI save only marks the document stale. The next etch
            // plan/pull re-observes it (cache keyed on the file hash). A save-triggered pull still
            // pending from before the switch is dropped; an explicit Sync stays queued.
            Pending.RemoveAutomatic(full);
            if (Pending.IsPending(full))
                return;
            Status.AddOrUpdate(full,
                _ => new LibraryStatus(full, kind, pullAction, nativeSha256, debounceKey, "stale", source, null, null, LastReceiptPath(full), DateTimeOffset.UtcNow, Note: note),
                (_, prior) => prior with { Kind = kind, PullAction = pullAction, NativeSha256 = nativeSha256, DebounceKey = debounceKey, State = "stale", Source = source, JobId = null, Error = null, Note = note, UpdatedUtc = DateTimeOffset.UtcNow });
            return;
        }
        // Export-on-save on (or an explicit sync): one pending pull per document, so a save
        // burst coalesces into one pull. A save-triggered pull waits for the debounce, for
        // the document's running pull, and for an idle host (HostBusy) before it starts.
        var ready = route == ExportOnSaveCore.PullNow ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow.AddMilliseconds(DebounceMs);
        Pending.Request(full, debounceKey, new PendingPull(full, kind, pullAction, nativeSha256, source, recycleAfter, ready, debounceKey),
            ready, automatic: route == ExportOnSaveCore.PullDebounced);
        Status.AddOrUpdate(full,
            _ => new LibraryStatus(full, kind, pullAction, nativeSha256, debounceKey, "queued", source, null, null, LastReceiptPath(full), DateTimeOffset.UtcNow),
            (_, prior) => prior with { Kind = kind, PullAction = pullAction, NativeSha256 = nativeSha256, DebounceKey = debounceKey, State = "queued", Source = source, JobId = null, Error = null, Note = null, UpdatedUtc = DateTimeOffset.UtcNow });
    }

    /// <summary>UI thread only (dispatcher tick, menu/panel Sync): starts due pulls.</summary>
    internal static void DrainDebounce()
    {
        if (Pending.Count == 0)
        {
            _waitingReason = null;
            ResetInputClock();
            return;
        }
        string? busy = null;
        var busyChecked = false;
        var client = _client;
        var (run, dropped, wait) = Pending.Take(DateTimeOffset.UtcNow, item =>
        {
            if (Running.ContainsKey(item.Path))
                return (PullHold.Wait, "previous pull of this document running");
            if (!item.Automatic)
                return (PullHold.Run, null);
            // Edited again after the save: the open document no longer equals the saved file. The
            // next save queues a fresh pull; until then it is stale.
            if (client is not null && DocumentModified(client, item.Path))
                return (PullHold.Drop, "unsaved edits since the save; the next save exports it");
            if (!busyChecked)
            {
                busy = HostBusyReason();
                busyChecked = true;
            }
            return busy is null ? (PullHold.Run, null) : (PullHold.Wait, busy);
        });
        _waitingReason = wait;
        foreach (var (item, reason) in dropped)
            Status.AddOrUpdate(item.Path,
                _ => new LibraryStatus(item.Path, item.Payload.Kind, item.Payload.PullAction, item.Payload.NativeSha256, item.Payload.DebounceKey, "stale", item.Payload.Source, null, null, LastReceiptPath(item.Path), DateTimeOffset.UtcNow, Note: reason),
                (_, prior) => prior with { State = "stale", JobId = null, Error = null, Note = reason, UpdatedUtc = DateTimeOffset.UtcNow });
        foreach (var item in run)
            Enqueue(item.Payload);
        if (Pending.Count == 0)
            ResetInputClock();
    }

    /// <summary>
    /// Why a save-triggered pull must wait, or null. It never fights a job: it waits while any dispatcher
    /// job runs or is queued (that job may hold the document), while etch writes, and while the operator
    /// is still typing or clicking (bounded: after MaxInputDeferral of continuous input it starts). The pull
    /// itself is a read-only job on Altium's main thread (Altium's object model is single-threaded).
    /// </summary>
    private static string? HostBusyReason()
    {
        if (EtchSelfWriteGuard.IsActive)
            return "self-write in progress";
        if (_dispatcher is not { } dispatcher || !dispatcher.DialogIsIdle)
            return "job running or queued";
        bool typing;
        try
        {
            typing = IdleRecycle.UserIdle() < InputQuiet;
        }
        catch (Exception)
        {
            typing = false;
        }
        lock (InputGate)
        {
            if (!typing)
            {
                _inputDeferredSince = null;
                return null;
            }
            _inputDeferredSince ??= DateTimeOffset.UtcNow;   // starts only once a pull is due (after the debounce)
            return DateTimeOffset.UtcNow - _inputDeferredSince.Value < MaxInputDeferral ? "operator typing" : null;
        }
    }

    private static void ResetInputClock()
    {
        lock (InputGate)
            _inputDeferredSince = null;
    }

    private static readonly TimeSpan MaxInputDeferral = TimeSpan.FromSeconds(10);
    private static readonly object InputGate = new();
    private static DateTimeOffset? _inputDeferredSince;
    private static volatile string? _waitingReason;

    private static void Enqueue(PendingPull pending)
    {
        var path = pending.Path;
        try
        {
            if (EtchSelfWriteGuard.IsSelfWrite(path))
                return;
            var dispatcher = _dispatcher ?? throw new InvalidOperationException("etch sync dispatcher is unavailable.");
            var target = BuildTarget(pending);
            var job = dispatcher.Enqueue(new JobRequest(target.PullAction,
                JsonSerializer.SerializeToElement(target.Parameters, JsonOptions.Default),
                "etch-sync-" + Guid.NewGuid().ToString("N")));
            Running[path] = job.Id;
            Status.AddOrUpdate(path,
                _ => new LibraryStatus(path, pending.Kind, target.PullAction, pending.NativeSha256, pending.DebounceKey, "running", pending.Source, job.Id, target.OutputPath, LastReceiptPath(path), DateTimeOffset.UtcNow),
                (_, current) => current with { State = "running", Source = pending.Source, JobId = job.Id, Error = null, OutputPath = target.OutputPath, UpdatedUtc = DateTimeOffset.UtcNow });
            _ = Task.Run(() => AwaitReceiptAsync(pending, target, job.Id));
        }
        catch (Exception exception)
        {
            Running.TryRemove(path, out _);
            var receipt = WriteReceipt(path, "enqueue-failed", exception.Message, new JsonObject
            {
                ["kind"] = pending.Kind,
                ["pull_action"] = pending.PullAction,
                ["native_sha256"] = pending.NativeSha256,
                ["debounce_key"] = pending.DebounceKey,
                ["source"] = pending.Source
            });
            Status[path] = new LibraryStatus(path, pending.Kind, pending.PullAction, pending.NativeSha256, pending.DebounceKey,
                "failed", pending.Source, null, null, receipt, DateTimeOffset.UtcNow, exception.Message);
        }
    }

    private static async Task AwaitReceiptAsync(PendingPull pending, SyncTarget target, string jobId)
    {
        var path = pending.Path;
        try
        {
            var dispatcher = _dispatcher;
            if (dispatcher is null)
                return;
            ManagedJob? job = null;
            for (var attempt = 0; attempt < 3600; attempt++)
            {
                job = dispatcher.Get(jobId);
                if (job is not null && job.Status is "succeeded" or "failed" or "canceled" or "interrupted")
                    break;
                await Task.Delay(250).ConfigureAwait(false);
            }
            var currentSha256 = File.Exists(path) ? HashFile(path) : null;
            var sourceStillCurrent = string.Equals(currentSha256, pending.NativeSha256, StringComparison.OrdinalIgnoreCase);
            var succeeded = job?.Status == "succeeded";
            var ok = succeeded && sourceStillCurrent;
            // "Not exportable right now" (edited again after the save, an open library that cannot be read in
            // place) is stale with a reason, not a failure; a newer pending pull keeps the row queued.
            var deferred = !succeeded && ExportOnSaveCore.IsDeferral(job?.Error?.Code);
            var state = ok ? "fresh" : succeeded || deferred ? "stale" : "failed";
            if (state == "stale" && Pending.IsPending(path))
                state = "queued";
            var error = ok ? null : succeeded ? "Native document hash changed before freshness publication." : job?.Error?.Message ?? job?.Status ?? "timeout";
            var receipt = WriteReceipt(path, ok ? "pulled" : succeeded ? "source-changed-during-pull" : (job?.Status ?? "timeout"),
                error, new JsonObject
                {
                    ["job_id"] = jobId,
                    ["kind"] = pending.Kind,
                    ["pull_action"] = target.PullAction,
                    ["source"] = pending.Source,
                    ["source_native_sha256"] = pending.NativeSha256,
                    ["current_native_sha256"] = currentSha256,
                    ["debounce_key"] = pending.DebounceKey,
                    ["output_path"] = target.OutputPath,
                    ["output_sha256"] = OutputIdentity(target.OutputPath),
                    ["job_status"] = job?.Status,
                    ["recycle_after"] = false
                });
            Status[path] = new LibraryStatus(path, pending.Kind, target.PullAction, currentSha256 ?? pending.NativeSha256, pending.DebounceKey,
                state, pending.Source, jobId, target.OutputPath, receipt, DateTimeOffset.UtcNow, state == "failed" ? error : null, state == "stale" ? error : null);
        }
        catch (Exception exception)
        {
            var receipt = WriteReceipt(path, "await-failed", exception.Message, null);
            Status.AddOrUpdate(path,
                _ => new LibraryStatus(path, pending.Kind, target.PullAction, pending.NativeSha256, pending.DebounceKey, "failed", pending.Source, jobId, target.OutputPath, receipt, DateTimeOffset.UtcNow, exception.Message),
                (_, current) => current with { State = "failed", ReceiptPath = receipt, Error = exception.Message, UpdatedUtc = DateTimeOffset.UtcNow });
        }
        finally
        {
            Running.TryRemove(path, out _);   // the UI tick starts any pull that waited for this one
        }
    }

    private static SyncTarget BuildTarget(PendingPull pending)
    {
        var path = pending.Path;
        var assets = DefaultAssetDirectory(path);
        var observed = Path.Combine(assets, ".provider-cache", "observed");
        Directory.CreateDirectory(observed);
        return pending.Kind switch
        {
            "pcblib" or "schlib" => LibraryTarget(pending, assets, observed),
            "schdoc" => new SyncTarget("schematic.refresh", Path.Combine(observed, "latest.bundle.json"), new JsonObject
            {
                ["path"] = path,
                ["bundle_path"] = Path.Combine(observed, "latest.bundle.json"),
                ["capture"] = false,
                ["require_complete"] = true
            }),
            "pcbdoc" => new SyncTarget("design.pcb.pull", Path.Combine(observed, "pcb-ir"), new JsonObject
            {
                ["path"] = path,
                ["output_directory"] = Path.Combine(observed, "pcb-ir"),
                ["snapshot_path"] = Path.Combine(observed, "pcb-native-snapshot.json")
            }),
            "project" => new SyncTarget("project.snapshot", Path.Combine(observed, "project.snapshot.json"), new JsonObject
            {
                ["project_path"] = path,
                ["compile"] = true,
                ["artifact_path"] = Path.Combine(observed, "project.snapshot.json")
            }),
            "draftsman" => new SyncTarget("design.draftsman.pull", Path.Combine(observed, "draftsman-ir"), new JsonObject
            {
                ["path"] = path,
                ["output_directory"] = Path.Combine(observed, "draftsman-ir"),
                ["snapshot_path"] = Path.Combine(observed, "draftsman-native-snapshot.json")
            }),
            "workspace" => new SyncTarget("design.workspace.pull", Path.Combine(observed, "workspace-ir"), new JsonObject
            {
                ["path"] = path,
                ["output_directory"] = Path.Combine(observed, "workspace-ir"),
                ["snapshot_path"] = Path.Combine(observed, "workspace-native-snapshot.json")
            }),
            _ => throw new ApiException(409, "DOCUMENT_SYNC_KIND_NOT_ENABLED", pending.Kind)
        };
    }

    private static SyncTarget LibraryTarget(PendingPull pending, string assets, string observed)
    {
        var bundle = Path.Combine(observed, "latest.bundle.json");
        var parameters = new JsonObject
        {
            ["path"] = pending.Path,
            ["bundle_path"] = bundle,
            ["asset_directory"] = assets,
            ["require_complete"] = true,
            ["recycle_after"] = pending.RecycleAfter
        };
        if (pending.Kind == "pcblib" && TryLayerProfile(out var profile))
        {
            parameters["layer_profile"] = profile;
            parameters["require_layer_profile"] = true;
        }
        return new SyncTarget("library.refresh", bundle, parameters);
    }

    internal static string? FocusedLibraryPath() => FocusedManagedDocumentPath();

    internal static string? FocusedManagedDocumentPath()
    {
        try
        {
            var workspace = DXP.GlobalVars.DXPWorkSpace;
            if (workspace is null)
                return null;
            var typed = (IWorkspace)(object)workspace;
            var focused = IWorkspaceHelper.DM_FocusedDocument(typed);
            var path = focused?.DM_FullPath();
            if (path is not null && IsManagedDocument(path))
                return Path.GetFullPath(path);
            var projectPath = IWorkspaceHelper.DM_FocusedProject(typed)?.DM_ProjectFullPath();
            return projectPath is not null && IsManagedDocument(projectPath) ? Path.GetFullPath(projectPath) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IEnumerable<string> OpenManagedDocumentPaths(IClient client)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var focused = FocusedManagedDocumentPath();
        if (focused is not null)
            paths.Add(focused);
        try
        {
            var workspace = DXP.GlobalVars.DXPWorkSpace;
            if (workspace is null)
                return paths;
            var ws = (IWorkspace)(object)workspace;
            for (var projectIndex = 0; projectIndex < ws.DM_ProjectCount(); projectIndex++)
            {
                var project = IWorkspaceHelper.DM_Projects(ws, projectIndex);
                if (project is null)
                    continue;
                var projectPath = project.DM_ProjectFullPath();
                if (!string.IsNullOrWhiteSpace(projectPath) && IsManagedDocument(projectPath))
                    paths.Add(Path.GetFullPath(projectPath));
                for (var documentIndex = 0; documentIndex < project.DM_LogicalDocumentCount(); documentIndex++)
                {
                    var logical = IProjectHelper.DM_LogicalDocuments(project, documentIndex);
                    if (logical is null || !logical.DM_DocumentIsLoaded())
                        continue;
                    var path = logical.DM_FullPath();
                    if (!string.IsNullOrWhiteSpace(path) && IsManagedDocument(path))
                        paths.Add(Path.GetFullPath(path));
                }
            }
        }
        catch (Exception)
        {
            // Workspace inventory is best-effort; the focused document still syncs.
        }
        foreach (var known in Status.Keys)
            if ((IClientHelper.GetDocumentByPath(client, known) is not null
                || known.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase)
                || known.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase)) && IsManagedDocument(known))
                paths.Add(known);
        return paths;
    }

    private static bool DocumentModified(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null)
            return document.GetModified();
        if (path.EndsWith(".DsnWrk", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!path.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            return false;
        var workspace = (IWorkspace?)(object?)DXP.GlobalVars.DXPWorkSpace;
        if (workspace is null)
            return false;
        for (var index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = IWorkspaceHelper.DM_Projects(workspace, index);
            if (project is not null && PathsEqual(project.DM_ProjectFullPath(), path))
                return IProjectHelper.DM_ServerDocument(project)?.GetModified() == true;
        }
        return false;
    }

    internal static bool IsManagedLibrary(string path)
    {
        if (!IsManagedDocument(path))
            return false;
        var extension = Path.GetExtension(path);
        return extension.Equals(".PcbLib", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".SchLib", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsManagedDocument(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        // F10: the allowed-root check runs before ANY filesystem access, so a caller path outside the roots
        // (e.g. a UNC path, which would make Windows authenticate to that host) is never touched.
        try
        {
            ServerConfig.Load().RequireAllowedPath(path);
        }
        catch (ApiException)
        {
            return false;
        }
        return File.Exists(path)
            && ManagedDocumentSyncContract.TryClassify(path, out var kind, out var managed)
            && managed && RuntimeKinds.Contains(kind);
    }

    private static string DefaultAssetDirectory(string path) =>
        Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".assets");

    private static bool TryLayerProfile(out JsonNode profile)
    {
        profile = new JsonObject();
        // Optional fallback: ETCH_LAYER_PROFILE, else the monorepo host's fixture files (LegacyNames; none in a public build).
        var candidate = new[] { Environment.GetEnvironmentVariable("ETCH_LAYER_PROFILE") }.Concat(LegacyNames.LayerProfileFiles)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .FirstOrDefault(File.Exists);
        if (candidate is null)
            return false;
        try
        {
            profile = JsonNode.Parse(File.ReadAllText(candidate)) ?? new JsonObject();
            return profile is JsonObject;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static string SettingsPath => Path.Combine(ServerConfig.Root, "server.json");
    private static readonly object SettingGate = new();
    private static (DateTime WriteUtc, long Length, ExportOnSaveState State)? _setting;

    /// <summary>The export-on-save setting of this instance's server.json, re-read when the file changes.</summary>
    internal static ExportOnSaveState ExportOnSave()
    {
        try
        {
            var info = new FileInfo(SettingsPath);
            if (!info.Exists)
                return new ExportOnSaveState(true, "default");
            lock (SettingGate)
            {
                if (_setting is { } cached && cached.WriteUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
                    return cached.State;
                var (enabled, source) = ExportOnSaveCore.Read(File.ReadAllText(SettingsPath));
                var state = new ExportOnSaveState(enabled, source);
                _setting = (info.LastWriteTimeUtc, info.Length, state);
                return state;
            }
        }
        catch (Exception)
        {
            return _setting?.State ?? new ExportOnSaveState(true, "default-unreadable");
        }
    }

    /// <summary>
    /// Persist export-on-save in this instance's server.json, following the host writers' conventions: only
    /// that key changes; the result must pass the fail-closed ServerConfig validation; a temporary file in the
    /// same folder replaces the original through File.Replace (keeps its explicit ACL and owner) only while the
    /// file still has the bytes it was patched from (a concurrent writer wins and is re-read); short async
    /// retries. Takes effect on the next save; no restart.
    /// </summary>
    internal static async Task<ExportOnSaveState> SetExportOnSaveAsync(bool enabled)
    {
        var path = SettingsPath;
        Exception? last = null;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(40 * attempt).ConfigureAwait(false);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var original = File.ReadAllText(path);
                var text = ExportOnSaveCore.Write(original, enabled);
                _ = ServerConfig.FromText(text);
                File.WriteAllText(temporary, text, new UTF8Encoding(false));
                if (!string.Equals(HashText(File.ReadAllText(path)), HashText(original), StringComparison.Ordinal))
                {
                    last = new IOException("server.json changed while the setting was written; retrying on the new contents.");
                    continue;
                }
                File.Replace(temporary, path, null);
                lock (SettingGate)
                    _setting = null;
                var state = ExportOnSave();
                WriteReceipt(null, "export-on-save-set", null, new JsonObject { ["enabled"] = state.Enabled, ["source"] = state.Source, ["attempts"] = attempt + 1 });
                return state;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                last = exception;
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (Exception) { }
            }
        }
        throw new IOException("export-on-save was not written: " + (last?.Message ?? "unknown"), last);
    }

    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string WriteReceipt(string? path, string status, string? error, JsonObject? extra)
    {
        Directory.CreateDirectory(ReceiptRoot);
        var file = Path.Combine(ReceiptRoot, DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + "-" +
            (path is null ? "sync" : Path.GetFileNameWithoutExtension(path)) + ".json");
        var payload = new JsonObject
        {
            ["schema"] = "org.etch.document-sync-receipt",
            ["version"] = "2.0.0",
            ["status"] = status,
            ["path"] = path,
            ["error"] = error,
            ["utc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["authority"] = "in-Altium typed document sync; failures stay on receipts, not UI"
        };
        if (extra is not null)
            foreach (var property in extra)
                payload[property.Key] = property.Value?.DeepClone();
        var temporary = file + ".tmp";
        File.WriteAllText(temporary, payload.ToJsonString(JsonOptions.Indented), new UTF8Encoding(false));
        File.Move(temporary, file, true);
        return file;
    }

    internal static string? LastReceiptPath(string path) =>
        Directory.Exists(ReceiptRoot)
            ? Directory.GetFiles(ReceiptRoot, "*-" + Path.GetFileNameWithoutExtension(path) + ".json")
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string? OutputIdentity(string path)
    {
        if (File.Exists(path))
            return HashFile(path);
        var manifest = Path.Combine(path, "manifest.json");
        return File.Exists(manifest) ? HashFile(manifest) : null;
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    }

    internal static void NoteManagedWrites(JsonElement parameters)
    {
        try
        {
            NoteManagedWrites(parameters, null);
        }
        catch (Exception exception) { WriteReceipt(null, "self-write-note-failed", exception.Message, null); }
    }

    private static void NoteManagedWrites(JsonElement value, string? propertyName)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
                NoteManagedWrites(property.Value, property.Name);
            return;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                NoteManagedWrites(item, propertyName);
            return;
        }
        if (value.ValueKind != JsonValueKind.String || propertyName is null
            || !propertyName.Contains("path", StringComparison.OrdinalIgnoreCase))
            return;
        var candidate = value.GetString();
        if (!string.IsNullOrWhiteSpace(candidate) && IsManagedDocument(candidate))
            EtchSelfWriteGuard.Note(candidate);
    }

    private sealed record PendingPull(string Path, string Kind, string PullAction, string NativeSha256, string Source, bool RecycleAfter, DateTimeOffset ReadyUtc, string DebounceKey);
    private sealed record SyncTarget(string PullAction, string OutputPath, JsonObject Parameters);
    private sealed record OpenSample(bool Modified, string Sha256, long Length, long LastWriteTicks);
    internal sealed record LibraryStatus(string Path, string Kind, string PullAction, string NativeSha256, string DebounceKey, string State, string Source, string? JobId, string? OutputPath, string? ReceiptPath, DateTimeOffset UpdatedUtc, string? Error = null, string? Note = null);
    internal sealed record ExportOnSaveState(bool Enabled, string Source);
}
