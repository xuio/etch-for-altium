using System.Drawing;

namespace Etch.Plugin;

/// <summary>Altium-free arithmetic of the SchDoc region crop (RenderSchRegion.cs): argument conversion
/// without int32 overflow, the safe affine fit span, region-vs-sheet validation, crop-origin subtraction
/// and clamping, the mil to mm affine, the drawn-line position proof with its offset scan, and the host/DPI/obscured decisions. Linked into
/// tools/RenderLayerTests so the exact Worker source is executed by the table tests.</summary>
internal static class SchRegionMath
{
    internal const double MmPerMil = 0.0254;
    internal const double MaxFitSpanMils = 200_000;
    internal const double MinFitSpanMils = 100;

    /// <summary>Sheet mils to the SCHLocationToClient int argument; null when it does not fit an int32.</summary>
    internal static int? ToArg(double mils, double argPerMil)
    {
        var value = Math.Round(mils * argPerMil);
        return double.IsFinite(value) && value >= int.MinValue && value <= int.MaxValue ? (int)value : null;
    }

    /// <summary>The affine fit span (mils): ~20000 px of travel, clamped to [100, 200000] mils and to what keeps
    /// every probe (centre +- span) inside int32 at this argument unit. Null when no safe span >= 100 mils exists.</summary>
    internal static double? FitSpan(double cx, double cy, double roughPxPerMil, double argPerMil)
    {
        var wanted = Math.Round(Math.Clamp(20000.0 / Math.Max(1e-4, roughPxPerMil), MinFitSpanMils, MaxFitSpanMils));
        var limit = Math.Floor(int.MaxValue / argPerMil - Math.Max(Math.Abs(cx), Math.Abs(cy)) - 1);
        var span = Math.Min(wanted, limit);
        return span >= MinFitSpanMils ? span : null;
    }

    /// <summary>Null when the region [x1,y1,x2,y2] (mils) overlaps the sheet [0,w]x[0,h]; otherwise the reason.</summary>
    internal static string? RegionSheetProblem(double[] region, double sheetWidthMils, double sheetHeightMils)
    {
        if (!(sheetWidthMils > 0 && sheetHeightMils > 0))
            return "sheet size unknown";
        return region[2] <= 0 || region[3] <= 0 || region[0] >= sheetWidthMils || region[1] >= sheetHeightMils
            ? $"region lies entirely outside the {Math.Round(sheetWidthMils, 1)} x {Math.Round(sheetHeightMils, 1)} mil sheet"
            : null;
    }

    /// <summary>Client pixels of two region corners -> the wanted canvas rectangle (client origin minus canvas origin
    /// added: dx,dy) and the crop clamped to the canvas [0,w)x[0,h).</summary>
    internal static (Rectangle Wanted, Rectangle Crop) Crop((int X, int Y) p1, (int X, int Y) p2, int dx, int dy, int canvasWidth, int canvasHeight)
    {
        var wanted = Rectangle.FromLTRB(Math.Min(p1.X, p2.X) + dx, Math.Min(p1.Y, p2.Y) + dy, Math.Max(p1.X, p2.X) + dx + 1, Math.Max(p1.Y, p2.Y) + dy + 1);
        return (wanted, Rectangle.Intersect(wanted, new Rectangle(0, 0, canvasWidth, canvasHeight)));
    }

    /// <summary>Shift from client pixels to PNG pixels: client origin offset (dx,dy) minus the crop origin.</summary>
    internal static (int X, int Y) PngShift(int dx, int dy, Rectangle crop) => (dx - crop.X, dy - crop.Y);

    /// <summary>mils->px affine to mm->px (x_mils = x_mm / 0.0254).</summary>
    internal static RenderLayerResolver.Affine MilsToMm(RenderLayerResolver.Affine fit)
        => new(fit.A / MmPerMil, fit.B / MmPerMil, fit.Tx, fit.C / MmPerMil, fit.D / MmPerMil, fit.Ty);

    /// <summary>Region clamped to the sheet [0,w]x[0,h] (mils) before mapping, so the crop and the proof work on sheet pixels only.</summary>
    internal static double[] ClampToSheet(double[] region, double sheetWidthMils, double sheetHeightMils)
        => [Math.Clamp(region[0], 0, sheetWidthMils), Math.Clamp(region[1], 0, sheetHeightMils), Math.Clamp(region[2], 0, sheetWidthMils), Math.Clamp(region[3], 0, sheetHeightMils)];

    /// <summary>Nearest multiple of the argument unit (1/argPerMil mils, at least 1 mil): ToArg is then exact, so the 10-mil DXP
    /// unit rounding cannot shift a fit probe and hide a translation.</summary>
    internal static double Snap(double mils, double argPerMil) { var unit = Math.Max(1, 1 / argPerMil); return Math.Round(mils / unit) * unit; }

    /// <summary>Largest multiple of the argument unit (>= 1 mil) not above <paramref name="mils"/>.</summary>
    internal static double SnapDown(double mils, double argPerMil) { var unit = Math.Max(1, 1 / argPerMil); return Math.Floor(mils / unit) * unit; }

    /// <summary>The dominant colour (24-bit RGB) of a frame, from a strided sample.</summary>
    internal static int Dominant(int[] rgb, int stride = 3) => Dominant(rgb, rgb.Length, 1, new Rectangle(0, 0, rgb.Length, 1), stride);

