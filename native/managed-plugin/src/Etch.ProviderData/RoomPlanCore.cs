using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Room geometry for pcb.room.plan, free of the Altium SDK so it runs under unit test. All coordinates are
/// world nanometres. Wrap: a room outline around component bounding boxes grown by a margin, either their bounding
/// rectangle or their convex hull (counter-clockwise, collinear points dropped). Slice: a simple room polygon cut by an
/// infinite line through two points into exactly two pieces (the line must cross the outline exactly twice); the piece
/// left of the line direction is "left". Output pieces carry the IR room shape fields (boundary_nm, shape_kind,
/// rectangle_nm) so they drop straight into a design.pcb room resource.</summary>
public static class RoomPlanCore
{
    public const string Schema = "org.etch.pcb-room-plan";
    public const string Version = "1.0.0";

    public sealed class PlanException(string code, string message) : Exception(message) { public string Code { get; } = code; }

    public readonly record struct Point(long X, long Y);

    /// <summary>ProviderDataCli entry: {"op":"wrap","shape":"rectangle|hull","margin_nm":n,"boxes_nm":[[x1,y1,x2,y2],...]}
    /// or {"op":"slice","boundary_nm":[[x,y],...],"line_nm":[[x,y],[x,y]]}.</summary>
    public static JsonObject Build(JsonNode? input)
    {
        var data = input as JsonObject ?? throw new PlanException("ROOM_PLAN_INPUT_INVALID", "Input must be an object.");
        var op = data["op"]?.GetValue<string>();
        if (op == "wrap")
        {
            var boxes = (data["boxes_nm"] as JsonArray ?? throw new PlanException("ROOM_WRAP_MEMBERS_REQUIRED", "boxes_nm is required."))
                .Select(value => value!.AsArray().Select(item => item!.GetValue<long>()).ToArray()).ToArray();
            var outline = Wrap(boxes, data["shape"]?.GetValue<string>() ?? "rectangle", data["margin_nm"]?.GetValue<long>() ?? 0);
            return new JsonObject { ["schema"] = Schema, ["op"] = op, ["piece"] = Shape(outline) };
        }
        if (op == "slice")
        {
            var boundary = Points(data["boundary_nm"]);
            var line = Points(data["line_nm"]);
            var (left, right) = Slice(boundary, line);
            return new JsonObject { ["schema"] = Schema, ["op"] = op, ["left"] = Shape(left), ["right"] = Shape(right) };
        }
        if (op == "slice-classes")
        {
            static string[] Names(JsonNode? node) => (node as JsonArray ?? []).Select(value => value!.GetValue<string>()).ToArray();
            var result = SliceClasses(data["old_class"]?.GetValue<string>() ?? "", Names(data["old_members"]), data["new_class"]?.GetValue<string>() ?? "",
                data["new_members"] is null ? null : Names(data["new_members"]), Names(data["right_members"]), data["empty_class"]?.GetValue<string>());
            result["schema"] = Schema;
            return result;
        }
        if (op == "slice-check")
            return new JsonObject { ["schema"] = Schema, ["already_sliced"] = AlreadySliced(Points(data["boundary_nm"]), Points(data["line_nm"])) };
        throw new PlanException("ROOM_PLAN_OP_INVALID", "op is wrap or slice.");
    }

    /// <summary>The component-class edits of a slice. The members right of the line leave the old class and join the
    /// new one (created when <paramref name="newMembers"/> is null, else updated when it lacks some). An old class that
    /// ends up empty is removed when <paramref name="emptyClass"/> is "remove" (default; the caller removes its room
    /// too, since a class still bound to a room cannot be deleted) or kept empty with "keep". Update and remove edits
    /// carry the full resulting member list plus the add/remove deltas. Converged classes give no edit, so re-planning
    /// an applied slice is empty and a slice applied without the membership move is repaired.</summary>
    public static JsonObject SliceClasses(string oldClass, IReadOnlyList<string> oldMembers, string newClass,
        IReadOnlyList<string>? newMembers, IReadOnlyList<string> rightMembers, string? emptyClass)
    {
        emptyClass ??= "remove";
        if (emptyClass is not ("remove" or "keep"))
            throw new PlanException("ROOM_EMPTY_CLASS_INVALID", "empty_class is remove (default) or keep.");
        if (string.Equals(oldClass, newClass, StringComparison.OrdinalIgnoreCase))
            throw new PlanException("ROOM_SLICE_SAME_CLASS", $"new_component_class {newClass} is the sliced room's own class; name another class.");
        var move = rightMembers.Distinct(StringComparer.Ordinal).ToArray();
        var edits = new JsonArray();
        if (newMembers is null)
            edits.Add(new JsonObject { ["name"] = newClass, ["action"] = "create", ["members"] = Names(move) });
        else
        {
            var add = move.Except(newMembers, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (add.Length > 0)
                edits.Add(ClassEdit(newClass, "update", newMembers.Union(add, StringComparer.Ordinal), add, []));
        }
        var leaving = oldMembers.Intersect(move, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var staying = oldMembers.Except(move, StringComparer.Ordinal).ToArray();
        var emptied = leaving.Length > 0 && staying.Length == 0;
        if (leaving.Length > 0)
            edits.Add(ClassEdit(oldClass, emptied && emptyClass == "remove" ? "remove" : "update", staying, [], leaving));
        return new JsonObject
        {
            ["component_classes"] = edits,
            ["emptied_component_class"] = emptied ? oldClass : null,
            ["empty_class"] = emptyClass
        };

        static JsonArray Names(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)value).ToArray());
        static JsonObject ClassEdit(string name, string action, IEnumerable<string> members, string[] add, string[] remove) => new()
        {
            ["name"] = name, ["action"] = action, ["members"] = Names(members.Order(StringComparer.Ordinal)),
            ["add"] = Names(add), ["remove"] = Names(remove)
        };
    }

