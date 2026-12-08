using System.Text.Json;
using DXP;
using Dxf = RT_ExpImpDxf;

namespace Etch.Plugin;

/// <summary>
/// Headless DXF-to-PCB bridge built entirely on Altium-shipped APIs: the
/// installed Altium.Dxf/Teigha reader is the file authority and typed IPCB
/// factories are the document authority. This avoids the native file/options
/// dialogs while retaining Altium's own parser and PcbDoc object model.
/// </summary>
internal static class NativeDxfImport
{
    private sealed record Transform(double A, double B, double C, double D, double Tx, double Ty)
    {
        internal static readonly Transform Identity = new(1, 0, 0, 1, 0, 0);
        internal (double X, double Y) Point(double x, double y) => (A * x + C * y + Tx, B * x + D * y + Ty);
        internal Transform Then(Transform child) => new(A * child.A + C * child.B, B * child.A + D * child.B, A * child.C + C * child.D, B * child.C + D * child.D, A * child.Tx + C * child.Ty + Tx, B * child.Tx + D * child.Ty + Ty);
    }

    private sealed class Context(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, Dxf.IAcadImporter importer,
        Dictionary<string, string> layerMap, double millimetersPerUnit, long defaultWidthNm, long pointDiameterNm, long curveToleranceNm,
        long offsetXNm, long offsetYNm, string unmappedPolicy, string unsupportedPolicy)
    {
        internal readonly PCB.IPCB_ServerInterface Server = server; internal readonly PCB.IPCB_Board Board = board; internal readonly Dxf.IAcadImporter Importer = importer;
        internal readonly Dictionary<string, string> LayerMap = layerMap; internal readonly double MmPerUnit = millimetersPerUnit; internal readonly long DefaultWidthNm = defaultWidthNm;
        internal readonly long PointDiameterNm = pointDiameterNm; internal readonly long CurveToleranceNm = curveToleranceNm; internal readonly long OffsetXNm = offsetXNm; internal readonly long OffsetYNm = offsetYNm;
        internal readonly string UnmappedPolicy = unmappedPolicy; internal readonly string UnsupportedPolicy = unsupportedPolicy; internal readonly Dictionary<string, int> Counts = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<object> Skipped = []; internal readonly HashSet<string> BlockStack = new(StringComparer.OrdinalIgnoreCase); internal int Created;
    }

