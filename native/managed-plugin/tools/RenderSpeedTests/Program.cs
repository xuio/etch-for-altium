using System.Text;
using Etch.Plugin;

// usage: RenderSpeedTests - frame hash, buffer pool, seeded capture rule, fit margins, selection ledger, state-major
// order and the inspect row cache (RenderSpeedCore.cs).
var passed = 0;
var failed = 0;
void Case(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name + ": " + detail); }
}

// ---------------------------------------------------------------- frame hash
{
    var pattern = Enumerable.Range(0, 768).Select(index => (byte)(index % 256)).ToArray();
    var vectors = new (byte[] Data, string Hex)[]
    {
        ([], "ef46db3751d8e999"),
        (Encoding.ASCII.GetBytes("a"), "d24ec4f1a98c6e5b"),
        (Encoding.ASCII.GetBytes("abc"), "44bc2cf5ad770999"),
        (pattern, "8e03c838c596036f"),
        (Enumerable.Repeat((byte)'x', 31).ToArray(), "60dd0d01083b99f0"),
        (Enumerable.Repeat((byte)'y', 32).ToArray(), "64da1f1d3495ce66"),
        (Enumerable.Repeat((byte)'z', 37).ToArray(), "8fef2fa6ee2d279c"),
    };
    var wrong = vectors.Where(vector => FrameHash.Compute(vector.Data).ToString("x16") != vector.Hex).Select(vector => vector.Data.Length + ":" + FrameHash.Compute(vector.Data).ToString("x16")).ToArray();
    Case("frame hash: XXH64 reference vectors", wrong.Length == 0, string.Join(",", wrong));
}
{
    var random = new Random(7);
    var frame = new byte[1600 * 1000 * 4];
    random.NextBytes(frame);
    var copy = (byte[])frame.Clone();
    Case("frame hash: identical frames hash equal", FrameHash.Of(frame) == FrameHash.Of(copy));
    var differing = 0;
    foreach (var offset in new[] { 0, 3, 4096, frame.Length / 2, frame.Length - 1 })
    {
        var changed = (byte[])frame.Clone();
        changed[offset] ^= 0x01;
        if (FrameHash.Of(changed) != FrameHash.Of(frame))
            differing++;
    }
    Case("frame hash: a one-bit change anywhere changes the hash", differing == 5, differing + "/5");
    var swapped = (byte[])frame.Clone();
    (swapped[100], swapped[200]) = (swapped[200], swapped[100]);
    Case("frame hash: order matters (swapped pixels differ)", swapped[100] == swapped[200] || FrameHash.Of(swapped) != FrameHash.Of(frame));
    Case("frame hash: length matters", FrameHash.Of(new byte[64]) != FrameHash.Of(new byte[65]));
    Case("frame hash: tagged as a non-cryptographic equality hash", FrameHash.Of(frame).StartsWith("xxh64:", StringComparison.Ordinal) && FrameHash.Of(frame).Length == 22);
    var started = System.Diagnostics.Stopwatch.StartNew();
    for (var round = 0; round < 10; round++)
        FrameHash.Compute(frame);
    var perFrameMs = started.Elapsed.TotalMilliseconds / 10;
    Case("frame hash: a 6.4 MB frame hashes in under 25 ms", perFrameMs < 25, perFrameMs.ToString("0.0") + " ms");
}

// ---------------------------------------------------------------- buffer pool
{
    var discarded = new List<byte[]>();
    var pool = new FramePool<byte[]>(2, discarded.Add);
    var a = pool.Rent(value => value.Length == 16, () => new byte[16]);
    pool.Return(a);
    var b = pool.Rent(value => value.Length == 16, () => new byte[16]);
    Case("pool: a returned buffer is reused", ReferenceEquals(a, b) && pool.Reused == 1 && pool.Created == 1, $"reused={pool.Reused} created={pool.Created}");
    var c = pool.Rent(value => value.Length == 16, () => new byte[16]);
    var d = pool.Rent(value => value.Length == 16, () => new byte[16]);
    pool.Return(b);
    pool.Return(c);
    pool.Return(d);
    Case("pool: keeps at most its capacity, discards the rest", pool.Pooled == 2 && discarded.Count == 1 && ReferenceEquals(discarded[0], d), $"pooled={pool.Pooled} discarded={discarded.Count}");
    pool.Return(b);
    Case("pool: the same item is never pooled twice", pool.Pooled == 2);
    var e = pool.Rent(value => value.Length == 32, () => new byte[32]);
    Case("pool: a size change allocates and drops the wrong-sized items", e.Length == 32 && pool.Pooled == 0 && discarded.Count == 4, $"pooled={pool.Pooled} discarded={discarded.Count}");
    var none = new FramePool<byte[]>(0);
    var f = none.Rent(_ => true, () => new byte[1]);
    none.Return(f);
    Case("pool: capacity 0 never keeps anything", none.Pooled == 0);
}

