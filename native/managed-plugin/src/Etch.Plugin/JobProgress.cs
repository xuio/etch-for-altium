namespace Etch.Plugin;

/// <summary>
/// What a running action calls to report progress: <c>JobProgress.Report(done, total, label)</c> in per-item loops,
/// <c>JobProgress.Phase("compiling")</c> for steps without a count. Linked into the host and the reloadable worker; the
/// host attaches the running job's <see cref="JobProgressTracker.Sink"/> (a BCL delegate, so it crosses the worker's
/// load context) before the action and detaches it after. With no job attached every call is a no-op. Never throws.
/// </summary>
internal static class JobProgress
{
    private static Action<int, string?, double, double>? _sink;
    private static int _outerDepth;

    /// <summary>Attach (or with null, detach) the running job's sink. Called by the host only.</summary>
    internal static void Attach(Action<int, string?, double, double>? sink)
    {
        Volatile.Write(ref _sink, sink);
        Volatile.Write(ref _outerDepth, 0);
    }

    internal static Action<int, string?, double, double>? Current => Volatile.Read(ref _sink);

    /// <summary>A counted step. Inside a batch (<see cref="Batch"/>) the nested action's count becomes a detail line.</summary>
    internal static void Report(double done, double? total, string? label = null)
    {
        if (Volatile.Read(ref _outerDepth) > 0)
            Send(JobProgressTracker.KindLabel, Detail(label, done, total), 0, double.NaN);
        else
            Send(JobProgressTracker.KindCount, label, done, total ?? double.NaN);
    }

    /// <summary>A step without a count (indeterminate bar). Inside a batch it becomes a detail line.</summary>
    internal static void Phase(string label)
    {
        Prof.Step();   // profiler: a progress step boundary on the phase track (the label is never recorded)
        Send(Volatile.Read(ref _outerDepth) > 0 ? JobProgressTracker.KindLabel : JobProgressTracker.KindPhase, label, 0, double.NaN);
    }

    /// <summary>The existing worker activity reports (<c>AutomationModule.ReportActivity</c>) as progress.</summary>
    internal static void FromActivity(string phase, string? message, double? completed, double? total)
    {
        if (phase is "dispatch" or "idle")
            return;
        var label = string.IsNullOrWhiteSpace(message) ? phase : message;
        if (completed is { } done)
            Report(done, total, label);
        else
            Phase(label);
    }

    /// <summary>An outer loop over nested actions (bulk.execute, change_set.apply): its own <see cref="BatchScope.Step"/> sets the
    /// count; reports of the nested actions only add a detail line until the scope ends.</summary>
    internal static BatchScope Batch() => new();

    internal sealed class BatchScope : IDisposable
    {
        private int _disposed;

        internal BatchScope() => Interlocked.Increment(ref _outerDepth);

        internal void Step(double done, double total, string label)
        {
            if (Volatile.Read(ref _disposed) == 0)
                Send(JobProgressTracker.KindCount, label, done, total);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && Volatile.Read(ref _outerDepth) > 0)
                Interlocked.Decrement(ref _outerDepth);
        }
    }

    private static string? Detail(string? label, double done, double? total)
    {
        var count = total is { } t ? $"{JobProgressText.Number(done)}/{JobProgressText.Number(t)}" : null;
        return label ?? count;
    }

    private static void Send(int kind, string? label, double done, double total)
    {
        var sink = Volatile.Read(ref _sink);
        if (sink is null)
            return;
        try { sink(kind, label, done, total); }
        catch (Exception) { }   // progress must never fail the action
    }
}
