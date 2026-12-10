using System.Diagnostics;

namespace Etch.Plugin;

/// <summary>One job's progress as the panel, the job status route and the CLI see it.</summary>
/// <param name="Label">What the job is doing now (phase, item); null before the first report.</param>
/// <param name="Done">Items done; null while the step has no count (indeterminate).</param>
/// <param name="Total">Item count of the step; null when unknown (indeterminate bar plus the count done).</param>
/// <param name="Rate">Smoothed items per second; null until there is enough data or while the step has no count.</param>
/// <param name="EtaSeconds">Seconds left; null until at least <see cref="JobProgressTracker.MinSamplesForEta"/> samples
/// over <see cref="JobProgressTracker.MinSpanForEtaSeconds"/> s, with an unknown total, or while stalled.</param>
/// <param name="ElapsedSeconds">Seconds since the job started.</param>
/// <param name="Stalled">The count has not moved for much longer than the rate predicts.</param>
/// <param name="Version">Increments on each published change (at most ~4 per second).</param>
internal sealed record JobProgressSnapshot(string? Label, double? Done, double? Total, double? Rate, double? EtaSeconds,
    double ElapsedSeconds, bool Stalled, long Version);

/// <summary>
/// Thread-safe progress model of one running job. The action (Altium's main thread) reports; the panel (same thread)
/// and the HTTP listener (another thread) read <see cref="Snapshot"/>. Reports are cheap (one monotonic clock read and
/// an uncontended lock) and published at most every <see cref="PublishIntervalSeconds"/> s, so readers never see more
/// than ~4 changes per second. Nothing here throws into the caller.
/// </summary>
internal sealed class JobProgressTracker
{
    internal const double PublishIntervalSeconds = 0.25;
    internal const int MinSamplesForEta = 3;
    internal const double MinSpanForEtaSeconds = 2.0;
    /// <summary>Time constant of the exponential rate smoothing (seconds).</summary>
    internal const double RateTimeConstantSeconds = 8.0;
    /// <summary>The count counts as stalled after this many predicted item times, and at least <see cref="StallFloorSeconds"/>.</summary>
    internal const double StallItemFactor = 5.0;
    internal const double StallFloorSeconds = 10.0;

    internal const int KindCount = 0, KindPhase = 1, KindLabel = 2;

    private readonly Func<double> _clock;
    private readonly object _gate = new();
    private readonly double _started;

    // Latest raw report (may be newer than the published state).
    private string? _rawLabel, _rawDetail;
    private double? _rawDone, _rawTotal;
    private bool _dirty;
    private bool _rawReset;

    // Published state.
    private string? _label, _detail;
    private double? _done, _total;
    private double _lastPublish = double.NegativeInfinity;
    private long _version;

    // Rate state of the current counted segment (reset on a new phase, a new total or a count that goes back).
    private double _segmentStart;
    private double _lastSampleTime;
    private double _lastSampleDone;
    private double _lastAdvanceTime;
    private double? _rate;
    private int _samples;

    /// <summary>Called after a change was published (at most ~4 per second), outside the lock; exceptions are swallowed.</summary>
    internal Action? Published { get; set; }

    /// <summary>The job's activity trail (host: logs\jobs\job-&lt;id&gt;-activity.jsonl); sees every raw report.</summary>
    internal JobActivityTrail? Trail { get; init; }

    internal JobProgressTracker(Func<double>? clock = null)
    {
        _clock = clock ?? MonotonicSeconds;
        _started = SafeNow();
    }

