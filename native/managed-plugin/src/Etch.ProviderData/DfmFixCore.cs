using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Opt-in DFM copper fixes (pcb.dfm_fix.plan / pcb.dfm_fix.apply), pure part. The host reads a board snapshot
/// (vias, tracks, pads, all copper as simple shapes, per-pair clearance gaps from the native dominant rules); this
/// core finds the findings, plans only local, deterministic fixes and refuses every fix that could create a new
/// clearance, angle, ring, via-size, short or open problem on the planned geometry.
///
/// Fixable: minimum annular ring on a simple-stack via (grow the land to hole + 2 x minimum), acute angle between
/// two tracks that meet alone at a corner (miter: shorten both by one leg and join them with a chamfer track).
/// Report only: annular ring on footprint pads (fix in the library), anything refused.
///
/// Snapshot (nm): vias[{id, net, x, y, diameter, hole, layers[], simple_stack, locked, min_ring, ring_rule,
/// max_diameter}], tracks[{id, net, layer, x1, y1, x2, y2, width, locked, min_angle, angle_rule}],
/// pads[{id, designator, pin, net, size_min, hole, min_ring, ring_rule}], copper[{id, net, layers[] ("*" = all),
/// shape circle{x, y, r} | capsule{x1, y1, x2, y2, width} | box{l, b, r, t} | contours{contours[{is_hole,
/// points_nm[[x, y]]}]}}], clearances{"a|b": gap or null (no applicable rule)}, max_gap.
/// A pair missing from clearances is held to max_gap (conservative); same-net copper is not a clearance obstacle.
/// </summary>
public static class DfmFixCore
{
    public const string Schema = "org.etch.pcb-dfm-fix-plan";
    public const string Version = "1.0.0";
    public const string AnnularRing = "minimum-annular-ring";
    public const string AcuteAngle = "acute-angle";

    sealed record Pt(double X, double Y);

    sealed class Copper
    {
        public required string Id;
        public string? Net;
        public required string[] Layers;
        public required string Kind;
        public Pt A = new(0, 0), B = new(0, 0);
        public double R;
        public List<(bool Hole, Pt[] Points)> Contours = [];
        public bool OnLayer(string layer) => Layers.Contains("*") || Layers.Contains(layer, StringComparer.OrdinalIgnoreCase);
        public bool Overlaps(string[] layers) => layers.Contains("*") ? Layers.Length > 0 : layers.Any(OnLayer);
    }

    sealed class Track
    {
        public required string Id;
        public string? Net;
        public required string Layer;
        public required Pt P1, P2;
        public double Width;
        public bool Locked;
        public double? MinAngle;
        public string? AngleRule;
    }

    // ------------------------------------------------------------------ plan

