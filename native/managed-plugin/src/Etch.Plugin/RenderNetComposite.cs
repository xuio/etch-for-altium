using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.Plugin;

/// <summary>N10 (recheck 2026-12-03): Altium does not draw the net override colour in a temporary render viewport, so a
/// highlighted net stays bright red on dark red. The net-color highlight therefore adds a composite capture: the dimmed
/// native frame darkened further, with the net's own copper (tracks, arcs, pads, vias, regions, poured polygon pieces, read
/// from the typed board objects) drawn on top as a solid high-contrast fill with an outline, placed through the native
/// mm -> px affine of that frame (PCBLocationToClient). The native frames stay untouched; the composite is an extra capture.</summary>
internal static partial class RenderActions
{
    private const int CompositeDarkenAlpha = 120;   // extra black over the dimmed frame (0-255)
    private const float CompositeOutlinePx = 2f;

    private enum NetShapeKind { Line, Arc, Disc, Poly }

    /// <summary>One copper shape in board mm. Layer null = all layers (multi-layer pad, via).
    /// Layers (vias): the copper layers the object spans. Approx: why the drawn shape is not the exact copper (counted per composite).
    /// LayerVariant: a multi-layer pad whose mid/bottom copper differs from the top shape that is drawn.</summary>
    private sealed record NetShape(NetShapeKind Kind, string Source, string? Layer, double[] Data, double[][][]? Contours = null, string? Approx = null, string[]? Layers = null, bool LayerVariant = false);

    internal sealed record NetComposite(string Path, string Sha256, object Report);