    /// <summary>The dominant colour (24-bit RGB) inside <paramref name="area"/> of a width x height frame, from a strided sample.</summary>
    internal static int Dominant(int[] rgb, int width, int height, Rectangle area, int stride = 3)
    {
        var counts = new Dictionary<int, int>();
        var r = Rectangle.Intersect(area, new Rectangle(0, 0, width, height));
        for (var y = r.Top; y < r.Bottom; y += r.Height > 1 ? Math.Max(1, stride / 2) : 1)
            for (var x = r.Left; x < r.Right; x += stride)
                counts[rgb[y * width + x] & 0xFFFFFF] = counts.TryGetValue(rgb[y * width + x] & 0xFFFFFF, out var n) ? n + 1 : 1;
        return counts.Count == 0 ? 0 : counts.MaxBy(pair => pair.Value).Key;
    }

    /// <summary>Delphi TColor / COLORREF (0x00BBGGRR) to 24-bit RGB.</summary>
    internal static int ColorRefToRgb(long color) => (int)(((color & 0xFF) << 16) | (color & 0xFF00) | ((color >> 16) & 0xFF));

    /// <summary>The proof background: the document's native sheet colour when it covers >= 5 % of the crop (it is the paper the
    /// primitives are drawn on), else the mode of the crop's pixels (never the whole canvas, whose off-sheet grey can dominate).</summary>
    internal static (int Rgb, string Source) Background(int[] rgb, int width, int height, Rectangle crop, int? sheetRgb)
    {
        if (sheetRgb is { } sheet)
        {
            int total = 0, near = 0;
            var r = Rectangle.Intersect(crop, new Rectangle(0, 0, width, height));
            for (var y = r.Top; y < r.Bottom; y += 2)
                for (var x = r.Left; x < r.Right; x += 2, total++)
                    if (!Differs(rgb[y * width + x], sheet)) near++;
            if (total > 0 && near * 20 >= total)
                return (sheet, "native sheet area colour");
        }
        return (Dominant(rgb, width, height, crop), sheetRgb is null ? "mode of crop pixels (sheet colour unreadable)" : "mode of crop pixels (sheet colour covers < 5 % of the crop)");
    }