    public static JsonObject Plan(JsonObject snapshot)
    {
        var copper = (snapshot["copper"] as JsonArray ?? []).Select(node => ParseCopper((JsonObject)node!)).ToList();
        var clearances = snapshot["clearances"] as JsonObject ?? [];
        var maxGap = Num(snapshot["max_gap"]) ?? 0;
        var fixes = new JsonArray();
        var refused = new JsonArray();
        var reported = new JsonArray();
        var added = new List<Copper>();   // new copper of the fixes accepted so far (checked against later fixes)

        foreach (var via in (snapshot["vias"] as JsonArray ?? []).Select(n => (JsonObject)n!).OrderBy(v => Str(v, "id"), StringComparer.Ordinal))
        {
            if (Num(via["min_ring"]) is not { } minRing)
                continue;
            var id = Str(via, "id")!;
            var diameter = Num(via["diameter"]) ?? 0;
            var hole = Num(via["hole"]) ?? 0;
            var ring = (diameter - hole) / 2;
            if (ring >= minRing)
                continue;
            var fixId = "via:" + id;
            var target = new JsonObject { ["kind"] = "via", ["id"] = id, ["net"] = Str(via, "net"), ["at_nm"] = new JsonArray(L(Num(via["x"])), L(Num(via["y"]))) };
            var before = new JsonObject { ["diameter_nm"] = L(diameter), ["hole_nm"] = L(hole), ["annular_ring_nm"] = L(ring) };
            var newDiameter = hole + 2 * minRing;
            string? reason = via["simple_stack"]?.GetValue<bool>() == false ? "via_stack_not_simple"
                : via["locked"]?.GetValue<bool>() == true ? "locked"
                : Num(via["max_diameter"]) is { } maxD && newDiameter > maxD ? "exceeds_via_style_maximum" : null;
            var layers = (via["layers"] as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToArray();
            var grown = new Copper { Id = fixId, Net = Str(via, "net"), Layers = layers, Kind = "circle", A = new(Num(via["x"]) ?? 0, Num(via["y"]) ?? 0), B = new(Num(via["x"]) ?? 0, Num(via["y"]) ?? 0), R = newDiameter / 2 };
            var check = reason is null ? Check(grown, [id], copper.Concat(added), clearances, maxGap, [id]) : null;
            reason ??= check!.Reason;
            var row = new JsonObject
            {
                ["id"] = fixId,
                ["rule"] = AnnularRing,
                ["rule_name"] = Str(via, "ring_rule"),
                ["object"] = target,
                ["before"] = before,
            };
            if (reason is not null)
            {
                row["reason"] = reason;
                if (check?.Detail is { } detail) row["detail"] = detail;
                refused.Add(row);
                continue;
            }
            row["after"] = new JsonObject { ["diameter_nm"] = L(newDiameter), ["annular_ring_nm"] = L(minRing) };
            row["why_safe"] = Safe(check!, ["clearance (other-net copper on the via's layers)", "minimum-annular-ring", "routing via style maximum"],
                "The land grows concentrically; the hole, net and position are unchanged, so no connection is lost.");
            fixes.Add(row);
            added.Add(grown);
        }

        var tracks = (snapshot["tracks"] as JsonArray ?? []).Select(n => ParseTrack((JsonObject)n!)).Where(t => Len(t.P1, t.P2) > 0).ToList();
        var ends = new Dictionary<(string, long, long), List<(Track Track, int End)>>();
        foreach (var track in tracks)
            for (var end = 1; end <= 2; end++)
            {
                var p = end == 1 ? track.P1 : track.P2;
                var key = (track.Layer.ToLowerInvariant(), (long)Math.Round(p.X), (long)Math.Round(p.Y));
                if (!ends.TryGetValue(key, out var list)) ends[key] = list = [];
                list.Add((track, end));
            }
        foreach (var ((_, cx, cy), list) in ends.OrderBy(e => e.Key.Item1, StringComparer.Ordinal).ThenBy(e => e.Key.Item2).ThenBy(e => e.Key.Item3))
            for (var i = 0; i < list.Count; i++)
                for (var j = i + 1; j < list.Count; j++)
                {
                    var (t1, e1) = list[i];
                    var (t2, e2) = list[j];
                    if (t1.Net != t2.Net)
                        continue;
                    var min = new[] { t1.MinAngle, t2.MinAngle }.Where(v => v is not null).Select(v => v!.Value).DefaultIfEmpty(double.NaN).Max();
                    if (double.IsNaN(min))
                        continue;
                    var c = new Pt(cx, cy);
                    var far1 = e1 == 1 ? t1.P2 : t1.P1;
                    var far2 = e2 == 1 ? t2.P2 : t2.P1;
                    var theta = Angle(c, far1, far2);
                    if (theta >= min - 1e-9)
                        continue;
                    var ordered = string.CompareOrdinal(t1.Id, t2.Id) <= 0 ? new[] { t1, t2 } : new[] { t2, t1 };
                    var fixId = "corner:" + ordered[0].Id + "+" + ordered[1].Id;
                    var row = new JsonObject
                    {
                        ["id"] = fixId,
                        ["rule"] = AcuteAngle,
                        ["rule_name"] = (t1.MinAngle >= (t2.MinAngle ?? double.MinValue) ? t1.AngleRule : t2.AngleRule) ?? t1.AngleRule ?? t2.AngleRule,
                        ["object"] = new JsonObject { ["kind"] = "track-corner", ["tracks"] = new JsonArray(ordered[0].Id, ordered[1].Id), ["net"] = t1.Net, ["layer"] = t1.Layer, ["corner_nm"] = new JsonArray((long)cx, (long)cy) },
                        ["before"] = new JsonObject
                        {
                            ["angle_deg"] = Math.Round(theta, 4),
                            ["tracks"] = new JsonArray(TrackRow(t1), TrackRow(t2))
                        }
                    };
                    var w = Math.Min(t1.Width, t2.Width);
                    var leg = Math.Min(Math.Max(t1.Width, t2.Width), Math.Min(Len(c, far1), Len(c, far2)) / 2);
                    var newAngle = (180 + theta) / 2;
                    var a = Round(Along(c, far1, leg));
                    var b = Round(Along(c, far2, leg));
                    var shared = list.Count > 2 || copper.Any(other => other.Id != t1.Id && other.Id != t2.Id && other.Net == t1.Net && other.OnLayer(t1.Layer) && Distance(c, c, 0, other) <= 0);
                    string? reason = shared ? "corner_shared"
                        : t1.Locked || t2.Locked ? "locked"
                        : leg < Math.Max(t1.Width, t2.Width) / 2 || Len(a, b) < 1 ? "track_too_short"
                        : newAngle < min - 1e-9 ? "mitred_angle_below_minimum" : null;
                    var chamfer = new Copper { Id = fixId, Net = t1.Net, Layers = [t1.Layer], Kind = "capsule", A = a, B = b, R = w / 2 };
                    var check = reason is null ? Check(chamfer, [t1.Id, t2.Id], copper.Concat(added), clearances, maxGap, [t1.Id, t2.Id]) : null;
                    reason ??= check!.Reason;
                    if (reason is not null)
                    {
                        row["reason"] = reason;
                        if (check?.Detail is { } detail) row["detail"] = detail;
                        refused.Add(row);
                        continue;
                    }
                    row["after"] = new JsonObject
                    {
                        ["tracks"] = new JsonArray(Moved(t1, e1, a), Moved(t2, e2, b)),
                        ["add_track"] = new JsonObject { ["net"] = t1.Net, ["layer"] = t1.Layer, ["start_nm"] = P(a), ["end_nm"] = P(b), ["width_nm"] = L(w) },
                        ["corner_angles_deg"] = new JsonArray(Math.Round(newAngle, 4), Math.Round(newAngle, 4)),
                        ["leg_nm"] = L(leg)
                    };
                    row["why_safe"] = Safe(check!, ["clearance (other-net copper on the layer, exact chamfer geometry)", "acute-angle (new corners " + Math.Round(newAngle, 2) + " deg)", "connectivity (the two tracks meet alone at the corner; the chamfer joins the new ends)"],
                        "Both tracks are only shortened at the shared corner and the chamfer joins the new ends on the same net and layer.");
                    fixes.Add(row);
                    added.Add(chamfer);
                }

        foreach (var pad in (snapshot["pads"] as JsonArray ?? []).Select(n => (JsonObject)n!).OrderBy(p => Str(p, "id"), StringComparer.Ordinal))
        {
            if (Num(pad["min_ring"]) is not { } minRing || Num(pad["hole"]) is not { } hole || hole <= 0 || Num(pad["size_min"]) is not { } size)
                continue;
            var ring = (size - hole) / 2;
            if (ring >= minRing)
                continue;
            reported.Add(new JsonObject
            {
                ["id"] = "pad:" + Str(pad, "id"),
                ["rule"] = AnnularRing,
                ["rule_name"] = Str(pad, "ring_rule"),
                ["object"] = new JsonObject { ["kind"] = "pad", ["id"] = Str(pad, "id"), ["designator"] = Str(pad, "designator"), ["pin"] = Str(pad, "pin"), ["net"] = Str(pad, "net") },
                ["before"] = new JsonObject { ["annular_ring_nm"] = L(ring), ["hole_nm"] = L(hole) },
                ["reason"] = "footprint_pad (fix it in the footprint library, then update the board from the library)"
            });
        }

        return new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["fixes"] = fixes,
            ["refused"] = refused,
            ["reported"] = reported,
            ["plan_sha256"] = PlanSha(fixes),
            ["counts"] = new JsonObject { ["fixes"] = fixes.Count, ["refused"] = refused.Count, ["reported"] = reported.Count }
        };
    }

