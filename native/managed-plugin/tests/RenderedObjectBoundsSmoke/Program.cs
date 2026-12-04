using Etch.ProviderData;

// RenderedObjectBounds (run-length union-find) must return exactly what the original per-pixel
// flood fill in RenderActions returned; framing, and therefore every cached capture, depends on it.
// The oracle below is that original algorithm. Real 149-capture frames were also compared when
// the scan moved (identical); these synthetic frames keep the edge cases under test.
var inputs = new List<(string Name, byte[] Pixels, int W, int H)>();
// Optional: a directory of real frames (W_H_name.bgrx, 32bpp B,G,R,X rows; png_to_bgrx.py
// converts an etch render output directory) is compared as well.
if (args.Length > 0)
    foreach (var file in Directory.GetFiles(args[0], "*.bgrx"))
    {
        var parts = Path.GetFileName(file).Split('_');
        inputs.Add((Path.GetFileName(file), File.ReadAllBytes(file), int.Parse(parts[0]), int.Parse(parts[1])));
    }
// synthetic cases: noise, grid dots, thin lines, tiny blobs, near-threshold values, watermark ink
var random = new Random(1234);
for (var n = 0; n < 300; n++)
{
    int w = random.Next(30, 400), h = random.Next(30, 300);
    var p = new byte[w * h * 4];
    var mode = n % 5;
    for (var i = 0; i < w * h; i++)
    {
        byte v = mode switch
        {
            0 => (byte)(random.Next(100) < 3 ? random.Next(256) : 0),
            1 => (byte)(((i % w) % 7 == 0 && (i / w) % 7 == 0) ? 200 : 0),
            2 => (byte)(random.Next(100) < 30 ? random.Next(20, 60) : 0),
            3 => (byte)(random.Next(100) < 12 ? 255 : 0),
            _ => (byte)(random.Next(100) < 20 ? random.Next(215, 256) : 245),
        };
        p[i * 4] = v; p[i * 4 + 1] = mode == 4 ? (byte)Math.Min(255, v + random.Next(0, 40)) : (byte)(v / 2); p[i * 4 + 2] = v; p[i * 4 + 3] = 255;
    }
    if (mode == 3)
        for (var y = h / 3; y < h / 3 + 5 && y < h; y++) for (var x = w / 4; x < w / 2; x++) { var o = (y * w + x) * 4; p[o] = p[o + 1] = p[o + 2] = 255; }
    inputs.Add(($"synthetic-{n}", p, w, h));
}
var differ = 0;
foreach (var (name, pixels, w, h) in inputs)
{
    var expected = Reference.Find(pixels, w, h, w * 4);
    var actual = RenderedObjectBounds.Find(pixels, w, h, w * 4);
    var a = actual is { } v ? (v.Left, v.Top, v.Right, v.Bottom, v.Count) : ((int, int, int, int, int)?)null;
    if (a != expected)
    {
        differ++;
        Console.Error.WriteLine($"DIFF {name}: reference={expected} fast={a}");
    }
}
if (differ != 0)
    throw new InvalidOperationException($"RenderedObjectBounds differs from the flood-fill oracle on {differ} frame(s)");
Console.WriteLine($"rendered object bounds: {inputs.Count} frames identical to the flood-fill oracle");

// Verbatim port of RenderActions.FindRenderedObjectBounds (before this change), minus the Bitmap plumbing.
static class Reference
{
    public static (int, int, int, int, int)? Find(byte[] bytes, int width, int height, int stride)
    {
        var mask = new bool[width * height];
        const int edgeSamples = 12;
        const int threshold = 34;
        for (var y = 0; y < height; y++)
        {
            long bb = 0, bg = 0, br = 0;
            var samples = 0;
            var row = y * Math.Abs(stride);
            for (var x = 0; x < edgeSamples; x++)
                foreach (var sampleX in new[] { x, width - 1 - x })
                {
                    var offset = row + sampleX * 4;
                    bb += bytes[offset]; bg += bytes[offset + 1]; br += bytes[offset + 2]; samples++;
                }
            var baseB = (int)(bb / samples); var baseG = (int)(bg / samples); var baseR = (int)(br / samples);
            for (var x = 0; x < width; x++)
            {
                var offset = row + x * 4;
                var b = bytes[offset]; var g = bytes[offset + 1]; var r = bytes[offset + 2];
                var difference = Math.Max(Math.Abs(b - baseB), Math.Max(Math.Abs(g - baseG), Math.Abs(r - baseR)));
                var minimum = Math.Min(b, Math.Min(g, r));
                var chroma = Math.Max(b, Math.Max(g, r)) - minimum;
                if (difference <= threshold || (minimum > 220 && chroma < 38)) continue;
                mask[y * width + x] = true;
            }
        }
        var visited = new bool[mask.Length];
        var queue = new int[mask.Length];
        int left = width, top = height, right = -1, bottom = -1, count = 0;
        for (var seed = 0; seed < mask.Length; seed++)
        {
            if (!mask[seed] || visited[seed]) continue;
            int head = 0, tail = 0;
            queue[tail++] = seed; visited[seed] = true;
            int componentCount = 0, cl = width, ct = height, cr = -1, cb = -1;
            while (head < tail)
            {
                var index = queue[head++];
                var x = index % width; var y = index / width;
                componentCount++;
                cl = Math.Min(cl, x); cr = Math.Max(cr, x); ct = Math.Min(ct, y); cb = Math.Max(cb, y);
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        var nx = x + dx; var ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                        var next = ny * width + nx;
                        if (mask[next] && !visited[next]) { visited[next] = true; queue[tail++] = next; }
                    }
            }
            if (componentCount < 12) continue;
            left = Math.Min(left, cl); right = Math.Max(right, cr); top = Math.Min(top, ct); bottom = Math.Max(bottom, cb); count += componentCount;
        }
        if (right < left || bottom < top || count < 32) return null;
        return (left, top, right, bottom, count);
    }
}
