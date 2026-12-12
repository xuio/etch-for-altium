using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// <c>pcb.routing.quality</c>: a read-only report of the routed copper as raw metrics per net, per net class and for the
/// selected region (no single score). Per net: track/arc/via counts, layers, routed length against the Manhattan length
/// of the pads' minimum spanning tree, corners (all, 90-degree, acute), dangling track ends (stubs), width changes at
/// joins (neck-downs) and widths outside the dominant width rule, unrouted connections. Per differential pair: length
/// of each side, skew, coupled length and edge-to-edge gaps of parallel segments. Pour copper and internal planes are
/// not counted. The rule values used are returned with the report.
/// </summary>
internal static partial class PcbRoutingPathActions
{
    internal const string QualitySchema = "org.etch.pcb-routing-quality";
    const double JoinToleranceNm = 2000;

    /// <summary>A track or arc of a net (board nm). D1/D2 point from each end into the segment; arcs keep centre,
    /// radius and angles (degrees, counter-clockwise).</summary>
    internal sealed record Seg(string Net, string Layer, string Kind, double X1, double Y1, double X2, double Y2, double D1x, double D1y, double D2x, double D2y,
        double Width, double Length, double Cx = 0, double Cy = 0, double Radius = 0, double A0 = 0, double A1 = 0);
    internal sealed record Spot(double X, double Y, double Radius, string? Layer);

    internal sealed record NetQuality(int Tracks, int Arcs, int Vias, string[] Layers, double Length, double? Manhattan, int Corners, int Corners90, int Acute,
        int Stubs, int Neckdowns, double? WidthMin, double? WidthMax);

    internal sealed record PairQuality(double LengthP, double LengthN, double Coupled, double? GapMin, double? GapMax);

    internal static Seg Track(string net, string layer, double x1, double y1, double x2, double y2, double width)
    {
        var length = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
        var (ux, uy) = length > 0 ? ((x2 - x1) / length, (y2 - y1) / length) : (0.0, 0.0);
        return new(net, layer, "track", x1, y1, x2, y2, ux, uy, -ux, -uy, width, length);
    }

    internal static Seg Arc(string net, string layer, double cx, double cy, double radius, double a0, double a1, double width)
    {
        var sweep = ((a1 - a0) % 360 + 360) % 360;
        if (sweep == 0)
            sweep = 360;
        double r0 = a0 * Math.PI / 180, r1 = a1 * Math.PI / 180;
        return new(net, layer, "arc", cx + radius * Math.Cos(r0), cy + radius * Math.Sin(r0), cx + radius * Math.Cos(r1), cy + radius * Math.Sin(r1),
            -Math.Sin(r0), Math.Cos(r0), Math.Sin(r1), -Math.Cos(r1), width, radius * sweep * Math.PI / 180, cx, cy, radius, a0, a0 + sweep);
    }

    static double Dist(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

    /// <summary>Distance from a point to the segment's centre line.</summary>
    internal static double DistanceTo(Seg s, double x, double y)
    {
        if (s.Kind == "arc")
        {
            var angle = Math.Atan2(y - s.Cy, x - s.Cx) * 180 / Math.PI;
            var rel = ((angle - s.A0) % 360 + 360) % 360;
            return rel <= s.A1 - s.A0 + 1e-9 ? Math.Abs(Dist(x, y, s.Cx, s.Cy) - s.Radius) : Math.Min(Dist(x, y, s.X1, s.Y1), Dist(x, y, s.X2, s.Y2));
        }
        if (s.Length == 0)
            return Dist(x, y, s.X1, s.Y1);
        var t = Math.Clamp(((x - s.X1) * s.D1x + (y - s.Y1) * s.D1y) / s.Length, 0, 1);
        return Dist(x, y, s.X1 + t * (s.X2 - s.X1), s.Y1 + t * (s.Y2 - s.Y1));
    }

    /// <summary>Manhattan length of the minimum spanning tree over the pad centres (Prim, L1 metric).</summary>
    internal static double? ManhattanTree(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 2)
            return null;
        var best = Enumerable.Repeat(double.MaxValue, points.Count).ToArray();
        var used = new bool[points.Count];
        best[0] = 0;
        double total = 0;
        for (var k = 0; k < points.Count; k++)
        {
            var i = -1;
            for (var j = 0; j < points.Count; j++)
                if (!used[j] && (i < 0 || best[j] < best[i]))
                    i = j;
            used[i] = true;
            total += best[i];
            for (var j = 0; j < points.Count; j++)
                if (!used[j])
                    best[j] = Math.Min(best[j], Math.Abs(points[i].X - points[j].X) + Math.Abs(points[i].Y - points[j].Y));
        }
        return total;
    }

