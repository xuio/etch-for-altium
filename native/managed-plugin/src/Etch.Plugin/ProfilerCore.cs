using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>
/// The optional profiler (docs/PROFILING.md): hierarchical spans per thread, a bounded in-memory event ring, running
/// aggregates per span name (count, total, self, p50/p95/max) and per action, and a Chrome trace-event export. Off by
/// default; while off every hook costs one flag read (<see cref="Prof"/>). No Altium or Windows types, so the
/// EtchProfilerTests tool runs this exact file on any OS.
///
/// Privacy: span names are code literals; details are literals, numbers, enumerated words or hashed path tags
/// (<see cref="Prof.PathTag"/>), never design data (tests/test_etch_profile.py checks every call site). Details are
/// dropped entirely unless the session was started with include_details.
/// </summary>
internal sealed class ProfilerCore
{
    internal const string Schema = "org.etch.profile.v1";
    internal const int DefaultMaxEvents = 200_000;
    internal const int MinMaxEvents = 1_000;
    internal const int MaxMaxEvents = 2_000_000;
    internal const int MaxDetailLength = 96;
    internal const int MaxActions = 64;
    internal const int SampleCap = 2048;
    internal const int MaxNames = 4096;
    internal const string OtherName = "(other)";
    internal const string NoAction = "(no job)";

    /// <summary>[0] = recording (1/0). Shared with the reloadable worker through the bridge (Prof).</summary>
    internal readonly int[] Flags = new int[1];