    /// <summary>sha256 of the fix list exactly as planned; apply re-plans and must reproduce it.</summary>
    public static string PlanSha(JsonArray fixes) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fixes.ToJsonString()))).ToLowerInvariant();

    // ------------------------------------------------------------------ apply gate

    public sealed record Gate(int Status, string? Code, string? Message, string[] Selected);

    /// <summary>Apply preconditions: explicit opt-in, the reviewed plan hash, and a known non-empty selection.</summary>
    public static Gate ApplyGate(bool? allowCopperChanges, string? expectedPlanSha, JsonObject plan, IReadOnlyCollection<string>? selected)
    {
        if (allowCopperChanges != true)
            return new(400, "DFM_FIX_OPT_IN_REQUIRED", "DFM copper fixes are opt-in: pass allow_copper_changes=true after reviewing the plan.", []);
        if (string.IsNullOrWhiteSpace(expectedPlanSha))
            return new(400, "DFM_FIX_PLAN_SHA_REQUIRED", "Pass expected_plan_sha256 from the reviewed pcb.dfm_fix.plan.", []);
        if (!FileSha256.Matches(expectedPlanSha, plan["plan_sha256"]!.GetValue<string>()))
            return new(409, "DFM_FIX_PLAN_STALE", "The board no longer produces the reviewed plan; plan again and review.", []);
        var known = (plan["fixes"] as JsonArray ?? []).Select(f => f!["id"]!.GetValue<string>()).ToArray();
        var chosen = selected is null ? known : selected.Distinct(StringComparer.Ordinal).ToArray();
        if (chosen.FirstOrDefault(id => !known.Contains(id, StringComparer.Ordinal)) is { } unknown)
            return new(409, "DFM_FIX_UNKNOWN", "Fix " + unknown + " is not a safe fix in the reviewed plan.", []);
        if (chosen.Length == 0)
            return new(409, "DFM_FIX_NOTHING_TO_APPLY", "The plan has no safe fixes.", []);
        return new(200, null, null, known.Where(id => chosen.Contains(id, StringComparer.Ordinal)).ToArray());
    }

    // ------------------------------------------------------------------ simulated apply (tests and readback reasoning)

    /// <summary>The snapshot after the selected fixes, as the host writes them (grown vias, shortened tracks, chamfers).</summary>
    public static JsonObject Simulate(JsonObject snapshot, JsonObject plan, IReadOnlyCollection<string> selected)
    {
        var next = (JsonObject)snapshot.DeepClone();
        var vias = next["vias"] as JsonArray ?? [];
        var tracks = next["tracks"] as JsonArray ?? (JsonArray)(next["tracks"] = new JsonArray());
        var copper = next["copper"] as JsonArray ?? (JsonArray)(next["copper"] = new JsonArray());
        foreach (var fix in (plan["fixes"] as JsonArray ?? []).Select(n => (JsonObject)n!).Where(f => selected.Contains(f["id"]!.GetValue<string>())))
        {
            var target = (JsonObject)fix["object"]!;
            if (fix["rule"]!.GetValue<string>() == AnnularRing)
            {
                var id = target["id"]!.GetValue<string>();
                var diameter = fix["after"]!["diameter_nm"]!.GetValue<long>();
                foreach (var via in vias.Select(n => (JsonObject)n!).Where(v => Str(v, "id") == id)) via["diameter"] = diameter;
                foreach (var row in copper.Select(n => (JsonObject)n!).Where(c => Str(c, "id") == id)) row["r"] = diameter / 2.0;
                continue;
            }
            var after = (JsonObject)fix["after"]!;
            foreach (var moved in (after["tracks"] as JsonArray)!.Select(n => (JsonObject)n!))
            {
                var id = moved["id"]!.GetValue<string>();
                var start = moved["start_nm"]!.AsArray();
                var end = moved["end_nm"]!.AsArray();
                foreach (var row in tracks.Concat(copper).Select(n => (JsonObject)n!).Where(t => Str(t, "id") == id))
                {
                    row["x1"] = start[0]!.GetValue<long>(); row["y1"] = start[1]!.GetValue<long>();
                    row["x2"] = end[0]!.GetValue<long>(); row["y2"] = end[1]!.GetValue<long>();
                }
            }
            var add = (JsonObject)after["add_track"]!;
            var source = tracks.Select(n => (JsonObject)n!).First(t => Str(t, "id") == target["tracks"]![0]!.GetValue<string>());
            var s = add["start_nm"]!.AsArray();
            var e = add["end_nm"]!.AsArray();
            var newId = "new:" + fix["id"]!.GetValue<string>();
            tracks.Add(new JsonObject
            {
                ["id"] = newId, ["net"] = add["net"]?.DeepClone(), ["layer"] = add["layer"]!.DeepClone(),
                ["x1"] = s[0]!.GetValue<long>(), ["y1"] = s[1]!.GetValue<long>(), ["x2"] = e[0]!.GetValue<long>(), ["y2"] = e[1]!.GetValue<long>(),
                ["width"] = add["width_nm"]!.GetValue<long>(), ["min_angle"] = source["min_angle"]?.DeepClone(), ["angle_rule"] = source["angle_rule"]?.DeepClone()
            });
            copper.Add(new JsonObject
            {
                ["id"] = newId, ["net"] = add["net"]?.DeepClone(), ["layers"] = new JsonArray(add["layer"]!.DeepClone()), ["shape"] = "capsule",
                ["x1"] = s[0]!.GetValue<long>(), ["y1"] = s[1]!.GetValue<long>(), ["x2"] = e[0]!.GetValue<long>(), ["y2"] = e[1]!.GetValue<long>(), ["width"] = add["width_nm"]!.GetValue<long>()
            });
        }
        return next;
    }

    // ------------------------------------------------------------------ safety check

    sealed record CheckResult(string? Reason, JsonObject? Detail, double Margin, int Checked);

    /// <summary>Clearance of planned copper against every other-net copper object on its layers.</summary>
    static CheckResult Check(Copper planned, string[] owners, IEnumerable<Copper> all, JsonObject clearances, double maxGap, string[] exclude)
    {
        var margin = double.PositiveInfinity;
        var count = 0;
        foreach (var other in all)
        {
            if (exclude.Contains(other.Id) || other.Id == planned.Id || (other.Net is not null && other.Net == planned.Net) || !other.Overlaps(planned.Layers))
                continue;
            // Required gap: the strictest native pair rule among the owners (missing pair = max_gap, null = no rule).
            double? required = null;
            var anyRule = false;
            foreach (var owner in owners)
            {
                var key = owner + "|" + other.Id;
                if (!clearances.ContainsKey(key))
                {
                    required = Math.Max(required ?? 0, maxGap);
                    anyRule = true;
                }
                else if (Num(clearances[key]) is { } gap)
                {
                    required = Math.Max(required ?? 0, gap);
                    anyRule = true;
                }
            }
            if (!anyRule)
                continue;
            count++;
            var distance = Distance(planned.A, planned.B, planned.R, other);
            margin = Math.Min(margin, distance - required!.Value);
            if (distance < required!.Value - 0.5)
                return new("would_violate_clearance", new JsonObject
                {
                    ["obstacle"] = other.Id,
                    ["obstacle_net"] = other.Net,
                    ["planned_gap_nm"] = L(Math.Max(0, distance)),
                    ["required_gap_nm"] = L(required.Value)
                }, margin, count);
        }
        return new(null, null, margin, count);
    }

    static JsonObject Safe(CheckResult check, string[] checkedRules, string why) => new()
    {
        ["checked"] = new JsonArray(checkedRules.Select(r => (JsonNode?)r).ToArray()),
        ["obstacles_checked"] = check.Checked,
        ["min_clearance_margin_nm"] = double.IsPositiveInfinity(check.Margin) ? null : L(check.Margin),
        ["why"] = why
    };

    // ------------------------------------------------------------------ geometry

    /// <summary>Gap between a probe (segment a-b, radius r; a circle when a == b) and a copper shape; &lt;= 0 means touching.</summary>
    static double Distance(Pt a, Pt b, double r, Copper other)
    {
        switch (other.Kind)
        {
            case "circle":
            case "capsule":
                return SegSeg(a, b, other.A, other.B) - r - other.R;
            case "box":
            {
                var corners = new[] { other.A, new Pt(other.B.X, other.A.Y), other.B, new Pt(other.A.X, other.B.Y) };
                if (InBox(a, other) || InBox(b, other))
                    return -r;
                return Enumerable.Range(0, 4).Min(i => SegSeg(a, b, corners[i], corners[(i + 1) % 4])) - r;
            }
            default:
            {
                if (Filled(a, other) || Filled(b, other))
                    return -r;
                var best = double.PositiveInfinity;
                foreach (var (_, points) in other.Contours)
                    for (var i = 0; i < points.Length; i++)
                        best = Math.Min(best, SegSeg(a, b, points[i], points[(i + 1) % points.Length]));
                return best - r;
            }
        }
    }

    static bool InBox(Pt p, Copper box) => p.X >= box.A.X && p.X <= box.B.X && p.Y >= box.A.Y && p.Y <= box.B.Y;

    static bool Filled(Pt p, Copper region)
    {
        var outer = region.Contours.Count(c => !c.Hole && Inside(p, c.Points));
        var holes = region.Contours.Count(c => c.Hole && Inside(p, c.Points));
        return outer > holes;
    }

    static bool Inside(Pt p, Pt[] ring)
    {
        var inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            if ((ring[i].Y > p.Y) != (ring[j].Y > p.Y) && p.X < (ring[j].X - ring[i].X) * (p.Y - ring[i].Y) / (ring[j].Y - ring[i].Y) + ring[i].X)
                inside = !inside;
        return inside;
    }

    static double SegSeg(Pt p1, Pt p2, Pt q1, Pt q2)
    {
        if (Intersect(p1, p2, q1, q2))
            return 0;
        return Math.Min(Math.Min(PointSeg(p1, q1, q2), PointSeg(p2, q1, q2)), Math.Min(PointSeg(q1, p1, p2), PointSeg(q2, p1, p2)));
    }

    static double PointSeg(Pt p, Pt a, Pt b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var len2 = dx * dx + dy * dy;
        var t = len2 == 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0, 1);
        return Len(p, new Pt(a.X + t * dx, a.Y + t * dy));
    }

    static double Cross(Pt o, Pt a, Pt b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    static bool Intersect(Pt p1, Pt p2, Pt q1, Pt q2)
    {
        var d1 = Cross(q1, q2, p1);
        var d2 = Cross(q1, q2, p2);
        var d3 = Cross(p1, p2, q1);
        var d4 = Cross(p1, p2, q2);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    static double Len(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    static double Angle(Pt c, Pt p, Pt q)
    {
        var ux = p.X - c.X; var uy = p.Y - c.Y; var vx = q.X - c.X; var vy = q.Y - c.Y;
        var cos = (ux * vx + uy * vy) / (Math.Sqrt(ux * ux + uy * uy) * Math.Sqrt(vx * vx + vy * vy));
        return Math.Acos(Math.Clamp(cos, -1, 1)) * 180 / Math.PI;
    }

    static Pt Along(Pt c, Pt toward, double distance)
    {
        var len = Len(c, toward);
        return new(c.X + (toward.X - c.X) / len * distance, c.Y + (toward.Y - c.Y) / len * distance);
    }

    static Pt Round(Pt p) => new(Math.Round(p.X), Math.Round(p.Y));

    // ------------------------------------------------------------------ parsing / rows

    static Copper ParseCopper(JsonObject row)
    {
        var layers = (row["layers"] as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToArray();
        var copper = new Copper { Id = Str(row, "id")!, Net = Str(row, "net"), Layers = layers, Kind = Str(row, "shape") ?? "box" };
        switch (copper.Kind)
        {
            case "circle":
                copper.A = copper.B = new(Num(row["x"]) ?? 0, Num(row["y"]) ?? 0);
                copper.R = Num(row["r"]) ?? 0;
                break;
            case "capsule":
                copper.A = new(Num(row["x1"]) ?? 0, Num(row["y1"]) ?? 0);
                copper.B = new(Num(row["x2"]) ?? 0, Num(row["y2"]) ?? 0);
                copper.R = (Num(row["width"]) ?? 0) / 2;
                break;
            case "contours":
                foreach (var contour in (row["contours"] as JsonArray ?? []).Select(n => (JsonObject)n!))
                    copper.Contours.Add((contour["is_hole"]?.GetValue<bool>() == true,
                        (contour["points_nm"] as JsonArray ?? []).Select(p => new Pt(Num(p![0]) ?? 0, Num(p[1]) ?? 0)).ToArray()));
                break;
            default:
                copper.Kind = "box";
                copper.A = new(Num(row["l"]) ?? 0, Num(row["b"]) ?? 0);
                copper.B = new(Num(row["r"]) ?? 0, Num(row["t"]) ?? 0);
                break;
        }
        return copper;
    }

    static Track ParseTrack(JsonObject row) => new()
    {
        Id = Str(row, "id")!,
        Net = Str(row, "net"),
        Layer = Str(row, "layer") ?? "",
        P1 = new(Num(row["x1"]) ?? 0, Num(row["y1"]) ?? 0),
        P2 = new(Num(row["x2"]) ?? 0, Num(row["y2"]) ?? 0),
        Width = Num(row["width"]) ?? 0,
        Locked = row["locked"]?.GetValue<bool>() == true,
        MinAngle = Num(row["min_angle"]),
        AngleRule = Str(row, "angle_rule")
    };

    static JsonObject TrackRow(Track t) => new() { ["id"] = t.Id, ["start_nm"] = P(t.P1), ["end_nm"] = P(t.P2), ["width_nm"] = L(t.Width) };

    static JsonObject Moved(Track t, int end, Pt to) => new()
    {
        ["id"] = t.Id,
        ["moved_end"] = end == 1 ? "start" : "end",
        ["start_nm"] = P(end == 1 ? to : t.P1),
        ["end_nm"] = P(end == 2 ? to : t.P2)
    };

    static JsonArray P(Pt p) => new((long)Math.Round(p.X), (long)Math.Round(p.Y));
    static long L(double? value) => (long)Math.Round(value ?? 0);
    static string? Str(JsonObject row, string key) => row[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static double? Num(JsonNode? node) => node is JsonValue v ? (v.TryGetValue<double>(out var d) ? d : v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var i) ? i : null) : null;
}