// ---------------------------------------------------------------- seeded stable-frame rule
{
    var unseeded = new StableFrameTracker();
    var first = unseeded.Observe("h1");
    var second = unseeded.Observe("h1");
    Case("capture: without a seed two identical new frames are needed", !first && second && unseeded.Frames == 2 && !unseeded.SeedConfirmed);
    var seeded = new StableFrameTracker("h1");
    Case("capture: a seed equal to the first new frame is stable after one frame", seeded.Observe("h1") && seeded.Frames == 2 && seeded.SeedConfirmed);
    var moved = new StableFrameTracker("old");
    var a = moved.Observe("new");
    var b = moved.Observe("new");
    Case("capture: a seed that differs falls back to the two-frame rule", !a && b && moved.Frames == 3 && !moved.SeedConfirmed);
    var flicker = new StableFrameTracker("h1");
    var results = new[] { "h2", "h1", "h3", "h3" }.Select(flicker.Observe).ToArray();
    Case("capture: only consecutive identical frames count", results.SequenceEqual([false, false, false, true]), string.Join(",", results));
    var late = new StableFrameTracker("h1");
    late.Observe("h2");
    Case("capture: a seed is confirmed only by the first new frame", late.Observe("h2") && !late.SeedConfirmed);
}

// ---------------------------------------------------------------- fit margins and the optimistic fit
{
    Case("fit: margins are 5 % with a 24 px floor", FitMargins.Required(1600, 1000) == (80, 50) && FitMargins.Required(200, 100) == (24, 24));
    Case("fit: a well-framed foreground is accepted in one frame", FitMargins.AcceptOptimistic((200, 120, 1400, 880), 1600, 1000));
    Case("fit: foreground on the left margin falls back", !FitMargins.AcceptOptimistic((79, 120, 1400, 880), 1600, 1000));
    Case("fit: foreground on the right margin falls back", !FitMargins.AcceptOptimistic((200, 120, 1520, 880), 1600, 1000));
    Case("fit: foreground on the top or bottom margin falls back", !FitMargins.AcceptOptimistic((200, 49, 1400, 880), 1600, 1000) && !FitMargins.AcceptOptimistic((200, 120, 1400, 950), 1600, 1000));
    Case("fit: the exact margin edge is inside", FitMargins.AcceptOptimistic((80, 50, 1519, 949), 1600, 1000));
    Case("fit: no foreground falls back", !FitMargins.AcceptOptimistic(null, 1600, 1000));
    Case("fit: the one-frame fit aims at the refit's fill (86.4 %)", Math.Abs(FitMargins.OneFrameFill - 0.864) < 1e-12);
    var scale = FitMargins.OneFrameScale(500, 400, 1600, 1000);
    Case("fit: one-frame scale fills the limiting axis", Math.Abs(scale - 0.864 * 1000 / 400) < 1e-9 && Math.Abs(400 * scale - 864) < 1e-6, scale.ToString("0.0000"));
    var wide = FitMargins.OneFrameScale(2000, 100, 1600, 1000);
    Case("fit: one-frame scale shrinks content wider than the image", wide < 1 && Math.Abs(2000 * wide - 0.864 * 1600) < 1e-6);
    var (mx, my) = FitMargins.Required(1600, 1000);
    var filled = (int)Math.Round(400 * scale);
    var top = (1000 - filled) / 2;
    Case("fit: content at the one-frame fill keeps the pixel margins (slack for paint overhang)", FitMargins.Inside(800 - 300, top, 800 + 300, top + filled - 1, 1600, 1000) && top - my >= 15, $"top={top} margin={my}");
    Case("fit: empty content leaves the zoom alone", FitMargins.OneFrameScale(0, 0, 1600, 1000) == 1);
    Case("fit: a footprint at the one-frame fill is not underfilled", !FitMargins.Underfilled((800 - 300, top, 800 + 300, top + filled - 1), 1600, 1000));
    Case("fit: a footprint at 59 % fill is underfilled and refits", FitMargins.Underfilled((500, 205, 1100, 794), 1600, 1000));
    Case("fit: the underfill limit sits near 75 % fill", !FitMargins.Underfilled((500, 124, 1100, 875), 1600, 1000) && FitMargins.Underfilled((500, 126, 1100, 873), 1600, 1000));
}

