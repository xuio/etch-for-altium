using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// Deterministic, Altium-free plan for schematic 4-way crossings (document mode of "convert cross junctions").
/// Input (internal SCH coordinates): <c>{ mode, grid, wires: [{ id, vertices }], junctions: [{ id, x, y }] }</c>.
/// Modes: <c>junction</c> adds a junction at every crossing without one (connects the wires), <c>unjunction</c>
/// removes the junction at every crossing with one (disconnects them), <c>split_t</c> turns every junctioned crossing
/// into two T junctions one grid apart (connectivity kept): wire B keeps its part up to the crossing, its other part
/// becomes a new wire that starts one grid along wire A with an orthogonal jog back onto B's line, plus a junction at
/// the new T. The decision carries the expected post-state (wire vertex lists and junction points as multisets) that a
/// reopen readback must match.
/// </summary>
public static class SchCrossJunctionCore
{
    public static readonly string[] Modes = ["split_t", "junction", "unjunction"];

    public static JsonObject Plan(JsonObject input)
    {
        var crossings = SchCoordRoundCore.Crossings(input);
        var with = crossings.Count(c => c!["junction"] is not null);
        return new JsonObject { ["crossing_count"] = crossings.Count, ["with_junction"] = with, ["without_junction"] = crossings.Count - with, ["crossings"] = crossings };
    }

