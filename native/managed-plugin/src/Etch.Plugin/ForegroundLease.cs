using System.Threading;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Desktop-wide lease for jobs that bring an Altium view to the foreground. Every etch instance
/// shares one interactive desktop, and a view shown while another Altium process owns the
/// foreground fails natively (<c>IClient.ShowDocument</c>: E_UNEXPECTED, seen when two instances
/// ran the canary at once). The first view call of a job takes the lease and holds it until the
/// job ends, so jobs that never show a view still run in parallel across instances.
/// </summary>
internal static class ForegroundLease
{
    private const string MutexName = "Local\\Etch.Foreground";
    private static readonly TimeSpan MaximumWait = TimeSpan.FromSeconds(120);
    private static Mutex? _held;

    internal static void ShowDocument(IClient client, IServerDocument document)
    {
        using var profSpan = Prof.Span("document.show");
        Acquire();
        IClientHelper.ShowDocument(client, document);
    }

    /// <summary>Take the lease for the rest of the current job (no-op when already held).</summary>
    internal static void Acquire()
    {
        if (_held is not null)
            return;
        var mutex = new Mutex(false, MutexName);
        bool acquired;
        try { acquired = mutex.WaitOne(MaximumWait); }
        catch (AbandonedMutexException) { acquired = true; }   // the previous owner exited; the lease is ours
        if (!acquired)
        {
            mutex.Dispose();
            throw new ApiException(409, "FOREGROUND_BUSY", "Another etch instance holds the Altium foreground; retry when its view job ends.");
        }
        _held = mutex;
    }

    /// <summary>End of job: called on the job's thread by the worker entry.</summary>
    internal static void Release()
    {
        var mutex = _held;
        _held = null;
        if (mutex is null)
            return;
        try { mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        mutex.Dispose();
    }
}
