using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;

namespace Etch.Plugin;

// Speed features without Altium or Windows types (the SpeedTests tool runs them on any OS):
// the ordered work pipeline (pipelining), read-job coalescing keys, the per-visit drain budget (batching),
// the job change signal and SSE framing (push), the quiet-scope runner and policy, and the warm-up state.

/// <summary>
/// One ordered background lane for non-Altium work (file writes, result serialization, journal and access-log
/// writes). Items run strictly in submission order on one thread-pool consumer that exists only while work is
/// queued (no lingering thread, so the collectible action worker can still unload). The queue is bounded by item
/// count and bytes: <see cref="Enqueue"/> blocks the caller (back-pressure) until there is room. The first failure is
/// kept and re-thrown on the caller's thread at the next <see cref="WaitFor"/> or <see cref="Flush"/>; later items
/// still run. Paths named at submit can be awaited one by one, so a reader of an output waits only for that output.
/// </summary>
internal sealed class OrderedWorkPipeline
{
    private readonly object _gate = new();
    private readonly Queue<Item> _items = new();
    private readonly Dictionary<string, int> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxItems;
    private readonly long _maxBytes;
    private long _queuedBytes;
    private int _inFlight;
    private bool _consumerRunning;
    private ExceptionDispatchInfo? _failure;
    private long _completed;

    private sealed record Item(Action Work, string[] Paths, long Bytes);

    internal OrderedWorkPipeline(int maxItems = 8, long maxBytes = 256L * 1024 * 1024)
    {
        _maxItems = Math.Max(1, maxItems);
        _maxBytes = Math.Max(1, maxBytes);
    }

    /// <summary>Items queued or running (0 = idle).</summary>
    internal int Pending
    {
        get
        {
            lock (_gate)
                return _items.Count + _inFlight;
        }
    }

    internal long Completed => Interlocked.Read(ref _completed);

    /// <summary>Queue one item; blocks while the queue is full (back-pressure). An item larger than the byte bound
    /// waits until the queue is empty and then runs alone.</summary>
    internal void Enqueue(Action work, long bytes = 0, params string[] paths)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            while (_items.Count + _inFlight > 0 &&
                   (_items.Count + _inFlight >= _maxItems || _queuedBytes + Math.Max(0, bytes) > _maxBytes))
                Monitor.Wait(_gate);
            _items.Enqueue(new Item(work, paths ?? [], Math.Max(0, bytes)));
            _queuedBytes += Math.Max(0, bytes);
            foreach (var path in paths ?? [])
                _pendingPaths[path] = _pendingPaths.TryGetValue(path, out var count) ? count + 1 : 1;
            if (_consumerRunning)
                return;
            _consumerRunning = true;
        }
        ThreadPool.UnsafeQueueUserWorkItem(_ => Consume(), null);
    }

    /// <summary>Write bytes to a file through the lane (same bytes as File.WriteAllBytes).</summary>
    internal void WriteFile(string path, byte[] bytes) => Enqueue(() => File.WriteAllBytes(path, bytes), bytes.LongLength, path);

    /// <summary>Wait until no queued item names <paramref name="path"/>; re-throws a lane failure.</summary>
    internal void WaitFor(string path)
    {
        lock (_gate)
        {
            while (_pendingPaths.ContainsKey(path))
                Monitor.Wait(_gate);
        }
        ThrowIfFailed();
    }

    /// <summary>Wait until every queued item has run; re-throws (once) the first failure.</summary>
    internal void Flush()
    {
        lock (_gate)
        {
            while (_items.Count + _inFlight > 0)
                Monitor.Wait(_gate);
        }
        ThrowIfFailed();
    }

    private void ThrowIfFailed()
    {
        ExceptionDispatchInfo? failure;
        lock (_gate)
        {
            failure = _failure;
            _failure = null;
        }
        failure?.Throw();
    }

    private void Consume()
    {
        while (true)
        {
            Item item;
            lock (_gate)
            {
                if (_items.Count == 0)
                {
                    _consumerRunning = false;
                    Monitor.PulseAll(_gate);
                    return;
                }
                item = _items.Dequeue();
                _inFlight++;
            }
            try { item.Work(); }
            catch (Exception ex)
            {
                lock (_gate)
                    _failure ??= ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                lock (_gate)
                {
                    _inFlight--;
                    _queuedBytes -= item.Bytes;
                    foreach (var path in item.Paths)
                        if (_pendingPaths.TryGetValue(path, out var count))
                        {
                            if (count <= 1)
                                _pendingPaths.Remove(path);
                            else
                                _pendingPaths[path] = count - 1;
                        }
                    Interlocked.Increment(ref _completed);
                    Monitor.PulseAll(_gate);
                }
            }
        }
    }
}