    public static JsonObject Decide(JsonObject input)
    {
        var mode = input["mode"]?.GetValue<string>() ?? "";
        if (!Modes.Contains(mode))
            return Refuse(400, "CROSS_MODE_INVALID", new JsonObject { ["mode"] = mode, ["allowed"] = new JsonArray(Modes.Select(m => (JsonNode)m).ToArray()) });
        var grid = input["grid"]?.GetValue<long>() ?? 0;
        if (mode == "split_t" && grid <= 0)
            return Refuse(400, "CROSS_GRID_INVALID", new JsonObject { ["grid"] = grid });
        var targets = SchCoordRoundCore.Crossings(input).Select(n => n!.AsObject()).Where(c => mode == "junction" ? c["junction"] is null : c["junction"] is not null).ToList();
        var result = new JsonObject { ["mode"] = mode, ["target_count"] = targets.Count, ["targets"] = new JsonArray(targets.Select(t => t.DeepClone()).ToArray()) };
        var addJunctions = new List<(long X, long Y)>();
        var removeJunctions = new List<string>();
        var splits = new List<(string Wire, int Segment, (long X, long Y)[] Keep, (long X, long Y)[] Add)>();
        var conflicts = new JsonArray();
        var wires = SchCoordRoundCore.Wires(input);
        var used = new HashSet<string>();
        foreach (var target in targets)
        {
            var p = (target["x"]!.GetValue<long>(), target["y"]!.GetValue<long>());
            if (mode == "junction") { addJunctions.Add(p); continue; }
            if (mode == "unjunction") { removeJunctions.Add(target["junction"]!.GetValue<string>()); continue; }
            var (aId, bId) = (target["wire_a"]!.GetValue<string>(), target["wire_b"]!.GetValue<string>());
            JsonObject Conflict(string code) => new() { ["code"] = code, ["at"] = new JsonArray(p.Item1, p.Item2), ["wire_a"] = aId, ["wire_b"] = bId };
            if (!used.Add(aId) | !used.Add(bId) || wires.Count(w => w.Id == aId) != 1 || wires.Count(w => w.Id == bId) != 1)
            {
                conflicts.Add(Conflict("CROSS_WIRE_SHARED"));
                continue;
            }
            var a = wires.Single(w => w.Id == aId).V;
            var b = wires.Single(w => w.Id == bId).V;
            var (segA, segB) = (target["segment_a"]!.GetValue<int>(), target["segment_b"]!.GetValue<int>());
            var (aS, aE, bS, bE) = (a[segA - 1], a[segA], b[segB - 1], b[segB]);
            if (!Orthogonal(aS, aE) || !Orthogonal(bS, bE))
            {
                conflicts.Add(Conflict("CROSS_NOT_ORTHOGONAL"));
                continue;
            }
            var da = Unit(aS, aE);
            var db = Unit(bS, bE);
            (long X, long Y)? q = Length(p, aE) > grid ? Step(p, da, grid) : Length(p, aS) > grid ? Step(p, (-da.X, -da.Y), grid) : null;
            if (q is not { } tee || Length(p, bE) < grid)
            {
                conflicts.Add(Conflict("CROSS_NO_ROOM"));
                continue;
            }
            var jog1 = Step(tee, db, grid);
            var jog2 = Step(p, db, grid);
            var keep = b.Take(segB).Append(p).ToArray();
            var add = new[] { tee, jog1, jog2 }.Concat(b.Skip(jog2 == bE ? segB + 1 : segB)).ToArray();
            var jog = new[] { tee, jog1, jog2, bE };
            var touches = wires.Where(w => w.Id != aId && w.Id != bId).Any(w => w.V.Any(v => SchCoordRoundCore.OnAnySegment(v, jog)) || jog.Skip(1).Any(v => SchCoordRoundCore.OnAnySegment(v, w.V)))
                || jog.Skip(1).Take(2).Any(v => SchCoordRoundCore.OnAnySegment(v, a));
            if (touches)
            {
                conflicts.Add(Conflict("CROSS_NEW_TOUCH"));
                continue;
            }
            splits.Add((bId, segB, keep, add));
            addJunctions.Add(tee);
        }
        if (conflicts.Count > 0)
        {
            var refused = Refuse(422, "CROSS_CONFLICTS", null);
            refused["conflicts"] = conflicts;
            return refused;
        }
        result["status"] = targets.Count == 0 ? "noop" : "apply";
        result["add_junctions"] = new JsonArray(addJunctions.Select(j => (JsonNode)Pair(j)).ToArray());
        result["remove_junctions"] = new JsonArray(removeJunctions.Select(j => (JsonNode)j).ToArray());
        result["splits"] = new JsonArray(splits.Select(s => (JsonNode)new JsonObject { ["wire"] = s.Wire, ["segment"] = s.Segment, ["keep"] = Vertices(s.Keep), ["add"] = Vertices(s.Add), ["style"] = Style(input, s.Wire) }).ToArray());
        var expectedWires = wires.Where(w => splits.All(s => s.Wire != w.Id)).Select(w => w.V).Concat(splits.SelectMany(s => new[] { s.Keep, s.Add })).Select(Key).Order(StringComparer.Ordinal);
        var expectedJunctions = Junctions(input).Where(j => !removeJunctions.Contains(j.Id)).Select(j => (j.X, j.Y)).Concat(addJunctions).Select(j => Key([j])).Order(StringComparer.Ordinal);
        // split_t: the new wire carries the source wire's colour and line width (readback-checked by Verify).
        var styles = new JsonArray(splits.Select(s => (Split: s, Style: Style(input, s.Wire))).Where(t => t.Style is not null)
            .Select(t => (JsonNode)new JsonObject { ["wire"] = Key(t.Split.Add), ["color"] = t.Style!["color"]!.GetValue<long>(), ["line_width"] = t.Style["line_width"]!.GetValue<long>() }).ToArray());
        result["expected"] = new JsonObject { ["wires"] = Strings(expectedWires), ["junctions"] = Strings(expectedJunctions), ["styles"] = styles };
        return result;
    }

