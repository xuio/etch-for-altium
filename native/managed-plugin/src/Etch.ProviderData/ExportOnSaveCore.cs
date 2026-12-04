using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Etch.ProviderData;

/// <summary>
/// Export-on-save policy for in-Altium document sync: the server.json setting (key <see cref="Key"/>,
/// absent = on) and the routing of one save event. Pure: no Altium, no clock, no file access.
/// </summary>
public static class ExportOnSaveCore
{
    public const string Key = "exportOnSave";
    public const int DebounceMs = 750;
    public const string Suppress = "self-write-suppressed";
    public const string PullNow = "pull-now";
    public const string PullDebounced = "pull-debounced";
    public const string MarkStale = "mark-stale";

    /// <summary>The setting in one server.json text. Absent, non-boolean or unreadable = on (the default).</summary>
    public static (bool Enabled, string Source) Read(string? serverJsonText)
    {
        if (string.IsNullOrWhiteSpace(serverJsonText))
            return (true, "default");
        try
        {
            if (JsonNode.Parse(serverJsonText) is not JsonObject root || !root.TryGetPropertyValue(Key, out var value))
                return (true, "default");
            return value is JsonValue scalar && scalar.TryGetValue<bool>(out var enabled)
                ? (enabled, "server.json")
                : (true, "default-invalid-value");
        }
        catch (Exception)
        {
            // Any unreadable text (invalid JSON, a duplicate key, ...) falls back to the default; never throws.
            return (true, "default-unreadable");
        }
    }

    /// <summary>server.json text with only <see cref="Key"/> set; every other key keeps its value and order.</summary>
    public static string Write(string serverJsonText, bool enabled)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(serverJsonText) as JsonObject ?? throw new InvalidDataException("server.json is not a JSON object.");
            root[Key] = enabled;
        }
        catch (Exception exception) when (exception is not InvalidDataException)
        {
            throw new InvalidDataException("server.json is not readable JSON (" + exception.Message + "); fix it on the host first.");
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new DefaultJsonTypeInfoResolver() });
    }

    /// <summary>
    /// One save or sync event: etch's own writes are suppressed; an explicit request (Sync to etch, panel
    /// button, /v1/etch/sync, /v1/etch/user-save) pulls now; a GUI save pulls after the debounce when
    /// export-on-save is on and only marks the document stale when it is off.
    /// </summary>
    public static string Route(bool selfWrite, bool exportOnSave, bool immediate) =>
        selfWrite ? Suppress : immediate ? PullNow : exportOnSave ? PullDebounced : MarkStale;

    /// <summary>True when a setting source means the configured value could not be used.</summary>
    public static bool IsFallback(string source) => source is "default-invalid-value" or "default-unreadable";

    /// <summary>Host error codes that mean "not exportable right now" (state stale with a reason), not a failure.</summary>
    public static bool IsDeferral(string? errorCode) => errorCode is "UNSAVED_DOCUMENT_CHANGES" or "PCBLIB_OPEN_NOT_READABLE";
}

/// <summary>What the host decides for one due pull.</summary>
public enum PullHold { Run, Wait, Drop }

/// <summary>
/// Debounced pull queue: one pending pull per document, so a save burst gives one pull. A pull waits while the
/// same document's previous pull runs; an automatic (save-triggered) pull also waits while the host is busy
/// (another job running or queued, etch writing, the user typing). Thread-safe.
/// </summary>
public sealed class SyncDebounceQueue<T>
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Item> _items = new(StringComparer.OrdinalIgnoreCase);

    public sealed record Item(string Path, string Key, T Payload, DateTimeOffset ReadyUtc, bool Automatic, int Coalesced);

    /// <summary>Queue or replace the pending pull for <paramref name="path"/>; returns how many earlier requests it absorbed.</summary>
    public int Request(string path, string key, T payload, DateTimeOffset readyUtc, bool automatic)
    {
        lock (_gate)
        {
            if (_items.TryGetValue(path, out var prior))
            {
                var stillAutomatic = prior.Automatic && automatic;
                var ready = automatic ? (stillAutomatic ? readyUtc : prior.ReadyUtc) : readyUtc < prior.ReadyUtc ? readyUtc : prior.ReadyUtc;
                _items[path] = new Item(path, key, payload, ready, stillAutomatic, prior.Coalesced + 1);
                return prior.Coalesced + 1;
            }
            _items[path] = new Item(path, key, payload, readyUtc, automatic, 0);
            return 0;
        }
    }

    /// <summary>
    /// Decide every due pull (ReadyUtc reached): Run (removed and returned), Wait (kept; the first wait reason is
    /// returned) or Drop (removed, returned as dropped). Not-yet-due pulls wait with reason "debounce".
    /// </summary>
    public (IReadOnlyList<Item> Run, IReadOnlyList<(Item Item, string Reason)> Dropped, string? WaitReason) Take(
        DateTimeOffset nowUtc, Func<Item, (PullHold Hold, string? Reason)> decide)
    {
        lock (_gate)
        {
            var run = new List<Item>();
            var dropped = new List<(Item, string)>();
            string? wait = null;
            foreach (var item in _items.Values.OrderBy(item => item.ReadyUtc).ToArray())
            {
                if (item.ReadyUtc > nowUtc)
                {
                    wait ??= "debounce";
                    continue;
                }
                var (hold, reason) = decide(item);
                if (hold == PullHold.Wait)
                {
                    wait = reason ?? wait ?? "waiting";
                    continue;
                }
                _items.Remove(item.Path);
                if (hold == PullHold.Run)
                    run.Add(item);
                else
                    dropped.Add((item, reason ?? "dropped"));
            }
            return (run, dropped, wait);
        }
    }

    /// <summary>The old contract: run every due pull unless its document's pull runs or (automatic) the host is busy.</summary>
    public IReadOnlyList<Item> TakeDue(DateTimeOffset nowUtc, Func<string, bool> running, bool hostBusy) =>
        Take(nowUtc, item => running(item.Path) || (item.Automatic && hostBusy) ? (PullHold.Wait, null) : (PullHold.Run, null)).Run;

    /// <summary>Remove a pending save-triggered pull (export-on-save switched off); explicit syncs stay.</summary>
    public bool RemoveAutomatic(string path)
    {
        lock (_gate)
            return _items.TryGetValue(path, out var item) && item.Automatic && _items.Remove(path);
    }

    public bool HasDue(DateTimeOffset nowUtc)
    {
        lock (_gate)
            return _items.Values.Any(item => item.ReadyUtc <= nowUtc);
    }

    public bool IsPending(string path)
    {
        lock (_gate)
            return _items.ContainsKey(path);
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _items.Count;
        }
    }
}