    internal static double MonotonicSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>The sink the job facade calls: kind (<see cref="KindCount"/>, <see cref="KindPhase"/>,
    /// <see cref="KindLabel"/>), label, done, total (NaN = unknown).</summary>
    internal void Sink(int kind, string? label, double done, double total)
    {
        Trail?.Observe(kind, label, done, total);
        switch (kind)
        {
            case KindCount: Report(done, double.IsNaN(total) ? null : total, label); break;
            case KindPhase: Phase(label); break;
            default: Label(label); break;
        }
    }

    /// <summary>A counted step: <paramref name="done"/> of <paramref name="total"/> (null = unknown).</summary>
    internal void Report(double done, double? total, string? label)
    {
        try
        {
            if (double.IsNaN(done) || double.IsInfinity(done))
                return;
            if (total is { } t && (double.IsNaN(t) || double.IsInfinity(t) || t < 0))
                total = null;
            done = Math.Max(0, done);
            Update(() =>
            {
                // A new segment: the first count after a phase, a count that went back, or a different total.
                _rawReset |= _rawDone is null || done < _rawDone || total != _rawTotal;
                _rawDone = done;
                _rawTotal = total;
                if (label is not null) _rawLabel = label;
                _rawDetail = null;
            });
        }
        catch (Exception) { }
    }

    /// <summary>A new phase without a count (indeterminate bar): "opening", "compiling", "capturing".</summary>
    internal void Phase(string? label)
    {
        try
        {
            Update(() =>
            {
                _rawReset = true;
                _rawDone = null;
                _rawTotal = null;
                _rawLabel = label;
                _rawDetail = null;
            });
        }
        catch (Exception) { }
    }

    /// <summary>A detail line under the current step; the count and the rate stay (nested actions in a batch).</summary>
    internal void Label(string? label)
    {
        try { Update(() => _rawDetail = label); }
        catch (Exception) { }
    }

    private void Update(Action change)
    {
        bool published;
        lock (_gate)
        {
            change();
            _dirty = true;
            published = TryPublish(SafeNow(), force: false);
        }
        if (published)
            Notify();
    }

    private void Notify()
    {
        var callback = Published;
        if (callback is null) return;
        try { callback(); }
        catch (Exception) { }
    }

    /// <summary>Publish the raw state when the rate limit allows (caller holds the lock).</summary>
    private bool TryPublish(double now, bool force)
    {
        if (!_dirty)
            return false;
        // A clock that went back re-anchors the publish clock instead of blocking publishing until it catches up.
        if (now < _lastPublish)
            _lastPublish = now - PublishIntervalSeconds;
        if (!force && now - _lastPublish < PublishIntervalSeconds)
            return false;
        _lastPublish = now;
        _dirty = false;
        if (_rawReset || _rawDone is null)
        {
            _rawReset = false;
            _segmentStart = now;
            _lastSampleTime = now;
            _lastSampleDone = _rawDone ?? 0;
            _lastAdvanceTime = now;
            _rate = null;
            _samples = _rawDone is null ? 0 : 1;
        }
        else
            Sample(now, _rawDone.Value);
        _label = _rawLabel;
        _detail = _rawDetail;
        _done = _rawDone;
        _total = _rawTotal;
        _version++;
        return true;
    }

    private void Sample(double now, double done)
    {
        var dt = now - _lastSampleTime;
        if (dt <= 0)
        {
            // Clock jump backwards (or no time passed): re-anchor, never divide by zero or a negative span.
            if (dt < 0) { _lastSampleTime = now; _lastAdvanceTime = Math.Min(_lastAdvanceTime, now); _segmentStart = Math.Min(_segmentStart, now); }
            _lastSampleDone = done;
            return;
        }
        var advanced = done - _lastSampleDone;
        if (advanced < 0)
            advanced = 0;
        var instant = advanced / dt;
        var alpha = 1 - Math.Exp(-dt / RateTimeConstantSeconds);
        _rate = _rate is { } previous ? previous + alpha * (instant - previous) : instant;
        if (advanced > 0)
            _lastAdvanceTime = now;
        _lastSampleTime = now;
        _lastSampleDone = done;
        _samples++;
    }

    /// <summary>The published state with rate and ETA computed for now. Any thread; never throws.</summary>
    internal JobProgressSnapshot Snapshot()
    {
        bool published;
        JobProgressSnapshot snapshot;
        try
        {
            lock (_gate)
            {
                var now = SafeNow();
                // A report that arrived inside the rate-limit window becomes visible once the window has passed.
                published = TryPublish(now, force: false);
                snapshot = Compute(now);
            }
        }
        catch (Exception)
        {
            return new JobProgressSnapshot(null, null, null, null, null, 0, false, 0);
        }
        if (published)
            Notify();
        return snapshot;
    }

    private JobProgressSnapshot Compute(double now)
    {
        var elapsed = Math.Max(0, now - _started);
        var label = _detail is null ? _label : _label is null ? _detail : _label + " — " + _detail;
        if (_done is not { } done)
            return new JobProgressSnapshot(label, null, null, null, null, elapsed, false, _version);
        double? rate = null;
        double? eta = null;
        var stalled = false;
        if (_rate is { } smoothed && smoothed > 0)
        {
            var itemSeconds = 1 / smoothed;
            var sinceAdvance = Math.Max(0, now - _lastAdvanceTime);
            var grace = Math.Max(2 * itemSeconds, 1.0);
            // A pause longer than the predicted item time drags the rate down the same way a zero sample would.
            var effective = sinceAdvance > grace ? smoothed * Math.Exp(-(sinceAdvance - grace) / RateTimeConstantSeconds) : smoothed;
            stalled = sinceAdvance > Math.Max(StallItemFactor * itemSeconds, StallFloorSeconds);
            rate = effective;
            var enough = _samples >= MinSamplesForEta && now - _segmentStart >= MinSpanForEtaSeconds;
            if (_total is { } total && enough && !stalled && effective > 0)
            {
                var remaining = Math.Max(0, total - done) / effective;
                if (!double.IsNaN(remaining) && !double.IsInfinity(remaining))
                    eta = remaining;
            }
        }
        if (_total is { } whole && done >= whole)
        {
            eta = 0;
            stalled = false;
        }
        return new JobProgressSnapshot(label, done, _total, rate is { } r ? Math.Round(r, 3) : null,
            eta is { } e ? Math.Round(e, 1) : null, Math.Round(elapsed, 1), stalled, _version);
    }

    private double SafeNow()
    {
        try
        {
            var now = _clock();
            return double.IsNaN(now) || double.IsInfinity(now) ? 0 : now;
        }
        catch (Exception) { return 0; }
    }
}

/// <summary>Human text for progress: "123 / 456", "about 2 min left", "1:05". Pure; shared by the panel and tests.</summary>
/// <summary>
/// One job's activity trail: each step change (a new phase, a new detail line, a count with a new label or total; not
/// every count tick) as one JSON line {t, s, kind, label, done, total}, plus an end line. Bounded: at most
/// <see cref="MaxLines"/> step lines (then one "truncated" line) and labels cut to <see cref="MaxLabelChars"/>.
/// The writer gets whole lines in order; nothing here throws into the action.
/// </summary>
internal sealed class JobActivityTrail
{
    internal const int MaxLines = 500;
    internal const int MaxLabelChars = 200;

