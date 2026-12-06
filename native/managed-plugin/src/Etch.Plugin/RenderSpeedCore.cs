using System.Buffers.Binary;

namespace Etch.Plugin;

// Native PCB render bookkeeping without Altium or Windows types (the RenderSpeedTests tool runs it on any OS):
// the frame equality hash, the frame buffer pool, the stable-frame rule with a seed frame, the fit margins, the
// selection ledger and the state-major render order.

/// <summary>
/// Equality hash of a raw RenderToDC frame (XXH64 over every byte). It is only ever compared with another frame's
/// hash to decide whether two frames are identical; saved PNGs still carry their SHA-256.
/// </summary>
internal static class FrameHash
{
    private const ulong P1 = 11400714785074694791UL;
    private const ulong P2 = 14029467366897019727UL;
    private const ulong P3 = 1609587929392839161UL;
    private const ulong P4 = 9650029242287828579UL;
    private const ulong P5 = 2870177450012600261UL;

    internal static string Of(ReadOnlySpan<byte> data) => "xxh64:" + Compute(data).ToString("x16");

    internal static ulong Compute(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        var length = data.Length;
        var offset = 0;
        ulong hash;
        if (length >= 32)
        {
            var v1 = seed + P1 + P2;
            var v2 = seed + P2;
            var v3 = seed;
            var v4 = seed - P1;
            var limit = length - 32;
            for (; offset <= limit; offset += 32)
            {
                v1 = Round(v1, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset)));
                v2 = Round(v2, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset + 8)));
                v3 = Round(v3, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset + 16)));
                v4 = Round(v4, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset + 24)));
            }
            hash = Rotl(v1, 1) + Rotl(v2, 7) + Rotl(v3, 12) + Rotl(v4, 18);
            hash = Merge(hash, v1);
            hash = Merge(hash, v2);
            hash = Merge(hash, v3);
            hash = Merge(hash, v4);
        }
        else
            hash = seed + P5;
        hash += (ulong)length;
        for (; offset + 8 <= length; offset += 8)
        {
            hash ^= Round(0, BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset)));
            hash = Rotl(hash, 27) * P1 + P4;
        }
        if (offset + 4 <= length)
        {
            hash ^= BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset)) * P1;
            hash = Rotl(hash, 23) * P2 + P3;
            offset += 4;
        }
        for (; offset < length; offset++)
        {
            hash ^= data[offset] * P5;
            hash = Rotl(hash, 11) * P1;
        }
        hash ^= hash >> 33;
        hash *= P2;
        hash ^= hash >> 29;
        hash *= P3;
        hash ^= hash >> 32;
        return hash;
    }

    private static ulong Round(ulong accumulator, ulong input) => Rotl(accumulator + input * P2, 31) * P1;
    private static ulong Merge(ulong hash, ulong value) => (hash ^ Round(0, value)) * P1 + P4;
    private static ulong Rotl(ulong value, int bits) => (value << bits) | (value >> (64 - bits));
}

/// <summary>
/// A small pool of reusable frame objects (pixel buffers, bitmaps): a frame is 6.4 MB at 1600x1000, and four of them
/// per footprint used to be allocated and dropped. <see cref="Rent"/> reuses a pooled item that fits, otherwise
/// creates one; <see cref="Return"/> keeps up to <c>capacity</c> items and discards the rest (and anything that no
/// longer fits). Thread-safe, though the render path uses it from the Altium main thread only.
/// </summary>
internal sealed class FramePool<T> where T : class
{
    private readonly object _gate = new();
    private readonly List<T> _free = [];
    private readonly int _capacity;
    private readonly Action<T>? _discard;

    internal FramePool(int capacity = 2, Action<T>? discard = null)
    {
        _capacity = Math.Max(0, capacity);
        _discard = discard;
    }

    internal int Created { get; private set; }
    internal int Reused { get; private set; }
    internal int Pooled { get { lock (_gate) return _free.Count; } }

