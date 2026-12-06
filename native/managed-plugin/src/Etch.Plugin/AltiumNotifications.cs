using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Altium client notifications (2026-09-27). AD26 delivers them only to a handler registered with
/// <c>IClient.RegisterNotificationHandler</c>, called late-bound at DISPID 266; the ServerModule
/// override receives nothing. Document saves feed <see cref="EtchLibrarySync"/> (managed-document
/// staleness), which then only needs a slow backstop poll. The last events are readable at
/// GET /v1/notifications. Registration waits for the first UI ticks after startup: a handler Altium
/// cannot dispatch to aborts application initialization ("Member not found" in DXPSDK.dll).
/// </summary>
internal static class AltiumNotifications
{
    internal const string DocumentType = "altium.dxp.document";
    internal const int DocumentSaved = 10;          // cDocumentSaved (SDK DXP.Types)
    internal const int DocumentModifiedChanged = 11; // cDocumentModifiedChanged: a project save raises only this
    private static readonly TimeSpan FreshWrite = TimeSpan.FromSeconds(10);
    private const int Capacity = 500;
    private static readonly TimeSpan RegisterAfter = TimeSpan.FromSeconds(5);
    private static readonly DateTimeOffset LoadedUtc = DateTimeOffset.UtcNow;
    private static readonly ConcurrentQueue<object> Entries = new();
    private static readonly ConcurrentQueue<string> SavedPaths = new();
    private static NotificationHandler? _handler;
    private static bool _registrationFailed;
    private static string? _lastError;
    private static long _received;
    private static long _saves;
    private static DateTimeOffset? _lastUtc;
    private static MainThreadDispatcher? _dispatcher;

    internal static bool Subscribed => _handler is not null;

    /// <summary>UI-thread tick: subscribe once Altium is up, then hand queued saves to the sync.</summary>
    internal static void Tick(IClient client, MainThreadDispatcher? dispatcher)
    {
        _dispatcher = dispatcher;
        if (_handler is null && !_registrationFailed && DateTimeOffset.UtcNow - LoadedUtc >= RegisterAfter)
        {
            try
            {
                var handler = new NotificationHandler();
                client.RegisterNotificationHandler(handler);
                _handler = handler;
            }
            catch (Exception error) { _registrationFailed = true; _lastError = error.ToString(); }
        }
        while (SavedPaths.TryDequeue(out var path))
            EtchLibrarySync.OnDocumentSaved(path);
    }

    internal static void Handle(object raw)
    {
        Interlocked.Increment(ref _received);
        _lastUtc = DateTimeOffset.UtcNow;
        var notification = raw as INotification;
        var type = notification is null ? null : Safe(() => notification.GetNotificationType());
        var code = notification is null ? null : Safe(() => notification.GetNotificationCode());
        object? payload = null;
        try { payload = notification?.GetNotificationData(); } catch { }
        var data = payload as IDataForDocumentNotification;
        var path = data is null ? null : DocumentPath(data);
        // A save raised inside an etch job (the job's own DoSafeFileSave) is a self-write.
        var selfWrite = EtchSelfWriteGuard.IsActive || _dispatcher?.DialogRunningAction is not null;
        if (type == DocumentType)
            _dispatcher?.NoteDocumentChange();   // coalescing state generation
        if (type == DocumentType && !string.IsNullOrEmpty(path) && !selfWrite && (code == DocumentSaved.ToString() || (code == DocumentModifiedChanged.ToString() && SavedEdge(data!, path))))
        {
            Interlocked.Increment(ref _saves);
            SavedPaths.Enqueue(path);
        }
        Entries.Enqueue(new { utc = _lastUtc, type, code, path, self_write = selfWrite });
        while (Entries.Count > Capacity && Entries.TryDequeue(out _)) { }
    }

    internal static object Health() => new
    {
        subscribed = Subscribed,
        received = Interlocked.Read(ref _received),
        saves_routed = Interlocked.Read(ref _saves),
        last_utc = _lastUtc,
        last_error = _lastError
    };

    internal static object Recent(int limit) => new
    {
        schema = "org.etch.notification-trace",
        version = "1.0.0",
        health = Health(),
        entries = Entries.ToArray().TakeLast(Math.Clamp(limit, 1, Capacity)).ToArray()
    };

    // Modified flag cleared and the file just written: a save (not a revert or a discard on close).
    private static bool SavedEdge(IDataForDocumentNotification data, string path)
    {
        try
        {
            var document = data.Internal_GetServerDocument() as IServerDocument;
            return document is not null && !document.GetModified() && File.Exists(path)
                && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < FreshWrite;
        }
        catch { return false; }
    }

    // Open/close/compile events carry the path only on the attached server document.
    private static string? DocumentPath(IDataForDocumentNotification data)
    {
        var name = Safe(() => data.GetFileName());
        return !string.IsNullOrEmpty(name) ? name : Safe(() => (data.Internal_GetServerDocument() as IServerDocument)?.GetFileName());
    }

    private static string? Safe(Func<object?> read)
    {
        try { return read()?.ToString(); }
        catch (Exception error) { return "!" + error.GetType().Name; }
    }
}

/// <summary>
/// Altium calls notification handlers through IDispatch at DISPID 266
/// (DispConsts.DXPINotificationHandlerSDKHandleNotificationDispId), the SDK's own AutoDispatch +
/// DispId pattern. Never throws back into Altium's broadcast.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDispatch)]
public sealed class NotificationHandler
{
    /// <summary>Receive one notification.</summary>
    [DispId(266)]
    public void HandleNotification(object argNotification)
    {
        try
        {
            if (argNotification is not null)
                AltiumNotifications.Handle(argNotification);
        }
        catch { }
    }
}
