namespace Etch.ProviderData;

/// <summary>
/// Foreground bounds of a native RenderToDC frame (32bpp BGRX rows), used to fit the camera
/// before a PcbLib capture. A pixel is foreground when it differs from its row's edge-sampled
/// background by more than 34 in any channel and is not near-white watermark ink. Only
/// 8-connected foreground components of at least 12 pixels count (isolated grid dots do not);
/// the result is the union of their boxes and their total pixel count.
///
/// Components are labelled from horizontal runs with union-find, one pass over the rows: the
/// same components as a per-pixel flood fill, without its per-pixel queue and label arrays.
/// </summary>
public static class RenderedObjectBounds
{
    public readonly record struct Bounds(int Left, int Top, int Right, int Bottom, int Count);

    private const int EdgeSamples = 12;
    private const int Threshold = 34;
    private const int MinimumComponent = 12;

    /// <summary>Null when fewer than 32 qualifying foreground pixels exist.</summary>
    public static Bounds? Find(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        var parent = new List<int>();
        var count = new List<int>();
        var left = new List<int>();
        var top = new List<int>();
        var right = new List<int>();
        var bottom = new List<int>();
        var previous = new List<(int Start, int End, int Label)>();
        var current = new List<(int Start, int End, int Label)>();
        var mask = new bool[width];
        for (var y = 0; y < height; y++)
        {
            RowMask(pixels.Slice(y * stride, width * 4), width, mask);
            current.Clear();
            var cursor = 0;
            for (var x = 0; x < width;)
            {
                if (!mask[x])
                {
                    x++;
                    continue;
                }
                var start = x;
                while (x < width && mask[x])
                    x++;
                var end = x - 1;
                var label = parent.Count;
                parent.Add(label);
                count.Add(end - start + 1);
                left.Add(start);
                right.Add(end);
                top.Add(y);
                bottom.Add(y);
                // 8-connectivity: a run touches previous-row runs overlapping [start-1, end+1].
                while (cursor < previous.Count && previous[cursor].End < start - 1)
                    cursor++;
                for (var index = cursor; index < previous.Count && previous[index].Start <= end + 1; index++)
                    Union(label, previous[index].Label);
                current.Add((start, end, label));
            }
            (previous, current) = (current, previous);
        }
        int boundsLeft = width, boundsTop = height, boundsRight = -1, boundsBottom = -1, total = 0;
        for (var label = 0; label < parent.Count; label++)
        {
            if (parent[label] != label || count[label] < MinimumComponent)
                continue;
            boundsLeft = Math.Min(boundsLeft, left[label]);
            boundsRight = Math.Max(boundsRight, right[label]);
            boundsTop = Math.Min(boundsTop, top[label]);
            boundsBottom = Math.Max(boundsBottom, bottom[label]);
            total += count[label];
        }
        return boundsRight < boundsLeft || boundsBottom < boundsTop || total < 32 ? null : new Bounds(boundsLeft, boundsTop, boundsRight, boundsBottom, total);

        int Root(int label)
        {
            while (parent[label] != label)
            {
                parent[label] = parent[parent[label]];
                label = parent[label];
            }
            return label;
        }

        void Union(int a, int b)
        {
            a = Root(a);
            b = Root(b);
            if (a == b)
                return;
            if (a > b)
                (a, b) = (b, a);
            parent[b] = a;
            count[a] += count[b];
            left[a] = Math.Min(left[a], left[b]);
            right[a] = Math.Max(right[a], right[b]);
            top[a] = Math.Min(top[a], top[b]);
            bottom[a] = Math.Max(bottom[a], bottom[b]);
        }
    }

    private static void RowMask(ReadOnlySpan<byte> row, int width, bool[] mask)
    {
        long sumB = 0, sumG = 0, sumR = 0;
        var samples = 0;
        for (var x = 0; x < EdgeSamples; x++)
        {
            foreach (var sampleX in (ReadOnlySpan<int>)[x, width - 1 - x])
            {
                var offset = sampleX * 4;
                sumB += row[offset];
                sumG += row[offset + 1];
                sumR += row[offset + 2];
                samples++;
            }
        }
        var baseB = (int)(sumB / samples);
        var baseG = (int)(sumG / samples);
        var baseR = (int)(sumR / samples);
        for (var x = 0; x < width; x++)
        {
            var offset = x * 4;
            int b = row[offset], g = row[offset + 1], r = row[offset + 2];
            var difference = Math.Max(Math.Abs(b - baseB), Math.Max(Math.Abs(g - baseG), Math.Abs(r - baseR)));
            // Pale Designator/Comment watermark ink is not geometry; saturated or solid pixels are.
            var minimum = Math.Min(b, Math.Min(g, r));
            var chroma = Math.Max(b, Math.Max(g, r)) - minimum;
            mask[x] = difference > Threshold && !(minimum > 220 && chroma < 38);
        }
    }
}