    internal T Rent(Func<T, bool> fits, Func<T> create)
    {
        T? stale = null;
        lock (_gate)
        {
            for (var index = _free.Count - 1; index >= 0; index--)
            {
                var item = _free[index];
                _free.RemoveAt(index);
                if (fits(item))
                {
                    Reused++;
                    if (stale is not null)
                        _discard?.Invoke(stale);
                    return item;
                }
                if (stale is not null)
                    _discard?.Invoke(stale);
                stale = item;   // the wrong size: drop it, the caller's size is the current one
            }
            Created++;
        }
        if (stale is not null)
            _discard?.Invoke(stale);
        return create();
    }

    internal void Return(T item)
    {
        lock (_gate)
        {
            if (_free.Count < _capacity && !_free.Contains(item))
            {
                _free.Add(item);
                return;
            }
        }
        _discard?.Invoke(item);
    }
}

/// <summary>
/// The capture rule: a frame is saved only when it is identical to the frame rendered just before it at the same
/// camera. A seed is the hash of the frame the pixel fit rendered last when the fit returned without touching the
/// camera again: it counts as that previous frame, so a stable capture needs one new frame instead of two.
/// </summary>
internal sealed class StableFrameTracker
{
    private string? _previous;
    private bool _first = true;

    internal StableFrameTracker(string? seed = null)
    {
        _previous = seed;
        Seeded = seed is not null;
        Frames = Seeded ? 1 : 0;
    }

    internal bool Seeded { get; }
    /// <summary>Frames that took part, the seed frame included.</summary>
    internal int Frames { get; private set; }
    /// <summary>The first new frame equalled the seed.</summary>
    internal bool SeedConfirmed { get; private set; }

    /// <summary>True when <paramref name="hash"/> equals the previous frame (the frame is stable).</summary>
    internal bool Observe(string hash)
    {
        Frames++;
        var stable = _previous is not null && string.Equals(hash, _previous, StringComparison.Ordinal);
        if (stable && _first && Seeded)
            SeedConfirmed = true;
        _first = false;
        _previous = hash;
        return stable;
    }
}

/// <summary>
/// The safety margin a fitted PCB frame must keep around its foreground pixels (5 % of each side, at least 24 px),
/// and the decision for the optimistic one-frame 2D fit: accept the frame rendered at the direct fit only when the
/// foreground was found and stays inside the margins; otherwise fall back to the back-off-and-refit loop.
/// </summary>
internal static class FitMargins
{
    internal static (int X, int Y) Required(int width, int height) => (Math.Max(24, width / 20), Math.Max(24, height / 20));

    internal static bool Inside(int left, int top, int right, int bottom, int width, int height)
    {
        var (marginX, marginY) = Required(width, height);
        return left >= marginX && right < width - marginX && top >= marginY && bottom < height - marginY;
    }

    /// <summary>The share of the limiting image axis the footprint fills after the pixel refit: inside the 5 % margins
    /// (90 %) times the refit's 0.96 safety factor. The one-frame fit aims at the same share.</summary>
    internal const double OneFrameFill = 0.9 * 0.96;

    /// <summary>Zoom factor that makes content of <paramref name="contentWidth"/> x <paramref name="contentHeight"/>
    /// pixels fill <see cref="OneFrameFill"/> of the image's limiting axis; 1 for empty content.</summary>
    internal static double OneFrameScale(int contentWidth, int contentHeight, int width, int height)
    {
        if (contentWidth <= 0 && contentHeight <= 0 || width <= 0 || height <= 0)
            return 1;
        return Math.Min(OneFrameFill * width / Math.Max(1, contentWidth), OneFrameFill * height / Math.Max(1, contentHeight));
    }

    internal static bool AcceptOptimistic((int Left, int Top, int Right, int Bottom)? foreground, int width, int height) =>
        foreground is { } bounds && Inside(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, width, height);

    /// <summary>Zoom-in beyond which an accepted one-frame fit counts as underfilled: Altium's paint and body bounds
    /// can be much larger than the visible pixels of a tiny footprint (a 0402 filled 59 % instead of 86 %).</summary>
    internal const double UnderfillScale = 1.15;