    /// <summary><c>{ expected: { wires, junctions, styles? }, readback: { wires, junctions } }</c> -> multiset differences plus,
    /// per expected style, the new wire's read-back colour/line width (<c>new_wires</c>) and any that differ (<c>style_mismatches</c>).</summary>
    public static JsonObject Verify(JsonObject input)
    {
        var expected = input["expected"]!.AsObject();
        var readback = input["readback"]!.AsObject();
        var wires = SchCoordRoundCore.Wires(readback).Select(w => Key(w.V)).ToList();
        var junctions = Junctions(readback).Select(j => Key([(j.X, j.Y)])).ToList();
        var (missingWires, extraWires) = Diff(expected["wires"]!.AsArray().Select(n => n!.GetValue<string>()).ToList(), wires);
        var (missingJunctions, extraJunctions) = Diff(expected["junctions"]!.AsArray().Select(n => n!.GetValue<string>()).ToList(), junctions);
        var newWires = new JsonArray();
        var mismatches = new JsonArray();
        foreach (var style in (expected["styles"]?.AsArray() ?? []).Select(n => n!.AsObject()))
        {
            var key = style["wire"]!.GetValue<string>();
            var (color, width) = (style["color"]!.GetValue<long>(), style["line_width"]!.GetValue<long>());
            foreach (var node in (readback["wires"]?.AsArray() ?? []).Select(n => n!.AsObject()).Where(w => Key(SchCoordRoundCore.Wires(new JsonObject { ["wires"] = new JsonArray(w.DeepClone()) })[0].V) == key))
            {
                var row = new JsonObject { ["wire"] = key, ["color"] = node["color"]?.GetValue<long>(), ["line_width"] = node["line_width"]?.GetValue<long>(), ["source_color"] = color, ["source_line_width"] = width };
                newWires.Add(row);
                if (node["color"]?.GetValue<long>() != color || node["line_width"]?.GetValue<long>() != width)
                    mismatches.Add(row.DeepClone());
            }
        }
        return new JsonObject
        {
            ["ok"] = missingWires.Count + extraWires.Count + missingJunctions.Count + extraJunctions.Count + mismatches.Count == 0,
            ["missing_wires"] = Strings(missingWires), ["extra_wires"] = Strings(extraWires),
            ["missing_junctions"] = Strings(missingJunctions), ["extra_junctions"] = Strings(extraJunctions),
            ["new_wires"] = newWires, ["style_mismatches"] = mismatches,
        };
    }

    private static (List<string> Missing, List<string> Extra) Diff(List<string> expected, List<string> actual)
    {
        var extra = new List<string>(actual);
        var missing = new List<string>();
        foreach (var item in expected)
            if (!extra.Remove(item))
                missing.Add(item);
        return (missing, extra);
    }

    private static List<(string Id, long X, long Y)> Junctions(JsonObject input) =>
        (input["junctions"]?.AsArray() ?? []).Select(n => (n!["id"]?.GetValue<string>() ?? "", n["x"]!.GetValue<long>(), n["y"]!.GetValue<long>())).ToList();

    private static JsonObject Refuse(int http, string code, JsonObject? details)
    {
        var refused = new JsonObject { ["status"] = "refused", ["http"] = http, ["code"] = code };
        if (details is not null)
            refused["details"] = details;
        return refused;
    }

    private static bool Orthogonal((long X, long Y) s, (long X, long Y) e) => (s.X == e.X) != (s.Y == e.Y);

    private static (long X, long Y) Unit((long X, long Y) s, (long X, long Y) e) => (Math.Sign(e.X - s.X), Math.Sign(e.Y - s.Y));

    private static (long X, long Y) Step((long X, long Y) p, (long X, long Y) unit, long grid) => (p.X + unit.X * grid, p.Y + unit.Y * grid);

    private static long Length((long X, long Y) p, (long X, long Y) q) => Math.Abs(q.X - p.X) + Math.Abs(q.Y - p.Y);

    private static string Key((long X, long Y)[] vertices) => string.Join(";", vertices.Select(v => $"{v.X},{v.Y}"));

    private static JsonArray Pair((long X, long Y) p) => [p.X, p.Y];

    /// <summary><c>{ color, line_width }</c> of the input wire <paramref name="id"/> when it carries both, else null.</summary>
    private static JsonObject? Style(JsonObject input, string id)
    {
        var wire = (input["wires"]?.AsArray() ?? []).Select(n => n!.AsObject()).Single(w => w["id"]?.GetValue<string>() == id);
        return wire["color"] is null || wire["line_width"] is null ? null
            : new JsonObject { ["color"] = wire["color"]!.GetValue<long>(), ["line_width"] = wire["line_width"]!.GetValue<long>() };
    }

    private static JsonArray Vertices((long X, long Y)[] v) => new(v.Select(p => (JsonNode)Pair(p)).ToArray());

    private static JsonArray Strings(IEnumerable<string> items) => new(items.Select(i => (JsonNode)i).ToArray());
}
