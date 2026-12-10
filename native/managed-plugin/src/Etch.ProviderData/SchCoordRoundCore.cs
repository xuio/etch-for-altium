using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Deterministic, Altium-free plan for snapping schematic coordinates to a grid. Input (internal SCH coordinates):
/// <c>{ grid, points: [{ kind, id, x, y }], wires: [{ id, vertices: [[x, y], ...] }] }</c>. Output: every off-grid
/// point and wire vertex with its snapped target, plus the conflicts the snap would create (wire segments that
/// collapse to zero length, collinear overlaps between different wires, and new vertex-on-segment touches between
/// different wires that did not exist before the snap). Apply must refuse any plan with conflicts.
/// </summary>
public static class SchCoordRoundCore
{
    public static JsonObject Plan(JsonObject input)
    {
        var grid = input["grid"]?.GetValue<long>() ?? throw new InvalidDataException("grid is required.");
        if (grid <= 0)
            throw new InvalidDataException("grid must be positive.");
        var points = new JsonArray();
        foreach (var node in input["points"]?.AsArray() ?? [])
        {
            var item = node!.AsObject();
            var (x, y) = (item["x"]!.GetValue<long>(), item["y"]!.GetValue<long>());
            var (sx, sy) = (Snap(x, grid), Snap(y, grid));
            if (sx != x || sy != y)
                points.Add(new JsonObject { ["kind"] = item["kind"]?.GetValue<string>() ?? "", ["id"] = item["id"]?.GetValue<string>() ?? "", ["from"] = Pair(x, y), ["to"] = Pair(sx, sy) });
        }
        var before = new List<(string Id, (long X, long Y)[] V)>();
        var after = new List<(string Id, (long X, long Y)[] V)>();
        var vertices = new JsonArray();
        foreach (var node in input["wires"]?.AsArray() ?? [])
        {
            var wire = node!.AsObject();
            var id = wire["id"]?.GetValue<string>() ?? "";
            var original = wire["vertices"]!.AsArray().Select(v => (X: v![0]!.GetValue<long>(), Y: v[1]!.GetValue<long>())).ToArray();
            var snapped = original.Select(v => (X: Snap(v.X, grid), Y: Snap(v.Y, grid))).ToArray();
            for (var index = 0; index < original.Length; index++)
                if (original[index] != snapped[index])
                    vertices.Add(new JsonObject { ["id"] = id, ["index"] = index + 1, ["from"] = Pair(original[index].X, original[index].Y), ["to"] = Pair(snapped[index].X, snapped[index].Y) });
            before.Add((id, original));
            after.Add((id, snapped));
        }
        var conflicts = new JsonArray();
        foreach (var (id, v) in after)
            for (var index = 1; index < v.Length; index++)
                if (v[index - 1] == v[index] && before.First(w => w.Id == id).V is var o && o[index - 1] != o[index])
                    conflicts.Add(new JsonObject { ["code"] = "SEGMENT_COLLAPSED", ["id"] = id, ["segment"] = index });
        for (var a = 0; a < after.Count; a++)
            for (var b = a + 1; b < after.Count; b++)
            {
                if (Segments(after[a].V).Any(s => Segments(after[b].V).Any(t => Overlap(s, t))) && !Segments(before[a].V).Any(s => Segments(before[b].V).Any(t => Overlap(s, t))))
                    conflicts.Add(new JsonObject { ["code"] = "WIRE_OVERLAP", ["id"] = after[a].Id, ["other"] = after[b].Id });
                else if (Touches(after[a].V, after[b].V) && !Touches(before[a].V, before[b].V))
                    conflicts.Add(new JsonObject { ["code"] = "WIRE_NEW_TOUCH", ["id"] = after[a].Id, ["other"] = after[b].Id });
            }
        return new JsonObject
        {
            ["grid"] = grid,
            ["off_grid_count"] = points.Count + vertices.Count,
            ["points"] = points,
            ["wire_vertices"] = vertices,
            ["conflict_count"] = conflicts.Count,
            ["conflicts"] = conflicts,
        };
    }

    /// <summary>Nearest grid multiple, halves away from zero (Altium's round-to-grid behaviour is not documented).</summary>
    public static long Snap(long value, long grid)
    {
        var q = Math.DivRem(Math.Abs(value), grid, out var r);
        var magnitude = (r * 2 >= grid ? q + 1 : q) * grid;
        return value < 0 ? -magnitude : magnitude;
    }

    private static JsonArray Pair(long x, long y) => [x, y];

    private static IEnumerable<((long X, long Y) A, (long X, long Y) B)> Segments((long X, long Y)[] v)
    {
        for (var index = 1; index < v.Length; index++)
            if (v[index - 1] != v[index])
                yield return (v[index - 1], v[index]);
    }

    private static long Cross((long X, long Y) o, (long X, long Y) a, (long X, long Y) b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    /// <summary>Collinear segments sharing more than one point.</summary>
    private static bool Overlap(((long X, long Y) A, (long X, long Y) B) s, ((long X, long Y) A, (long X, long Y) B) t)
    {
        if (Cross(s.A, s.B, t.A) != 0 || Cross(s.A, s.B, t.B) != 0)
            return false;
        var horizontal = s.A.X != s.B.X;
        long Key((long X, long Y) p) => horizontal ? p.X : p.Y;
        var (s0, s1) = (Math.Min(Key(s.A), Key(s.B)), Math.Max(Key(s.A), Key(s.B)));
        var (t0, t1) = (Math.Min(Key(t.A), Key(t.B)), Math.Max(Key(t.A), Key(t.B)));
        return Math.Min(s1, t1) - Math.Max(s0, t0) > 0;
    }

    /// <summary>Any vertex of one wire on any segment (ends included) of the other: an electrical connection.</summary>
    private static bool Touches((long X, long Y)[] a, (long X, long Y)[] b) =>
        a.Any(p => Segments(b).Any(s => OnSegment(p, s))) || b.Any(p => Segments(a).Any(s => OnSegment(p, s)));

    private static bool OnSegment((long X, long Y) p, ((long X, long Y) A, (long X, long Y) B) s) =>
        Cross(s.A, s.B, p) == 0 && p.X >= Math.Min(s.A.X, s.B.X) && p.X <= Math.Max(s.A.X, s.B.X) && p.Y >= Math.Min(s.A.Y, s.B.Y) && p.Y <= Math.Max(s.A.Y, s.B.Y);
}