    private readonly Action<string> _write;
    private readonly Func<double> _clock;
    private readonly Func<DateTimeOffset> _now;
    private readonly double _started;
    private readonly object _gate = new();
    private string? _lastKey;
    private int _lines;
    private bool _ended;

    internal JobActivityTrail(Action<string> write, Func<double>? clock = null, Func<DateTimeOffset>? now = null)
    {
        _write = write;
        _clock = clock ?? JobProgressTracker.MonotonicSeconds;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _started = _clock();
    }

    internal int Lines { get { lock (_gate) return _lines; } }

    /// <summary>A raw progress report (the tracker's sink arguments).</summary>
    internal void Observe(int kind, string? label, double done, double total)
    {
        try
        {
            lock (_gate)
            {
                if (_ended)
                    return;
                var name = kind switch { JobProgressTracker.KindCount => "count", JobProgressTracker.KindPhase => "phase", _ => "detail" };
                var key = name + "|" + label + (kind == JobProgressTracker.KindCount ? "|" + total.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");
                if (key == _lastKey)
                    return;
                _lastKey = key;
                if (_lines > MaxLines)
                    return;
                if (_lines++ == MaxLines)
                    _write(Line("truncated", $"more than {MaxLines} steps; later steps are not recorded", null, null));
                else
                    _write(Line(name, label, kind == JobProgressTracker.KindCount ? done : null, kind == JobProgressTracker.KindCount && !double.IsNaN(total) ? total : null));
            }
        }
        catch (Exception) { }
    }

    /// <summary>The job's last line (status: succeeded, failed, ...). Later reports are ignored.</summary>
    internal void End(string status)
    {
        try
        {
            lock (_gate)
            {
                if (_ended)
                    return;
                _ended = true;
                _write(Line("end", status, null, null));
            }
        }
        catch (Exception) { }
    }

    private string Line(string kind, string? label, double? done, double? total)
    {
        if (label is { Length: > MaxLabelChars })
            label = label[..MaxLabelChars];
        var line = new System.Text.Json.Nodes.JsonObject
        {
            ["t"] = _now().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture),
            ["s"] = Math.Round(Math.Max(0, _clock() - _started), 3),
            ["kind"] = kind,
            ["label"] = label,
        };
        if (done is { } d && !double.IsInfinity(d))
            line["done"] = d;
        if (total is { } t && !double.IsInfinity(t))
            line["total"] = t;
        return line.ToJsonString();
    }
}

internal static class JobProgressText
{
    internal static string Count(double? done, double? total)
    {
        if (done is not { } d) return "";
        return total is { } t ? $"{Number(d)} / {Number(t)}" : Number(d) + " done";
    }

    internal static string Number(double value) =>
        Math.Abs(value - Math.Round(value)) < 1e-9 ? ((long)Math.Round(value)).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"about 40 s left", "about 2 min left", "about 1 h 5 min left"; "almost done" under 5 s.</summary>
    internal static string Eta(double? seconds)
    {
        if (seconds is not { } s || double.IsNaN(s) || s < 0) return "";
        if (s < 5) return "almost done";
        if (s < 60) return $"about {(int)(Math.Ceiling(s / 5) * 5)} s left";
        if (s < 3600)
        {
            var minutes = (int)Math.Round(s / 60);
            return $"about {Math.Max(1, minutes)} min left";
        }
        var hours = (int)(s / 3600);
        var rest = (int)Math.Round((s - hours * 3600) / 60);
        if (rest == 60) { hours++; rest = 0; }
        return rest == 0 ? $"about {hours} h left" : $"about {hours} h {rest} min left";
    }

