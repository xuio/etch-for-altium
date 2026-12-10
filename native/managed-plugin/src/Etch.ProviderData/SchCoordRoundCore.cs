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

    /// <summary>Apply gate, in order: the live SchDoc hash must equal <c>if_hash</c> (409 SHA256_MISMATCH), the plan
    /// must have no conflicts (422 ROUND_CONFLICTS), and an empty plan is a noop (no save). Input
    /// <c>{ if_hash, actual_sha256, plan }</c>; output <c>{ decision: refuse|noop|apply, http?, code? }</c>.</summary>
    public static JsonObject Decide(JsonObject input)
    {
        var expected = (input["if_hash"]?.GetValue<string>() ?? "").Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).Trim().ToLowerInvariant();
        var actual = (input["actual_sha256"]?.GetValue<string>() ?? "").ToLowerInvariant();
        var plan = input["plan"]?.AsObject() ?? throw new InvalidDataException("plan is required.");
        if (expected.Length != 64 || !expected.Equals(actual, StringComparison.Ordinal))
            return new JsonObject { ["decision"] = "refuse", ["http"] = 409, ["code"] = "SHA256_MISMATCH", ["expected"] = expected, ["actual"] = actual };
        if ((plan["conflict_count"]?.GetValue<int>() ?? 0) > 0)
            return new JsonObject { ["decision"] = "refuse", ["http"] = 422, ["code"] = "ROUND_CONFLICTS", ["conflicts"] = plan["conflicts"]?.DeepClone() };
        return new JsonObject { ["decision"] = (plan["off_grid_count"]?.GetValue<int>() ?? 0) == 0 ? "noop" : "apply" };
    }

    /// <summary>Reopen readback check. Input <c>{ plan, readback }</c> where <c>readback</c> is a Plan input read from
    /// the reopened SchDoc with the same grid. Every planned point and wire vertex must sit at its target and the
    /// readback must have no off-grid coordinate left. Output <c>{ mismatch_count, mismatches }</c>.</summary>
    public static JsonObject Verify(JsonObject input)
    {
        var plan = input["plan"]?.AsObject() ?? throw new InvalidDataException("plan is required.");
        var readback = input["readback"]?.AsObject() ?? throw new InvalidDataException("readback is required.");
        var mismatches = new JsonArray();
        var points = (readback["points"]?.AsArray() ?? []).Select(n => n!.AsObject()).GroupBy(p => p["id"]?.GetValue<string>() ?? "").ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var moved in (plan["points"]?.AsArray() ?? []).Select(n => n!.AsObject()))
        {
            var id = moved["id"]?.GetValue<string>() ?? "";
            var to = (moved["to"]![0]!.GetValue<long>(), moved["to"]![1]!.GetValue<long>());
            var actual = points.TryGetValue(id, out var found) && found.Length == 1 ? ((long X, long Y)?)(found[0]["x"]!.GetValue<long>(), found[0]["y"]!.GetValue<long>()) : null;
            if (actual != to)
                mismatches.Add(new JsonObject { ["id"] = id, ["expected"] = Pair(to.Item1, to.Item2), ["actual"] = actual is { } a ? Pair(a.X, a.Y) : null });
        }
        var wires = (readback["wires"]?.AsArray() ?? []).Select(n => n!.AsObject()).GroupBy(w => w["id"]?.GetValue<string>() ?? "").ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var moved in (plan["wire_vertices"]?.AsArray() ?? []).Select(n => n!.AsObject()))
        {
            var id = moved["id"]?.GetValue<string>() ?? "";
            var index = moved["index"]!.GetValue<int>();
            var to = (moved["to"]![0]!.GetValue<long>(), moved["to"]![1]!.GetValue<long>());
            var vertices = wires.TryGetValue(id, out var found) && found.Length == 1 ? found[0]["vertices"]!.AsArray() : null;
            var actual = vertices is not null && index >= 1 && index <= vertices.Count ? ((long X, long Y)?)(vertices[index - 1]![0]!.GetValue<long>(), vertices[index - 1]![1]!.GetValue<long>()) : null;
            if (actual != to)
                mismatches.Add(new JsonObject { ["id"] = id, ["index"] = index, ["expected"] = Pair(to.Item1, to.Item2), ["actual"] = actual is { } a ? Pair(a.X, a.Y) : null });
        }
        var again = Plan(new JsonObject { ["grid"] = plan["grid"]!.GetValue<long>(), ["points"] = readback["points"]?.DeepClone() ?? new JsonArray(), ["wires"] = readback["wires"]?.DeepClone() ?? new JsonArray() });
        if (again["off_grid_count"]!.GetValue<int>() > 0)
            mismatches.Add(new JsonObject { ["code"] = "OFF_GRID_REMAINS", ["off_grid_count"] = again["off_grid_count"]!.GetValue<int>() });
        return new JsonObject { ["mismatch_count"] = mismatches.Count, ["mismatches"] = mismatches };
    }

    /// <summary>Byte-exact rollback: copy <paramref name="backup"/> over <paramref name="path"/> and prove the restored
    /// SHA-256 equals <paramref name="expectedSha256"/>; throws <see cref="IOException"/> otherwise.</summary>
    public static string Restore(string path, string backup, string expectedSha256)
    {
        File.Copy(backup, path, true);
        string actual;
        using (var stream = File.OpenRead(path))
            actual = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
        if (!actual.Equals(expectedSha256.ToLowerInvariant(), StringComparison.Ordinal))
            throw new IOException($"restored hash {actual} != {expectedSha256.ToLowerInvariant()}");
        return actual;
    }

    /// <summary>Nearest grid multiple, halves away from zero (Altium's round-to-grid behaviour is not documented).</summary>
    /// <summary>
    /// 4-way crossings: two different wires whose segments cross at a point interior to both segments and not a vertex
    /// of either wire (Ts, corners and end-to-end touches are not crossings). Input <c>{ wires: [{ id, vertices }],
    /// junctions: [{ id, x, y }] }</c>; each crossing names both wires, their 1-based segment numbers and the junction id
    /// at the point (null when none). Non-integer intersections of slanted wires are skipped.
    /// </summary>
    public static JsonArray Crossings(JsonObject input)
    {
        var wires = Wires(input);
        var junctions = (input["junctions"]?.AsArray() ?? []).Select(node => (Id: node!["id"]?.GetValue<string>() ?? "", X: node["x"]!.GetValue<long>(), Y: node["y"]!.GetValue<long>())).ToList();
        var result = new JsonArray();
        for (var i = 0; i < wires.Count; i++)
            for (var j = i + 1; j < wires.Count; j++)
                for (var si = 1; si < wires[i].V.Length; si++)
                    for (var sj = 1; sj < wires[j].V.Length; sj++)
                    {
                        if (ProperCross((wires[i].V[si - 1], wires[i].V[si]), (wires[j].V[sj - 1], wires[j].V[sj])) is not { } p || wires[i].V.Contains(p) || wires[j].V.Contains(p))
                            continue;
                        var junction = junctions.FindIndex(k => k.X == p.X && k.Y == p.Y);
                        result.Add(new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["wire_a"] = wires[i].Id, ["segment_a"] = si, ["wire_b"] = wires[j].Id, ["segment_b"] = sj, ["junction"] = junction < 0 ? null : junctions[junction].Id });
                    }
        return result;
    }

    internal static List<(string Id, (long X, long Y)[] V)> Wires(JsonObject input) =>
        (input["wires"]?.AsArray() ?? []).Select(node => (node!["id"]?.GetValue<string>() ?? "", node["vertices"]!.AsArray().Select(v => (v![0]!.GetValue<long>(), v[1]!.GetValue<long>())).ToArray())).ToList();

    /// <summary>Single interior intersection point of two segments (strict straddle on both), integer only.</summary>
    private static (long X, long Y)? ProperCross(((long X, long Y) A, (long X, long Y) B) s, ((long X, long Y) A, (long X, long Y) B) t)
    {
        if (Math.Sign(Cross(s.A, s.B, t.A)) * Math.Sign(Cross(s.A, s.B, t.B)) >= 0 || Math.Sign(Cross(t.A, t.B, s.A)) * Math.Sign(Cross(t.A, t.B, s.B)) >= 0)
            return null;
        Int128 den = (Int128)(s.B.X - s.A.X) * (t.B.Y - t.A.Y) - (Int128)(s.B.Y - s.A.Y) * (t.B.X - t.A.X);
        Int128 num = (Int128)(t.A.X - s.A.X) * (t.B.Y - t.A.Y) - (Int128)(t.A.Y - s.A.Y) * (t.B.X - t.A.X);
        Int128 nx = (s.B.X - s.A.X) * num, ny = (s.B.Y - s.A.Y) * num;
        if (nx % den != 0 || ny % den != 0)
            return null;
        return (s.A.X + (long)(nx / den), s.A.Y + (long)(ny / den));
    }

    internal static bool OnAnySegment((long X, long Y) p, (long X, long Y)[] wire) => Segments(wire).Any(s => OnSegment(p, s));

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
