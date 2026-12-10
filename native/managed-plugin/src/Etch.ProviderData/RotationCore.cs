using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Optimize Selected Rotations, SDK-free. Every named part tries the rotations current + k * steps (90 or 45
/// degrees, counter-clockwise about its origin) and keeps the one with the smallest ratsnest length: the sum over its
/// netted pins of the straight distance to the nearest pin of the same net on another part. Ties keep the current
/// rotation (a candidate must be shorter by more than 1 nm). Parts are revisited in designator order with the others at
/// their newest rotation until a pass changes nothing (at most MaxPasses), so a re-plan after apply has no moves.
/// Locked, unknown and duplicate designators are refused; locations and sides never change.</summary>
public static class RotationCore
{
    public const string PlanSchema = "etch.pcb.components.rotation.plan/v1";
    public const int MaxPasses = 16;

    public sealed class RotationException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    sealed record Pin(string Net, double Rx, double Ry);
    sealed class Part
    {
        public required string Designator, Side;
        public required long X, Y, Rotation;
        public required Pin[] Pins;     // offsets from the origin at the current rotation
        public bool Locked;
        public long Delta;              // planned rotation change in micro-degrees
        public IEnumerable<(string Net, double X, double Y)> At(long delta)
        {
            var a = delta / 1_000_000d * Math.PI / 180d;
            double c = Math.Round(Math.Cos(a), 12), s = Math.Round(Math.Sin(a), 12);
            return Pins.Select(pin => (pin.Net, X + pin.Rx * c - pin.Ry * s, Y + pin.Rx * s + pin.Ry * c));
        }
        public (double X, double Y) PinAt(Pin pin, long delta)
        {
            if (delta == 0)
                return (X + pin.Rx, Y + pin.Ry);
            var a = delta / 1_000_000d * Math.PI / 180d;
            double c = Math.Round(Math.Cos(a), 12), s = Math.Round(Math.Sin(a), 12);
            return (X + pin.Rx * c - pin.Ry * s, Y + pin.Rx * s + pin.Ry * c);
        }
    }

    /// <summary>Input: components [{designator, at_nm, rotation_udeg, side, locked, pins [{pin, net, at_nm}]}], designators,
    /// steps (90 | 45, default 90), objective (ratsnest_length), native_sha256. Output: per-part lengths before/after,
    /// moves (changed parts only, from/to pose), totals, passes, converged and the plan hash.</summary>
    public static JsonObject Plan(JsonObject input)
    {
        var steps = input["steps"]?.GetValue<int>() ?? 90;
        if (steps != 90 && steps != 45)
            throw new RotationException("ROT_STEP_INVALID", "steps is 90 or 45 (degrees).");
        var objective = input["objective"]?.GetValue<string>() ?? "ratsnest_length";
        if (objective != "ratsnest_length")
            throw new RotationException("ROT_OBJECTIVE_UNSUPPORTED", "objective is ratsnest_length.");
        var parts = new Dictionary<string, Part>(StringComparer.Ordinal);
        foreach (var row in (input["components"] as JsonArray ?? throw new RotationException("ROT_COMPONENTS_REQUIRED", "components is required.")).OfType<JsonObject>())
        {
            var at = row["at_nm"]!.AsArray();
            long x = at[0]!.GetValue<long>(), y = at[1]!.GetValue<long>();
            var pins = (row["pins"] as JsonArray ?? []).OfType<JsonObject>().Select(pin =>
            {
                var p = pin["at_nm"]!.AsArray();
                return new Pin(pin["net"]?.GetValue<string>() ?? "", p[0]!.GetValue<long>() - x, p[1]!.GetValue<long>() - y);
            }).Where(pin => pin.Net.Length != 0 && !pin.Net.Equals("No Net", StringComparison.OrdinalIgnoreCase)).ToArray();
            parts[row["designator"]!.GetValue<string>()] = new Part
            {
                Designator = row["designator"]!.GetValue<string>(), Side = row["side"]?.GetValue<string>() ?? "top", X = x, Y = y,
                Rotation = row["rotation_udeg"]?.GetValue<long>() ?? 0, Pins = pins, Locked = row["locked"]?.GetValue<bool>() ?? false
            };
        }
        var names = (input["designators"] as JsonArray ?? []).Select(node => node!.GetValue<string>()).ToArray();
        if (names.Length == 0)
            throw new RotationException("ROT_DESIGNATORS_REQUIRED", "name at least one part (designators or selection).");
        var duplicate = names.GroupBy(name => name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new RotationException("ROT_DESIGNATOR_DUPLICATE", duplicate.Key);
        var missing = names.Where(name => !parts.ContainsKey(name)).ToArray();
        if (missing.Length != 0)
            throw new RotationException("ROT_COMPONENT_NOT_FOUND", string.Join(", ", missing));
        var locked = names.Where(name => parts[name].Locked).ToArray();
        if (locked.Length != 0)
            throw new RotationException("ROT_COMPONENT_LOCKED", $"{string.Join(", ", locked)} locked; locked parts are never rotated.");

        var byNet = new Dictionary<string, List<(Part Part, Pin Pin)>>(StringComparer.Ordinal);
        foreach (var part in parts.Values)
            foreach (var pin in part.Pins)
            {
                if (!byNet.TryGetValue(pin.Net, out var list))
                    byNet[pin.Net] = list = [];
                list.Add((part, pin));
            }
        var ordered = names.Order(StringComparer.Ordinal).Select(name => parts[name]).ToArray();
        var before = ordered.ToDictionary(part => part.Designator, part => Length(part, 0, byNet));
        var step = steps * 1_000_000L;
        var passes = 0;
        var converged = false;
        while (passes < MaxPasses && !converged)
        {
            passes++;
            converged = true;
            foreach (var part in ordered)
            {
                var best = part.Delta;
                var bestLength = Length(part, part.Delta, byNet);
                for (var k = 0; k < 360 / steps; k++)
                {
                    var delta = PlacementPlanCore.Normalize(k * step);
                    var length = Length(part, delta, byNet);
                    if (length < bestLength - 1)
                        (best, bestLength) = (delta, length);
                }
                if (best != part.Delta)
                    (part.Delta, converged) = (best, false);
            }
        }

        JsonObject Pose(Part part, long delta) => new()
        {
            ["at_nm"] = new JsonArray(part.X, part.Y), ["rotation_udeg"] = PlacementPlanCore.Normalize(part.Rotation + delta), ["side"] = part.Side
        };
        var rows = new JsonArray();
        var moves = new JsonArray();
        long totalBefore = 0, totalAfter = 0;
        foreach (var part in ordered)
        {
            long lengthBefore = (long)Math.Round(before[part.Designator]), lengthAfter = (long)Math.Round(Length(part, part.Delta, byNet));
            (totalBefore, totalAfter) = (totalBefore + lengthBefore, totalAfter + lengthAfter);
            var changed = part.Delta != 0;
            rows.Add(new JsonObject
            {
                ["designator"] = part.Designator, ["rotation_before_udeg"] = PlacementPlanCore.Normalize(part.Rotation),
                ["rotation_after_udeg"] = PlacementPlanCore.Normalize(part.Rotation + part.Delta),
                ["length_before_nm"] = lengthBefore, ["length_after_nm"] = lengthAfter, ["changed"] = changed
            });
            if (changed)
                moves.Add(new JsonObject { ["designator"] = part.Designator, ["from"] = Pose(part, 0), ["to"] = Pose(part, part.Delta) });
        }
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["native_sha256"] = input["native_sha256"]?.DeepClone(),
            ["objective"] = objective,
            ["steps"] = steps,
            ["designators"] = new JsonArray(ordered.Select(part => (JsonNode?)part.Designator).ToArray()),
            ["parts"] = rows,
            ["moves"] = moves,
            ["total_length_before_nm"] = totalBefore,
            ["total_length_after_nm"] = totalAfter,
            ["passes"] = passes,
            ["converged"] = converged,
            ["rotation_sense"] = "counter-clockwise about the component origin, as Altium's rotation field"
        };
        plan["plan_hash"] = PlanHash(plan);
        return plan;
    }

    public static string PlanHash(JsonObject plan)
    {
        var body = new JsonObject();
        foreach (var field in new[] { "schema", "native_sha256", "objective", "steps", "designators", "moves" })
            body[field] = plan[field]?.DeepClone();
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString()))).ToLowerInvariant();
    }

    /// <summary>Ratsnest length of one part at a planned rotation change, the other parts at their newest delta.</summary>
    static double Length(Part part, long delta, Dictionary<string, List<(Part Part, Pin Pin)>> byNet)
    {
        var total = 0d;
        foreach (var (net, x, y) in part.At(delta))
        {
            var nearest = double.PositiveInfinity;
            foreach (var (other, pin) in byNet[net])
                if (!ReferenceEquals(other, part))
                {
                    var (ox, oy) = other.PinAt(pin, other.Delta);
                    nearest = Math.Min(nearest, Math.Sqrt((x - ox) * (x - ox) + (y - oy) * (y - oy)));
                }
            if (!double.IsPositiveInfinity(nearest))
                total += nearest;
        }
        return total;
    }
}
