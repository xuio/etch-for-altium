namespace Etch.ProviderData;

/// <summary>
/// Compare decoded Altium RGB pixels. Native RenderToDC may vary a few
/// antialiased edge samples between otherwise identical cold captures. This
/// accepts only sparse, bounded changes at a local edge with a shared nearby
/// color anchor; it never treats the compressed PNG bytes as visual evidence.
/// </summary>
public static class NativeRenderPixelComparison
{
    public const string Policy = "decoded-rgb-sparse-native-edge-v2";

    public sealed record Result(bool Equivalent, string Reason, int ChangedPixels, int AllowedChangedPixels,
        int MaxChannelDelta, int Width, int Height, int? RejectedX = null, int? RejectedY = null,
        string? BaselineColor = null, string? FreshColor = null);

    private static Result Reject(string reason, int changed, int allowed, int maxDelta, int width, int height, int index, uint old, uint next)
        => new(false, reason, changed, allowed, maxDelta, width, height, index % width, index / width,
            (old & 0xFFFFFFu).ToString("X6"), (next & 0xFFFFFFu).ToString("X6"));

    public static Result Compare(ReadOnlySpan<int> baseline, ReadOnlySpan<int> fresh, int width, int height)
    {
        if (width <= 0 || height <= 0 || baseline.Length != width * height || fresh.Length != width * height)
            return new(false, "DIMENSIONS_INVALID", 0, 0, 0, width, height);
        var allowed = Math.Min(4096, Math.Max(128, baseline.Length / 5000));
        var changed = 0;
        var maxDelta = 0;
        for (var index = 0; index < baseline.Length; index++)
        {
            var old = (uint)baseline[index];
            var next = (uint)fresh[index];
            if ((old & 0xFFFFFFu) == (next & 0xFFFFFFu))
                continue;
            changed++;
            if (changed > allowed)
                return new(false, "CHANGED_PIXEL_BUDGET_EXCEEDED", changed, allowed, maxDelta, width, height);
            var oldSupport = Support(old);
            var newSupport = Support(next);
            // A visible color turning into an unrelated visible color is a real change; a near-black
            // antialias sample (e.g. 0x002600) fading to the black background is not.
            if (((oldSupport & newSupport) == 0 && MaxChannel(old) >= 64 && MaxChannel(next) >= 64) ||
               (oldSupport != newSupport && MaxChannel(old) >= 192 && MaxChannel(next) >= 192))
                return Reject("COLOR_CHANNEL_SUPPORT_CHANGED", changed, allowed, maxDelta, width, height, index, old, next);
            var delta = Math.Max(Math.Max(Math.Abs(Channel(old, 0) - Channel(next, 0)),
                Math.Abs(Channel(old, 8) - Channel(next, 8))), Math.Abs(Channel(old, 16) - Channel(next, 16)));
            maxDelta = Math.Max(maxDelta, delta);
            var x = index % width;
            var y = index / width;
            if (!IsLocalEdge(baseline, width, height, x, y, old) || !IsLocalEdge(fresh, width, height, x, y, next))
                return Reject("NON_EDGE_PIXEL_CHANGED", changed, allowed, maxDelta, width, height, index, old, next);
            // Faint strokes (e.g. a dim courtyard line) have no bright core to anchor to; their
            // antialias samples shift between Altium sessions. Bright features still need an anchor.
            var faint = MaxChannel(old) < 128 && MaxChannel(next) < 128;
            if (!faint && !HasSharedColorAnchor(baseline, fresh, width, height, x, y))
                return Reject("EDGE_HAS_NO_SHARED_ANCHOR", changed, allowed, maxDelta, width, height, index, old, next);
        }
        return new(true, changed == 0 ? "EXACT_PIXELS" : "BOUNDED_NATIVE_ANTIALIAS", changed, allowed, maxDelta, width, height);
    }

    private static int Channel(uint color, int shift) => (int)((color >> shift) & 0xFFu);
    private static int Support(uint color) => (Channel(color, 0) > 0 ? 1 : 0) | (Channel(color, 8) > 0 ? 2 : 0) | (Channel(color, 16) > 0 ? 4 : 0);
    private static int MaxChannel(uint color) => Math.Max(Math.Max(Channel(color, 0), Channel(color, 8)), Channel(color, 16));

    private static bool IsLocalEdge(ReadOnlySpan<int> pixels, int width, int height, int x, int y, uint center)
    {
        for (var row = Math.Max(0, y - 2); row <= Math.Min(height - 1, y + 2); row++)
            for (var column = Math.Max(0, x - 2); column <= Math.Min(width - 1, x + 2); column++)
            {
                var neighbor = (uint)pixels[row * width + column];
                if (Math.Abs(Channel(center, 0) - Channel(neighbor, 0)) >= 64 ||
                   Math.Abs(Channel(center, 8) - Channel(neighbor, 8)) >= 64 ||
                   Math.Abs(Channel(center, 16) - Channel(neighbor, 16)) >= 64)
                    return true;
            }
        return false;
    }

    private static bool HasSharedColorAnchor(ReadOnlySpan<int> baseline, ReadOnlySpan<int> fresh, int width, int height, int x, int y)
    {
        for (var row = Math.Max(0, y - 2); row <= Math.Min(height - 1, y + 2); row++)
            for (var column = Math.Max(0, x - 2); column <= Math.Min(width - 1, x + 2); column++)
            {
                var index = row * width + column;
                var color = (uint)baseline[index];
                if ((color & 0xFFFFFFu) != ((uint)fresh[index] & 0xFFFFFFu) || Support(color) == 0)
                    continue;
                if (MaxChannel(color) >= 128)
                    return true;
            }
        return false;
    }
}