/// <summary>Output-file writes of the render actions go through one ordered lane, so Altium renders item N+1 while
/// item N's PNG and sidecar are written. Readers of an output call <see cref="WaitFor"/>; every job ends with
/// <see cref="Flush"/> (worker and host), so a finished job's files are always complete on disk.</summary>
internal static class RenderOutputWrites
{
    // Bounded: about ten 1600x1000 RGBA-sized frames (6.4 MB each) in flight; the renderer waits beyond that.
    private static readonly OrderedWorkPipeline Lane = new(maxItems: 16, maxBytes: 64L * 1024 * 1024);
    // PNG encodes of library captures, off Altium's UI thread: same bound (raw frame bytes), same back-pressure. An
    // encode item writes its outputs through Lane, so it names the same paths until its writes are queued.
    private static readonly OrderedWorkPipeline Encodes = new(maxItems: 16, maxBytes: 64L * 1024 * 1024);
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Off = write inline (the pre-1.8 path); the tests compare both.</summary>
    internal static bool Enabled { get; set; } = true;

    internal static void WriteAllBytes(string path, byte[] bytes)
    {
        if (Enabled)
            Lane.WriteFile(path, bytes);
        else
            File.WriteAllBytes(path, bytes);
    }

    /// <summary>Same bytes as File.WriteAllText(path, text) (UTF-8, no BOM).</summary>
    internal static void WriteAllText(string path, string text) => WriteAllBytes(path, Utf8NoBom.GetBytes(text));

    /// <summary>Run <paramref name="work"/> (encode, hash, write <paramref name="paths"/>) on the encode lane; inline
    /// when the lanes are off. Blocks while the lane holds <c>64 MiB</c> or 16 items (back-pressure). A failure fails
    /// the job at its <see cref="Flush"/> (or at <see cref="WaitFor"/> of one of the paths).</summary>
    internal static void Encode(Action work, long bytes, params string[] paths)
    {
        if (Enabled)
            Encodes.Enqueue(work, bytes, paths);
        else
            work();
    }

    internal static void WaitFor(string path)
    {
        if (Encodes.Pending > 0)
            Encodes.WaitFor(path);
        if (Lane.Pending > 0)
            Lane.WaitFor(path);
    }

    /// <summary>All encodes first (they queue writes), then all writes.</summary>
    internal static void Flush()
    {
        ExceptionDispatchInfo? first = null;
        try { Encodes.Flush(); }
        catch (Exception ex) { first = ExceptionDispatchInfo.Capture(ex); }
        try { Lane.Flush(); }
        catch (Exception ex) { first ??= ExceptionDispatchInfo.Capture(ex); }
        first?.Throw();
    }

    internal static int Pending => Encodes.Pending + Lane.Pending;
}

/// <summary>
/// Coalescing of identical concurrent read jobs. Two requests share one run only when the action, the canonical
/// params, the caller kind and access mode (X-Etch-Client "cli" / "mcp; mode=…") and the document epoch are all equal.
/// Writes, self-test jobs and actions with side effects outside the documents are never coalesced. A follower joins
/// only a leader that has not started yet, so the single run happens after both requests arrived.
/// </summary>
internal static class JobCoalesceCore
{
    /// <summary>Read actions that still act on Altium's UI or the plugin itself: always run per request.</summary>
    private static readonly string[] NeverPrefixes = ["system.", "show.", "selection.", "crossprobe.", "cross_probe.", "ui.", "dialog.", "workspace.", "document.", "upgrade.", "vcs."];