    /// <summary>Elapsed time as m:ss or h:mm:ss.</summary>
    internal static string Elapsed(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var whole = (long)seconds;
        return whole >= 3600 ? $"{whole / 3600}:{whole / 60 % 60:00}:{whole % 60:00}" : $"{whole / 60}:{whole % 60:00}";
    }

    /// <summary>The panel's right-hand detail: "1:05 · about 2 min left", "1:05 · no progress for 30 s".</summary>
    internal static string Timing(JobProgressSnapshot progress)
    {
        var elapsed = Elapsed(progress.ElapsedSeconds);
        if (progress.Stalled)
            return elapsed + " · waiting";
        var eta = Eta(progress.EtaSeconds);
        return eta.Length == 0 ? elapsed : elapsed + " · " + eta;
    }

    /// <summary>"queued" or "queued (2 ahead)".</summary>
    internal static string Queued(int ahead) => ahead > 0 ? $"queued ({ahead} ahead)" : "queued (next)";

    /// <summary>Bar fill 0..1, or null for an indeterminate bar (no count or no total).</summary>
    internal static double? Fraction(JobProgressSnapshot progress) =>
        progress.Done is { } d && progress.Total is { } t && t > 0 ? Math.Clamp(d / t, 0, 1) : null;
}

/// <summary>The <c>progress</c> object of the job status route (<c>GET /v1/jobs/{id}</c>, also with compact=true).</summary>
internal static class JobProgressApi
{
    /// <summary>Field names, in order (MANAGED-API.md and the openapi document list the same).</summary>
    internal static readonly string[] Fields = ["label", "done", "total", "rate", "eta_s", "elapsed_s", "stalled", "queue_ahead"];

    /// <summary>Running: the live snapshot. Queued: label "queued" and queue_ahead. Finished: null (no progress field).</summary>
    internal static System.Text.Json.Nodes.JsonObject? View(string status, JobProgressSnapshot? snapshot, int? queueAhead)
    {
        if (status == "queued")
            return new System.Text.Json.Nodes.JsonObject
            {
                ["label"] = JobProgressText.Queued(queueAhead ?? 0),
                ["done"] = null,
                ["total"] = null,
                ["rate"] = null,
                ["eta_s"] = null,
                ["elapsed_s"] = 0,
                ["stalled"] = false,
                ["queue_ahead"] = queueAhead,
            };
        if (status != "running")
            return null;
        var value = snapshot ?? new JobProgressSnapshot(null, null, null, null, null, 0, false, 0);
        return new System.Text.Json.Nodes.JsonObject
        {
            ["label"] = value.Label ?? "running",
            ["done"] = value.Done,
            ["total"] = value.Total,
            ["rate"] = value.Rate,
            ["eta_s"] = value.EtaSeconds,
            ["elapsed_s"] = value.ElapsedSeconds,
            ["stalled"] = value.Stalled,
            ["queue_ahead"] = null,
        };
    }
}

/// <summary>Pure helpers of the panel's Running rows.</summary>
internal static class JobProgressRows
{
    /// <summary>Queued jobs listed as rows in the panel; the Running header counts all of them.</summary>
    internal const int MaxQueuedRows = 3;

    /// <summary>"cli · local", "mcp (agent-1) · remote".</summary>
    internal static string ClientText(string kind, string? label, bool remote) =>
        (string.IsNullOrWhiteSpace(label) ? kind : $"{kind} ({label})") + (remote ? " · remote" : " · local");

    /// <summary>Opacity of a finished row: 1 at the finish, 0 after <paramref name="fadeSeconds"/>.</summary>
    internal static double FadeAlpha(double sinceFinishSeconds, double fadeSeconds) =>
        fadeSeconds <= 0 ? 0 : Math.Clamp(1 - sinceFinishSeconds / fadeSeconds, 0, 1);

    /// <summary>The colour at <paramref name="alpha"/> over the background (GDI text has no alpha).</summary>
    internal static System.Drawing.Color Blend(System.Drawing.Color colour, System.Drawing.Color background, double alpha)
    {
        alpha = Math.Clamp(alpha, 0, 1);
        int Mix(int a, int b) => (int)Math.Round(b + (a - b) * alpha);
        return System.Drawing.Color.FromArgb(Mix(colour.R, background.R), Mix(colour.G, background.G), Mix(colour.B, background.B));
    }

    /// <summary>The moving block of an indeterminate bar: a quarter of the width, one sweep every 2 s.</summary>
    internal static (int Start, int Length) IndeterminateBlock(DateTime now, int width)
    {
        if (width <= 4) return (0, Math.Max(0, width));
        var length = Math.Max(4, width / 4);
        var phase = now.Ticks / (double)TimeSpan.TicksPerSecond % 2.0 / 2.0;
        return ((int)Math.Round((width - length) * phase), length);
    }
}