    private readonly object _gate = new();
    private Event[] _ring = [];
    private long _written;
    private long _spans;
    private long _startTimestamp;
    private long _stopTimestamp;
    private DateTimeOffset? _startedUtc;
    private DateTimeOffset? _stoppedUtc;
    private Options _options = new(null, DefaultMaxEvents, false);
    private readonly Dictionary<string, Aggregate> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Action, string Name), Aggregate> _byAction = new();
    private readonly Dictionary<string, (long Jobs, long Ticks)> _actionTotals = new(StringComparer.Ordinal);
    private readonly Queue<JsonObject> _recentJobs = new();
    private double _overheadNsPerSpan;
    private int _mainThread;

    [ThreadStatic] private static List<Frame>? t_stack;
    [ThreadStatic] private static JobScope? t_job;
    [ThreadStatic] private static long t_stepStart;
    [ThreadStatic] private static int t_stepIndex;

    internal sealed record Options(string[]? Actions, int MaxEvents, bool IncludeDetails);

    internal readonly record struct Event(string Name, string Cat, string? Detail, long Start, long Duration, long Self, int Thread,
        int Depth, string? JobId, string? Action, KeyValuePair<string, long>[]? Counters);

    private sealed class Frame(ProfilerCore owner, string name, string cat, string? detail, long start)
    {
        internal readonly ProfilerCore Owner = owner;
        internal readonly string Name = name;
        internal readonly string Cat = cat;
        internal readonly string? Detail = detail;
        internal readonly long Start = start;
        internal long Child;
        internal Dictionary<string, long>? Counters;
    }

    private sealed class Aggregate(string cat)
    {
        internal readonly string Cat = cat;
        internal long Count, Total, Self, Max, Seen;
        internal readonly List<long> Samples = [];
        internal Dictionary<string, long>? Counters;
    }

    internal bool Enabled => Volatile.Read(ref Flags[0]) != 0;
    internal Options CurrentOptions => _options;
    internal int MainThread { get => _mainThread; set => _mainThread = value; }

    // ------------------------------------------------------------------------------------------------ control

    /// <summary>Starts a session (clears the previous one). Actions: null = every job and non-job span (HTTP
    /// requests, artifact transfers); a list = only spans inside jobs of those actions.</summary>
    internal void Start(string[]? actions, int? maxEvents, bool includeDetails)
    {
        var capacity = Math.Clamp(maxEvents ?? DefaultMaxEvents, MinMaxEvents, MaxMaxEvents);
        var scope = actions is { Length: > 0 }
            ? actions.Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxActions).ToArray()
            : null;
        var overhead = Calibrate();
        lock (_gate)
        {
            ClearLocked();
            _ring = new Event[capacity];
            _options = new Options(scope, capacity, includeDetails);
            _startedUtc = DateTimeOffset.UtcNow;
            _startTimestamp = Stopwatch.GetTimestamp();
            _stoppedUtc = null;
            _stopTimestamp = 0;
            _overheadNsPerSpan = overhead;
            Volatile.Write(ref Flags[0], 1);
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            if (!Enabled)
                return;
            Volatile.Write(ref Flags[0], 0);
            _stoppedUtc = DateTimeOffset.UtcNow;
            _stopTimestamp = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>Stops and drops every event and aggregate (the ring's memory is released).</summary>
    internal void Clear()
    {
        lock (_gate)
        {
            Volatile.Write(ref Flags[0], 0);
            ClearLocked();
            _ring = [];
            _startedUtc = null;
            _stoppedUtc = null;
            _startTimestamp = 0;
            _stopTimestamp = 0;
        }
    }

    private void ClearLocked()
    {
        _written = 0;
        _spans = 0;
        _byName.Clear();
        _byAction.Clear();
        _actionTotals.Clear();
        _recentJobs.Clear();
    }

    /// <summary>Cost of one empty Begin/End pair while recording, measured on a scratch instance (ns).</summary>
    private static double Calibrate()
    {
        var scratch = new ProfilerCore();
        scratch._ring = new Event[4096];
        scratch._options = new Options(null, 4096, false);
        Volatile.Write(ref scratch.Flags[0], 1);
        // The calling thread may hold open spans (the http.request of this very start): park them meanwhile.
        var saved = t_stack;
        t_stack = null;
        try
        {
            const int rounds = 2000;
            for (var i = 0; i < 200; i++)
                scratch.End(scratch.Begin("calibrate", null));
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < rounds; i++)
                scratch.End(scratch.Begin("calibrate", null));
            return Stopwatch.GetElapsedTime(started).TotalMilliseconds * 1e6 / rounds;
        }
        finally { t_stack = saved; }
    }

    // ------------------------------------------------------------------------------------------------ recording

    /// <summary>Opens a span on the calling thread; returns a token for <see cref="End"/> (0 = not recorded).</summary>
    internal int Begin(string name, string? detail, string cat = "span")
    {
        if (!Enabled)
            return 0;
        var job = t_job;
        if (_options.Actions is { } actions && (job is null || job.Owner != this || Array.IndexOf(actions, job.Action) < 0))
            return 0;
        var stack = t_stack ??= [];
        PruneForeign(stack);
        stack.Add(new Frame(this, name, cat, _options.IncludeDetails ? Trim(detail) : null, Stopwatch.GetTimestamp()));
        return stack.Count;
    }

    /// <summary>Closes the span opened with <paramref name="token"/> and any span still open inside it.</summary>
    internal void End(int token)
    {
        if (token <= 0)
            return;
        var stack = t_stack;
        if (stack is null || stack.Count < token)
            return;
        var now = Stopwatch.GetTimestamp();
        while (stack.Count >= token)
        {
            var frame = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            if (frame.Owner != this)
                continue;
            var duration = now - frame.Start;
            var parent = stack.Count > 0 && stack[^1].Owner == this ? stack[^1] : null;
            if (parent is not null)
            {
                parent.Child += duration;
                if (frame.Counters is not null)
                    foreach (var (key, value) in frame.Counters)
                        AddCounter(parent, key, value);
            }
            Record(frame.Name, frame.Cat, frame.Detail, frame.Start, duration, Math.Max(0, duration - frame.Child), stack.Count,
                frame.Counters?.ToArray());
        }
    }

    /// <summary>Adds to a counter on the innermost open span (it rolls up into every enclosing span).</summary>
    internal void Count(string counter, long amount)
    {
        if (!Enabled)
            return;
        var stack = t_stack;
        if (stack is { Count: > 0 } && stack[^1].Owner == this)
            AddCounter(stack[^1], counter, amount);
    }

    /// <summary>A finished phase measured by its caller (JobPhases.Mark): recorded on the thread's phase track; it
    /// does not nest in the span tree, so it never changes any span's self time.</summary>
    internal void Phase(string name, long elapsedTicks)
    {
        if (!Enabled || elapsedTicks < 0)
            return;
        var job = t_job;
        if (_options.Actions is { } actions && (job is null || job.Owner != this || Array.IndexOf(actions, job.Action) < 0))
            return;
        var now = Stopwatch.GetTimestamp();
        Record("phase:" + name, "phase", null, now - elapsedTicks, elapsedTicks, elapsedTicks, -1, null);
    }

    /// <summary>A progress step boundary (JobProgress.Phase): closes the thread's previous step as a numbered
    /// "progress.step" segment on the phase track and opens the next. <see cref="JobScope"/> closes the last one.</summary>
    internal void Step()
    {
        if (!Enabled)
            return;
        var now = Stopwatch.GetTimestamp();
        if (t_stepStart != 0)
            RecordStep(now);
        t_stepStart = now;
        t_stepIndex++;
    }

    private void RecordStep(long now)
    {
        var job = t_job;
        if (_options.Actions is { } actions && (job is null || job.Owner != this || Array.IndexOf(actions, job.Action) < 0))
            return;
        var detail = _options.IncludeDetails ? t_stepIndex.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        Record("progress.step", "phase", detail, t_stepStart, now - t_stepStart, now - t_stepStart, -1, null);
    }

    private void EndSteps()
    {
        if (t_stepStart != 0)
            RecordStep(Stopwatch.GetTimestamp());
        t_stepStart = 0;
        t_stepIndex = 0;
    }

    private static void AddCounter(Frame frame, string key, long amount)
    {
        frame.Counters ??= new Dictionary<string, long>(StringComparer.Ordinal);
        frame.Counters[key] = frame.Counters.GetValueOrDefault(key) + amount;
    }

    private void PruneForeign(List<Frame> stack)
    {
        // Frames of an earlier (cleared) instance or of a test's other instance never parent this one's spans.
        if (stack.Count > 0 && stack[^1].Owner != this && stack.TrueForAll(f => f.Owner != this))
            stack.Clear();
    }

    private void Record(string name, string cat, string? detail, long start, long duration, long self, int depth,
        KeyValuePair<string, long>[]? counters, string? jobIdOverride = null, string? actionOverride = null)
    {
        var job = t_job is { } j && j.Owner == this ? j : null;
        var jobId = jobIdOverride ?? job?.Id;
        var action = actionOverride ?? job?.Action;
        var thread = Environment.CurrentManagedThreadId;
        lock (_gate)
        {
            if (!Enabled || _ring.Length == 0)
                return;
            _ring[(int)(_written % _ring.Length)] = new Event(name, cat, detail, start, duration, self, thread, depth, jobId, action, counters);
            _written++;
            if (cat != "phase")
                _spans++;
            Accumulate(_byName, name, cat, duration, self, counters);
            Accumulate(_byAction, (action ?? NoAction, name), cat, duration, self, counters);
        }
    }

    private static void Accumulate<TKey>(Dictionary<TKey, Aggregate> map, TKey key, string cat, long duration, long self,
        KeyValuePair<string, long>[]? counters) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var aggregate))
        {
            if (map.Count >= MaxNames)
            {
                key = key is ValueTuple<string, string> pair ? (TKey)(object)(pair.Item1, OtherName) : (TKey)(object)OtherName;
                if (!map.TryGetValue(key, out aggregate))
                    map[key] = aggregate = new Aggregate(cat);
            }
            else
                map[key] = aggregate = new Aggregate(cat);
        }
        Add(aggregate, duration, self, counters);
    }

    private static void Add(Aggregate aggregate, long duration, long self, KeyValuePair<string, long>[]? counters)
    {
        aggregate.Count++;
        aggregate.Total += duration;
        aggregate.Self += self;
        aggregate.Max = Math.Max(aggregate.Max, duration);
        aggregate.Seen++;
        if (aggregate.Samples.Count < SampleCap)
            aggregate.Samples.Add(duration);
        else
        {
            // Deterministic reservoir sampling (Algorithm R with a hash of the running count).
            var slot = (long)(unchecked((ulong)aggregate.Seen * 0x9E3779B97F4A7C15UL) % (ulong)aggregate.Seen);
            if (slot < SampleCap)
                aggregate.Samples[(int)slot] = duration;
        }
        if (counters is not null)
        {
            aggregate.Counters ??= new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (key, value) in counters)
                aggregate.Counters[key] = aggregate.Counters.GetValueOrDefault(key) + value;
        }
    }

    private static string? Trim(string? detail) =>
        detail is null ? null : detail.Length <= MaxDetailLength ? detail : detail[..MaxDetailLength];

    // ------------------------------------------------------------------------------------------------ jobs

    /// <summary>Opens the job span on the calling (Altium main) thread, after recording its queue wait. Null when off
    /// or when the session is scoped to other actions. <see cref="JobScope.Stage"/> splits the job into its dispatcher
    /// stages; the action's own spans nest inside the "job.action" stage.</summary>
    internal JobScope? BeginJob(string jobId, string action, double queueWaitMs)
    {
        if (!Enabled)
            return null;
        if (_options.Actions is { } actions && Array.IndexOf(actions, action) < 0)
            return null;
        _mainThread = Environment.CurrentManagedThreadId;
        var now = Stopwatch.GetTimestamp();
        var waitTicks = (long)(Math.Max(0, queueWaitMs) * Stopwatch.Frequency / 1000.0);
        var scope = new JobScope(this, jobId, action);
        t_job = scope;
        t_stepStart = 0;
        t_stepIndex = 0;
        Record("job.queue_wait", "job", null, now - waitTicks, waitTicks, waitTicks, t_stack?.Count ?? 0, null);
        scope.Open();
        return scope;
    }

    internal sealed class JobScope : IDisposable
    {
        private readonly long _gc0, _gc1, _gc2, _allocated;
        private int _jobToken, _stageToken;
        private bool _done;
        internal ProfilerCore Owner { get; }
        internal string Id { get; }
        internal string Action { get; }

        internal JobScope(ProfilerCore owner, string id, string action)
        {
            Owner = owner;
            Id = id;
            Action = action;
            _gc0 = GC.CollectionCount(0);
            _gc1 = GC.CollectionCount(1);
            _gc2 = GC.CollectionCount(2);
            _allocated = GC.GetTotalAllocatedBytes(false);
        }

        internal void Open() => _jobToken = Owner.Begin("job", Action, "job");

        /// <summary>Ends the current stage span and opens "job.&lt;name&gt;".</summary>
        internal void Stage(string name)
        {
            if (_done)
                return;
            if (_stageToken > 0)
                Owner.End(_stageToken);
            _stageToken = Owner.Begin("job." + name, null, "job");
        }

        public void Dispose()
        {
            if (_done)
                return;
            _done = true;
            var stack = t_stack;
            var started = stack is not null && _jobToken > 0 && stack.Count >= _jobToken ? stack[_jobToken - 1].Start : Stopwatch.GetTimestamp();
            var duration = Stopwatch.GetTimestamp() - started;
            if (_jobToken > 0 && stack is not null && stack.Count >= _jobToken)
            {
                var frame = stack[_jobToken - 1];
                AddCounter(frame, "gc0", GC.CollectionCount(0) - _gc0);
                AddCounter(frame, "gc1", GC.CollectionCount(1) - _gc1);
                AddCounter(frame, "gc2", GC.CollectionCount(2) - _gc2);
                AddCounter(frame, "alloc_bytes", Math.Max(0, GC.GetTotalAllocatedBytes(false) - _allocated));
            }
            Owner.EndSteps();
            Owner.End(_jobToken);
            lock (Owner._gate)
            {
                var totals = Owner._actionTotals.GetValueOrDefault(Action);
                if (Owner._actionTotals.Count < MaxNames || Owner._actionTotals.ContainsKey(Action))
                    Owner._actionTotals[Action] = (totals.Jobs + 1, totals.Ticks + duration);
                Owner._recentJobs.Enqueue(new JsonObject
                {
                    ["job_id"] = Id,
                    ["action"] = Action,
                    ["total_ms"] = Ms(duration),
                    ["gc0"] = GC.CollectionCount(0) - _gc0,
                    ["gc1"] = GC.CollectionCount(1) - _gc1,
                    ["gc2"] = GC.CollectionCount(2) - _gc2,
                    ["alloc_bytes"] = Math.Max(0, GC.GetTotalAllocatedBytes(false) - _allocated)
                });
                while (Owner._recentJobs.Count > 50)
                    Owner._recentJobs.Dequeue();
            }
            if (t_job == this)
                t_job = null;
        }
    }

    // ------------------------------------------------------------------------------------------------ readout

    private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 3);

    private long WallTicks() => _startTimestamp == 0 ? 0 : (_stopTimestamp != 0 ? _stopTimestamp : Stopwatch.GetTimestamp()) - _startTimestamp;

    internal long EventCount { get { lock (_gate) return _written; } }

    /// <summary>Status plus the aggregate table. <paramref name="jobs"/>: only events of those job ids (computed
    /// from the retained ring, so a long session may have dropped early events; "events.dropped" says so).</summary>
    internal JsonObject Report(int top = 30, IReadOnlyCollection<string>? jobs = null)
    {
        top = Math.Clamp(top, 1, 500);
        lock (_gate)
        {
            var wall = WallTicks();
            Dictionary<string, Aggregate> byName;
            Dictionary<(string Action, string Name), Aggregate> byAction;
            Dictionary<string, (long Jobs, long Ticks)> actionTotals;
            if (jobs is { Count: > 0 })
            {
                byName = new(StringComparer.Ordinal);
                byAction = new();
                actionTotals = new(StringComparer.Ordinal);
                foreach (var item in RetainedLocked())
                {
                    if (item.JobId is null || !jobs.Contains(item.JobId))
                        continue;
                    Accumulate(byName, item.Name, item.Cat, item.Duration, item.Self, item.Counters);
                    Accumulate(byAction, (item.Action ?? NoAction, item.Name), item.Cat, item.Duration, item.Self, item.Counters);
                    if (item.Name == "job" && item.Action is not null)
                    {
                        var t = actionTotals.GetValueOrDefault(item.Action);
                        actionTotals[item.Action] = (t.Jobs + 1, t.Ticks + item.Duration);
                    }
                }
            }
            else
            {
                byName = _byName;
                byAction = _byAction;
                actionTotals = _actionTotals;
            }
            var spans = new JsonArray();
            foreach (var (name, aggregate) in byName.OrderByDescending(p => p.Value.Self).ThenBy(p => p.Key, StringComparer.Ordinal).Take(top))
                spans.Add(Row(name, aggregate, wall));
            var actions = new JsonArray();
            foreach (var (action, totals) in actionTotals.OrderByDescending(p => p.Value.Ticks).ThenBy(p => p.Key, StringComparer.Ordinal))
            {
                var rows = new JsonArray();
                foreach (var (key, aggregate) in byAction.Where(p => p.Key.Action == action && p.Key.Name != "job")
                             .OrderByDescending(p => p.Value.Self).ThenBy(p => p.Key.Name, StringComparer.Ordinal).Take(Math.Min(top, 15)))
                    rows.Add(Row(key.Name, aggregate, totals.Ticks));
                actions.Add(new JsonObject
                {
                    ["action"] = action,
                    ["jobs"] = totals.Jobs,
                    ["total_ms"] = Ms(totals.Ticks),
                    ["mean_ms"] = totals.Jobs == 0 ? 0 : Ms(totals.Ticks / totals.Jobs),
                    ["wall_pct"] = wall <= 0 ? 0 : Math.Round(100.0 * totals.Ticks / wall, 2),
                    ["top"] = rows
                });
            }
            var retained = Math.Min(_written, _ring.Length);
            var recent = new JsonArray();
            foreach (var job in _recentJobs.Reverse())
                if (jobs is not { Count: > 0 } || jobs.Contains((string?)job["job_id"] ?? ""))
                    recent.Add(job.DeepClone());
            return new JsonObject
            {
                ["schema"] = Schema,
                ["enabled"] = Enabled,
                ["started_utc"] = _startedUtc?.ToString("O"),
                ["stopped_utc"] = _stoppedUtc?.ToString("O"),
                ["wall_ms"] = Ms(wall),
                ["options"] = new JsonObject
                {
                    ["scope"] = _options.Actions is { } scoped ? new JsonArray(scoped.Select(a => (JsonNode)a).ToArray()) : "all",
                    ["max_events"] = _options.MaxEvents,
                    ["include_details"] = _options.IncludeDetails
                },
                ["events"] = new JsonObject
                {
                    ["recorded"] = _written,
                    ["retained"] = retained,
                    ["dropped"] = _written - retained,
                    ["capacity"] = _ring.Length
                },
                ["overhead"] = new JsonObject
                {
                    ["ns_per_span"] = Math.Round(_overheadNsPerSpan, 1),
                    ["spans"] = _spans,
                    ["estimated_ms"] = Math.Round(_spans * _overheadNsPerSpan / 1e6, 3),
                    ["estimated_pct_of_wall"] = wall <= 0 ? 0 : Math.Round(100.0 * _spans * _overheadNsPerSpan / 1e6 / (wall * 1000.0 / Stopwatch.Frequency), 3)
                },
                ["job_filter"] = jobs is { Count: > 0 } ? new JsonArray(jobs.Select(j => (JsonNode)j).ToArray()) : null,
                ["spans"] = spans,
                ["actions"] = actions,
                ["recent_jobs"] = recent
            };
        }
    }

    private static JsonObject Row(string name, Aggregate aggregate, long wall)
    {
        var sorted = aggregate.Samples.ToArray();
        Array.Sort(sorted);
        var row = new JsonObject
        {
            ["name"] = name,
            ["cat"] = aggregate.Cat,
            ["count"] = aggregate.Count,
            ["total_ms"] = Ms(aggregate.Total),
            ["self_ms"] = Ms(aggregate.Self),
            ["mean_ms"] = aggregate.Count == 0 ? 0 : Ms(aggregate.Total / aggregate.Count),
            ["p50_ms"] = Ms(Percentile(sorted, 0.50)),
            ["p95_ms"] = Ms(Percentile(sorted, 0.95)),
            ["max_ms"] = Ms(aggregate.Max),
            ["self_pct"] = wall <= 0 ? 0 : Math.Round(100.0 * aggregate.Self / wall, 2)
        };
        if (aggregate.Counters is { Count: > 0 } counters)
        {
            var values = new JsonObject();
            foreach (var (key, value) in counters.OrderBy(p => p.Key, StringComparer.Ordinal))
                values[key] = value;
            row["counters"] = values;
        }
        return row;
    }

    /// <summary>Nearest-rank percentile of sorted samples (0 when empty).</summary>
    internal static long Percentile(long[] sorted, double q)
    {
        if (sorted.Length == 0)
            return 0;
        var rank = (int)Math.Ceiling(q * sorted.Length);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Length - 1)];
    }

    private IEnumerable<Event> RetainedLocked()
    {
        var retained = Math.Min(_written, _ring.Length);
        for (var i = _written - retained; i < _written; i++)
            yield return _ring[(int)(i % _ring.Length)];
    }

    internal Event[] Retained()
    {
        lock (_gate)
            return RetainedLocked().ToArray();
    }

    /// <summary>Chrome trace-event JSON (Perfetto, speedscope, chrome://tracing). Timestamps are Unix microseconds so
    /// the client's track (etch profile trace) lines up; pid 1 = the plugin; spans are "X" events, one track per
    /// thread plus a phase track per thread for JobPhases.</summary>
    internal byte[] ChromeTrace(IReadOnlyCollection<string>? jobs = null)
    {
        Event[] events;
        long startTimestamp;
        DateTimeOffset startedUtc;
        lock (_gate)
        {
            events = RetainedLocked().Where(e => jobs is not { Count: > 0 } || (e.JobId is not null && jobs.Contains(e.JobId))).ToArray();
            startTimestamp = _startTimestamp;
            startedUtc = _startedUtc ?? DateTimeOffset.UtcNow;
        }
        var originUs = startedUtc.ToUnixTimeMilliseconds() * 1000.0;
        double Us(long ticks) => Math.Round(ticks * 1e6 / Stopwatch.Frequency, 3);
        Array.Sort(events, (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Duration.CompareTo(a.Duration));
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("displayTimeUnit", "ms");
            writer.WriteStartObject("otherData");
            writer.WriteString("schema", Schema);
            writer.WriteString("clock", "unix-microseconds");
            writer.WriteString("started_utc", startedUtc.ToString("O"));
            writer.WriteEndObject();
            writer.WriteStartArray("traceEvents");
            Metadata(writer, "process_name", 0, "etch plugin");
            foreach (var thread in events.Select(e => (e.Thread, Phase: e.Cat == "phase")).Distinct().OrderBy(t => t.Thread).ThenBy(t => t.Phase))
            {
                var label = thread.Thread == _mainThread ? "Altium main thread" : "thread " + thread.Thread;
                Metadata(writer, "thread_name", TrackId(thread.Thread, thread.Phase), thread.Phase ? label + " (phases)" : label);
            }
            foreach (var item in events)
            {
                writer.WriteStartObject();
                writer.WriteString("name", item.Name);
                writer.WriteString("cat", item.Cat);
                writer.WriteString("ph", "X");
                writer.WriteNumber("ts", Math.Round(originUs + Us(item.Start - startTimestamp), 3));
                writer.WriteNumber("dur", Us(item.Duration));
                writer.WriteNumber("pid", 1);
                writer.WriteNumber("tid", TrackId(item.Thread, item.Cat == "phase"));
                writer.WriteStartObject("args");
                if (item.Detail is not null)
                    writer.WriteString("detail", item.Detail);
                if (item.JobId is not null)
                    writer.WriteString("job", item.JobId);
                if (item.Action is not null)
                    writer.WriteString("action", item.Action);
                writer.WriteNumber("self_us", Us(item.Self));
                if (item.Counters is not null)
                    foreach (var (key, value) in item.Counters)
                        writer.WriteNumber(key, value);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static int TrackId(int thread, bool phase) => phase ? 1_000_000 + thread : thread;

    private static void Metadata(Utf8JsonWriter writer, string name, int tid, string value)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("ph", "M");
        writer.WriteNumber("pid", 1);
        writer.WriteNumber("tid", tid);
        writer.WriteStartObject("args");
        writer.WriteString("name", value);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    // ------------------------------------------------------------------------------------------------ bridge

    /// <summary>AppDomain data key of the bridge the reloadable worker binds to (its own Prof copy lives in another
    /// AssemblyLoadContext, so only BCL types cross: the flag array and delegates).</summary>
    internal const string BridgeKey = "Etch.Profiler.v1";

    internal object[] Bridge() =>
    [
        Flags,
        (Func<string, string?, int>)((name, detail) => Begin(name, detail)),
        (Action<int>)End,
        (Action<string, long>)Count,
        (Action<string, long>)Phase,
        (Action)Step
    ];
}
