using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using DXP;

namespace Etch.Plugin;

/// <summary>Altium server module hosting the authenticated managed HTTP API.</summary>
public sealed class AutomationModule : ServerModule
{
    private static readonly DateTimeOffset LoadedUtc = DateTimeOffset.UtcNow;
    private static ManagedHttpHost? _httpHost;
    private static MainThreadDispatcher? _dispatcher;
    private static DispatcherTimer? _dispatchTimer;
    private static Dispatcher? _uiDispatcher;
    private static FileStream? _instanceLease;
    private static int _exclusiveOperations;
    private static IClient? _client;
    internal static AutomationModule? Instance
    {
        get; private set;
    }

    /// <summary>Creates the module and starts the in-process HTTP service.</summary>
    public AutomationModule(IClient client) : base(client, "Etch.Plugin")
    {
        Instance = this;
        _client = client;
        _uiDispatcher = Dispatcher.CurrentDispatcher;
        try
        {
            _instanceLease ??= InstanceConfiguration.AcquireLease(ServerConfig.Root);
            // A missing default server.json is generated here; an INVALID one no longer stops startup: the HTTP host
            // starts closed and reports CONFIG_INVALID on health (ServerConfig.StartupConfig).
            try { _ = ServerConfig.Load(); }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException) { WriteDiagnostic("server-config-invalid-at-start", ex.Message); }
            WriteLoadMarker();
            _dispatcher ??= new MainThreadDispatcher(client);
            DialogPolicyMonitor.Initialize(_dispatcher);
            var dialogCanaryRequest = Path.Combine(ServerConfig.Root, "dialog-policy-observation-canary.requested");
            if (File.Exists(dialogCanaryRequest))
            {
                var active = Path.Combine(ServerConfig.Root, "dialog-policy-observation-canary.active");
                File.Move(dialogCanaryRequest, active, true);
                try
                {
                    DXP.Utils.ShowInfo("ETCH_M17B_ACCESSIBLE_MESSAGE_CANARY", "Information");
                }
                finally { File.Delete(active); }
            }
            EtchLibrarySync.Attach(_dispatcher, client);
            JobErrorLog.Prune();   // job error log retention (logs\jobs); never throws
            ReloadableWorkerHost.Initialize(client, _uiDispatcher);
            try { _ = AltiumCompat.Current(); }   // the Altium surface probe at host load (cached per worker generation)
            catch (Exception ex) { WriteDiagnostic("altium-surface-probe-error", ex.ToString()); }
            if (_dispatchTimer is null)
            {
                _dispatchTimer = new DispatcherTimer(DispatcherPriority.Normal)
                {
                    Interval = TimeSpan.FromMilliseconds(50)
                };
                _dispatchTimer.Tick += (_, _) =>
                {
                    try
                    {
                        _dispatcher?.SampleUiState();
                        _dispatcher?.DrainOne();
                        if (_dispatcher is not null)
                            EngineWarmUp.Tick(client, _dispatcher);   // once per Altium session, when idle
                        EtchLibrarySync.PollOpenLibrarySaves();
                        AltiumNotifications.Tick(client, _dispatcher);
                        AltiumCompatNotifier.Tick(_dispatcher);   // one-time new-Altium-version line (Messages + etch panel)
                        if (_dispatcher is not null)
                            IdleRecycle.Tick(_dispatcher, client);
                    }
                    catch (Exception ex) { WriteDiagnostic("dispatcher-timer-error", ex.ToString()); }
                };
                _dispatchTimer.Start();
            }
            _httpHost ??= ManagedHttpHost.Start(_dispatcher);
        }
        catch (Exception ex)
        {
            if (_instanceLease is not null) WriteDiagnostic("http-start-error", ex.ToString());
            else System.Diagnostics.Trace.WriteLine("Etch instance startup denied before markers/shadow cleanup: " + ex);
        }
        // The docked "etch" panel (Panels list, like Properties). Never throws; on failure the menu opens the floating window.
        if (_instanceLease is not null)
        {
            EtchPanel.Register(this, client);
            EtchPanel.StartPlacement();
        }
    }


    /// <summary>Called (by reflection) by the registered build when THIS copy was loaded as a per-instance host build and
    /// its start failed after the constructor began: releases the instance lease, the HTTP listener and the dispatch
    /// timer so the registered build can start in its place (see HostPin).</summary>
    internal static void AbandonFailedStart()
    {
        // Each release runs even when an earlier one throws (the lease last: a kept lease denies the registered build).
        try { _dispatchTimer?.Stop(); }
        finally
        {
            _dispatchTimer = null;
            try { _httpHost?.Dispose(); }
            finally
            {
                _httpHost = null;
                try { _instanceLease?.Dispose(); }
                finally { _instanceLease = null; }
            }
        }
    }

    /// <inheritdoc />
    protected override ServerDocument? NewDocumentInstance(string documentKind, string fileName) => null;

    /// <inheritdoc />
    protected override IServerView? CreateServerViewImpl(string argName)
    {
        try { return EtchPanel.Find(argName) ?? base.CreateServerViewImpl(argName); }
        catch (Exception ex)
        {
            WriteDiagnostic("etch-panel-view-error", ex.ToString());
            return null;
        }
    }

    /// <inheritdoc />
    protected override void InitializeCommands()
    {
        try
        {
            base.InitializeCommands();
        }
        catch (Exception ex) { WriteDiagnostic("command-base-init-error", ex.ToString()); }
        try
        {
            if (CommandLauncher is CommandLauncher launcher)
            {
                launcher.RegisterCommand(EtchLibrarySync.SyncCommand, OnSyncToEtch, GetSyncToEtchState);
                launcher.RegisterCommand(EtchLibrarySync.StatusCommand, OnShowEtchStatus, GetShowEtchStatusState);
            }
        }
        catch (Exception ex)
        {
            WriteDiagnostic("command-register-error", ex.ToString());
        }
    }

    /// <inheritdoc />
    protected override void ApplicationIdleImpl()
    {
        try
        {
            _dispatcher?.SampleUiState();
            _dispatcher?.DrainOne();
            EtchLibrarySync.PollOpenLibrarySaves();
        }
        catch (Exception ex) { WriteDiagnostic("dispatcher-error", ex.ToString()); }
    }

    private static void OnSyncToEtch(IServerDocumentView? view, ref string parameters)
    {
        _ = view;
        _ = parameters;
        try
        {
            EtchLibrarySync.SyncFocused();
        }
        catch (Exception ex) { EtchLibrarySync.WriteReceipt(null, "command-failed", ex.Message, null); }
    }

    private static void GetSyncToEtchState(IServerDocumentView? view, ref string parameters, ref bool enabled, ref bool @checked, ref bool visible, ref string caption, ref string imageFile)
    {
        _ = view;
        _ = parameters;
        _ = imageFile;
        enabled = true;
        @checked = false;
        visible = true;
        caption = "Sync to etch";
    }

    private static void OnShowEtchStatus(IServerDocumentView? view, ref string parameters)
    {
        _ = view;
        _ = parameters;
        try
        {
            // The docked etch panel; the floating window only when the panel is not available on this Altium.
            if (!EtchPanel.Show(_client))
                EtchLibrarySync.ShowPanel();
        }
        catch (Exception ex) { EtchLibrarySync.WriteReceipt(null, "panel-command-failed", ex.Message, null); }
    }

    private static void GetShowEtchStatusState(IServerDocumentView? view, ref string parameters, ref bool enabled, ref bool @checked, ref bool visible, ref string caption, ref string imageFile)
    {
        _ = view;
        _ = parameters;
        _ = imageFile;
        enabled = true;
        @checked = false;
        visible = true;
        caption = "etch status";
    }

    private static void WriteLoadMarker() => WriteDiagnostic("loaded", JsonSerializer.Serialize(new
    {
        schema = "org.etch.altium-managed-plugin-load",
        version = "1.0.0",
        status = "ok",
        process_id = Environment.ProcessId,
        instance_id = ServerConfig.InstanceId,
        process_name = Process.GetCurrentProcess().ProcessName,
        loaded_utc = LoadedUtc
    }));

    internal static void WriteDiagnostic(string name, string content)
    {
        // Atomic (temp + move) and no-follow: a reader never sees a half-written file, and a linked folder or target is refused.
        Etch.ProviderData.AtomicDiagnosticFile.Write(ServerConfig.Root, $"{name}.txt", content);
    }

    internal static T InvokeOnMainThread<T>(Func<T> operation)
    {
        var dispatcher = _uiDispatcher ?? throw new InvalidOperationException("Altium UI dispatcher is unavailable.");
        return dispatcher.CheckAccess() ? operation() : dispatcher.Invoke(operation, DispatcherPriority.Send);
    }

    /// <summary>True on Altium's UI thread (the etch panel's pause switch checks it).</summary>
    internal static bool IsUiThread => _uiDispatcher?.CheckAccess() == true;
    internal static string HttpState => ServerConfig.IsInvalid ? "config invalid" : _httpHost is null ? "HTTP not started" : "HTTP listening";
    internal static bool HasExclusiveOperation => Volatile.Read(ref _exclusiveOperations) > 0;
    // Action sources are linked into both assemblies. Worker builds publish the
    // detailed phase; in the stable host it only feeds the running job's progress.
    internal static void ReportActivity(string phase, string? message = null, double? completed = null, double? total = null, object? details = null)
    {
        _ = details;
        JobProgress.FromActivity(phase, message, completed, total);
    }
    /// <summary>The job dispatcher (the etch panel's Running section reads it); null before the module starts it.</summary>
    internal static MainThreadDispatcher? JobDispatcher => _dispatcher;
    // WorkspaceActions is compiled into the host too, but only the reloadable worker tracks the invocation document census.
    internal static bool WasDocumentOpenAtInvocation(string path) => throw new InvalidOperationException("Worker invocation document census is unavailable in the host.");
    internal static void LeaseDocumentPaths(string[] paths) => DocumentLifecycleSession.LeaseDocumentPaths(paths);
    /// <summary>PS-MEM-PEAK10 (c): native-pass boundary; over the lifecycle hard cap K the action aborts with 507.</summary>
    internal static void MemoryBoundary()
    {
        try { DocumentLifecycleSession.LeaseDocumentPaths([]); }
        catch (InsufficientMemoryException error) { throw new ApiException(507, Etch.ProviderData.DocumentLifecycleCore.HardCapAbortCode, error.Message, new { actual = error.Data["actual"], maximum = error.Data["maximum"] }, error); }
    }
    internal static void RetainNativeDependencyPaths(string[] paths) => DocumentLifecycleSession.RetainNativeDependencyPaths(paths);
    internal static object? OwnCommandLauncher => Instance?.CommandLauncher;
    internal static IntPtr MainWindowHandle => _uiDispatcher is null ? IntPtr.Zero : Process.GetCurrentProcess().MainWindowHandle;
    internal static IDisposable BeginExclusiveOperation(string name)
    {
        if (Interlocked.CompareExchange(ref _exclusiveOperations, 1, 0) != 0)
            throw new ApiException(409, "ALTIUM_EXCLUSIVE_OPERATION_ACTIVE", "Another asynchronous native Altium operation is already active.", new
            {
                requested = name
            });
        return new ExclusiveLease();
    }
    private sealed class ExclusiveLease : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Volatile.Write(ref _exclusiveOperations, 0);
        }
    }
}
