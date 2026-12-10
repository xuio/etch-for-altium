using System.Text.Json;
using System.Windows.Threading;
using System.IO;
using DXP;

namespace Etch.Plugin;

internal sealed record WorkerActivityState(string Phase, string? Message, double? Completed, double? Total, string? PreviousPhase, DateTimeOffset UpdatedUtc, object? Details);

/// <summary>Worker-local facade for services owned by the stable extension.</summary>
internal static class AutomationModule
{
    private static Dispatcher? _dispatcher;
    private static IClient? _client;
    private static Action<string[]>? _documentLeaseRegistrar;
    private static Action<string[]>? _nativeDependencyRetentionRegistrar;
    private static HashSet<string>? _openAtInvocation;
    private static int _exclusiveOperations;
    // 1 between BeginInvocation and EndInvocation. An exclusive (asynchronous) operation can outlive its invocation; the
    // last of the two to finish clears the invocation state, and a lease never clears the state of a newer invocation.
    private static int _invocationActive;
    private static WorkerActivityState _activity = new("idle", null, null, null, null, DateTimeOffset.UtcNow, null);

    internal static void BeginInvocation(IClient client, Dispatcher dispatcher, Action<string[]> documentLeaseRegistrar, Action<string[]> nativeDependencyRetentionRegistrar)
    {
        Interlocked.Exchange(ref _invocationActive, 1);
        _client = client;
        _dispatcher = dispatcher;
        _documentLeaseRegistrar = documentLeaseRegistrar;
        _nativeDependencyRetentionRegistrar = nativeDependencyRetentionRegistrar;
        _openAtInvocation = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
            {
                var path = module.GetDocuments(documentIndex)?.GetFileName();
                if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                    _openAtInvocation.Add(Path.GetFullPath(path));
            }
        }
        ReportActivity("dispatch", null, null, null);
    }
    internal static void EndInvocation()
    {
        Interlocked.Exchange(ref _invocationActive, 0);
        if (!HasExclusiveOperation)
        {
            ReportActivity("idle", null, null, null);
            ClearInvocationState();
        }
    }
    internal static void ShutdownWorker() => ClearInvocationState();
    private static void ClearInvocationState()
    {
        _client = null;
        _dispatcher = null;
        _documentLeaseRegistrar = null;
        _nativeDependencyRetentionRegistrar = null;
        _openAtInvocation = null;
    }
    internal static bool WasDocumentOpenAtInvocation(string path) => _openAtInvocation?.Contains(Path.GetFullPath(path)) ?? throw new InvalidOperationException("Worker invocation document census is unavailable.");
    internal static object? OwnCommandLauncher => _client is null ? null : IClientHelper.GetCommandLauncher(_client);
    internal static IntPtr MainWindowHandle => _client is null ? IntPtr.Zero : (IntPtr)IClientHelper.GetRealMainWindowHandle(_client);
    internal static bool HasExclusiveOperation => Volatile.Read(ref _exclusiveOperations) > 0;
    internal static void ReportActivity(string phase, string? message = null, double? completed = null, double? total = null, object? details = null)
    {
        using var profSpan = Prof.Span("job.report_activity");
        var previous = Volatile.Read(ref _activity);
        Volatile.Write(ref _activity, new(phase, message, completed, total, previous.Phase, DateTimeOffset.UtcNow, details));
        // Every activity report is also the running job's progress (panel, job status route, CLI, MCP).
        JobProgress.FromActivity(phase, message, completed, total);
    }
    internal static void LeaseDocumentPaths(string[] paths) => (_documentLeaseRegistrar ?? throw new InvalidOperationException("Native document lease registrar is unavailable."))(paths);
    /// <summary>PS-MEM-PEAK10 (c): native-pass boundary through the existing lease delegate (an empty lease; no new
    /// host/worker bridge). The host throws a BCL InsufficientMemoryException over the hard cap K; here it becomes 507.</summary>
    internal static void MemoryBoundary()
    {
        try { LeaseDocumentPaths([]); }
        catch (InsufficientMemoryException error) { throw new ApiException(507, Etch.ProviderData.DocumentLifecycleCore.HardCapAbortCode, error.Message, new { actual = error.Data["actual"], maximum = error.Data["maximum"] }, error); }
    }
    internal static void RetainNativeDependencyPaths(string[] paths) => (_nativeDependencyRetentionRegistrar ?? throw new InvalidOperationException("Native dependency retention registrar is unavailable."))(paths);
    internal static WorkerActivityState ActivityStatus() => Volatile.Read(ref _activity);
    internal static T InvokeOnMainThread<T>(Func<T> operation)
    {
        var dispatcher = _dispatcher ?? throw new InvalidOperationException("Altium UI dispatcher is unavailable.");
        return dispatcher.CheckAccess() ? operation() : dispatcher.Invoke(operation, DispatcherPriority.Send);
    }
    internal static IDisposable BeginExclusiveOperation(string name)
    {
        if (Interlocked.CompareExchange(ref _exclusiveOperations, 1, 0) != 0)
            throw new ApiException(409, "ALTIUM_EXCLUSIVE_OPERATION_ACTIVE", "Another asynchronous native Altium operation is already active.", new
            {
                requested = name
            });
        return new ExclusiveLease();
    }
    internal static void WriteDiagnostic(string name, string content)
    {
        // Atomic (temp + move) and no-follow: a reader never sees a half-written file, and a linked folder or target is refused.
        Etch.ProviderData.AtomicDiagnosticFile.Write(ServerConfig.Root, $"{name}.txt", content);
    }
    private sealed class ExclusiveLease : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            Interlocked.Exchange(ref _exclusiveOperations, 0);
            // The invocation already ended (EndInvocation kept its state for this operation): release all of it, not
            // just the client and dispatcher. An invocation still running keeps its state; its EndInvocation clears it.
            if (Volatile.Read(ref _invocationActive) == 0)
            {
                ReportActivity("idle", null, null, null);
                ClearInvocationState();
            }
        }
    }
}