    internal static bool Eligible(string action, bool mutating, bool selfTest)
    {
        if (mutating || selfTest || string.IsNullOrWhiteSpace(action))
            return false;
        foreach (var prefix in NeverPrefixes)
            if (action.StartsWith(prefix, StringComparison.Ordinal))
                return false;
        return true;
    }

    /// <summary>Caller kind and access mode from X-Etch-Client; the free-text label is not part of the identity.</summary>
    internal static string CallerMode(string? clientHeader)
    {
        if (string.IsNullOrWhiteSpace(clientHeader))
            return "none";
        var parts = clientHeader.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var kind = parts.Length > 0 ? parts[0] : "none";
        var mode = parts.FirstOrDefault(part => part.StartsWith("mode=", StringComparison.Ordinal)) ?? "";
        return kind + (mode.Length > 0 ? ";" + mode : "");
    }

    /// <summary>The coalescing key, or null when the request must run on its own.</summary>
    internal static string? Key(string action, JsonElement parameters, bool mutating, bool selfTest, string? clientHeader, long documentEpoch)
    {
        if (!Eligible(action, mutating, selfTest))
            return null;
        string canonical;
        try { canonical = Canonical(parameters); }
        catch (Exception) { return null; }
        return string.Join("\n", action, CallerMode(clientHeader), documentEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture), canonical);
    }

    /// <summary>Params with object members sorted by name (ordinal), numbers and strings as sent.</summary>
    internal static string Canonical(JsonElement value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            Write(writer, value);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Write(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    Write(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    Write(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}

/// <summary>
/// How many queued jobs one UI-thread visit may run. A visit always runs one job; it continues with the next queued
/// job only while both are reads, the visit is under its time budget (about 50 ms) and under the job cap, so Altium's
/// message loop gets the thread back at least every budget (a job longer than the budget ends the visit after it).
/// A write always runs alone.
/// </summary>
internal static class DrainBudget
{
    internal static readonly TimeSpan Default = TimeSpan.FromMilliseconds(50);
    internal const int MaxJobsPerVisit = 16;

    internal static bool Continue(int ranThisVisit, TimeSpan elapsed, bool lastWasRead, bool nextIsRead, TimeSpan budget)
        => ranThisVisit >= 1 && ranThisVisit < MaxJobsPerVisit && lastWasRead && nextIsRead && elapsed < budget;
}

/// <summary>A per-job change counter that waiters can await (status and progress changes bump it).</summary>
internal sealed class JobChangeSignal
{
    private readonly object _gate = new();
    private long _version;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal long Version => Interlocked.Read(ref _version);

    internal void Bump()
    {
        TaskCompletionSource fired;
        lock (_gate)
        {
            _version++;
            fired = _changed;
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        fired.TrySetResult();
    }

    /// <summary>Completes with true as soon as the version is past <paramref name="seen"/>; false at the timeout.</summary>
    internal async Task<bool> WaitAsync(long seen, TimeSpan timeout, CancellationToken cancellation = default)
    {
        Task changed;
        lock (_gate)
        {
            if (_version > seen)
                return true;
            changed = _changed.Task;
        }
        if (timeout <= TimeSpan.Zero)
            return false;
        try { await changed.WaitAsync(timeout, cancellation).ConfigureAwait(false); }
        catch (TimeoutException) { }
        return Version > seen;
    }
}

/// <summary>Server-sent-events framing (text/event-stream): one event = event, id, one data line, blank line.</summary>
internal static class SseFormat
{
    internal static byte[] Event(string name, long id, string json)
    {
        if (name.Contains('\n') || name.Contains('\r'))
            throw new ArgumentException("SSE event names are single-line.", nameof(name));
        // JSON from System.Text.Json never contains a raw newline, so one data line carries the whole payload.
        var data = json.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes($"event: {name}\nid: {id}\ndata: {data}\n\n");
    }

    internal static byte[] Retry(int milliseconds) => Encoding.UTF8.GetBytes($"retry: {milliseconds}\n\n");

    internal static byte[] Heartbeat() => Encoding.UTF8.GetBytes(": keep-alive\n\n");
}

/// <summary>
/// Runs a list of enter/exit steps: enters in order, exits in reverse, always. A step whose enter throws is not
/// exited; the steps entered before it are. Every exit runs even when another exit throws. Errors are reported to the
/// callback and kept in <see cref="Errors"/>, never thrown: a restore problem must not replace the action's own
/// outcome or exception (Dispose runs in a finally).
/// </summary>
internal sealed class QuietScope : IDisposable
{
    private readonly List<(string Name, Action Exit)> _entered = [];
    private readonly Action<string, Exception>? _onError;
    private int _disposed;

    internal QuietScope(IEnumerable<(string Name, Action Enter, Action Exit)> steps, Action<string, Exception>? onError = null)
    {
        _onError = onError;
        foreach (var step in steps)
        {
            try
            {
                step.Enter();
                _entered.Add((step.Name, step.Exit));
            }
            catch (Exception ex)
            {
                Errors.Add(step.Name + ".enter: " + ex.Message);
                try { _onError?.Invoke(step.Name + ".enter", ex); }
                catch (Exception) { }
            }
        }
    }

    internal string[] Entered => _entered.Select(step => step.Name).ToArray();

    internal List<string> Errors { get; } = [];

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        for (var index = _entered.Count - 1; index >= 0; index--)
        {
            try { _entered[index].Exit(); }
            catch (Exception ex)
            {
                Errors.Add(_entered[index].Name + ".exit: " + ex.Message);
                try { _onError?.Invoke(_entered[index].Name + ".exit", ex); }
                catch (Exception) { }
            }
        }
    }
}

/// <summary>
/// The quiet scope of the running job (one per assembly copy: the action worker enters it around the action). Before
/// any screen capture and before a step that may show a dialog, <see cref="BeforeVisualWork"/> restores Altium's
/// screen updates for the rest of the job: a capture must never see a frozen (stale) canvas, which would pass the
/// "two identical frames" check, and a dialog must paint normally.
/// </summary>
internal static class QuietGate
{
    private static QuietScope? _active;

    internal static bool Active => Volatile.Read(ref _active) is not null;

    internal static void Enter(QuietScope? scope)
    {
        Exit();
        Volatile.Write(ref _active, scope);
    }

    /// <summary>Restore now (idempotent); true when a quiet scope was active.</summary>
    internal static bool BeforeVisualWork()
    {
        var scope = Interlocked.Exchange(ref _active, null);
        scope?.Dispose();
        return scope is not null;
    }

    internal static void Exit() => BeforeVisualWork();
}

/// <summary>Which jobs run with Altium's screen updates suspended: mutating batch jobs (bulk.execute,
/// change_set.apply, *.apply / *.converge) whose params name no render, capture, preview, snapshot or show step.</summary>
internal static class QuietPolicy
{
    private static readonly string[] VisualWords = ["render", "capture", "snapshot", "preview", "show", "visual", "screenshot", "highlight", "inspect_view"];

    internal static bool ShouldQuiet(string action, bool mutating, JsonElement parameters, bool enabled = true)
    {
        if (!enabled || !mutating || IsVisual(action))
            return false;
        var batch = action is "bulk.execute" or "change_set.apply" || action.EndsWith(".apply", StringComparison.Ordinal) || action.EndsWith(".converge", StringComparison.Ordinal);
        return batch && !NamesVisualStep(parameters, 0);
    }

    internal static bool IsVisual(string action)
    {
        foreach (var word in VisualWords)
            if (action.Contains(word, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool NamesVisualStep(JsonElement value, int depth)
    {
        if (depth > 32)
            return true;   // unknown shape this deep: stay loud
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (property.Name is "action" or "op" or "operation" && property.Value.ValueKind == JsonValueKind.String && IsVisual(property.Value.GetString() ?? ""))
                        return true;
                    if (NamesVisualStep(property.Value, depth + 1))
                        return true;
                }
                return false;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                    if (NamesVisualStep(item, depth + 1))
                        return true;
                return false;
            default:
                return false;
        }
    }
}

/// <summary>
/// Engine warm-up at Altium start: once per session, after Altium has been idle for <see cref="IdleDelay"/>, start
/// the PCB, schematic and 3D servers (no document is opened). Skipped while a job is queued or running; never
/// retried after it ran. The state is shown on /v1/health (warm_up), the etch panel and `etch doctor`.
/// </summary>
internal sealed class WarmUpState
{
    internal static readonly string[] Servers = ["PCB", "SCH", "PCB3D"];
    internal static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(3);

    private readonly object _gate = new();
    private readonly List<object> _servers = [];
    private DateTimeOffset? _idleSince;

    private int _next;
    private bool _failed;
    private double _engineMs;

    internal string Status { get; private set; } = "pending";   // pending | running | done | off | failed
    internal DateTimeOffset? CompletedUtc { get; private set; }
    internal double? ElapsedMs { get; private set; }

    /// <summary>Server-registry calls during Altium's cold start crash X2.exe (WorkspaceActions
    /// NativeServerRegistryNotBeforeUtc): the warm-up never starts before process start + this.</summary>
    internal static readonly TimeSpan ColdStartGuard = TimeSpan.FromSeconds(120);

    /// <summary>The engine to start next, or null when all are done.</summary>
    internal string? NextServer
    {
        get { lock (_gate) return _next < Servers.Length ? Servers[_next] : null; }
    }

    /// <summary>Called on every dispatcher tick; true when the next engine should start now: one engine per idle
    /// window of 3 s, so starting one engine (which blocks the UI thread) never makes the next look "busy", and a job
    /// that arrives in between runs first.</summary>
    internal bool ShouldRun(bool enabled, bool altiumIdle, DateTimeOffset now, DateTimeOffset? notBefore = null)
    {
        lock (_gate)
        {
            if (Status is not ("pending" or "running") || _next >= Servers.Length)
                return false;
            if (!enabled)
            {
                if (Status == "pending")
                    Status = "off";
                return false;
            }
            if (notBefore is { } guard && now < guard)
            {
                _idleSince = null;
                return false;
            }
            if (!altiumIdle)
            {
                _idleSince = null;
                return false;
            }
            _idleSince ??= now;
            if (now - _idleSince.Value < IdleDelay)
                return false;
            _idleSince = null;              // the next engine waits for a fresh idle window
            Status = "running";
            return true;
        }
    }

    /// <summary>Records the outcome of the next engine; the last one finishes the warm-up.</summary>
    internal void Record(string server, string outcome, double elapsedMs, string? error = null)
    {
        lock (_gate)
        {
            _servers.Add(new { server, outcome, elapsed_ms = Math.Round(elapsedMs, 1), error });
            _failed |= outcome == "failed";
            _engineMs += elapsedMs;
            if (_next < Servers.Length && Servers[_next] == server)
                _next++;
            if (_next < Servers.Length)
                return;
            Status = _failed ? "failed" : "done";
            ElapsedMs = Math.Round(_engineMs, 1);
            CompletedUtc = DateTimeOffset.UtcNow;
        }
    }

    internal object Health(bool enabled)
    {
        lock (_gate)
            return new
            {
                enabled,
                status = Status,
                servers = _servers.ToArray(),
                elapsed_ms = ElapsedMs,
                completed_utc = CompletedUtc
            };
    }

    /// <summary>One line for the etch panel.</summary>
    internal string PanelLine(bool enabled)
    {
        lock (_gate)
            return !enabled || Status == "off" ? "Warm-up: off (server.json warmUpAtStart)"
                : Status switch
                {
                    "done" => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Warm-up: engines ready ({ElapsedMs / 1000:0.0} s)"),
                    "failed" => "Warm-up: finished with errors (see etch doctor)",
                    "running" => "Warm-up: starting engines…",
                    _ => "Warm-up: waits for Altium to finish starting and be idle"
                };
    }
}