    /// <summary>True when the room already lies left of (or on) the slice line with some area left of it: the old room
    /// of an applied slice, so a re-plan of the same slice changes no geometry.</summary>
    public static bool AlreadySliced(Point[] boundary, Point[] line)
    {
        if (line.Length != 2 || line[0] == line[1])
            throw new PlanException("ROOM_SLICE_LINE_INVALID", "line_nm is two distinct points.");
        var sides = boundary.Select(p => Side(line, p)).ToArray();
        return sides.Contains(1) && !sides.Contains(-1);
    }

    public static Point[] Points(JsonNode? node) => (node as JsonArray ?? throw new PlanException("ROOM_POINTS_INVALID", "Point list required."))
        .Select(value => value is JsonArray pair && pair.Count == 2 ? new Point(pair[0]!.GetValue<long>(), pair[1]!.GetValue<long>())
            : throw new PlanException("ROOM_POINTS_INVALID", "Each point is [x, y].")).ToArray();

    public static Point[] Wrap(IReadOnlyList<long[]> boxes, string shape, long marginNm)
    {
        if (boxes.Count == 0)
            throw new PlanException("ROOM_WRAP_MEMBERS_REQUIRED", "Wrap needs at least one component.");
        if (marginNm < 0)
            throw new PlanException("ROOM_MARGIN_INVALID", "margin must be >= 0.");
        if (boxes.Any(box => box.Length != 4 || box[2] < box[0] || box[3] < box[1]))
            throw new PlanException("ROOM_WRAP_BOX_INVALID", "Each box is [x1, y1, x2, y2] with x1 <= x2 and y1 <= y2.");
        var corners = boxes.SelectMany(box => new[]
        {
            new Point(box[0] - marginNm, box[1] - marginNm), new Point(box[2] + marginNm, box[1] - marginNm),
            new Point(box[2] + marginNm, box[3] + marginNm), new Point(box[0] - marginNm, box[3] + marginNm)
        }).ToArray();
        return shape switch
        {
            "rectangle" => Rectangle(corners),
            "hull" => Hull(corners),
            _ => throw new PlanException("ROOM_WRAP_SHAPE_INVALID", "shape is rectangle or hull.")
        };
    }

    static Point[] Rectangle(Point[] points)
    {
        long x1 = points.Min(p => p.X), y1 = points.Min(p => p.Y), x2 = points.Max(p => p.X), y2 = points.Max(p => p.Y);
        return [new(x1, y1), new(x2, y1), new(x2, y2), new(x1, y2)];
    }