    internal static object Apply(IClient client, JsonElement parameters, string boardPath, string source, IServerDocument document)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, boardPath) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", boardPath);
        var map = LayerMap(parameters);
        var units = JsonFields.String(parameters, "units") ?? "Metric";
        var factor = units is "Imperial" or "Inch" ? 25.4 : 1.0;
        var origin = JsonFields.String(parameters, "origin") ?? "Absolute";
        var defaultWidth = Positive(parameters, "default_line_width_nm", 200_000);
        var pointDiameter = Positive(parameters, "point_diameter_nm", 500_000);
        var tolerance = Positive(parameters, "curve_tolerance_nm", 25_000);
        var offset = Offset(parameters);
        if (origin != "Absolute" && !parameters.TryGetProperty("offset_nm", out _))
            throw new ApiException(400, "DXF_OFFSET_REQUIRED", "User/Relative origin requires explicit offset_nm.");
        var unmapped = Policy(parameters, "unmapped_layer_policy", "error");
        var unsupported = Policy(parameters, "unsupported_entity_policy", "error");
        var factory = new Altium.Dxf.CadFactory();
        var importer = factory.CreateImporter();
        try
        {
            importer.Open(source);
            importer.SetActiveSpace(0);
            var context = new Context(server, board, importer, map, factor, defaultWidth, pointDiameter, tolerance, offset.X, offset.Y, unmapped, unsupported);
            var model = ModelBlock(importer);
            server.PreProcess();
            try
            {
                ImportBlock(context, model, Transform.Identity);
            }
            finally { server.PostProcess(); }
            if (context.Created == 0)
                throw new ApiException(422, "DXF_IMPORT_EMPTY", "DXF parsing succeeded but no PCB primitives were created.", new
                {
                    layers = map.Keys,
                    skipped = context.Skipped
                });
            document.SetModified(true);
            var minX = importer.GetExtMinX();
            var minY = importer.GetExtMinY();
            var maxX = importer.GetExtMaxX();
            var maxY = importer.GetExtMaxY();
            object? sourceBounds = Math.Abs(minX) > 1e19 || Math.Abs(minY) > 1e19 || Math.Abs(maxX) > 1e19 || Math.Abs(maxY) > 1e19 ? null : new
            {
                min_x = minX,
                min_y = minY,
                max_x = maxX,
                max_y = maxY
            };
            return new
            {
                created_count = context.Created,
                created_by_family = context.Counts,
                skipped = context.Skipped,
                source_layers = Enumerable.Range(0, importer.GetLayerCount()).Select(importer.GetLayerName).ToArray(),
                source_bounds = sourceBounds,
                units,
                origin,
                millimeters_per_unit = factor,
                parser = "Altium.Dxf.CadFactory/IAcadImporter",
                authority = "installed AD26 Altium.Dxf parser plus typed IPCB object factories"
            };
        }
        finally { try { importer.DisposeTeigha(); } catch { } if (importer is IDisposable disposable) disposable.Dispose(); }
    }

    /// <summary>Layer names and model-space entity count of a DXF/DWG file read by the installed Altium.Dxf parser
    /// (export readback; nothing is imported).</summary>
    internal static (string[] Layers, int ModelSpaceEntities) ReadContent(string path)
    {
        var importer = new Altium.Dxf.CadFactory().CreateImporter();
        try
        {
            importer.Open(path);
            importer.SetActiveSpace(0);
            var layers = Enumerable.Range(0, importer.GetLayerCount()).Select(importer.GetLayerName).Where(name => !string.IsNullOrEmpty(name)).ToArray();
            int entities;
            try { entities = ModelBlock(importer).GetItemsCount(); }
            catch (ApiException error) when (error.Code == "DXF_MODEL_SPACE_MISSING") { entities = 0; }
            return (layers, entities);
        }
        finally { try { importer.DisposeTeigha(); } catch { } if (importer is IDisposable disposable) disposable.Dispose(); }
    }

    private static Dxf.IAcadBlock ModelBlock(Dxf.IAcadImporter importer)
    {
        foreach (var name in new[] { "*Model_Space", "*MODEL_SPACE", "Model_Space", "MODEL_SPACE" })
        {
            var value = importer.GetBlockByName(name);
            if (value is not null)
                return value;
        }
        Dxf.IAcadBlock? best = null;
        for (var index = 0; index < importer.GetBlockCount(); index++)
        {
            var value = importer.GetBlock(index);
            if (value is not null && (best is null || value.GetItemsCount() > best.GetItemsCount()))
                best = value;
        }
        return best ?? throw new ApiException(422, "DXF_MODEL_SPACE_MISSING", "DXF has no readable model-space block.");
    }

    private static void ImportBlock(Context context, Dxf.IAcadBlock block, Transform transform)
    {
        var name = block.GetName() ?? "";
        if (!context.BlockStack.Add(name))
            throw new ApiException(422, "DXF_BLOCK_RECURSION", name);
        try
        {
            if (context.Created + block.GetItemsCount() > 100_000)
                throw new ApiException(413, "DXF_ENTITY_LIMIT", "DXF import exceeds the 100000 primitive safety limit.");
            for (var index = 0; index < block.GetItemsCount(); index++)
            {
                var entity = block.GetItem(index);
                if (entity is not null)
                    ImportEntity(context, entity, transform);
            }
        }
        finally { context.BlockStack.Remove(name); }
    }

    private static void ImportEntity(Context c, Dxf.IAcadEntity entity, Transform t)
    {
        var layer = TargetLayer(c, entity);
        if (layer is null)
            return;
        var before = c.Created;
        switch (entity)
        {
            case Dxf.IAcadLine line:
                AddTrack(c, t.Point(line.GetStartPointX(), line.GetStartPointY()), t.Point(line.GetEndPointX(), line.GetEndPointY()), c.DefaultWidthNm, layer);
                break;
            case Dxf.IAcadArc arc:
                AddArc(c, (arc.GetCenterX(), arc.GetCenterY()), arc.GetRadius(), arc.GetStartAngle(), arc.GetEndAngle(), c.DefaultWidthNm, layer, t);
                break;
            case Dxf.IAcadCircle circle:
                AddArc(c, (circle.GetCenterX(), circle.GetCenterY()), circle.GetRadius(), 0, Math.PI * 2, c.DefaultWidthNm, layer, t);
                break;
            case Dxf.IAcadPoint point:
                var p = t.Point(point.GetX(), point.GetY());
                AddTrack(c, p, p, c.PointDiameterNm, layer);
                break;
            case Dxf.IAcadLWPolyline poly:
                Polyline(c, layer, t, poly.GetCoordCount(), poly.GetClosed(), poly.GetCoordX, poly.GetCoordY, poly.GetBulge, i => Math.Max(poly.GetStartWidth(i), poly.GetEndWidth(i)));
                break;
            case Dxf.IAcadPolyline poly:
                Polyline(c, layer, t, poly.GetCoordCount(), poly.GetClosed(), poly.GetCoordX, poly.GetCoordY, poly.GetBulge, i => Math.Max(poly.GetConstantWidth(), poly.GetStartWidth(i)));
                break;
            case Dxf.IAcadMLine multi:
                Polyline(c, layer, t, multi.GetCoordCount(), false, multi.GetCoordX, multi.GetCoordY, _ => 0, _ => 0);
                break;
            case Dxf.IAcadText text:
                AddText(c, t.Point(text.GetInsertionPointX(), text.GetInsertionPointY()), text.GetText(), text.GetHeight(), text.GetRotation(), layer, t);
                break;
            case Dxf.IAcadMText text:
                AddText(c, t.Point(text.GetInsertionPointX(), text.GetInsertionPointY()), text.GetText(), text.GetHeight(), text.GetRotation(), layer, t);
                break;
            case Dxf.IAcadEllipse ellipse:
                Ellipse(c, ellipse, t, layer);
                break;
            case Dxf.IAcadSpline spline:
                Spline(c, spline, t, layer);
                break;
            case Dxf.IAcadTrace trace:
                Polygon(c, layer, Enumerable.Range(0, trace.GetCoordCount()).Select(i => t.Point(trace.GetCoordX((short)i), trace.GetCoordY((short)i))).ToArray());
                break;
            case Dxf.IAcadSolid solid:
                Polygon(c, layer, Enumerable.Range(0, solid.GetCoordCount()).Select(i => t.Point(solid.GetCoordX((short)i), solid.GetCoordY((short)i))).ToArray());
                break;
            case Dxf.IAcadHatch hatch:
                Hatch(c, hatch, t, layer);
                break;
            case Dxf.IAcadRegion region:
                var exploded = region.Explode();
                for (var i = 0; i < exploded.GetCount(); i++)
                {
                    var child = exploded.Get(i);
                    if (child is not null)
                        ImportEntity(c, child, t);
                }
                break;
            case Dxf.IAcadBlockReference reference:
                var block = c.Importer.GetBlockByName(reference.GetName());
                if (block is null)
                    Unsupported(c, entity, "referenced block not found");
                else
                {
                    var cos = Math.Cos(reference.GetRotation());
                    var sin = Math.Sin(reference.GetRotation());
                    ImportBlock(c, block, t.Then(new(reference.GetXScaleFactor() * cos, reference.GetXScaleFactor() * sin, -reference.GetYScaleFactor() * sin, reference.GetYScaleFactor() * cos, reference.GetInsertionPointX(), reference.GetInsertionPointY())));
                }
                break;
            case Dxf.IAcadDimension dimension:
                var dimensionBlock = c.Importer.GetBlockByName(dimension.GetBlockName());
                if (dimensionBlock is null)
                    Unsupported(c, entity, "dimension block not found");
                else
                    ImportBlock(c, dimensionBlock, t.Then(new(1, 0, 0, 1, dimension.GetInsertClonePointX1(), dimension.GetInsertClonePointY1())));
                break;
            default:
                Unsupported(c, entity, "entity type is not mapped to a PCB primitive");
                break;
        }
        if (c.Created > before)
            c.Counts[entity.GetEntityName() ?? entity.GetType().Name] = c.Counts.GetValueOrDefault(entity.GetEntityName() ?? entity.GetType().Name) + (c.Created - before);
    }

    private static void Polyline(Context c, string layer, Transform t, int count, bool closed, Func<int, double> x, Func<int, double> y, Func<int, double> bulge, Func<int, double> width)
    {
        if (count < 2)
            return;
        var segments = closed ? count : count - 1;
        for (var i = 0; i < segments; i++)
        {
            var j = (i + 1) % count;
            var sourceA = (X: x(i), Y: y(i));
            var sourceB = (X: x(j), Y: y(j));
            var a = t.Point(sourceA.X, sourceA.Y);
            var b = t.Point(sourceB.X, sourceB.Y);
            var sourceWidth = width(i);
            var w = sourceWidth > 0 ? LengthNm(c, sourceWidth * AverageScale(t)) : c.DefaultWidthNm;
            var value = bulge(i);
            if (Math.Abs(value) < 1e-12)
                AddTrack(c, a, b, w, layer);
            else if (IsPositiveSimilarity(t))
                Bulge(c, a, b, value, w, layer);
            else
                BulgeAffine(c, sourceA, sourceB, value, w, layer, t);
        }
    }

    private static void Bulge(Context c, (double X, double Y) a, (double X, double Y) b, double bulge, long width, string layer)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var chord = Math.Sqrt(dx * dx + dy * dy);
        if (chord <= 0)
            return;
        var theta = 4 * Math.Atan(bulge);
        var radius = Math.Abs(chord / (2 * Math.Sin(theta / 2)));
        var midX = (a.X + b.X) / 2;
        var midY = (a.Y + b.Y) / 2;
        var distance = chord / (2 * Math.Tan(theta / 2));
        var center = (X: midX - dy / chord * distance, Y: midY + dx / chord * distance);
        var start = Math.Atan2(a.Y - center.Y, a.X - center.X);
        AddArcRaw(c, center, radius, start, start + theta, width, layer);
    }

    private static void BulgeAffine(Context c, (double X, double Y) a, (double X, double Y) b, double bulge, long width, string layer, Transform transform)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var chord = Math.Sqrt(dx * dx + dy * dy);
        if (chord <= 0)
            return;
        var theta = 4 * Math.Atan(bulge);
        var radius = Math.Abs(chord / (2 * Math.Sin(theta / 2)));
        var midX = (a.X + b.X) / 2;
        var midY = (a.Y + b.Y) / 2;
        var distance = chord / (2 * Math.Tan(theta / 2));
        var center = (X: midX - dy / chord * distance, Y: midY + dx / chord * distance);
        var start = Math.Atan2(a.Y - center.Y, a.X - center.X);
        TessellateArc(c, center, radius, start, start + theta, width, layer, transform);
    }
    private static void AddArc(Context c, (double X, double Y) sourceCenter, double radius, double start, double end, long width, string layer, Transform t)
    {
        if (IsPositiveSimilarity(t))
        {
            var rotation = Math.Atan2(t.B, t.A);
            AddArcRaw(c, t.Point(sourceCenter.X, sourceCenter.Y), radius * AverageScale(t), start + rotation, end + rotation, width, layer);
            return;
        }
        TessellateArc(c, sourceCenter, radius, start, end, width, layer, t);
    }
    private static void TessellateArc(Context c, (double X, double Y) center, double radius, double start, double end, long width, string layer, Transform transform)
    {
        var sweep = end - start;
        if (Math.Abs(sweep) < 1e-12)
            sweep = Math.PI * 2;
        var transformedRadius = radius * Math.Max(Math.Sqrt(transform.A * transform.A + transform.B * transform.B), Math.Sqrt(transform.C * transform.C + transform.D * transform.D));
        var segments = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep) * transformedRadius * c.MmPerUnit * 1_000_000 / c.CurveToleranceNm), 8, 4096);
        var previous = transform.Point(center.X + radius * Math.Cos(start), center.Y + radius * Math.Sin(start));
        for (var i = 1; i <= segments; i++)
        {
            var angle = start + sweep * i / segments;
            var current = transform.Point(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
            AddTrack(c, previous, current, width, layer);
            previous = current;
        }
    }
    private static void AddArcRaw(Context c, (double X, double Y) center, double radius, double start, double end, long width, string layer)
    {
        var props = new
        {
            center_nm = new[] { XNm(c, center.X), YNm(c, center.Y) },
            radius_nm = LengthNm(c, radius),
            line_width_nm = width,
            start_angle_udeg = (long)Math.Round(start * 180 / Math.PI * 1_000_000),
            end_angle_udeg = (long)Math.Round(end * 180 / Math.PI * 1_000_000),
            layer
        };
        Add(c, "arc", props);
    }
    private static void AddTrack(Context c, (double X, double Y) a, (double X, double Y) b, long width, string layer) => Add(c, "track", new { start_nm = new[] { XNm(c, a.X), YNm(c, a.Y) }, end_nm = new[] { XNm(c, b.X), YNm(c, b.Y) }, width_nm = width, layer });
    private static void AddText(Context c, (double X, double Y) at, string text, double height, double rotation, string layer, Transform t) => Add(c, "text", new { at_nm = new[] { XNm(c, at.X), YNm(c, at.Y) }, text = text ?? "", text_height_nm = Math.Max(LengthNm(c, height), 100_000), stroke_width_nm = Math.Max(c.DefaultWidthNm / 2, 25_000), rotation_udeg = (long)Math.Round((rotation + Math.Atan2(t.B, t.A)) * 180 / Math.PI * 1_000_000), layer });
    private static void Polygon(Context c, string layer, (double X, double Y)[] points)
    {
        if (points.Length < 3)
            return;
        Add(c, "region", new
        {
            points_nm = points.Select(p => new[] { XNm(c, p.X), YNm(c, p.Y) }).ToArray(),
            holes_nm = Array.Empty<long[][]>(),
            name = "DXF",
            region_kind = 0,
            layer
        });
    }
    private static void Hatch(Context c, Dxf.IAcadHatch hatch, Transform t, string layer)
    {
        var loops = new List<long[][]>();
        for (var i = 0; i < hatch.GetNumberOfLoops(); i++)
        {
            var loop = hatch.GetLoop(i);
            loops.Add(Enumerable.Range(0, loop.GetCount()).Select(j => { var p = t.Point(loop.GetX(j), loop.GetY(j)); return new[] { XNm(c, p.X), YNm(c, p.Y) }; }).ToArray());
        }
        if (loops.Count > 0)
            Add(c, "region", new
            {
                points_nm = loops[0],
                holes_nm = loops.Skip(1).ToArray(),
                name = "DXF-HATCH",
                region_kind = 0,
                layer
            });
    }
    private static void Ellipse(Context c, Dxf.IAcadEllipse e, Transform t, string layer)
    {
        var start = e.GetStartParameter();
        var end = e.GetEndParameter();
        if (end <= start)
            end += Math.PI * 2;
        var segments = Math.Clamp((int)Math.Ceiling((end - start) * Math.Max(e.GetMajorRadius(), e.GetMinorRadius()) * c.MmPerUnit * 1_000_000 / c.CurveToleranceNm), 12, 2048);
        var points = Enumerable.Range(0, segments + 1).Select(i => { var angle = start + (end - start) * i / segments; return t.Point(e.GetCenterX() + e.GetMajorAxisX() * Math.Cos(angle) + e.GetMinorAxisX() * Math.Sin(angle), e.GetCenterY() + e.GetMajorAxisY() * Math.Cos(angle) + e.GetMinorAxisY() * Math.Sin(angle)); }).ToArray();
        for (var i = 0; i < points.Length - 1; i++)
            AddTrack(c, points[i], points[i + 1], c.DefaultWidthNm, layer);
    }
    private static void Spline(Context c, Dxf.IAcadSpline s, Transform t, string layer)
    {
        var controlCount = s.GetNumberOfControlPoints();
        var knotCount = s.GetKnotsCount();
        var degree = knotCount - controlCount - 1;
        if (controlCount < 2 || degree < 1 || degree >= controlCount || knotCount < controlCount + 2)
        {
            Unsupported(c, s, "invalid NURBS control-point/knot vector");
            return;
        }
        var controls = Enumerable.Range(0, controlCount).Select(i => (X: s.GetControlPointX(i), Y: s.GetControlPointY(i), W: s.GetIsRational() ? s.GetWeight(i) : 1.0)).ToArray();
        var knots = Enumerable.Range(0, knotCount).Select(s.GetKnot).ToArray();
        var start = knots[degree];
        var end = knots[controlCount];
        if (!double.IsFinite(start) || !double.IsFinite(end) || end <= start || controls.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.W) || p.W <= 0))
        {
            Unsupported(c, s, "invalid NURBS data");
            return;
        }
        var polygonLength = 0.0;
        for (var i = 1; i < controls.Length; i++)
        {
            var dx = controls[i].X - controls[i - 1].X;
            var dy = controls[i].Y - controls[i - 1].Y;
            polygonLength += Math.Sqrt(dx * dx + dy * dy);
        }
        var segments = Math.Clamp((int)Math.Ceiling(polygonLength * c.MmPerUnit * 1_000_000 / c.CurveToleranceNm), Math.Max(16, controlCount * 4), 4096);
        var previous = t.Point(NurbsPoint(controls, knots, degree, start).X, NurbsPoint(controls, knots, degree, start).Y);
        for (var i = 1; i <= segments; i++)
        {
            var parameter = i == segments ? end : start + (end - start) * i / segments;
            var value = NurbsPoint(controls, knots, degree, parameter);
            var current = t.Point(value.X, value.Y);
            AddTrack(c, previous, current, c.DefaultWidthNm, layer);
            previous = current;
        }
    }

    private static (double X, double Y) NurbsPoint((double X, double Y, double W)[] controls, double[] knots, int degree, double parameter)
    {
        var count = controls.Length;
        var span = parameter >= knots[count] ? count - 1 : degree;
        if (parameter < knots[count])
            for (var index = degree; index < count; index++)
                if (parameter >= knots[index] && parameter < knots[index + 1])
                {
                    span = index;
                    break;
                }
        var x = new double[degree + 1];
        var y = new double[degree + 1];
        var w = new double[degree + 1];
        for (var j = 0; j <= degree; j++)
        {
            var point = controls[span - degree + j];
            x[j] = point.X * point.W;
            y[j] = point.Y * point.W;
            w[j] = point.W;
        }
        for (var level = 1; level <= degree; level++)
            for (var j = degree; j >= level; j--)
            {
                var index = span - degree + j;
                var denominator = knots[index + degree - level + 1] - knots[index];
                var alpha = Math.Abs(denominator) < 1e-15 ? 0 : (parameter - knots[index]) / denominator;
                x[j] = (1 - alpha) * x[j - 1] + alpha * x[j];
                y[j] = (1 - alpha) * y[j - 1] + alpha * y[j];
                w[j] = (1 - alpha) * w[j - 1] + alpha * w[j];
            }
        if (Math.Abs(w[degree]) < 1e-15)
            throw new ApiException(422, "DXF_SPLINE_WEIGHT_INVALID", "NURBS evaluation produced a zero homogeneous weight.");
        return (x[degree] / w[degree], y[degree] / w[degree]);
    }

    private static void Add(Context c, string family, object properties)
    {
        var json = JsonSerializer.SerializeToElement(properties, JsonOptions.Default);
        var primitive = RoomActions.CreateGeometry(c.Server, c.Board, family, "dxf:" + Guid.NewGuid().ToString("N"), json, new(StringComparer.OrdinalIgnoreCase));
        c.Board.AddPCBObject(primitive);
        c.Created++;
    }
    private static double AverageScale(Transform value) => (Math.Sqrt(value.A * value.A + value.B * value.B) + Math.Sqrt(value.C * value.C + value.D * value.D)) / 2;
    private static bool IsPositiveSimilarity(Transform value)
    {
        var x = Math.Sqrt(value.A * value.A + value.B * value.B);
        var y = Math.Sqrt(value.C * value.C + value.D * value.D);
        var dot = value.A * value.C + value.B * value.D;
        return value.A * value.D - value.B * value.C > 0 && Math.Abs(x - y) <= Math.Max(x, y) * 1e-10 && Math.Abs(dot) <= Math.Max(1, x * y) * 1e-10;
    }
    private static string? TargetLayer(Context c, Dxf.IAcadEntity entity)
    {
        var source = entity.GetLayer() ?? "0";
        if (c.LayerMap.TryGetValue(source, out var target))
        {
            if (target.Equals("Not Imported", StringComparison.OrdinalIgnoreCase))
                return null;
            return target;
        }
        if (c.UnmappedPolicy == "skip")
        {
            c.Skipped.Add(new
            {
                entity = entity.GetEntityName(),
                layer = source,
                reason = "unmapped layer"
            });
            return null;
        }
        throw new ApiException(409, "DXF_LAYER_UNMAPPED", source, new
        {
            entity = entity.GetEntityName(),
            known = c.LayerMap.Keys
        });
    }
    private static void Unsupported(Context c, Dxf.IAcadEntity entity, string reason)
    {
        if (c.UnsupportedPolicy == "skip")
        {
            c.Skipped.Add(new
            {
                entity = entity.GetEntityName(),
                layer = entity.GetLayer(),
                reason
            });
            return;
        }
        throw new ApiException(422, "DXF_ENTITY_UNSUPPORTED", entity.GetEntityName() ?? entity.GetType().Name, new
        {
            layer = entity.GetLayer(),
            reason
        });
    }
    private static Dictionary<string, string> LayerMap(JsonElement p)
    {
        if (!p.TryGetProperty("layer_map", out var value) || value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "DXF_LAYER_MAP_REQUIRED", "layer_map must explicitly map every imported DXF layer or use Not Imported.");
        return value.EnumerateObject().ToDictionary(v => v.Name, v => v.Value.GetString() ?? "", StringComparer.OrdinalIgnoreCase);
    }
    private static (long X, long Y) Offset(JsonElement p)
    {
        if (!p.TryGetProperty("offset_nm", out var value))
            return (0, 0);
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2 || !value[0].TryGetInt64(out var x) || !value[1].TryGetInt64(out var y))
            throw new ApiException(400, "DXF_OFFSET_INVALID", "offset_nm must be [x,y].");
        return (x, y);
    }
    private static string Policy(JsonElement p, string name, string fallback)
    {
        var value = JsonFields.String(p, name) ?? fallback;
        if (value is not ("error" or "skip"))
            throw new ApiException(400, "DXF_POLICY_INVALID", name);
        return value;
    }
    private static long Positive(JsonElement p, string name, long fallback)
    {
        if (!p.TryGetProperty(name, out var value))
            return fallback;
        if (!value.TryGetInt64(out var result) || result <= 0)
            throw new ApiException(400, "DXF_DIMENSION_INVALID", name);
        return result;
    }
    private static long XNm(Context c, double value) => checked((long)Math.Round(value * c.MmPerUnit * 1_000_000) + c.OffsetXNm); private static long YNm(Context c, double value) => checked((long)Math.Round(value * c.MmPerUnit * 1_000_000) + c.OffsetYNm); private static long LengthNm(Context c, double value) => Math.Max(1, checked((long)Math.Round(Math.Abs(value) * c.MmPerUnit * 1_000_000)));
}