    private static List<NetShape> CollectNetShapes(PCB.IPCB_Board board, IEnumerable<PCB.IPCB_Primitive> matches, Dictionary<string, int> approximated)
    {
        static double Mm(int coord) => NativeUnits.CoordToMillimeters(coord);
        var shapes = new List<NetShape>();
        var topLayer = PcbCopperActions.TopSignalLayer(board);
        void Approx(string key) => approximated[key] = approximated.GetValueOrDefault(key) + 1;
        void Add(PCB.IPCB_Primitive value, string? layerOverride)
        {
            var layer = layerOverride ?? RoomActions.LayerName(board, value);
            switch (AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()))
            {
                case "eTrackObject":
                {
                    var track = (PCB.IPCB_Track)value;
                    if (track.GetState_IsKeepout()) return;
                    shapes.Add(new(NetShapeKind.Line, "track", layer, [Mm(track.GetState_X1()), Mm(track.GetState_Y1()), Mm(track.GetState_X2()), Mm(track.GetState_Y2()), Mm(track.GetState_Width())]));
                    break;
                }
                case "eArcObject":
                {
                    var arc = (PCB.IPCB_Arc)value;
                    if (arc.GetState_IsKeepout()) return;
                    shapes.Add(new(NetShapeKind.Arc, "arc", layer, [Mm(arc.GetState_CenterX()), Mm(arc.GetState_CenterY()), Mm(arc.GetState_Radius()), arc.GetState_StartAngle(), arc.GetState_EndAngle(), Mm(arc.GetState_LineWidth())]));
                    break;
                }
                case "eViaObject":
                {
                    var via = (PCB.IPCB_Via)value;
                    shapes.Add(new(NetShapeKind.Disc, "via", null, [Mm(via.GetState_XLocation()), Mm(via.GetState_YLocation()), Mm(via.GetState_Size())], Layers: PcbCopperActions.ViaLayerNames(board, via)));
                    break;
                }
                case "ePadObject":
                {
                    var pad = (PCB.IPCB_Pad)value;
                    var multi = (int)value.Internal_GetState_Layer() == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer");
                    var variant = multi && (pad.GetState_MidXSize() != pad.GetState_TopXSize() || pad.GetState_MidYSize() != pad.GetState_TopYSize()
                        || pad.GetState_BotXSize() != pad.GetState_TopXSize() || pad.GetState_BotYSize() != pad.GetState_TopYSize()
                        || pad.Internal_GetState_MidShape() != pad.Internal_GetState_TopShape() || pad.Internal_GetState_BotShape() != pad.Internal_GetState_TopShape());
                    shapes.Add(PadShape(pad, topLayer, multi ? null : layer) with { LayerVariant = variant });
                    break;
                }
                case "eRegionObject":
                {
                    var region = (PCB.IPCB_Region)value;
                    if (region.GetState_IsKeepout()) return;
                    shapes.Add(new(NetShapeKind.Poly, layerOverride is null ? "region" : "polygon_piece", layer, [], RegionContoursMm(region)));
                    break;
                }
                case "eFillObject":
                {
                    var bounds = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
                    double x1 = Mm(bounds.X1), y1 = Mm(bounds.Y1), x2 = Mm(bounds.X2), y2 = Mm(bounds.Y2);
                    shapes.Add(new(NetShapeKind.Poly, "fill", layer, [], [[[x1, y1], [x2, y1], [x2, y2], [x1, y2]]], Approx: "fill_as_bounding_rectangle"));
                    break;
                }
                case "ePolyObject":
                {
                    var group = (PCB.IPCB_Group)value;
                    var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
                    if (iterator is null) { Approx("polygon_without_children"); return; }
                    try
                    {
                        iterator.SetState_FilterAll();
                        for (var child = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); child is not null; child = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                            if (AltiumEnum.NameOf((PCB.TObjectId)child.Internal_GetState_ObjectID()) is "eRegionObject" or "eTrackObject" or "eArcObject")
                                Add(child, layer ?? "");
                    }
                    finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
                    break;
                }
            }
        }
        foreach (var value in matches)
            try { Add(value, null); }
            catch (COMException) { Approx("unreadable_primitive"); }
        return shapes;
    }

    private static double[][][] RegionContoursMm(PCB.IPCB_Region region)
    {
        static double Mm(int coord) => NativeUnits.CoordToMillimeters(coord);
        var result = new List<double[][]>();
        if (PCB.IPCB_RegionHelper.GetGeometricPolygon(region) is { } polygon && polygon.GetState_Count() > 0)
        {
            for (var index = 0; index < polygon.GetState_Count(); index++)
                if (PCB.IPCB_GeometricPolygonHelper.GetState_Contour(polygon, index) is { } contour)
                    result.Add(Enumerable.Range(0, contour.GetState_Count()).Select(i => new[] { Mm(contour.GetState_PointX(i)), Mm(contour.GetState_PointY(i)) }).ToArray());
        }
        else if (PCB.IPCB_RegionHelper.GetMainContour(region) is { } main)
            result.Add(Enumerable.Range(0, main.GetState_Count()).Select(i => new[] { Mm(main.GetState_PointX(i)), Mm(main.GetState_PointY(i)) }).ToArray());
        return [.. result];
    }

    /// <summary>Pad as drawn on its top copper: round (circle or stadium), rectangular, rounded-rectangular (corner radius from
    /// IPCB_Pad2.CRPercentageOnLayer); other shapes (octagonal, custom) as their rotated rectangle, counted as approximated.</summary>
    private static NetShape PadShape(PCB.IPCB_Pad pad, PCB.V7_LayerBase? topLayer, string? layer)
    {
        double Mm(int coord) => NativeUnits.CoordToMillimeters(coord);
        double x = Mm(pad.GetState_XLocation()), y = Mm(pad.GetState_YLocation());
        double sx = Mm(pad.GetState_TopXSize()), sy = Mm(pad.GetState_TopYSize());
        var rotation = pad.GetState_Rotation() * Math.PI / 180.0;
        var shape = ((PCB.TShape)pad.Internal_GetState_TopShape()).ToString();
        double radius = 0;
        if (shape.Contains("RoundedRect", StringComparison.OrdinalIgnoreCase))
        {
            var percent = topLayer is null ? 0 : (int)((PCB.IPCB_Pad2)(object)pad).GetState_CRPercentageOnLayer(topLayer);
            radius = Math.Min(sx, sy) / 2 * percent / 100.0;
        }
        else if (shape.Contains("Round", StringComparison.OrdinalIgnoreCase))
        {
            if (Math.Abs(sx - sy) < 1e-6)
                return new(NetShapeKind.Disc, "pad", layer, [x, y, sx]);
            // stadium: a round-capped line along the long axis
            var half = Math.Abs(sx - sy) / 2;
            var (ux, uy) = sx > sy ? (Math.Cos(rotation), Math.Sin(rotation)) : (-Math.Sin(rotation), Math.Cos(rotation));
            return new(NetShapeKind.Line, "pad", layer, [x - ux * half, y - uy * half, x + ux * half, y + uy * half, Math.Min(sx, sy)]);
        }
        else if (shape.Contains("Custom", StringComparison.OrdinalIgnoreCase) && topLayer is not null && pad is PCB.IPCB_CustomPadShape custom
            && custom.Internal_GetState_RegionShapeOnLayer(topLayer) is PCB.IPCB_Region region && RegionContoursMm(region) is { Length: > 0 } local)
        {
            // custom pad outline: pad-local contour (as pcb.copper.inspect), placed at the pad location and rotation (test machine 2026-12-04: test-board PAD510 CT pad)
            double cr = Math.Cos(rotation), sr = Math.Sin(rotation);
            return new(NetShapeKind.Poly, "pad", layer, [0], local.Select(contour => contour.Select(p => new[] { x + p[0] * cr - p[1] * sr, y + p[0] * sr + p[1] * cr }).ToArray()).ToArray());
        }
        string? approx = shape.Contains("Rect", StringComparison.OrdinalIgnoreCase) ? null : "pad_" + shape.TrimStart('e').ToLowerInvariant() + "_as_rectangle";
        // rectangle inset by the corner radius; the radius is drawn as a round-joined pen of width 2r
        double hx = sx / 2 - radius, hy = sy / 2 - radius, c = Math.Cos(rotation), s = Math.Sin(rotation);
        var corners = new[] { (-hx, -hy), (hx, -hy), (hx, hy), (-hx, hy) }.Select(p => new[] { x + p.Item1 * c - p.Item2 * s, y + p.Item1 * s + p.Item2 * c }).ToArray();
        return new(NetShapeKind.Poly, "pad", layer, [radius], [corners], Approx: approx);
    }

    /// <summary>Composite captures of a net-color highlight: one for the 2d frame, one per single-layer capture (copper of that
    /// layer plus multi-layer pads and vias). A failure never fails the render: the node reports why instead.</summary>
    private static JsonObject[] NetComposites(PCB.IPCB_Board board, PCB.IPCB_Primitive[] matches, HighlightRequest request, CaptureResult highlighted, object mapping, object camera, JsonObject[] layerNodes)
    {
        if (request.Mode != "net-color")
            return [];
        var approximated = new Dictionary<string, int>();
        List<NetShape> shapes;
        try { shapes = CollectNetShapes(board, matches, approximated); }
        catch (Exception error) when (error is COMException or InvalidCastException)
        {
            return [new JsonObject { ["view"] = "2d-net-composite", ["composite"] = new JsonObject { ["error"] = "NET_COMPOSITE_UNAVAILABLE", ["reason"] = "net geometry unreadable: " + error.Message } }];
        }
        var fillRgb = CompositeFillRgb(request.ColorBgr);
        var topLayerName = PcbCopperActions.TopSignalLayer(board) is { } top ? board.LayerName(top) : null;
        var result = new List<JsonObject>();
        void Compose(string sourcePath, JsonNode? pixelMapping, string? layer, Func<NetComposite, JsonObject> node)
        {
            JsonObject entry;
            try
            {
                var affine = AffineOf(pixelMapping) ?? throw new InvalidOperationException("the frame has no native mm_to_px pixel_mapping");
                var composite = ComposeNet(sourcePath, "--net-composite", affine, shapes, layer, fillRgb, approximated, topLayerName);
                entry = node(composite);
                entry["composite"] = JsonSerializer.SerializeToNode(composite.Report, JsonOptions.Default);
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or IOException or System.Runtime.InteropServices.ExternalException)
            {
                entry = new JsonObject { ["view"] = layer is null ? "2d-net-composite" : "layer-net-composite", ["layer"] = layer, ["composite"] = new JsonObject { ["error"] = "NET_COMPOSITE_UNAVAILABLE", ["reason"] = error.Message } };
            }
            result.Add(entry);
        }
        var mappingNode = JsonSerializer.SerializeToNode(mapping, JsonOptions.Default);
        Compose(highlighted.path, mappingNode, null, composite => CaptureNode(highlighted with
        {
            path = composite.Path, sha256 = composite.Sha256, view = "2d-net-composite", pixel_mapping = mapping,
            render_backend = "IPCB_GraphicalView.RenderToDC (dimmed net highlight) + etch net composite"
        }, camera, null));
        foreach (var layerNode in layerNodes)
            if (layerNode["path"]?.GetValue<string>() is { } layerPath)
            {
                var layer = layerNode["layer"]?.GetValue<string>();
                Compose(layerPath, layerNode["pixel_mapping"], layer, composite =>
                {
                    var copy = layerNode.DeepClone().AsObject();
                    copy["path"] = composite.Path;
                    copy["sha256"] = composite.Sha256;
                    copy["view"] = "layer-net-composite";
                    copy["render_backend"] = (layerNode["render_backend"]?.GetValue<string>() ?? "single-layer capture") + " + etch net composite";
                    return copy;
                });
            }
        return [.. result];
    }

    /// <summary>mm_to_px of a capture node's pixel_mapping (single-layer captures carry their own).</summary>
    private static RenderLayerResolver.Affine? AffineOf(JsonNode? mapping)
    {
        if (mapping?["mm_to_px"] is not JsonArray { Count: 2 } rows || rows[0] is not JsonArray r0 || rows[1] is not JsonArray r1)
            return null;
        return new(r0[0]!.GetValue<double>(), r0[1]!.GetValue<double>(), r0[2]!.GetValue<double>(), r1[0]!.GetValue<double>(), r1[1]!.GetValue<double>(), r1[2]!.GetValue<double>());
    }

    /// <summary>The fill is the colour Altium draws the highlighted net in (the net colour set for the highlight,
    /// default DefaultHighlightColorBgr), never a colour etch picks.</summary>
    internal static uint CompositeFillRgb(uint? colorBgr)
    {
        var bgr = colorBgr ?? DefaultHighlightColorBgr;
        return ((bgr & 0xFF) << 16) | (bgr & 0xFF00) | ((bgr >> 16) & 0xFF);
    }

    /// <summary>Darken the source frame and draw the shapes (layer filter: null = every shape) as fill + outline.</summary>
    private static NetComposite ComposeNet(string sourcePath, string suffix, RenderLayerResolver.Affine affine, IReadOnlyList<NetShape> shapes, string? layer, uint fillRgb, Dictionary<string, int> collectionIssues, string? topLayerName)
    {
        var drawn = shapes.Where(shape => layer is null || (shape.Layers is { } span ? span.Contains(layer, StringComparer.OrdinalIgnoreCase)
            : shape.Layer is null || string.Equals(shape.Layer, layer, StringComparison.OrdinalIgnoreCase))).ToList();
        // Approximations of the shapes this composite draws (not the whole net): exact-copper deviations per shape, plus a
        // multi-layer pad drawn with its top shape on a layer where its copper differs.
        var approximated = drawn.Where(shape => shape.Approx is not null).GroupBy(shape => shape.Approx!).ToDictionary(group => group.Key, group => group.Count());
        var variants = drawn.Count(shape => shape.LayerVariant && (layer is null || !string.Equals(layer, topLayerName, StringComparison.OrdinalIgnoreCase)));
        if (variants > 0)
            approximated["multilayer_pad_drawn_with_top_shape"] = variants;
        var fill = Color.FromArgb(255, (int)(fillRgb >> 16) & 0xFF, (int)(fillRgb >> 8) & 0xFF, (int)fillRgb & 0xFF);
        var luminance = (0.299 * fill.R + 0.587 * fill.G + 0.114 * fill.B) / 255;
        var outline = luminance > 0.5 ? Color.Black : Color.White;
        var scale = Math.Sqrt(Math.Abs(affine.Det));
        double[] affineArray = [affine.A, affine.B, affine.Tx, affine.C, affine.D, affine.Ty];
        PointF P(double xmm, double ymm) { var (px, py) = affine.Apply(xmm, ymm); return new((float)px, (float)py); }
        float W(double mm) => (float)Math.Max(1.0, mm * scale);

        RenderOutputWrites.WaitFor(sourcePath);
        using var source = new Bitmap(sourcePath);
        using var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.DrawImage(source, 0, 0, source.Width, source.Height);
            using (var shade = new SolidBrush(Color.FromArgb(CompositeDarkenAlpha, 0, 0, 0)))
                g.FillRectangle(shade, 0, 0, source.Width, source.Height);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // pass 1: every shape grown by the outline width in the outline colour; pass 2: the shapes in the fill colour.
            foreach (var (color, grow) in new[] { (outline, CompositeOutlinePx), (fill, 0f) })
                foreach (var shape in drawn)
                    DrawNetShape(g, shape, color, grow, P, W, affineArray);
        }
        var path = Path.Combine(Path.GetDirectoryName(sourcePath)!, Path.GetFileNameWithoutExtension(sourcePath) + suffix + ".png");
        bitmap.Save(path, ImageFormat.Png);
        var counts = drawn.GroupBy(shape => shape.Source).OrderBy(group => group.Key).ToDictionary(group => group.Key, group => group.Count());
        return new(path, HashFile(path), new
        {
            method = "net-composite",
            layer_filter = layer,
            fill_rgb = $"#{fillRgb:X6}",
            outline_rgb = outline == Color.Black ? "#000000" : "#FFFFFF",
            outline_px = CompositeOutlinePx,
            darken_alpha = CompositeDarkenAlpha,
            shapes_drawn = counts,
            approximated = approximated.Count == 0 ? null : approximated,
            collection_issues = collectionIssues.Count == 0 ? null : collectionIssues,
            geometry_source = "typed IPCB_Track/Arc/Via/Pad/Region/Fill state of the highlight matches; polygons via their group's poured region/track/arc children",
            placement = "native mm->px affine of this frame (IPCB_GraphicalView.PCBLocationToClient, +-1 px)",
            note = "drawn by etch over the native dimmed frame; the native highlighted frame is kept unchanged as its own capture"
        });
    }

    private static void DrawNetShape(Graphics g, NetShape shape, Color color, float grow, Func<double, double, PointF> P, Func<double, float> W, double[] affine)
    {
        var d = shape.Data;
        switch (shape.Kind)
        {
            case NetShapeKind.Line:
            {
                using var pen = new Pen(color, W(d[4]) + 2 * grow) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(pen, P(d[0], d[1]), P(d[2], d[3]));
                break;
            }
            case NetShapeKind.Arc:
            {
                // start/mid/end pushed through the affine, angles by atan2 in pixel space (RecheckMathCore.PixelArc): any view
                // rotation or mirror is honoured.
                var (cx, cy, r, start, sweep) = ProviderData.RecheckMathCore.PixelArc(affine, d[0], d[1], d[2], d[3], d[4]);
                using var pen = new Pen(color, W(d[5]) + 2 * grow) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                if (r > 0)
                    g.DrawArc(pen, (float)(cx - r), (float)(cy - r), (float)(2 * r), (float)(2 * r), (float)start, (float)sweep);
                break;
            }
            case NetShapeKind.Disc:
            {
                var center = P(d[0], d[1]);
                var r = W(d[2]) / 2 + grow;
                using var brush = new SolidBrush(color);
                g.FillEllipse(brush, center.X - r, center.Y - r, 2 * r, 2 * r);
                break;
            }
            case NetShapeKind.Poly:
            {
                using var path = new GraphicsPath(FillMode.Alternate);
                foreach (var contour in shape.Contours ?? [])
                    if (contour.Length >= 3)
                        path.AddPolygon(contour.Select(point => P(point[0], point[1])).ToArray());
                    else if (contour.Length == 2)
                        path.AddLine(P(contour[0][0], contour[0][1]), P(contour[1][0], contour[1][1]));
                using var brush = new SolidBrush(color);
                g.FillPath(brush, path);
                var corner = d.Length > 0 ? W(d[0]) * 2 : 0;
                var penWidth = (d.Length > 0 && d[0] > 0 ? corner : 0) + 2 * grow;
                if (penWidth > 0)
                {
                    using var pen = new Pen(color, penWidth) { LineJoin = LineJoin.Round };
                    g.DrawPath(pen, path);
                }
                break;
            }
        }
    }
}