    /// <summary>Metrics of one net's routed copper. A segment end that meets nothing (no other end, segment body, via or
    /// pad on its layer) is a stub end; two ends that meet form a join: a corner when the direction turns, acute when the
    /// inside angle is below 90 degrees, a neck-down when the widths differ.</summary>
    internal static NetQuality Measure(IReadOnlyList<Seg> all, IReadOnlyList<Spot> vias, IReadOnlyList<Spot> pads, double? manhattan)
    {
        // A zero-length track has no direction: it would read as a corner against both neighbours. Counted, not joined.
        var segs = all.Where(s => s.Length > 0).ToList();
        int corners = 0, corners90 = 0, acute = 0, stubs = 0, neckdowns = 0;
        for (var i = 0; i < segs.Count; i++)
            for (var end = 0; end < 2; end++)
            {
                var a = segs[i];
                var (x, y, dx, dy) = end == 0 ? (a.X1, a.Y1, a.D1x, a.D1y) : (a.X2, a.Y2, a.D2x, a.D2y);
                var met = false;
                for (var j = 0; j < segs.Count; j++)
                {
                    if (j == i || !string.Equals(segs[j].Layer, a.Layer, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var b = segs[j];
                    var other = Dist(x, y, b.X1, b.Y1) <= JoinToleranceNm ? 0 : Dist(x, y, b.X2, b.Y2) <= JoinToleranceNm ? 1 : -1;
                    if (other < 0)
                    {
                        met |= DistanceTo(b, x, y) <= (a.Width + b.Width) / 2 + JoinToleranceNm;   // copper overlap
                        continue;
                    }
                    met = true;
                    if (j < i)
                        continue;   // each join once
                    var (ex, ey) = other == 0 ? (b.D1x, b.D1y) : (b.D2x, b.D2y);
                    var inside = Math.Acos(Math.Clamp(dx * ex + dy * ey, -1, 1)) * 180 / Math.PI;
                    if (180 - inside > 0.5)
                    {
                        corners++;
                        if (Math.Abs(inside - 90) <= 0.5)
                            corners90++;
                        else if (inside < 89.5)
                            acute++;
                    }
                    if (Math.Abs(a.Width - b.Width) > 1)
                        neckdowns++;
                }
                met |= vias.Any(v => Dist(x, y, v.X, v.Y) <= v.Radius + a.Width / 2 + JoinToleranceNm)
                    || pads.Any(p => (p.Layer is null || string.Equals(p.Layer, a.Layer, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Layer, "Multi-Layer", StringComparison.OrdinalIgnoreCase))
                        && Dist(x, y, p.X, p.Y) <= p.Radius + a.Width / 2 + JoinToleranceNm);
                if (!met)
                    stubs++;
            }
        return new(all.Count(s => s.Kind == "track"), all.Count(s => s.Kind == "arc"), vias.Count, segs.Select(s => s.Layer).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(l => l, StringComparer.Ordinal).ToArray(),
            segs.Sum(s => s.Length), manhattan, corners, corners90, acute, stubs, neckdowns, segs.Count == 0 ? null : segs.Min(s => s.Width), segs.Count == 0 ? null : segs.Max(s => s.Width));
    }

    /// <summary>Pair coupling: every track of the positive net is matched to the nearest parallel track of the negative
    /// net on the same layer that overlaps it along its direction (edge gap up to 1 mm); concentric arcs couple over
    /// the shorter arc. Gaps are edge to edge.</summary>
    internal static PairQuality Couple(IReadOnlyList<Seg> p, IReadOnlyList<Seg> n)
    {
        double coupled = 0;
        var gaps = new List<double>();
        foreach (var a in p)
        {
            double bestGap = double.MaxValue, bestOverlap = 0;
            foreach (var b in n.Where(b => string.Equals(b.Layer, a.Layer, StringComparison.OrdinalIgnoreCase) && b.Kind == a.Kind))
            {
                double gap, overlap;
                if (a.Kind == "arc")
                {
                    if (Dist(a.Cx, a.Cy, b.Cx, b.Cy) > JoinToleranceNm)
                        continue;
                    gap = Math.Abs(a.Radius - b.Radius) - (a.Width + b.Width) / 2;
                    overlap = Math.Min(a.Length, b.Length);
                }
                else
                {
                    if (a.Length == 0 || b.Length == 0 || Math.Abs(a.D1x * b.D1y - a.D1y * b.D1x) > Math.Sin(Math.PI / 180))
                        continue;
                    double t1 = (b.X1 - a.X1) * a.D1x + (b.Y1 - a.Y1) * a.D1y, t2 = (b.X2 - a.X1) * a.D1x + (b.Y2 - a.Y1) * a.D1y;
                    overlap = Math.Min(a.Length, Math.Max(t1, t2)) - Math.Max(0, Math.Min(t1, t2));
                    if (overlap <= 0)
                        continue;
                    var normal = Math.Abs((b.X1 - a.X1) * -a.D1y + (b.Y1 - a.Y1) * a.D1x);
                    gap = normal - (a.Width + b.Width) / 2;
                }
                if (gap <= 1_000_000 && gap < bestGap)
                    (bestGap, bestOverlap) = (gap, overlap);
            }
            if (bestGap < double.MaxValue)
            {
                coupled += bestOverlap;
                gaps.Add(bestGap);
            }
        }
        return new(p.Sum(s => s.Length), n.Sum(s => s.Length), coupled, gaps.Count == 0 ? null : gaps.Min(), gaps.Count == 0 ? null : gaps.Max());
    }

    internal static object Quality(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.quality params", "path", "nets", "net_class", "area_mm", "pairs", "include_rules", "max_rows");
        var (path, document, guard, server, board) = OpenReadOnly(client, parameters, "pcb.routing.quality");
        var maxRows = JsonFields.Int(parameters, "max_rows", 400);
        var origin = RoomActions.BoardOriginNm(board);
        var nets = PcbTopologyActions.Nets(board);
        var connectivity = ConnectivityActions.RefreshConnectivity(document, board, nets.Values.ToArray(), path);
        guard.Note("connectivity_refresh", ConnectivityActions.RefreshEvidence(guard.InitiallyModified, connectivity));
        var objects = PcbTopologyActions.Objects(board);
        double[]? area = null;
        if (parameters.TryGetProperty("area_mm", out var areaValue))
        {
            area = areaValue.EnumerateArray().Select(v => v.GetDouble()).ToArray();
            if (area.Length != 4 || area[0] >= area[2] || area[1] >= area[3])
                throw new ApiException(400, "AREA_INVALID", "area_mm is [left, bottom, right, top] in board millimetres.");
        }
        bool InArea(double x, double y) => area is null || Inside(area, (long)x, (long)y);

        // Net classes (built-in "All Nets" excluded): membership for the selection and the per-class rows.
        var classes = new SortedDictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in objects.Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>())
        {
            if (AltiumEnum.NameOf(PCB.IPCB_ObjectClassHelper.GetState_MemberKind(c)) != "eClassMemberKind_Net" || c.GetState_Name() is not { } name || name.StartsWith("All ", StringComparison.OrdinalIgnoreCase))
                continue;
            var count = ((PCB.IPCB_ObjectClass2)c).GetState_MembersCount();
            classes[name] = Enumerable.Range(0, count).Select(c.GetState_MemberName).Where(nets.ContainsKey).Select(m => nets[m].GetState_Name()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        // Copper per net (board frame nm), pour and plane copper excluded.
        var segs = new Dictionary<string, List<Seg>>(StringComparer.OrdinalIgnoreCase);
        var vias = new Dictionary<string, List<Spot>>(StringComparer.OrdinalIgnoreCase);
        var padSpots = new Dictionary<string, List<Spot>>(StringComparer.OrdinalIgnoreCase);
        var unrouted = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in objects)
        {
            var net = RoomActions.NetName(p);
            if (net is null)
                continue;
            switch (AltiumEnum.NameOf((PCB.TObjectId)p.Internal_GetState_ObjectID()))
            {
                case "eTrackObject" when !p.GetState_InPolygon() && RoomActions.LayerKind(p) == "copper" && !OnPlane(p):
                {
                    var t = (PCB.IPCB_Track)p;
                    var s = Track(net, RoomActions.LayerName(board, p) ?? "", Nm(t.GetState_X1()) - origin[0], Nm(t.GetState_Y1()) - origin[1], Nm(t.GetState_X2()) - origin[0], Nm(t.GetState_Y2()) - origin[1], Nm(t.GetState_Width()));
                    if (InArea((s.X1 + s.X2) / 2, (s.Y1 + s.Y2) / 2))
                        (segs.TryGetValue(net, out var list) ? list : segs[net] = []).Add(s);
                    break;
                }
                case "eArcObject" when !p.GetState_InPolygon() && RoomActions.LayerKind(p) == "copper" && !OnPlane(p):
                {
                    var a = (PCB.IPCB_Arc)p;
                    var s = Arc(net, RoomActions.LayerName(board, p) ?? "", Nm(a.GetState_CenterX()) - origin[0], Nm(a.GetState_CenterY()) - origin[1], Nm(a.GetState_Radius()), a.GetState_StartAngle(), a.GetState_EndAngle(), Nm(a.GetState_LineWidth()));
                    if (InArea((s.X1 + s.X2) / 2, (s.Y1 + s.Y2) / 2))
                        (segs.TryGetValue(net, out var list) ? list : segs[net] = []).Add(s);
                    break;
                }
                case "eViaObject":
                {
                    var v = (PCB.IPCB_Via)p;
                    double x = Nm(v.GetState_XLocation()) - origin[0], y = Nm(v.GetState_YLocation()) - origin[1];
                    if (InArea(x, y))
                        (vias.TryGetValue(net, out var list) ? list : vias[net] = []).Add(new(x, y, Nm(v.GetState_Size()) / 2.0, null));
                    break;
                }
                case "ePadObject":
                {
                    var pad = (PCB.IPCB_Pad)p;
                    double x = Nm(pad.GetState_XLocation()) - origin[0], y = Nm(pad.GetState_YLocation()) - origin[1];
                    (padSpots.TryGetValue(net, out var list) ? list : padSpots[net] = []).Add(new(x, y, Math.Max(Nm(pad.GetState_TopXSize()), Nm(pad.GetState_TopYSize())) / 2.0, RoomActions.ContextLayerName(board, p)));
                    break;
                }
                case "eConnectionObject":
                {
                    var c = (PCB.IPCB_Connection)p;
                    if (InArea(Nm(c.GetState_X1()) - origin[0], Nm(c.GetState_Y1()) - origin[1]) || InArea(Nm(c.GetState_X2()) - origin[0], Nm(c.GetState_Y2()) - origin[1]))
                        unrouted[net] = unrouted.GetValueOrDefault(net) + 1;
                    break;
                }
            }
        }

        // Selection: explicit nets, a class, else every net with routed copper, vias or unrouted connections (in the area).
        var selected = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (parameters.TryGetProperty("nets", out _))
            foreach (var net in JsonFields.Strings(parameters, "nets"))
                selected.Add(nets.ContainsKey(net) ? nets[net].GetState_Name() : throw new ApiException(404, "NET_NOT_FOUND", net));
        if (JsonFields.String(parameters, "net_class") is { } className)
            selected.UnionWith(classes.TryGetValue(className, out var members) ? members : throw new ApiException(404, "NET_CLASS_NOT_FOUND", className));
        if (selected.Count == 0)
            selected.UnionWith(segs.Keys.Concat(vias.Keys).Concat(unrouted.Keys));

        var signal = CopperLayers(board).Where(l => !l.Plane).ToArray();
        var includeRules = JsonFields.Bool(parameters, "include_rules", true);
        var rules = includeRules ? Rules(server, board, nets, selected, signal) : null;
        var widthRule = new Dictionary<(string, string), (double Min, double Max)>();
        foreach (var row in (rules?["width"]?["rows"] as JsonArray) ?? [])
            widthRule[(row![0]!.GetValue<string>().ToUpperInvariant(), row[1]!.GetValue<string>().ToUpperInvariant())] = (row[2]!.GetValue<double>() * Mm, row[4]!.GetValue<double>() * Mm);

        var perNet = new Dictionary<string, (NetQuality Q, int OutOfRule, int Unrouted)>(StringComparer.OrdinalIgnoreCase);
        foreach (var net in selected)
        {
            var own = segs.GetValueOrDefault(net) ?? [];
            var spots = padSpots.GetValueOrDefault(net) ?? [];
            // With area_mm the copper is clipped to the area but the pads are not: no Manhattan length or ratio then.
            var q = Measure(own, vias.GetValueOrDefault(net) ?? [], spots, area is null ? ManhattanTree(spots.Select(s => (s.X, s.Y)).ToArray()) : null);
            var outOfRule = own.Count(s => (widthRule.TryGetValue((net.ToUpperInvariant(), s.Layer.ToUpperInvariant()), out var w) || widthRule.TryGetValue((net.ToUpperInvariant(), "*"), out w))
                && (s.Width < w.Min - 100 || s.Width > w.Max + 100));   // the rule table is rounded to 0.1 um
            perNet[net] = (q, outOfRule, unrouted.GetValueOrDefault(net));
        }
        static double? Ratio(double length, double? manhattan) => manhattan is > 0 && length > 0 ? Math.Round(length / manhattan.Value, 3) : null;
        var classOf = selected.ToDictionary(n => n, n => classes.Where(c => c.Value.Contains(n)).Select(c => c.Key).FirstOrDefault(), StringComparer.OrdinalIgnoreCase);
        var netRows = perNet.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new object?[]
        {
            p.Key, classOf[p.Key], p.Value.Q.Tracks, p.Value.Q.Arcs, p.Value.Q.Vias, string.Join(";", p.Value.Q.Layers), R(p.Value.Q.Length), Routed(p.Key, p.Value.Q.Length) is { } routedNm ? R(routedNm) : null, p.Value.Q.Manhattan is { } m ? R(m) : null,
            Ratio(p.Value.Q.Length, p.Value.Q.Manhattan), p.Value.Q.Corners, p.Value.Q.Corners90, p.Value.Q.Acute, p.Value.Q.Stubs, p.Value.Q.Neckdowns,
            p.Value.Q.WidthMin is { } wmin ? R(wmin) : null, p.Value.Q.WidthMax is { } wmax ? R(wmax) : null, p.Value.OutOfRule, p.Value.Unrouted
        }).ToArray();
        object?[] Sum(string label, int netCount, IEnumerable<(NetQuality Q, int OutOfRule, int Unrouted)> rows)
        {
            var list = rows.ToArray();
            var length = list.Sum(r => r.Q.Length);
            var manhattan = list.Where(r => r.Q.Length > 0 && r.Q.Manhattan is not null).Sum(r => r.Q.Manhattan!.Value);
            return [label, netCount, list.Count(r => r.Q.Length > 0), R(length), R(manhattan), Ratio(list.Where(r => r.Q.Manhattan is not null).Sum(r => r.Q.Length), manhattan),
                list.Sum(r => r.Q.Vias), list.Sum(r => r.Q.Corners), list.Sum(r => r.Q.Acute), list.Sum(r => r.Q.Stubs), list.Sum(r => r.Q.Neckdowns), list.Sum(r => r.OutOfRule), list.Sum(r => r.Unrouted)];
        }
        var classRows = classes.Where(c => c.Value.Any(selected.Contains))
            .Select(c => Sum(c.Key, c.Value.Count(selected.Contains), perNet.Where(p => c.Value.Contains(p.Key)).Select(p => p.Value))).ToList();
        classRows.Add(Sum(area is null ? "(selection)" : "(area)", perNet.Count, perNet.Values));

        // Pairs: the board's differential pair objects whose nets are selected, plus pairs given explicitly.
        var pairs = new List<(string Name, string P, string N)>();
        foreach (var pair in objects.Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject")).Cast<PCB.IPCB_DifferentialPair>())
        {
            var raw = (RT_PCB.IPCB_DifferentialPair)(object)pair;
            var (pn, nn) = (raw.GetState_PositiveNet()?.GetState_Name(), raw.GetState_NegativeNet()?.GetState_Name());
            if (pn is not null && nn is not null && (selected.Contains(pn) || selected.Contains(nn)))
                pairs.Add((pair.GetState_Name() ?? pn + "/" + nn, pn, nn));
        }
        if (parameters.TryGetProperty("pairs", out var given) && given.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "PAIR_INVALID", "pairs: [[positive net, negative net], ...] of existing nets.");
        if (parameters.TryGetProperty("pairs", out given))
            foreach (var item in given.EnumerateArray())
            {
                var two = item.ValueKind == JsonValueKind.Array && item.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String)
                    ? item.EnumerateArray().Select(v => v.GetString()!).ToArray() : [];
                if (two.Length != 2 || !nets.ContainsKey(two[0]) || !nets.ContainsKey(two[1]))
                    throw new ApiException(400, "PAIR_INVALID", "pairs: [[positive net, negative net], ...] of existing nets.");
                if (!pairs.Any(p => string.Equals(p.P, two[0], StringComparison.OrdinalIgnoreCase)))
                    pairs.Add((two[0] + "/" + two[1], nets[two[0]].GetState_Name(), nets[two[1]].GetState_Name()));
            }
        double? Routed(string net, double trackNm)
        {
            if (!nets.TryGetValue(net, out var native) || native is null)
                return null;
            var routed = (double)NativeUnits.CoordToNanometers(native.GetState_RoutedLength());
            return routed > 0 || trackNm <= 0 ? routed : null;
        }
        var pairRows = pairs.Select(p =>
        {
            var q = Couple(segs.GetValueOrDefault(p.P) ?? [], segs.GetValueOrDefault(p.N) ?? []);
            // H207: skew from Altium's native routed length (IPCB_Net.GetState_RoutedLength, what the length rules and DRC
            // use); the track sum stays as track_length/track_skew. Null routed length: the net is unrouted or touches a pour (N4).
            var (rp, rn) = (Routed(p.P, q.LengthP), Routed(p.N, q.LengthN));
            return new object?[] { p.Name, p.P, p.N, rp is { } a ? R(a) : null, rn is { } b ? R(b) : null, rp is { } a2 && rn is { } b2 ? R(Math.Abs(a2 - b2)) : null,
                R(q.LengthP), R(q.LengthN), R(Math.Abs(q.LengthP - q.LengthN)), R(q.Coupled),
                q.LengthP > 0 ? Math.Round(q.Coupled / q.LengthP, 3) : null, q.GapMin is { } g0 ? R(g0) : null, q.GapMax is { } g1 ? R(g1) : null };
        }).ToArray();

        var result = new JsonObject
        {
            ["schema"] = QualitySchema,
            ["version"] = "1.0.0",
            ["path"] = path,
            ["sha256"] = guard.HashBefore,
            ["frame"] = "board",
            ["units"] = "mm",
            ["area_mm"] = area is null ? null : new JsonArray(area.Select(v => (JsonNode)v).ToArray()),
            ["nets"] = Table(["net", "class", "tracks", "arcs", "vias", "layers", "length", "routed_length", "manhattan", "ratio", "corners", "corners_90", "acute", "stubs", "neckdowns", "width_min", "width_max", "width_out_of_rule", "unrouted"], netRows.Take(maxRows), netRows.Length),
            ["classes"] = Table(["class", "nets", "routed_nets", "length", "manhattan", "ratio", "vias", "corners", "acute", "stubs", "neckdowns", "width_out_of_rule", "unrouted"], classRows),
            ["pairs"] = Table(["pair", "positive", "negative", "routed_length_p", "routed_length_n", "skew", "track_length_p", "track_length_n", "track_skew", "coupled", "coupled_fraction", "gap_min", "gap_max"], pairRows),
            ["skew_basis"] = "routed_length",
            ["not_computed"] = new JsonArray("return_path_plane_gap_crossings"),
            ["definitions"] = "length = tracks + arcs of the net (pours, planes excluded); manhattan = L1 minimum spanning tree over the net's pad centres; ratio = length / manhattan; corner = a join of two segment ends on one layer whose direction turns by more than 0.5 degrees (acute: inside angle below 89.5); stub = a track or arc end whose copper overlaps no other track, arc, via or pad of the net on its layer; neckdown = a join between different widths; width_out_of_rule = segments outside the dominant width rule's min..max; unrouted = ratsnest connections after a connectivity refresh; gaps are edge to edge; with area_mm only copper whose midpoint lies inside is measured, manhattan/ratio are null and a segment cut at the area edge can count as a stub.",
        };
        if (rules is not null)
            result["rules"] = rules;
        result["authority"] = "Board iterator copper per net after the in-memory connectivity refresh; dominant width rules from IPCB_Board.Internal_FindDominantRuleForObject on unattached probe primitives; read-only";
        return guard.Seal(result);
    }
}