    /// <summary>True when the foreground fills clearly less than <see cref="OneFrameFill"/> of the limiting axis
    /// (it would need more than <see cref="UnderfillScale"/> zoom-in); the caller then refits from the pixels.</summary>
    internal static bool Underfilled((int Left, int Top, int Right, int Bottom) foreground, int width, int height) =>
        OneFrameScale(foreground.Right - foreground.Left + 1, foreground.Bottom - foreground.Top + 1, width, height) > UnderfillScale;
}

/// <summary>
/// Selection bookkeeping for a PcbLib render: an item is written only when its state must change, and only items
/// that really were selected before the render are selected again afterwards. Items Altium itself selects while a
/// footprint is made current are cleared but never "restored" to selected.
/// </summary>
internal sealed class SelectionLedger<T> where T : class
{
    private readonly List<T> _restore = [];
    private readonly HashSet<T> _remembered = new(ReferenceEqualityComparer.Instance);

    internal int Writes { get; private set; }

    /// <summary>First visit of an item: note whether it was selected (for the restore) and, when
    /// <paramref name="clear"/>, clear it. Later visits of the same item do nothing.</summary>
    internal void Remember(T item, Func<T, bool> isSelected, Action<T, bool> set, bool clear)
    {
        if (!_remembered.Add(item) || !isSelected(item))
            return;
        _restore.Add(item);
        if (!clear)
            return;
        set(item, false);
        Writes++;
    }

    /// <summary>Clear the item if it is selected now; true when it was written.</summary>
    internal bool ClearIfSelected(T item, Func<T, bool> isSelected, Action<T, bool> set)
    {
        if (!isSelected(item))
            return false;
        set(item, false);
        Writes++;
        return true;
    }

    /// <summary>Select again what was selected before; returns how many items were written. Errors on one item
    /// never stop the others.</summary>
    internal int Restore(Func<T, bool> isSelected, Action<T, bool> set)
    {
        var written = 0;
        foreach (var item in _restore)
            try
            {
                if (isSelected(item))
                    continue;
                set(item, true);
                Writes++;
                written++;
            }
            catch (Exception) { }
        _restore.Clear();
        return written;
    }
}

/// <summary>The model preview's 3D pass, state-major: each state is applied (and its footprint selected) once, then
/// every view is captured. View-major applied each state once per view.</summary>
internal static class RenderSchedule
{
    internal static IEnumerable<(int State, string[] Views)> StateMajor(int stateCount, IReadOnlyList<string> views)
    {
        var distinct = views.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length == 0)
            yield break;
        for (var state = 0; state < stateCount; state++)
            yield return (state, distinct);
    }
}

/// <summary>
/// Model-transform inspect rows by (file SHA-256, footprint), as JSON text: the model preview copies the library
/// byte for byte and would otherwise load and inspect it a second time right after the client's own inspect. Only
/// rows read from an off-screen load are stored (an open document reports other coordinates). Every lookup returns a
/// fresh object. Bounded: the oldest entries go first.
/// </summary>
internal sealed class InspectedRowCache
{
    private readonly object _gate = new();
    private readonly LinkedList<(string Key, string Json)> _order = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, string Json)>> _entries = new(StringComparer.Ordinal);
    private readonly int _capacity;

    internal InspectedRowCache(int capacity = 64) => _capacity = Math.Max(1, capacity);

    internal int Count { get { lock (_gate) return _entries.Count; } }

    private static string Key(string sha256, string footprint) => sha256.ToLowerInvariant() + "\n" + footprint;

    internal void Put(string sha256, string footprint, string json)
    {
        var key = Key(sha256, footprint);
        lock (_gate)
        {
            if (_entries.Remove(key, out var old))
                _order.Remove(old);
            _entries[key] = _order.AddLast((key, json));
            while (_entries.Count > _capacity && _order.First is { } first)
            {
                _entries.Remove(first.Value.Key);
                _order.RemoveFirst();
            }
        }
    }

    internal bool TryGet(string sha256, string footprint, out System.Text.Json.Nodes.JsonObject row)
    {
        string? json = null;
        lock (_gate)
            if (_entries.TryGetValue(Key(sha256, footprint), out var node))
                json = node.Value.Json;
        row = json is null ? null! : System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        return json is not null;
    }
}