    /// <summary>Andrew's monotone chain; counter-clockwise from the lowest-leftmost point, collinear points dropped.</summary>
    public static Point[] Hull(IEnumerable<Point> input)
    {
        var points = input.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
        if (points.Length < 3)
            throw new PlanException("ROOM_SHAPE_DEGENERATE", "The outline has no area.");
        var hull = new List<Point>();
        foreach (var pass in new[] { points, points.Reverse().ToArray() })
        {
            var start = hull.Count;
            foreach (var p in pass)
            {
                while (hull.Count >= start + 2 && Cross(hull[^2], hull[^1], p) <= 0)
                    hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            hull.RemoveAt(hull.Count - 1);
        }
        if (hull.Count < 3)
            throw new PlanException("ROOM_SHAPE_DEGENERATE", "The outline has no area.");
        return Canonical(hull.ToArray());
    }

    public static (Point[] Left, Point[] Right) Slice(Point[] boundary, Point[] line)
    {
        if (boundary.Length < 3)
            throw new PlanException("ROOM_SHAPE_DEGENERATE", "The room outline has fewer than three points.");
        if (line.Length != 2 || line[0] == line[1])
            throw new PlanException("ROOM_SLICE_LINE_INVALID", "line_nm is two distinct points.");
        var signs = boundary.Select(p => Math.Sign(Cross(line[0], line[1], p))).ToArray();
        var nonZero = signs.Where(s => s != 0).ToArray();
        var transitions = Enumerable.Range(0, nonZero.Length).Count(i => nonZero[i] != nonZero[(i + 1) % nonZero.Length]);
        if (!nonZero.Contains(1) || !nonZero.Contains(-1))
            throw new PlanException("ROOM_SLICE_LINE_MISSES_ROOM", "The slice line does not cut the room into two pieces.");
        if (transitions != 2)
            throw new PlanException("ROOM_SLICE_MULTIPLE_PIECES", "The slice line crosses the room outline more than twice; slice a simpler outline.");
        var left = Canonical(Clip(boundary, line, 1));
        var right = Canonical(Clip(boundary, line, -1));
        if (left.Length < 3 || right.Length < 3)
            throw new PlanException("ROOM_SLICE_LINE_MISSES_ROOM", "The slice line does not cut the room into two pieces.");
        return (left, right);
    }

    /// <summary>Sutherland-Hodgman clip of the polygon to the closed half-plane on <paramref name="side"/> of the line.</summary>
    static Point[] Clip(Point[] polygon, Point[] line, int side)
    {
        var output = new List<Point>();
        for (var i = 0; i < polygon.Length; i++)
        {
            var current = polygon[i];
            var next = polygon[(i + 1) % polygon.Length];
            var a = side * (double)Cross(line[0], line[1], current);
            var b = side * (double)Cross(line[0], line[1], next);
            if (a >= 0)
                output.Add(current);
            if ((a > 0 && b < 0) || (a < 0 && b > 0))
            {
                var t = a / (a - b);
                output.Add(new Point((long)Math.Round(current.X + t * (next.X - current.X)), (long)Math.Round(current.Y + t * (next.Y - current.Y))));
            }
        }
        return output.ToArray();
    }

    /// <summary>Drops repeated and collinear points, makes the ring counter-clockwise and starts it at the lowest-leftmost point.</summary>
    public static Point[] Canonical(Point[] ring)
    {
        var points = new List<Point>();
        foreach (var p in ring)
            if (points.Count == 0 || points[^1] != p)
                points.Add(p);
        while (points.Count > 1 && points[0] == points[^1])
            points.RemoveAt(points.Count - 1);
        var changed = true;
        while (changed && points.Count >= 3)
        {
            changed = false;
            for (var i = 0; i < points.Count; i++)
            {
                var prev = points[(i + points.Count - 1) % points.Count];
                var next = points[(i + 1) % points.Count];
                if (Cross(prev, points[i], next) == 0)
                {
                    points.RemoveAt(i);
                    changed = true;
                    break;
                }
            }
        }
        if (points.Count < 3)
            return points.ToArray();
        if (Area2(points) < 0)
            points.Reverse();
        var start = points.IndexOf(points.OrderBy(p => p.Y).ThenBy(p => p.X).First());
        return points.Skip(start).Concat(points.Take(start)).ToArray();
    }

    public static JsonObject Shape(Point[] outline)
    {
        var xs = outline.Select(p => p.X).Distinct().Order().ToArray();
        var ys = outline.Select(p => p.Y).Distinct().Order().ToArray();
        var rectangle = outline.Length == 4 && xs.Length == 2 && ys.Length == 2
            && Enumerable.Range(0, 4).All(i => outline[i].X == outline[(i + 1) % 4].X || outline[i].Y == outline[(i + 1) % 4].Y);
        if (rectangle)
            outline = [new(xs[0], ys[0]), new(xs[1], ys[0]), new(xs[1], ys[1]), new(xs[0], ys[1])];
        return new JsonObject
        {
            ["boundary_nm"] = new JsonArray(outline.Select(p => (JsonNode?)new JsonArray(p.X, p.Y)).ToArray()),
            ["shape_kind"] = rectangle ? "rectangle" : "polygon",
            ["rectangle_nm"] = rectangle ? new JsonArray(xs[0], ys[0], xs[1], ys[1]) : null,
            ["area_mm2"] = Math.Round(Math.Abs(Area2(outline)) / 2e12, 6)
        };
    }

    /// <summary>Which side of the line the point lies on: 1 left, -1 right, 0 on the line.</summary>
    public static int Side(Point[] line, Point point) => Math.Sign(Cross(line[0], line[1], point));

    static long Cross(Point o, Point a, Point b) => checked((a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X));

    static double Area2(IReadOnlyList<Point> ring) =>
        Enumerable.Range(0, ring.Count).Sum(i => (double)ring[i].X * ring[(i + 1) % ring.Count].Y - (double)ring[(i + 1) % ring.Count].X * ring[i].Y);
}
