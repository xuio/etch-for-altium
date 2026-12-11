using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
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
    private static readonly string[] PcbFamilyExtensions = [".PcbDoc", ".MbaDoc", ".PcbLib"];
    private static readonly TimeSpan MaximumPump = TimeSpan.FromMilliseconds(500);
    private static readonly HashSet<string> _shownPcbFamily = new(StringComparer.OrdinalIgnoreCase);
    private const uint QsAllInput = 0x04FF;
    [DllImport("user32.dll")] private static extern uint GetQueueStatus(uint flags);

    internal static void ShowDocument(IClient client, IServerDocument document)
    {
        using var profSpan = Prof.Span("document.show");
        Acquire();
        IClientHelper.ShowDocument(client, document);
        var path = PathOf(document);
        if (!IsPcbFamily(path))
            return;
        _shownPcbFamily.Add(path!);
        PumpUntilIdle();   // BATCH-FIX23 (b): let the new PCB-family view settle before native work
    }

    /// <summary>
    /// BATCH-FIX23 (b)/(c), F22/F28: ADVPCB faults when a PCB-family document (PcbDoc, MbaDoc, PcbLib) that was
    /// shown in this job is closed in the same main-thread pass, before Altium had an idle turn (BATCH-FIX18D).
    /// Every close in a job that may have shown such a document goes through here: a document this job showed is
    /// closed only after the message loop is pumped until idle, and the close is retried once (after another pump)
    /// when the first attempt throws and the document is still open. Any other document closes directly.
    /// F37: a close that throws (IClient.CloseDocument E_UNEXPECTED on an MbaDoc) but leaves the document closed is a
    /// close incident (the lifecycle books it as the advisory finding DOCUMENT_CLOSE_THREW plus a job warning), not a
    /// job error; a close fails only while the document is still open afterwards.
    /// </summary>
    internal static void CloseDocument(IClient client, IServerDocument document)
    {
        var path = PathOf(document);
        if (path is null || !_shownPcbFamily.Contains(path))
        {
            try
            {
                IClientHelper.CloseDocument(client, document);
            }
            catch (Exception error)
            {
                if (path is null || IClientHelper.GetDocumentByPath(client, path) is not null)
                    throw;
                RecordCloseIncident(path, "direct-close-threw", error, null);
            }
            return;
        }
        using var profSpan = Prof.Span("document.close_shown");
        PumpUntilIdle();
        try
        {
            IClientHelper.CloseDocument(client, document);
        }
        catch (Exception first)
        {
            PumpUntilIdle();
            var still = IClientHelper.GetDocumentByPath(client, path);
            if (still is null)
            {
                RecordCloseIncident(path, "first-close-threw", first, null);
            }
            else
            {
                try
                {
                    IClientHelper.CloseDocument(client, still);   // the one retry
                    RecordCloseIncident(path, "first-close-threw-retried", first, null);
                }
                catch (Exception second)
                {
                    PumpUntilIdle();
                    if (IClientHelper.GetDocumentByPath(client, path) is not null)
                        throw;   // the retry failed and the document is still open: a real close failure
                    RecordCloseIncident(path, "retry-threw-closed", first, second);
                }
            }
        }
        if (IClientHelper.GetDocumentByPath(client, path) is null)
            _shownPcbFamily.Remove(path);
    }

    /// <summary>F37: one close that threw although the document ended up closed (path is hashed by the lifecycle).</summary>
    internal sealed record CloseIncident(string Path, string Stage, string FirstHResult, string? RetryHResult);
    private static readonly List<CloseIncident> _closeIncidents = [];

    private static void RecordCloseIncident(string path, string stage, Exception first, Exception? retry)
    {
        _closeIncidents.Add(new(path, stage, "0x" + first.HResult.ToString("x8"), retry is null ? null : "0x" + retry.HResult.ToString("x8")));
        using (Prof.Span("document.close_threw", stage)) { }   // a profiler mark when the profiler is on
    }

    /// <summary>F37: the close incidents of the current job, once (the lifecycle finish books them).</summary>
    internal static CloseIncident[] DrainCloseIncidents()
    {
        var incidents = _closeIncidents.ToArray();
        _closeIncidents.Clear();
        return incidents;
    }

    /// <summary>True when this job showed the PCB-family document at <paramref name="path"/> and it is still open.</summary>
    internal static bool ShownThisJob(string? path) => path is not null && _shownPcbFamily.Contains(path);

    internal static bool IsPcbFamily(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var extension = Path.GetExtension(path);
        foreach (var family in PcbFamilyExtensions)
            if (string.Equals(extension, family, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>Pump the message loop until it is idle: stop after two consecutive turns with no queued input or
    /// messages (GetQueueStatus), at most <see cref="MaximumPump"/>.</summary>
    internal static void PumpUntilIdle()
    {
        using var profSpan = Prof.Span("document.pump_idle");
        var until = DateTime.UtcNow + MaximumPump;
        var quiet = 0;
        while (quiet < 2 && DateTime.UtcNow < until)
        {
            System.Windows.Forms.Application.DoEvents();
            quiet = (GetQueueStatus(QsAllInput) >> 16) == 0 ? quiet + 1 : 0;
            Thread.Sleep(10);
        }
    }

    private static string? PathOf(IServerDocument document)
    {
        try { return document.GetFileName(); }
        catch (Exception) { return null; }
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
        _shownPcbFamily.Clear();
        _closeIncidents.Clear();
        var mutex = _held;
        _held = null;
        if (mutex is null)
            return;
        try { mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        mutex.Dispose();
    }
}