// ---------------------------------------------------------------- selection ledger
{
    var selected = new Dictionary<string, bool> { ["container"] = true, ["pad1"] = true, ["pad2"] = false, ["track"] = false };
    var writes = new List<string>();
    bool IsSelected(string item) => selected[item];
    void Set(string item, bool value) { writes.Add(item + "=" + value); selected[item] = value; }
    var ledger = new SelectionLedger<string>();
    ledger.Remember("container", IsSelected, Set, clear: false);
    foreach (var child in new[] { "pad1", "pad2", "track" })
        ledger.Remember(child, IsSelected, Set, clear: true);
    Case("selection: only selected children are written when remembered", writes.SequenceEqual(["pad1=False"]), string.Join(",", writes));
    // Altium makes the footprint current and selects the container and a child as a side effect.
    selected["track"] = true;
    writes.Clear();
    var changed = new[] { "container", "pad1", "pad2", "track" }.Select(item => ledger.ClearIfSelected(item, IsSelected, Set)).ToArray();
    Case("selection: clear writes only what is selected now", writes.SequenceEqual(["container=False", "track=False"]) && changed.SequenceEqual([true, false, false, true]), string.Join(",", writes));
    writes.Clear();
    Case("selection: nothing selected means nothing to refresh", !new[] { "container", "pad1" }.Select(item => ledger.ClearIfSelected(item, IsSelected, Set)).Any(value => value) && writes.Count == 0);
    ledger.Remember("pad1", IsSelected, Set, clear: true);
    Case("selection: a second visit records nothing", writes.Count == 0);
    var restored = ledger.Restore(IsSelected, Set);
    Case("selection: restore selects again only what was selected before", restored == 2 && writes.SequenceEqual(["container=True", "pad1=True"]) && !selected["track"] && !selected["pad2"], string.Join(",", writes));
    writes.Clear();
    Case("selection: a second restore writes nothing", ledger.Restore(IsSelected, Set) == 0 && writes.Count == 0);
    var failing = new SelectionLedger<string>();
    var state = new Dictionary<string, bool> { ["a"] = true, ["b"] = true };
    failing.Remember("a", item => state[item], (item, value) => state[item] = value, true);
    failing.Remember("b", item => state[item], (item, value) => state[item] = value, true);
    var count = failing.Restore(item => state[item], (item, value) => { if (item == "a") throw new InvalidOperationException("gone"); state[item] = value; });
    Case("selection: one failing restore does not stop the others", count == 1 && state["b"]);
}

// ---------------------------------------------------------------- state-major order
{
    var views = new[] { "front", "top", "front" };
    var order = RenderSchedule.StateMajor(3, views).ToArray();
    Case("schedule: each state is applied once in the 3D pass", order.Length == 3 && order.Select(row => row.State).SequenceEqual([0, 1, 2]));
    Case("schedule: every state captures all views, in request order, once", order.All(row => row.Views.SequenceEqual(["front", "top"])));
    var applies = 24 + RenderSchedule.StateMajor(24, ["front", "top"]).Count();
    Case("schedule: 24 states x 2 views need 48 applies (view-major needed 72)", applies == 48, applies.ToString());
    Case("schedule: no 3D view means no 3D pass", !RenderSchedule.StateMajor(5, []).Any());
}

// ---------------------------------------------------------------- inspect row cache
{
    var cache = new InspectedRowCache(2);
    cache.Put("ABC", "SOIC-8", "{\"footprint\":\"SOIC-8\",\"pads\":[1]}");
    var hit = cache.TryGet("abc", "SOIC-8", out var row);
    Case("inspect cache: a byte-identical file (same sha256) reuses the row", hit && row["footprint"]!.GetValue<string>() == "SOIC-8");
    row["pads"] = null;
    cache.TryGet("abc", "SOIC-8", out var again);
    Case("inspect cache: every lookup returns a fresh object", again["pads"] is not null);
    Case("inspect cache: another hash or footprint misses", !cache.TryGet("abd", "SOIC-8", out _) && !cache.TryGet("abc", "SOIC-14", out _));
    cache.Put("abc", "B", "{}");
    cache.Put("abc", "C", "{}");
    Case("inspect cache: bounded, the oldest entry goes first", cache.Count == 2 && !cache.TryGet("abc", "SOIC-8", out _) && cache.TryGet("abc", "C", out _));
}

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