    internal static bool Differs(int a, int b, int threshold = 40)
        => Math.Max(Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255)), Math.Max(Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)), Math.Abs((a & 255) - (b & 255)))) > threshold;

    /// <summary>Is there a drawn LINE through frame point (x,y) running along the segment direction (<paramref name="axis"/> "y" =
    /// horizontal segment, "x" = vertical)? A line is a run of one non-background colour across the perpendicular, at most
    /// <paramref name="maxThickness"/> px thick, whose centre is within <paramref name="slack"/> px of the point, bounded on BOTH
    /// perpendicular sides by a different colour (background or a body fill), and continuing <paramref name="along"/> px either way
    /// along the segment. A filled body (no bounded run), the fill/background boundary, the grey off-sheet area and isolated
    /// glyph strokes of pin text (no continuation) are not lines.</summary>
    internal static bool LineAt(int[] rgb, int width, int height, int background, double x, double y, string axis, double slack = 1, int maxThickness = 12, int along = 3)
    {
        // A crossing or touching perpendicular line (a pin meeting a body edge) breaks the run at one spot: also try 2 and 4 px along.
        var at = axis == "y" ? x : y;
        foreach (var step in new[] { 0, 2, -2, 4, -4 })
            if (LineAtExact(rgb, width, height, background, axis == "y" ? at + step : x, axis == "y" ? y : at + step, axis, slack, maxThickness, along))
                return true;
        return false;
    }

    private static bool LineAtExact(int[] rgb, int width, int height, int background, double x, double y, string axis, double slack, int maxThickness, int along)
    {
        var horizontal = axis == "y";
        var a = (int)Math.Round(horizontal ? x : y);
        var p = horizontal ? y : x;
        var (alongMax, perpMax) = horizontal ? (width, height) : (height, width);
        if (a - along < 0 || a + along >= alongMax)
            return false;
        int Px(int al, int pe) => horizontal ? rgb[pe * width + al] : rgb[al * width + pe];
        for (var seed = (int)Math.Floor(p - slack); seed <= (int)Math.Ceiling(p + slack); seed++)
        {
            if (seed < 1 || seed >= perpMax - 1)
                continue;
            var colour = Px(a, seed);
            if (!Differs(colour, background))
                continue;
            int lo = seed, hi = seed;
            while (lo - 1 >= 0 && !Differs(Px(a, lo - 1), colour) && hi - lo < maxThickness) lo--;
            while (hi + 1 < perpMax && !Differs(Px(a, hi + 1), colour) && hi - lo < maxThickness) hi++;
            if (hi - lo + 1 > maxThickness || lo - 1 < 0 || hi + 1 >= perpMax || !Differs(Px(a, lo - 1), colour) || !Differs(Px(a, hi + 1), colour))
                continue;
            if (Math.Abs((lo + hi) / 2.0 - p) > slack + 0.5)
                continue;
            var continuous = true;
            for (var k = 1; k <= along && continuous; k++)
                foreach (var al in new[] { a - k, a + k })
                {
                    var any = false;
                    for (var pe = lo; pe <= hi && !any; pe++)
                        any = !Differs(Px(al, pe), colour);
                    continuous &= any;
                }
            if (continuous)
                return true;
        }
        return false;
    }

    /// <summary>A straight drawn primitive edge in sheet mils (a pin line, a wire segment, a body or sheet-symbol rectangle edge).</summary>
    internal sealed record Segment(string Source, double X1, double Y1, double X2, double Y2)
    {
        /// <summary>The axis a horizontal (vertical) segment pins down: its perpendicular, y (x).</summary>
        internal string Axis => Math.Abs(X2 - X1) >= Math.Abs(Y2 - Y1) ? "y" : "x";
        /// <summary>An aperiodic anchor (a body or sheet-symbol rectangle edge): it gets a reserved proof slot (review U6b D1).</summary>
        internal bool Anchor { get; init; }
        internal (double X, double Y)[] Probes => new[] { 0.1, 0.3, 0.5, 0.7, 0.9 }.Select(t => (X1 + (X2 - X1) * t, Y1 + (Y2 - Y1) * t)).ToArray();
        internal bool AxisAligned => Math.Abs(X2 - X1) < 0.5 || Math.Abs(Y2 - Y1) < 0.5;
    }

    /// <summary>The pin line from its native Location, PinLength and Orientation (0 = +x, 1 = +y, 2 = -x, 3 = -y), never the
    /// bounding box (which can include the pin's name/number text). Null for an unknown orientation.</summary>
    internal static Segment? PinLine(string source, double xMils, double yMils, double lengthMils, int orientation) => orientation switch
    {
        0 => new(source, xMils, yMils, xMils + lengthMils, yMils),
        1 => new(source, xMils, yMils, xMils, yMils + lengthMils),
        2 => new(source, xMils, yMils, xMils - lengthMils, yMils),
        3 => new(source, xMils, yMils, xMils, yMils - lengthMils),
        _ => null
    };

    /// <summary>The four edges of a rectangle (body rectangle, sheet symbol).</summary>
    internal static Segment[] RectangleEdges(string source, double x1, double y1, double x2, double y2)
    {
        var (l, r, b, t) = (Math.Min(x1, x2), Math.Max(x1, x2), Math.Min(y1, y2), Math.Max(y1, y2));
        return [new Segment(source + "/left", l, b, l, t) { Anchor = true }, new Segment(source + "/right", r, b, r, t) { Anchor = true },
            new Segment(source + "/bottom", l, b, r, b) { Anchor = true }, new Segment(source + "/top", l, t, r, t) { Anchor = true }];
    }

    /// <summary>Axis-aligned wire segments between consecutive vertices (diagonal segments are not used by the proof).</summary>
    internal static IEnumerable<Segment> WireSegments(string source, IReadOnlyList<(double X, double Y)> vertices)
    {
        for (var i = 1; i < vertices.Count; i++)
        {
            var s = new Segment($"{source}#{i}", vertices[i - 1].X, vertices[i - 1].Y, vertices[i].X, vertices[i].Y);
            if (s.AxisAligned && Math.Abs(s.X2 - s.X1) + Math.Abs(s.Y2 - s.Y1) > 0)
                yield return s;
        }
    }

    internal sealed record SegmentResult(string Source, string Axis, bool Verified, double[][] ProbesPx);
    /// <summary>Per-axis offset scan: segments verified at each perpendicular shift of the published offset; the peak within
    /// the tolerance and the best score more than tolerance px from the peak (the strongest alias, e.g. one pin pitch or one repeated part away).</summary>
    internal sealed record AxisScore(string Axis, int Checked, int Peak, int PeakOffsetPx, int SecondBest, int SecondBestOffsetPx, int WindowPx, string Verdict);
    internal sealed record ProofResult(bool Passed, bool Ambiguous, string Reason, int Checked, int Verified, string[] AxesVerified, SegmentResult[] Segments, AxisScore[] Axes, double PitchPx);

    /// <summary>Is the alias clearly lower than the peak: at most half of it, or at least max(2, 15 % of the peak) segments fewer?</summary>
    internal static bool ClearlyLower(int peak, int second) => second * 2 <= peak || peak - second >= Math.Max(2, (int)Math.Ceiling(0.15 * peak));

    /// <summary>The per-capture position proof. Each segment's probes are mapped with <paramref name="toFrame"/> (sheet mils to frame
    /// px: the published affine plus the crop origin). Per axis, the segments that pin it down (horizontal ones pin y) are scored at
    /// every perpendicular shift d across the whole crop extent (+-(scanWidth-1) px for x, +-(scanHeight-1) px for y; default the frame): a segment scores when a drawn line (LineAt) passes through all five
    /// probes. The proof passes when, for both axes, the peak within +-<paramref name="tolerance"/> px verifies >= 75 % of the
    /// checkable segments AND every shift more than tolerance px from that peak scores clearly lower (ClearlyLower); a tie or near-tie (pins on a
    /// 100 mil pitch, repeated parts, a grid) is AMBIGUOUS and refused. A 100 mil pitch below 4 x tolerance px is refused up front
    /// (periodic pins could alias within the tolerance). Segments shorter than 10 px or leaving the frame are not checkable.</summary>
    internal static ProofResult Prove(IEnumerable<Segment> segments, Func<double, double, (double X, double Y)> toFrame, int[] rgb, int width, int height, int background, double pxPerMil, int maxPerAxis = 16, int tolerance = 2, int minPerAxis = 1, int scanWidth = 0, int scanHeight = 0)
    {
        var pitch = 100 * pxPerMil;
        if (pitch < 4 * tolerance)
            return new(false, true, $"ambiguous: the 100 mil pin pitch is {pitch:0.#} px at this zoom (< {4 * tolerance} px = 4 x tolerance), so periodic pins alias within the tolerance; render a smaller region or zoom in", 0, 0, [], [], [], Math.Round(pitch, 2));
        var checkable = new List<(Segment Segment, (double X, double Y)[] Px)>();
        var margin = tolerance + 4;
        foreach (var segment in segments)
        {
            var px = segment.Probes.Select(p => toFrame(p.X, p.Y)).ToArray();
            var a = toFrame(segment.X1, segment.Y1); var b = toFrame(segment.X2, segment.Y2);
            if (Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)) < 10 || px.Any(p => p.X < margin || p.Y < margin || p.X > width - margin - 1 || p.Y > height - margin - 1))
                continue;
            checkable.Add((segment, px));
        }
        var chosen = new[] { "x", "y" }.SelectMany(axis => ProofSelection(checkable.Where(s => s.Segment.Axis == axis).ToList(), s => s.Segment, maxPerAxis)).ToList();
        bool Hits((Segment Segment, (double X, double Y)[] Px) s, int d)
            => s.Px.All(p => s.Segment.Axis == "y" ? LineAt(rgb, width, height, background, p.X, p.Y + d, "y") : LineAt(rgb, width, height, background, p.X + d, p.Y, "x"));
        var axes = new List<string>(); var failures = new List<string>(); var scores = new List<AxisScore>(); var results = new List<SegmentResult>();
        var ambiguous = false;
        foreach (var axis in new[] { "x", "y" })
        {
            var all = chosen.Where(s => s.Segment.Axis == axis).ToList();
            // sessionI5: scan the whole crop extent along the axis (x: crop width, y: crop height; default = the frame) so an alias
            // anywhere in the crop (a repeated part farther than a few pin pitches away) is seen; probes shifted off the frame do not match.
            var window = Math.Max((axis == "x" ? (scanWidth > 0 ? scanWidth : width) : (scanHeight > 0 ? scanHeight : height)) - 1, tolerance + 1);
            var counts = new Dictionary<int, int>();
            for (var d = -window; d <= window; d++)
                counts[d] = all.Count(s => Hits(s, d));
            var near = Enumerable.Range(-tolerance, 2 * tolerance + 1).OrderBy(Math.Abs).MaxBy(d => counts[d]);
            var far = counts.Keys.Where(d => Math.Abs(d - near) > tolerance).OrderBy(Math.Abs).MaxBy(d => counts[d]);
            int peak = counts[near], second = counts[far];
            results.AddRange(all.Select(s => new SegmentResult(s.Segment.Source, axis, Hits(s, near), s.Px.Select(p => new[] { Math.Round(p.X, 2), Math.Round(p.Y, 2) }).ToArray())));
            string verdict;
            if (all.Count < minPerAxis)
                verdict = $"no checkable primitive pins down {axis}";
            else if (peak == 0 || peak * 4 < all.Count * 3)
                verdict = $"unverified: {axis}: {peak}/{all.Count} primitives on drawn lines at the published offset";
            else if (!ClearlyLower(peak, second))
            {
                verdict = $"ambiguous: {axis}: {second}/{all.Count} primitives also match {far:+0;-0} px away (peak {peak} at {near:+0;-0;0} px)";
                ambiguous = true;
            }
            else
                verdict = "verified";
            scores.Add(new(axis, all.Count, peak, near, second, far, window, verdict));
            if (verdict == "verified") axes.Add(axis); else failures.Add(verdict);
        }
        return new(failures.Count == 0, ambiguous, failures.Count == 0 ? "both axes verified with a unique peak at the published offset" : string.Join("; ", failures),
            results.Count, results.Count(r => r.Verified), [.. axes], [.. results], [.. scores], Math.Round(pitch, 2));
    }

    /// <summary>Review U6b D1: which checkable segments of one axis the proof uses (at most <paramref name="max"/>). Reserved first,
    /// in input order (nearest the region centre first): the aperiodic anchors (body and sheet-symbol edges), then the two end
    /// members of every column (at least 3 parallel segments with the same extent along their direction, e.g. one connector pin column);
    /// then the rest in input order. At a one-pitch alias the anchors and one end per column miss, so a tall single-column part
    /// (body edges + 2 ends + 12 pins = 16) scores 16 vs 13 and clears the 15 % margin; with only nearest pins it scored N vs N-1.
    /// The cap is 16 because the 3 misses of one column + one body must reach max(2, 15 % of the peak): peak at most 20.</summary>
    internal static List<T> ProofSelection<T>(IReadOnlyList<T> items, Func<T, Segment> segmentOf, int max)
    {
        static (double Lo, double Hi, double Across) Extent(Segment s) => s.Axis == "y"
            ? (Math.Round(Math.Min(s.X1, s.X2), 1), Math.Round(Math.Max(s.X1, s.X2), 1), s.Y1)
            : (Math.Round(Math.Min(s.Y1, s.Y2), 1), Math.Round(Math.Max(s.Y1, s.Y2), 1), s.X1);
        var ends = new HashSet<int>();
        foreach (var column in Enumerable.Range(0, items.Count).Where(i => !segmentOf(items[i]).Anchor)
                     .GroupBy(i => { var e = Extent(segmentOf(items[i])); return (e.Lo, e.Hi); }).Where(g => g.Count() >= 3))
        {
            ends.Add(column.MinBy(i => Extent(segmentOf(items[i])).Across));
            ends.Add(column.MaxBy(i => Extent(segmentOf(items[i])).Across));
        }
        var order = Enumerable.Range(0, items.Count).Where(i => segmentOf(items[i]).Anchor)
            .Concat(Enumerable.Range(0, items.Count).Where(ends.Contains))
            .Concat(Enumerable.Range(0, items.Count)).Distinct().Take(Math.Max(max, 0));
        return order.Order().Select(i => items[i]).ToList();
    }

    /// <summary>DPI decision for the capture (all arguments measured natively): the crop must lie on the host window's monitor; the
    /// window must render at the monitor's effective DPI (an unaware or system-aware window on a monitor of another DPI is
    /// bitmap-stretched by DWM) unless it is per-monitor aware; and our own thread must not be DPI-unaware above 96 DPI
    /// (virtualised coordinates), nor system-aware on a monitor whose DPI differs from the system DPI (review U6b D4: window rects,
    /// ClientToScreen and CopyFromScreen would then be virtualised for a per-monitor window). Awareness: 0 unaware, 1 system,
    /// 2 per-monitor, other = invalid. Null = allowed.</summary>
    internal static string? DpiProblem(int windowDpi, int monitorDpi, int windowAwareness, int threadAwareness, bool cropOnHostMonitor, int systemDpi)
    {
        if (!cropOnHostMonitor)
            return "the crop is not on the schematic window's monitor";
        if (windowAwareness is not (0 or 1 or 2) || threadAwareness is not (0 or 1 or 2))
            return "the DPI awareness of the window or thread is unreadable";
        if (threadAwareness == 0 && monitorDpi != 96)
            return $"this thread is DPI-unaware on a {monitorDpi} DPI monitor (virtualised coordinates)";
        if (threadAwareness == 1 && monitorDpi != systemDpi)
            return $"this thread is system-DPI-aware ({systemDpi} DPI) on a {monitorDpi} DPI monitor (virtualised coordinates)";
        if (windowAwareness != 2 && windowDpi != monitorDpi)
            return $"the window renders at {windowDpi} DPI on a {monitorDpi} DPI monitor (DWM bitmap scaling)";
        return null;
    }

    /// <summary>Host decision: SCHLocationToClient refers to the canvas HWND's client area. The window under the canvas centre must
    /// be SchView or TDocumentForm and either the canvas itself or its parent with the SAME client origin. Null = allowed.</summary>
    internal static string? HostProblem(string centreClass, bool centreIsCanvas, bool centreIsParent, Point canvasClientOrigin, Point parentClientOrigin)
    {
        if (!(centreClass.Equals("SchView", StringComparison.OrdinalIgnoreCase) || centreClass.Equals("TDocumentForm", StringComparison.OrdinalIgnoreCase)))
            return $"the window under the canvas centre is {centreClass}, not SchView/TDocumentForm";
        if (centreIsCanvas)
            return null;
        if (!centreIsParent)
            return "the window under the canvas centre is neither the canvas EditorBounds picked nor its parent";
        return canvasClientOrigin == parentClientOrigin ? null : $"the canvas client origin {canvasClientOrigin} differs from its parent's {parentClientOrigin}";
    }

    /// <summary>A window above the canvas in Z-order (a preceding sibling of the canvas or of any ancestor) or a child of the canvas.</summary>
    /// <remarks><paramref name="FullyTransparent"/>: WS_EX_LAYERED with LWA_ALPHA and alpha 0 (GetLayeredWindowAttributes), which paints
    /// nothing (review U6b D5); a layered window whose attributes cannot be read (UpdateLayeredWindow) stays covering.</remarks>
    internal sealed record WindowInfo(string Class, Rectangle Screen, bool Visible, bool Cloaked, bool Minimized, string Relation, bool FullyTransparent = false, string? Title = null, string? Owner = null);

    /// <summary>The largest size of the source's aspect ratio inside a width x height box (same rounding as the capture
    /// scaler, so the scaled canvas fills the image exactly: no letterbox bands).</summary>
    internal static (int Width, int Height) FitInside(int sourceWidth, int sourceHeight, int boxWidth, int boxHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
            return (boxWidth, boxHeight);
        var scale = Math.Min(boxWidth / (double)sourceWidth, boxHeight / (double)sourceHeight);
        return (Math.Max(1, (int)Math.Round(sourceWidth * scale)), Math.Max(1, (int)Math.Round(sourceHeight * scale)));
    }

    /// <summary>A window title safe for a refusal (S8 capture-obscured diagnostics): empty stays null; a title that names a
    /// document or path (a file extension, a drive or a path separator) is redacted, so other documents never leak into a receipt;
    /// anything else is cut to 60 characters.</summary>
    internal static string? SafeWindowTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        var text = title.Trim();
        if (text.Contains('\\') || text.Contains('/') || System.Text.RegularExpressions.Regex.IsMatch(text, @"\.[A-Za-z][A-Za-z0-9]{1,9}\b|^[A-Za-z]:"))
            return "(redacted: names a document)";
        return text.Length <= 60 ? text : text[..60] + "...";
    }

    /// <summary>The canvas's visible client area (screen px): its client rect clipped by every ancestor's client rect.
    /// Empty when any of them is empty or they do not overlap.</summary>
    internal static Rectangle VisibleArea(IEnumerable<Rectangle> clientRects)
    {
        Rectangle? area = null;
        foreach (var r in clientRects)
            area = area is null ? r : Rectangle.Intersect(area.Value, r);
        return area is { Width: > 0, Height: > 0 } a ? a : Rectangle.Empty;
    }

    /// <summary>The windows that paint over the captured pixels: visible (layered and WS_EX_TRANSPARENT windows included, they
    /// still paint over the canvas, except a layered window at alpha 0), not DWM-cloaked, not minimised, non-empty, and whose window rect intersects the crop AFTER
    /// clipping the crop to the canvas's visible client area (<see cref="VisibleArea"/>), so a docked side bar or panel beside
    /// the canvas (sharing an edge, or overlapping only an ancestor form) does not count; one over the crop does. Rect edges
    /// that only touch do not intersect.</summary>
    internal static WindowInfo[] Obscuring(IEnumerable<WindowInfo> windows, Rectangle cropScreen, Rectangle visibleClient)
    {
        var clipped = Rectangle.Intersect(cropScreen, visibleClient);
        if (clipped.Width <= 0 || clipped.Height <= 0)
            return [];
        return windows.Where(w => w.Visible && !w.Cloaked && !w.FullyTransparent && !w.Minimized && w.Screen.Width > 0 && w.Screen.Height > 0 && w.Screen.IntersectsWith(clipped)).ToArray();
    }

    /// <summary>Null when the crop lies inside the canvas's visible client area; otherwise why not (the pixels outside it are not
    /// the schematic canvas: a clipped parent, a scroll bar, another window).</summary>
    internal static string? CropOutsideVisible(Rectangle cropScreen, Rectangle visibleClient)
        => visibleClient.Width <= 0 || visibleClient.Height <= 0 ? "the canvas has no visible client area"
        : visibleClient.Contains(cropScreen) ? null
        : $"the crop {cropScreen} extends beyond the canvas's visible client area {visibleClient}";

    // ---- Vector (native SVG) region crop: window-independent, no canvas, no DPI. ----

    /// <summary>The native Export_ToSvg scene: the sheet rectangle (scene units, y-down with the sheet at negative y) and
    /// K = scene units per mil. The sheet's bottom-left corner (X, Y + H) is sheet mils (0, 0), +y up.</summary>
    internal readonly record struct SvgSheet(double X, double Y, double W, double H, double K);

    /// <summary>Scene scale from the drawn sheet rectangle and the native sheet size; both axes must agree to 0.2 %.</summary>
    internal static SvgSheet? SvgSheetScale(double x, double y, double w, double h, double sheetWidthMils, double sheetHeightMils, out string? problem)
    {
        problem = null;
        if (!(w > 0 && h > 0 && sheetWidthMils > 0 && sheetHeightMils > 0) || !double.IsFinite(x + y + w + h + sheetWidthMils + sheetHeightMils))
        {
            problem = "sheet rectangle or sheet size is not finite and positive";
            return null;
        }
        var kx = w / sheetWidthMils;
        var ky = h / sheetHeightMils;
        if (Math.Abs(kx - ky) > 0.002 * Math.Max(kx, ky))
        {
            problem = $"scene scale differs per axis (x {kx:0.######}, y {ky:0.######} units/mil)";
            return null;
        }
        return new SvgSheet(x, y, w, h, (kx + ky) / 2);
    }

    internal static (double X, double Y) SvgPoint(SvgSheet sheet, double xMils, double yMils)
        => (sheet.X + xMils * sheet.K, sheet.Y + sheet.H - yMils * sheet.K);

    /// <summary>viewBox [x, y, w, h] (scene units) of a sheet-mils region [x1, y1, x2, y2] (any corner order).</summary>
    internal static double[] SvgViewBox(SvgSheet sheet, double[] regionMils)
    {
        var (x1, x2) = (Math.Min(regionMils[0], regionMils[2]), Math.Max(regionMils[0], regionMils[2]));
        var (y1, y2) = (Math.Min(regionMils[1], regionMils[3]), Math.Max(regionMils[1], regionMils[3]));
        var topLeft = SvgPoint(sheet, x1, y2);
        return [topLeft.X, topLeft.Y, (x2 - x1) * sheet.K, (y2 - y1) * sheet.K];
    }

    private static readonly System.Text.RegularExpressions.Regex SvgRoot = new(@"<svg\b[^>]*>", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex SvgToken = new(@"<g\b[^>]*?\bid\s*=\s*""(?:e[A-Za-z]+_)?(?<uid>[^""]+)""[^>]*>|<g\b[^>]*>|</g\s*>|<line\b[^>]*>", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex SvgLine = new(@"<line\s+x1\s*=\s*""(?<x1>[^""]+)""\s+y1\s*=\s*""(?<y1>[^""]+)""\s+x2\s*=\s*""(?<x2>[^""]+)""\s+y2\s*=\s*""(?<y2>[^""]+)""", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Container-only crop: the root svg tag gets width/height in mm and the region viewBox; paths, text and
    /// placement are untouched (the scene keeps its native coordinates).</summary>
    internal static string CropSvgRoot(string text, double[] viewBox, double widthMm, double heightMm)
    {
        static string N(double value) => value.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        var match = SvgRoot.Match(text);
        if (!match.Success)
            throw new System.IO.InvalidDataException("SVG has no root element.");
        var tag = match.Value;
        tag = System.Text.RegularExpressions.Regex.Replace(tag, @"\s+(width|height|viewBox|preserveAspectRatio)\s*=\s*""[^""]*""", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        tag = tag.Insert(4, $" width=\"{N(widthMm)}mm\" height=\"{N(heightMm)}mm\" viewBox=\"{N(viewBox[0])} {N(viewBox[1])} {N(viewBox[2])} {N(viewBox[3])}\" preserveAspectRatio=\"none\"");
        return text[..match.Index] + tag + text[(match.Index + match.Length)..];
    }

    /// <summary>Line endpoints (scene units) per SVG group id, keyed by the object's UniqueId. The native vector painter (the
    /// production painter) writes bare ids (&lt;g id = "UNIQUEID" &gt;); GetPainter writes "e&lt;Kind&gt;_UNIQUEID" - the kind
    /// prefix is stripped. Groups nest (component -&gt; pins): a line belongs to the innermost enclosing group with an id.</summary>
    internal static Dictionary<string, List<(double X, double Y)>> SvgGroupEndpoints(string text)
    {
        var result = new Dictionary<string, List<(double X, double Y)>>(StringComparer.Ordinal);
        static double D(string value) => double.Parse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
        var stack = new Stack<string?>();
        foreach (System.Text.RegularExpressions.Match token in SvgToken.Matches(text))
        {
            var value = token.Value;
            if (value.StartsWith("</", StringComparison.Ordinal))
            {
                if (stack.Count > 0)
                    stack.Pop();
                continue;
            }
            if (value.StartsWith("<g", StringComparison.OrdinalIgnoreCase))
            {
                var id = token.Groups["uid"].Success ? token.Groups["uid"].Value : stack.Count > 0 ? stack.Peek() : null;
                if (!value.EndsWith("/>", StringComparison.Ordinal))
                    stack.Push(id);
                continue;
            }
            var owner = stack.Count > 0 ? stack.Peek() : null;
            var line = SvgLine.Match(value);
            if (owner is null || !line.Success)
                continue;
            if (!result.TryGetValue(owner, out var points))
                result[owner] = points = [];
            points.Add((D(line.Groups["x1"].Value), D(line.Groups["y1"].Value)));
            points.Add((D(line.Groups["x2"].Value), D(line.Groups["y2"].Value)));
        }
        return result;
    }

    internal sealed record SvgCheck(int Checked, int Matched, double WorstMils, string[] Misses, string[] Sources, int ByUniqueId = 0)
    {
        /// <summary>Review U6c F2: all points matched AND at least 4 of them in their own UniqueId group; "near any drawn
        /// endpoint" alone (ByAnyEndpoint) is never enough evidence.</summary>
        internal bool Passed => Checked >= 4 && Matched == Checked && ByUniqueId >= 4;
        internal int ByAnyEndpoint => Checked - ByUniqueId;
    }

    /// <summary>Review U6c F7: the parse reads raw x/y/width/height and ignores transform= attributes, so a transformed
    /// non-text element would put lines or the sheet rect in another space. Altium does not emit them today; refuse if it
    /// ever does (text rotation is allowed: text is not parsed).</summary>
    internal static string? SvgTransformProblem(string text)
    {
        var match = SvgTransformedElement.Match(text);
        return match.Success ? $"native SVG <{match.Groups["tag"].Value}> carries transform= (parse ignores transforms; vector path refused)" : null;
    }

    private static readonly System.Text.RegularExpressions.Regex SvgTransformedElement = new(
        @"<(?!text\b|tspan\b)(?<tag>[A-Za-z][\w:-]*)\b[^>]*?\btransform\s*=", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Review U6c F1: refuse a page stamp whose mm size has a different aspect from the drawn sheet rectangle
    /// (more than tolerance relative), instead of scaling x and y independently.</summary>
    internal static string? SheetAspectProblem(double sheetW, double sheetH, double widthMm, double heightMm, double tolerance = 0.002)
    {
        if (sheetW <= 0 || sheetH <= 0 || widthMm <= 0 || heightMm <= 0)
            return "degenerate sheet size";
        var drawn = sheetW / sheetH;
        var native = widthMm / heightMm;
        var relative = Math.Abs(drawn - native) / native;
        return relative > tolerance ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"drawn sheet aspect {drawn:0.#####} differs from native {widthMm:0.###}x{heightMm:0.###} mm ({native:0.#####}) by {relative * 100:0.###} %") : null;
    }

    internal delegate T? FailableAttempt<T>(out string? failure) where T : class;

    /// <summary>Review U6c F5: an optional path (the vector region crop) that throws falls back with a reason; exceptions
    /// matching rethrow (intended API errors such as SCH_REGION_NOT_VISIBLE) still propagate.</summary>
    internal static T? FallbackOnException<T>(FailableAttempt<T> attempt, Func<Exception, bool> rethrow, out string? failure) where T : class
    {
        try
        {
            return attempt(out failure);
        }
        catch (Exception error) when (!rethrow(error))
        {
            failure = "exception: " + error.GetType().Name + ": " + error.Message;
            return null;
        }
    }

    /// <summary>Mapping check: every native point (pin hot ends, wire vertices; sheet mils) mapped through the scene affine
    /// must coincide with a line endpoint drawn in the same object's SVG group (by UniqueId) within toleranceMils.
    /// An object whose UniqueId names no SVG group is checked against every drawn wire/pin endpoint instead (host 2026-12-03:
    /// group ids need not be UniqueIds); ByUniqueId counts the points checked against their own group.</summary>
    internal static SvgCheck CheckSvgMapping(SvgSheet sheet, IEnumerable<(string Key, string Source, (double X, double Y)[] Points)> natives,
        IReadOnlyDictionary<string, List<(double X, double Y)>> drawn, double toleranceMils = 0.5)
    {
        int checkedCount = 0, matched = 0;
        var worst = 0.0;
        var misses = new List<string>();
        var sources = new List<string>();
        var all = drawn.Values.SelectMany(value => value).ToList();
        var byKey = 0;
        foreach (var (key, source, points) in natives)
        {
            var own = drawn.TryGetValue(key, out var endpoints) && endpoints.Count > 0;
            if (!own)
                endpoints = all;
            if (endpoints!.Count == 0)
                continue;
            if (own)
                byKey += points.Length;
            foreach (var point in points)
            {
                var (sx, sy) = SvgPoint(sheet, point.X, point.Y);
                var distance = endpoints.Min(e => Math.Max(Math.Abs(e.X - sx), Math.Abs(e.Y - sy))) / sheet.K;
                checkedCount++;
                if (distance <= toleranceMils)
                {
                    matched++;
                    worst = Math.Max(worst, distance);
                }
                else
                    misses.Add($"{source} ({point.X:0.###},{point.Y:0.###}) mil: nearest drawn endpoint {distance:0.###} mil away");
            }
            sources.Add(source);
        }
        return new SvgCheck(checkedCount, matched, Math.Round(worst, 4), misses.Take(8).ToArray(), sources.Take(16).ToArray(), byKey);
    }

    /// <summary>Sheet size decision (see RenderActions.TryReadSchDocSheetSizeMm): the native extent wins; the style table is
    /// the fallback for an unreadable native extent only. source names which one was used.
    /// orientTo (review U6c F1): when the drawn orientation is known, the native extent is swapped to it (a portrait sheet
    /// whose native X/Y are not swapped must not be stamped landscape).</summary>
    internal static bool ResolveSheetMm(int? rawX, int? rawY, bool custom, string unit, string styleName, bool landscape, Func<int, double> coordToMm,
        out double widthMm, out double heightMm, out string source, bool? orientTo = null)
    {
        if (rawX is { } x && rawY is { } y && TryInterpretExtentMm(x, y, unit, coordToMm, out widthMm, out heightMm))
        {
            source = custom ? "ISch_Document.GetState_CustomX/Y" : "ISch_Document.GetState_SheetSizeX/Y";
            if (orientTo is { } wantLandscape && widthMm != heightMm && (widthMm > heightMm) != wantLandscape)
            {
                (widthMm, heightMm) = (heightMm, widthMm);
                source += " (X/Y swapped to the drawn orientation)";
            }
            return true;
        }
        source = "sheet style table (native extent unreadable)";
        return !custom & TryStandardSheetMm(styleName, landscape, out widthMm, out heightMm);
    }

    internal static bool TryStandardSheetMm(string styleName, bool landscape, out double widthMm, out double heightMm)
    {
        widthMm = 0;
        heightMm = 0;
        var key = styleName.StartsWith("eSheet", StringComparison.Ordinal) ? styleName[6..] : styleName;
        (double Width, double Height)? paper = key switch
        {
            "A4" => (297, 210),
            "A3" => (420, 297),
            "A2" => (594, 420),
            "A1" => (841, 594),
            "A0" => (1189, 841),
            "A" or "Letter" or "OrcadA" => (279.4, 215.9),
            "B" or "Tabloid" or "OrcadB" => (431.8, 279.4),
            "C" or "OrcadC" => (558.8, 431.8),
            "D" or "OrcadD" => (863.6, 558.8),
            "E" or "OrcadE" => (1117.6, 863.6),
            "Legal" => (355.6, 215.9),
            _ => null
        };
        if (paper is null)
            return false;
        widthMm = landscape ? paper.Value.Width : paper.Value.Height;
        heightMm = landscape ? paper.Value.Height : paper.Value.Width;
        return true;
    }

    internal static bool TryInterpretExtentMm(int x, int y, string unit, Func<int, double> coordToMm, out double widthMm, out double heightMm)
    {
        widthMm = 0;
        heightMm = 0;
        if (x <= 0 || y <= 0)
            return false;
        var coordX = coordToMm(x);
        var coordY = coordToMm(y);
        if (InSheetRange(coordX, coordY))
        {
            widthMm = coordX;
            heightMm = coordY;
            return true;
        }
        if (TryUnitExtentMm(x, y, unit, out widthMm, out heightMm))
            return true;
        var milX = x * 0.0254;
        var milY = y * 0.0254;
        if (InSheetRange(milX, milY))
        {
            widthMm = milX;
            heightMm = milY;
            return true;
        }
        var dxpX = x * 0.254;
        var dxpY = y * 0.254;
        if (InSheetRange(dxpX, dxpY))
        {
            widthMm = dxpX;
            heightMm = dxpY;
            return true;
        }
        return false;
    }

    internal static bool TryUnitExtentMm(int x, int y, string unit, out double widthMm, out double heightMm)
    {
        widthMm = 0;
        heightMm = 0;
        var scale = unit switch
        {
            "eMil" => 0.0254,
            "eMM" => 1.0,
            "eIN" => 25.4,
            "eCM" => 10.0,
            "eDXP" => 0.254,
            "eM" => 1000.0,
            _ => 0.0
        };
        if (scale <= 0)
            return false;
        widthMm = x * scale;
        heightMm = y * scale;
        return InSheetRange(widthMm, heightMm);
    }

    /// <summary>Plausible sheet side in mm. The lower bound is 10 mm (review U6c F8): a small custom sheet such as
    /// 2000 x 1500 mil (50.8 x 38.1 mm) failed the old 50 mm bound in its true unit and was then read as DXP (10x).</summary>
    internal static bool InSheetRange(double widthMm, double heightMm) => widthMm >= MinSheetSideMm && widthMm <= 2000 && heightMm >= MinSheetSideMm && heightMm <= 2000;
    internal const double MinSheetSideMm = 10;

    /// <summary>A pin is drawn in the sheet SVG only when visible and owned by the component's current part (0 = all
    /// parts) in its current display mode (review U6c F4); undrawn pins have no SVG group and would fail the check.</summary>
    internal static bool PinDrawn(bool hidden, int ownerPartId, int currentPartId, int ownerDisplayMode, int currentDisplayMode) =>
        !hidden && (ownerPartId == 0 || ownerPartId == currentPartId) && ownerDisplayMode == currentDisplayMode;
}
