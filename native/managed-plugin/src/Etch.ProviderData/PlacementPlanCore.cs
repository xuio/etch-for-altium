using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>Deterministic placement proposal for pcb.placement.plan, free of the Altium SDK so it runs under unit test.
/// Input: the region (room or rectangle polygon), board outline, keepout boxes, grid, courtyard gap and every component
/// with its pose, lock, courtyard points and pins (world nanometres at the current pose). Movable = requested, unlocked,
/// on the region side. Greedy placement in connectivity order on the grid (decoupling capacitors right after their IC,
/// pulled to the IC pin on the shared net), then pairwise swaps while the ratsnest length drops. Courtyards never overlap
/// (gap), every courtyard stays inside the region and the board outline, keepouts are obstacles, locked and unrequested
/// components never move. Output: component pose edits for design.pcb.plan/apply plus a score.</summary>
public static class PlacementPlanCore
{
    public const string Schema = "org.etch.pcb-placement-plan";
    public const string Version = "1.0.0";
    public const int MaxCandidatesPerRotation = 40000;
    public const long LatticeToleranceNm = 5;
    /// <summary>A connector opens to one side when its 3D body (else its courtyard) extends past its pin field by at least this
    /// much on that side and by this much more than on any other side.</summary>
    public const long OpeningMinNm = 500_000;
    /// <summary>A room counts as touching a board edge when it reaches the edge line within this distance.</summary>
    public const long EdgeTouchToleranceNm = 50_000;
    /// <summary>Default connector designator prefixes: the drawing profile's symbol.designator_prefixes.connector_prefixes.</summary>
    public static readonly string[] DefaultConnectorPrefixes = ["J", "P", "CN"];
    static readonly Regex GroundNet = new("^(A|D|P|S|C)?(GND|VSS|0V)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public sealed class PlanException(string code, string message) : Exception(message) { public string Code { get; } = code; }

    sealed record Pin(string Name, string Net, long Rx, long Ry);
    sealed class Part
    {
        public required string Designator, Address, Side;
        public required long X, Y, Rotation;     // current pose (nm, microdegrees)
        public required long[] Rel;              // courtyard box relative to the origin, footprint frame (rotation 0)
        public required Pin[] Pins;              // pin offsets relative to the origin, footprint frame (rotation 0)
        public long[]? Body;                     // 3D body box relative to the origin, footprint frame (null: none)
        public bool Movable, Locked, Requested;
        public bool Connector;                   // connector by designator prefix or by the caller's list
        public int[]? Opening;                   // connector mating direction in the footprint frame (unit axis vector); null = unknown
        public long Front;                       // body (else courtyard) extent along Opening from the origin, footprint frame
        public bool OnEdge;                      // placed with its opening on a board edge (connector_placement edge)
        public long NX, NY, NDelta;              // planned pose: origin and rotation delta (microdegrees, multiple of 90 degrees)
    }

    /// <summary>An axis-parallel board outline segment that the region reaches: outward normal (N), the edge line along the
    /// normal (Line = edge coordinate projected on N), the span along the edge shared with the region box, and the clip line
    /// (projected on N) up to which a connector courtyard counts for the region and outline checks.</summary>
    sealed record Edge(int Nx, int Ny, long Line, long Lo, long Hi, long Clip);

    public static JsonObject Build(JsonObject input)
    {
        var region = Polygon(input["region"]?["vertices_nm"] as JsonArray, "region.vertices_nm")
            ?? throw new PlanException("PLACEMENT_REGION_REQUIRED", "A room or a rectangle is required.");
        var outline = Polygon(input["board_outline_nm"] as JsonArray, "board_outline_nm");
        var keepouts = (input["keepouts_nm"] as JsonArray ?? []).Select(value => Box(value, "keepouts_nm")).ToArray();
        var grid = Long(input, "grid_nm", 500_000);
        var gap = Long(input, "gap_nm", 0);
        var origin = input["grid_origin_nm"] is { } originNode ? Point(originNode, "grid_origin_nm") : [0L, 0L];
        if (grid <= 0 || gap < 0)
            throw new PlanException("PLACEMENT_PARAMETERS_INVALID", "grid_nm must be positive and gap_nm not negative.");
        var side = input["side"]?.GetValue<string>() ?? "top";
        var rotations = input["rotations"]?.GetValue<string>() ?? "any";
        if (rotations is not ("any" or "keep"))
            throw new PlanException("PLACEMENT_PARAMETERS_INVALID", "rotations is any or keep.");
        var connectorPlacement = input["connector_placement"]?.GetValue<string>() ?? "edge";
        if (connectorPlacement is not ("edge" or "free"))
            throw new PlanException("PLACEMENT_PARAMETERS_INVALID", "connector_placement is edge or free.");
        var edgeOffset = Long(input, "connector_edge_offset_nm", 0);
        var connectorNames = (input["connectors"] as JsonArray)?.Select(value => value!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var prefixes = (input["connector_prefixes"] as JsonArray)?.Select(value => value!.GetValue<string>()).ToArray() ?? DefaultConnectorPrefixes;
        var parts = (input["components"] as JsonArray ?? []).Select(value => ParsePart(value!.AsObject(), side)).ToList();
        foreach (var part in parts)
        {
            part.Connector = connectorNames?.Contains(part.Designator) ?? IsConnectorDesignator(part.Designator, prefixes);
            if (part.Connector)
                (part.Opening, part.Front) = OpeningOf(part);
            part.OnEdge = part.Connector && part.Movable && part.Opening is not null && connectorPlacement == "edge";
        }
        var duplicate = parts.GroupBy(part => part.Designator, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new PlanException("PLACEMENT_DESIGNATOR_AMBIGUOUS", duplicate.Key);
        var movable = parts.Where(part => part.Movable).ToList();
        var regionBox = Bounds(region);
        var edges = outline is null ? [] : Edges(outline, regionBox);
        var nets = parts.SelectMany(part => part.Pins.Select(pin => pin.Net)).Where(net => net.Length > 0)
            .GroupBy(net => net, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var decoupling = Decoupling(parts, movable);

        double before = Ratsnest(parts, false), overlapsBefore = Overlaps(parts, gap, false);
        var placed = parts.Where(part => !part.Movable).ToList();
        foreach (var part in parts)
            (part.NX, part.NY, part.NDelta) = (part.X, part.Y, 0);
        var unplaced = new List<string>();
        var reasons = new JsonObject();
        var proposed = input["proposed"] as JsonObject;
        // Connectors that open to one side go first: their poses are the most constrained (opening on a board edge
        // the room reaches, flush), and the rest of the circuit is then placed around them.
        foreach (var part in proposed is null ? movable.Where(part => part.OnEdge).OrderBy(part => part.Designator, StringComparer.Ordinal).ToArray() : [])
        {
            var best = BestOnEdge(part, placed, keepouts, region, outline, edges, edgeOffset, grid, origin, gap, rotations, decoupling, nets, regionBox);
            if (best is null)
            {
                unplaced.Add(part.Designator);
                reasons[part.Designator] = edges.Length == 0 ? "connector_not_on_edge" : "connector_edge_blocked";
                continue;
            }
            (part.NX, part.NY, part.NDelta) = best.Value;
            placed.Add(part);
        }
        foreach (var part in proposed is null ? Order(movable.Where(part => !part.OnEdge).ToList(), placed, decoupling) : [])
        {
            var best = Best(part, placed, keepouts, region, regionBox, outline, grid, origin, gap, rotations, decoupling, nets);
            if (best is null) { unplaced.Add(part.Designator); reasons[part.Designator] = "no_room"; continue; }
            (part.NX, part.NY, part.NDelta) = best.Value;
            placed.Add(part);
        }
        if (proposed is not null)
            foreach (var part in movable)
                if (proposed[part.Designator] is JsonObject pose)
                {
                    var at = Point(pose["at_nm"], part.Designator + ".proposed.at_nm");
                    (part.NX, part.NY, part.NDelta) = (at[0], at[1], Normalize((pose["rotation_udeg"]?.GetValue<long>() ?? part.Rotation) - part.Rotation));
                }
        var swaps = 0;
        if (unplaced.Count == 0 && proposed is null)
            swaps = Swap(movable.Where(part => !part.OnEdge).ToList(), parts, keepouts, region, outline, grid, gap, decoupling);
        var result = new JsonObject
        {
            ["schema"] = Schema,
            ["version"] = Version,
            ["mode"] = proposed is null ? "planner" : "native",
            ["region"] = input["region"]?.DeepClone(),
            ["parameters"] = new JsonObject { ["grid_nm"] = grid, ["grid_origin_nm"] = new JsonArray(origin[0], origin[1]), ["gap_nm"] = gap, ["rotations"] = rotations, ["side"] = side,
                ["connector_placement"] = connectorPlacement, ["connector_edge_offset_nm"] = edgeOffset },
            ["decoupling"] = new JsonArray(decoupling.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (JsonNode?)new JsonObject
            {
                ["capacitor"] = pair.Key, ["ic"] = pair.Value.Ic, ["net"] = pair.Value.Net, ["ic_pin"] = pair.Value.IcPin
            }).ToArray()),
            ["locked_not_moved"] = new JsonArray(parts.Where(part => part.Requested && part.Locked).Select(part => (JsonNode?)part.Designator).ToArray()),
            ["other_side_not_moved"] = new JsonArray(parts.Where(part => part.Requested && !part.Locked && part.Side != side).Select(part => (JsonNode?)part.Designator).ToArray())
        };
        if (unplaced.Count != 0)
        {
            result["status"] = "infeasible";
            result["unplaced"] = new JsonArray(unplaced.Select(value => (JsonNode?)value).ToArray());
            result["reasons"] = reasons;
            result["connectors"] = Connectors(parts, false, edges, edgeOffset);
            result["moves"] = new JsonArray();
            result["score"] = new JsonObject { ["ratsnest_before_mm"] = Mm(before), ["overlaps_before"] = (int)overlapsBefore };
            return result;
        }
        // Stability: an already legal placement that the plan does not beat by more than 1 % stays as it is, so planning
        // the applied result again proposes no change.
        if (proposed is null && CurrentIsLegal(movable, parts, keepouts, region, outline, grid, origin, gap, edges, edgeOffset)
            && Total(parts, decoupling, true) >= Total(parts, decoupling, false) * 0.99 - 1)
            foreach (var part in movable)
                (part.NX, part.NY, part.NDelta) = (part.X, part.Y, 0);
        var moves = new JsonArray();
        var unchanged = new JsonArray();
        foreach (var part in movable.OrderBy(part => part.Designator, StringComparer.Ordinal))
        {
            var rotation = Normalize(part.Rotation + part.NDelta);
            if (part.NX == part.X && part.NY == part.Y && rotation == part.Rotation) { unchanged.Add(part.Designator); continue; }
            moves.Add(new JsonObject
            {
                ["designator"] = part.Designator,
                ["address"] = part.Address,
                ["from"] = new JsonObject { ["at_nm"] = new JsonArray(part.X, part.Y), ["rotation_udeg"] = part.Rotation },
                ["to"] = new JsonObject { ["at_nm"] = new JsonArray(part.NX, part.NY), ["rotation_udeg"] = rotation }
            });
        }
        var after = Ratsnest(parts, true);
        if (proposed?["$arranged"] is { } arranged)
            result["native_arranged"] = arranged.GetValue<bool>();
        result["status"] = moves.Count == 0 ? "no-change" : "planned";
        result["connectors"] = Connectors(parts, true, edges, edgeOffset);
        result["moves"] = moves;
        result["unchanged"] = unchanged;
        result["score"] = new JsonObject
        {
            ["ratsnest_before_mm"] = Mm(before),
            ["ratsnest_after_mm"] = Mm(after),
            ["overlaps_before"] = (int)overlapsBefore,
            ["overlaps_after"] = (int)Overlaps(parts, gap, true),
            ["outside_region_after"] = movable.Count(part => !Inside(Fitted(part, true, edges, edgeOffset), region, null)),
            ["swaps"] = swaps
        };
        return result;
    }

    // ---------- input ----------

    static Part ParsePart(JsonObject row, string side)
    {
        var designator = row["designator"]?.GetValue<string>() ?? throw new PlanException("PLACEMENT_INPUT_INVALID", "designator");
        var at = Point(row["at_nm"], designator + ".at_nm");
        var rotation = Normalize(row["rotation_udeg"]?.GetValue<long>() ?? 0);
        var points = (row["courtyard_points_nm"] as JsonArray ?? []).Select(value => Point(value, designator + ".courtyard_points_nm")).ToArray();
        if (points.Length < 2)
            throw new PlanException("PLACEMENT_COURTYARD_MISSING", designator);
        var rel = points.Select(point => Unrotate(point[0] - at[0], point[1] - at[1], rotation)).ToArray();
        var pins = (row["pins"] as JsonArray ?? []).Select(value =>
        {
            var pin = value!.AsObject();
            var p = Point(pin["at_nm"], designator + ".pins.at_nm");
            var r = Unrotate(p[0] - at[0], p[1] - at[1], rotation);
            return new Pin(pin["pin"]?.GetValue<string>() ?? "", pin["net"]?.GetValue<string>() ?? "", r[0], r[1]);
        }).OrderBy(pin => pin.Name, StringComparer.Ordinal).ThenBy(pin => pin.Rx).ThenBy(pin => pin.Ry).ToArray();
        var body = (row["body_points_nm"] as JsonArray ?? []).Select(value => Point(value, designator + ".body_points_nm"))
            .Select(point => Unrotate(point[0] - at[0], point[1] - at[1], rotation)).ToArray();
        var partSide = row["side"]?.GetValue<string>() ?? "top";
        var requested = row["move"]?.GetValue<bool>() ?? false;
        var locked = row["locked"]?.GetValue<bool>() ?? false;
        return new Part
        {
            Designator = designator, Address = row["address"]?.GetValue<string>() ?? "", Side = partSide,
            X = at[0], Y = at[1], Rotation = rotation,
            Rel = [rel.Min(p => p[0]), rel.Min(p => p[1]), rel.Max(p => p[0]), rel.Max(p => p[1])],
            Body = body.Length < 2 ? null : [body.Min(p => p[0]), body.Min(p => p[1]), body.Max(p => p[0]), body.Max(p => p[1])],
            Pins = pins, Requested = requested, Locked = locked, Movable = requested && !locked && partSide == side
        };
    }

    static long[][]? Polygon(JsonArray? vertices, string field)
    {
        if (vertices is null || vertices.Count == 0)
            return null;
        var points = vertices.Select(value => Point(value, field)).ToArray();
        if (points.Length < 3)
            throw new PlanException("PLACEMENT_INPUT_INVALID", field + " needs at least 3 vertices");
        return points;
    }

    static long[] Point(JsonNode? value, string field)
    {
        if (value is not JsonArray array || array.Count != 2)
            throw new PlanException("PLACEMENT_INPUT_INVALID", field);
        return [array[0]!.GetValue<long>(), array[1]!.GetValue<long>()];
    }

    static long[] Box(JsonNode? value, string field)
    {
        if (value is not JsonArray array || array.Count != 4)
            throw new PlanException("PLACEMENT_INPUT_INVALID", field);
        var v = array.Select(item => item!.GetValue<long>()).ToArray();
        return [Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3])];
    }

    static long Long(JsonObject input, string field, long fallback) => input[field] is { } node ? node.GetValue<long>() : fallback;

    // ---------- geometry ----------

    public static long Normalize(long udeg) => ((udeg % 360_000_000) + 360_000_000) % 360_000_000;

    /// <summary>Rotate by -rotation (exact for multiples of 90 degrees).</summary>
    static long[] Unrotate(long x, long y, long rotation) => Rotate(x, y, Normalize(-rotation));

    static long[] Rotate(long x, long y, long rotation)
    {
        switch (Normalize(rotation))
        {
            case 0: return [x, y];
            case 90_000_000: return [-y, x];
            case 180_000_000: return [-x, -y];
            case 270_000_000: return [y, -x];
        }
        var radians = rotation / 1_000_000d * Math.PI / 180d;
        var (sin, cos) = Math.SinCos(radians);
        return [(long)Math.Round(x * cos - y * sin), (long)Math.Round(x * sin + y * cos)];
    }

    static long[] RotateBox(long[] box, long delta)
    {
        var a = Rotate(box[0], box[1], delta);
        var b = Rotate(box[2], box[3], delta);
        return [Math.Min(a[0], b[0]), Math.Min(a[1], b[1]), Math.Max(a[0], b[0]), Math.Max(a[1], b[1])];
    }

    /// <summary>Absolute rotation of the pose: Rel and pin offsets are stored at rotation 0 (footprint frame).</summary>
    static long Turn(Part part, bool planned) => planned ? Normalize(part.Rotation + part.NDelta) : part.Rotation;

    static long[] World(Part part, bool planned)
    {
        var (x, y) = planned ? (part.NX, part.NY) : (part.X, part.Y);
        var box = RotateBox(part.Rel, Turn(part, planned));
        return [box[0] + x, box[1] + y, box[2] + x, box[3] + y];
    }

    static IEnumerable<(long X, long Y, string Net)> PinsWorld(Part part, bool planned)
    {
        var (x, y) = planned ? (part.NX, part.NY) : (part.X, part.Y);
        var turn = Turn(part, planned);
        foreach (var pin in part.Pins)
        {
            var r = Rotate(pin.Rx, pin.Ry, turn);
            yield return (r[0] + x, r[1] + y, pin.Net);
        }
    }

    public static bool Overlap(long[] a, long[] b, long gap) =>
        a[0] < b[2] + gap && b[0] < a[2] + gap && a[1] < b[3] + gap && b[1] < a[3] + gap;

    static long[] Bounds(long[][] polygon) =>
        [polygon.Min(p => p[0]), polygon.Min(p => p[1]), polygon.Max(p => p[0]), polygon.Max(p => p[1])];

    /// <summary>The box lies inside the polygon (boundary counts as inside) and, when given, inside the outline.</summary>
    public static bool Inside(long[] box, long[][] polygon, long[][]? outline)
    {
        foreach (var shape in outline is null ? new[] { polygon } : [polygon, outline])
        {
            long[][] corners = [[box[0], box[1]], [box[2], box[1]], [box[2], box[3]], [box[0], box[3]]];
            if (!corners.All(corner => Contains(shape, corner[0], corner[1])))
                return false;
            for (var index = 0; index < shape.Length; index++)
                if (CrossesInterior(shape[index], shape[(index + 1) % shape.Length], box))
                    return false;
        }
        return true;
    }

    static bool Contains(long[][] polygon, long x, long y)
    {
        var inside = false;
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
        {
            long xi = polygon[i][0], yi = polygon[i][1], xj = polygon[j][0], yj = polygon[j][1];
            if (OnSegment(xi, yi, xj, yj, x, y))
                return true;
            if ((yi > y) != (yj > y))
            {
                var cross = (double)(xj - xi) * (y - yi) / (yj - yi) + xi;
                if (x < cross)
                    inside = !inside;
            }
        }
        return inside;
    }

    static bool OnSegment(long ax, long ay, long bx, long by, long x, long y) =>
        (double)(bx - ax) * (y - ay) - (double)(by - ay) * (x - ax) == 0
        && Math.Min(ax, bx) <= x && x <= Math.Max(ax, bx) && Math.Min(ay, by) <= y && y <= Math.Max(ay, by);

    /// <summary>The segment passes through the open interior of the box (Liang-Barsky clip against the open box).</summary>
    static bool CrossesInterior(long[] a, long[] b, long[] box)
    {
        double t0 = 0, t1 = 1, dx = b[0] - a[0], dy = b[1] - a[1];
        bool Clip(double p, double q)
        {
            if (p == 0) return q > 0;
            var r = q / p;
            if (p < 0) { if (r >= t1) return false; if (r > t0) t0 = r; }
            else { if (r <= t0) return false; if (r < t1) t1 = r; }
            return true;
        }
        if (!(Clip(-dx, a[0] - box[0]) && Clip(dx, box[2] - a[0]) && Clip(-dy, a[1] - box[1]) && Clip(dy, box[3] - a[1])))
            return false;
        if (t1 - t0 <= 1e-12)
            return false;
        var mx = a[0] + dx * (t0 + t1) / 2;
        var my = a[1] + dy * (t0 + t1) / 2;
        return mx > box[0] && mx < box[2] && my > box[1] && my < box[3];
    }

    // ---------- connectivity ----------

    sealed record Decap(string Ic, string Net, string IcPin, long Rx, long Ry);

    /// <summary>A movable two-pin capacitor with one pin on a ground net and the other on a net that an IC (U*, 3+ pins)
    /// also uses: the capacitor belongs to that IC's pin. Ties: an IC that is placed in the same plan, then the IC with most pins,
    /// then the lowest designator.</summary>
    static Dictionary<string, Decap> Decoupling(List<Part> parts, List<Part> movable)
    {
        var result = new Dictionary<string, Decap>(StringComparer.Ordinal);
        foreach (var cap in movable.Where(part => part.Designator.StartsWith('C') && part.Pins.Length == 2))
        {
            var ground = cap.Pins.Where(pin => GroundNet.IsMatch(pin.Net)).ToArray();
            if (ground.Length != 1)
                continue;
            var supply = cap.Pins.Single(pin => !ReferenceEquals(pin, ground[0])).Net;
            if (supply.Length == 0)
                continue;
            var ic = parts.Where(part => part.Designator.StartsWith('U') && part.Pins.Length >= 3 && part.Pins.Any(pin => pin.Net == supply))
                .OrderByDescending(part => part.Movable).ThenByDescending(part => part.Pins.Length).ThenBy(part => part.Designator, StringComparer.Ordinal).FirstOrDefault();
            if (ic is null)
                continue;
            var pin = ic.Pins.First(value => value.Net == supply);
            result[cap.Designator] = new Decap(ic.Designator, supply, pin.Name, pin.Rx, pin.Ry);
        }
        return result;
    }

    /// <summary>ICs and large parts first; then the part with most connections to what is placed; a decoupling capacitor
    /// follows its IC. Fully deterministic (designator ordinal tie-break).</summary>
    static IEnumerable<Part> Order(List<Part> movable, List<Part> fixedParts, Dictionary<string, Decap> decoupling)
    {
        var remaining = movable.OrderBy(part => part.Designator, StringComparer.Ordinal).ToList();
        var placedNets = new HashSet<string>(fixedParts.SelectMany(part => part.Pins.Select(pin => pin.Net)).Where(net => net.Length > 0 && !GroundNet.IsMatch(net)), StringComparer.Ordinal);
        while (remaining.Count > 0)
        {
            var next = remaining.Where(part => !decoupling.ContainsKey(part.Designator) || !remaining.Any(other => other.Designator == decoupling[part.Designator].Ic))
                .OrderByDescending(part => part.Pins.Count(pin => placedNets.Contains(pin.Net)))
                .ThenByDescending(part => part.Pins.Length)
                .ThenByDescending(part => (part.Rel[2] - part.Rel[0]) * (double)(part.Rel[3] - part.Rel[1]))
                .ThenBy(part => part.Designator, StringComparer.Ordinal).First();
            foreach (var part in new[] { next }.Concat(remaining.Where(part => decoupling.TryGetValue(part.Designator, out var d) && d.Ic == next.Designator)).ToArray())
            {
                remaining.Remove(part);
                foreach (var pin in part.Pins.Where(pin => pin.Net.Length > 0 && !GroundNet.IsMatch(pin.Net)))
                    placedNets.Add(pin.Net);
                yield return part;
            }
        }
    }

    /// <summary>Cost of one part at its planned pose against the placed parts: for every pin, the Manhattan distance to the
    /// nearest placed pin of the same net (weighted 1/(pins-1); ground nets weigh 0.1); a decoupling capacitor adds 4x the
    /// distance from its supply pin to its IC pin; a connector (J, P, CN, X + digit) is pulled to the nearest region edge; a
    /// part with no placed neighbour is pulled to the region centre.</summary>
    static double Cost(Part part, List<Part> placed, Dictionary<string, Decap> decoupling, Dictionary<string, int> nets, long[] centre, long[] region)
    {
        double cost = 0;
        var connected = false;
        foreach (var pin in PinsWorld(part, true))
        {
            if (pin.Net.Length == 0 || nets[pin.Net] < 2)
                continue;
            var nearest = double.MaxValue;
            foreach (var other in placed)
                foreach (var q in PinsWorld(other, true))
                    if (q.Net == pin.Net)
                        nearest = Math.Min(nearest, Math.Abs(q.X - pin.X) + (double)Math.Abs(q.Y - pin.Y));
            if (nearest == double.MaxValue)
                continue;
            connected = true;
            cost += nearest * (GroundNet.IsMatch(pin.Net) ? 0.1 : 1.0 / (nets[pin.Net] - 1));
        }
        if (decoupling.TryGetValue(part.Designator, out var decap) && placed.FirstOrDefault(other => other.Designator == decap.Ic) is { } ic)
        {
            var target = Rotate(decap.Rx, decap.Ry, Turn(ic, true));
            var supply = PinsWorld(part, true).First(pin => pin.Net == decap.Net);
            cost += 4 * (Math.Abs(supply.X - (target[0] + ic.NX)) + (double)Math.Abs(supply.Y - (target[1] + ic.NY)));
        }
        var box = World(part, true);
        if (part.Connector && !part.OnEdge)
            cost += 2.0 * Math.Min(Math.Min(box[0] - region[0], region[2] - box[2]), Math.Min(box[1] - region[1], region[3] - box[3]));
        var spread = Math.Abs((box[0] + box[2]) / 2 - centre[0]) + (double)Math.Abs((box[1] + box[3]) / 2 - centre[1]);
        return cost + (connected ? 0.05 : 1.0) * spread;
    }

    static (long, long, long)? Best(Part part, List<Part> placed, long[][] keepouts, long[][] region, long[] regionBox, long[][]? outline,
        long grid, long[] origin, long gap, string rotations, Dictionary<string, Decap> decoupling, Dictionary<string, int> nets)
    {
        var centre = new[] { (regionBox[0] + regionBox[2]) / 2, (regionBox[1] + regionBox[3]) / 2 };
        // Candidate rotations are absolute (0, 90, 180, 270 degrees; bottom side: current and current + 180), so the result does
        // not depend on the pose a part had before the plan.
        long[] absolute = rotations == "keep" ? [part.Rotation] : part.Side == "bottom" ? [part.Rotation, Normalize(part.Rotation + 180_000_000)]
            : part.Rotation % 90_000_000 == 0 ? [0, 90_000_000, 180_000_000, 270_000_000] : [part.Rotation, 0, 90_000_000, 180_000_000, 270_000_000];
        var deltas = absolute.Distinct().OrderBy(value => value).Select(value => Normalize(value - part.Rotation)).ToArray();
        (double Cost, long X, long Y, long Delta)? best = null;
        foreach (var delta in deltas)
        {
            var rel = RotateBox(part.Rel, Normalize(part.Rotation + delta));
            // Origin range that keeps the courtyard inside the region box, on the grid.
            var x0 = origin[0] + Ceil(regionBox[0] - rel[0] - origin[0], grid); var x1 = origin[0] + Floor(regionBox[2] - rel[2] - origin[0], grid);
            var y0 = origin[1] + Ceil(regionBox[1] - rel[1] - origin[1], grid); var y1 = origin[1] + Floor(regionBox[3] - rel[3] - origin[1], grid);
            if (x0 > x1 || y0 > y1)
                continue;
            var step = grid;
            while (((x1 - x0) / step + 1) * ((y1 - y0) / step + 1) > MaxCandidatesPerRotation)
                step += grid;
            for (var y = y0; y <= y1; y += step)
                for (var x = x0; x <= x1; x += step)
                {
                    var box = new[] { rel[0] + x, rel[1] + y, rel[2] + x, rel[3] + y };
                    if (placed.Any(other => Overlap(box, World(other, true), gap)) || keepouts.Any(keepout => Overlap(box, keepout, 0))
                        || !Inside(box, region, outline))
                        continue;
                    (part.NX, part.NY, part.NDelta) = (x, y, delta);
                    var cost = Cost(part, placed, decoupling, nets, centre, regionBox) + (Normalize(part.Rotation + delta) == 0 ? 0 : 1);
                    if (best is null || cost < best.Value.Cost - 1e-6)
                        best = (cost, x, y, delta);
                }
        }
        return best is null ? null : (best.Value.X, best.Value.Y, best.Value.Delta);
    }

    // ---------- connectors on the board edge ----------

    static readonly (int X, int Y, string Name)[] Directions = [(1, 0, "+x"), (0, 1, "+y"), (-1, 0, "-x"), (0, -1, "-y")];

    public static bool IsConnectorDesignator(string designator, IEnumerable<string> prefixes) =>
        prefixes.Any(prefix => designator.Length > prefix.Length && designator.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && char.IsAsciiDigit(designator[prefix.Length]));

    /// <summary>Mating direction of a connector in its footprint frame: the side where the 3D body (else the courtyard) reaches
    /// furthest past the pin field (USB, RJ45, right-angle headers and jacks: the mouth is ahead of the pads). Unknown when no
    /// side wins by OpeningMinNm (vertical headers, symmetric bodies). Front = the body's extent along that side.</summary>
    static (int[]?, long) OpeningOf(Part part)
    {
        if (part.Pins.Length == 0)
            return (null, 0);
        var b = part.Body ?? part.Rel;
        long px1 = part.Pins.Min(pin => pin.Rx), py1 = part.Pins.Min(pin => pin.Ry), px2 = part.Pins.Max(pin => pin.Rx), py2 = part.Pins.Max(pin => pin.Ry);
        long[] reach = [b[2] - px2, b[3] - py2, px1 - b[0], py1 - b[1]];
        long[] front = [b[2], b[3], -b[0], -b[1]];
        var order = Enumerable.Range(0, 4).OrderByDescending(index => reach[index]).ToArray();
        if (reach[order[0]] < OpeningMinNm || reach[order[0]] - reach[order[1]] < OpeningMinNm)
            return (null, 0);
        return ([Directions[order[0]].X, Directions[order[0]].Y], front[order[0]]);
    }

    static string DirectionName(int x, int y) => Directions.First(d => d.X == x && d.Y == y).Name;

    /// <summary>Axis-parallel outline segments that the region box reaches (within EdgeTouchToleranceNm) from the board side,
    /// with a shared span along the edge. Outline arcs and slanted segments are not edges for connectors.</summary>
    static Edge[] Edges(long[][] outline, long[] rb)
    {
        double area = 0;
        for (var i = 0; i < outline.Length; i++)
        {
            var (a, b) = (outline[i], outline[(i + 1) % outline.Length]);
            area += (double)a[0] * b[1] - (double)b[0] * a[1];
        }
        var orientation = area > 0 ? 1 : -1;
        var edges = new List<Edge>();
        for (var i = 0; i < outline.Length; i++)
        {
            var (a, b) = (outline[i], outline[(i + 1) % outline.Length]);
            int nx, ny; long line, lo, hi;
            if (a[0] == b[0] && a[1] != b[1]) { nx = Math.Sign(b[1] - a[1]) * orientation; ny = 0; line = a[0] * nx; lo = Math.Max(Math.Min(a[1], b[1]), rb[1]); hi = Math.Min(Math.Max(a[1], b[1]), rb[3]); }
            else if (a[1] == b[1] && a[0] != b[0]) { nx = 0; ny = -Math.Sign(b[0] - a[0]) * orientation; line = a[1] * ny; lo = Math.Max(Math.Min(a[0], b[0]), rb[0]); hi = Math.Min(Math.Max(a[0], b[0]), rb[2]); }
            else continue;
            // Region extent along the outward normal (outer) and against it (inner, the board side).
            long outer = nx > 0 ? rb[2] : nx < 0 ? -rb[0] : ny > 0 ? rb[3] : -rb[1];
            long inner = nx > 0 ? rb[0] : nx < 0 ? -rb[2] : ny > 0 ? rb[1] : -rb[3];
            if (hi > lo && inner < line && outer >= line - EdgeTouchToleranceNm)
                edges.Add(new Edge(nx, ny, line, lo, hi, Math.Min(line, outer)));
        }
        return edges.ToArray();
    }

    /// <summary>The courtyard part beyond the edge clip line does not count for the region and outline checks: a flush
    /// connector's courtyard (and a mouth that overhangs by design) may reach past the board edge.</summary>
    static long[] Clip(long[] box, Edge edge) => (edge.Nx, edge.Ny) switch
    {
        (1, _) => [box[0], box[1], Math.Min(box[2], edge.Clip), box[3]],
        (-1, _) => [Math.Max(box[0], -edge.Clip), box[1], box[2], box[3]],
        (_, 1) => [box[0], box[1], box[2], Math.Min(box[3], edge.Clip)],
        _ => [box[0], Math.Max(box[1], -edge.Clip), box[2], box[3]]
    };

    /// <summary>The edge an edge connector sits flush on at its (planned or current) pose: its opening faces the edge's outward
    /// normal and its front lies edgeOffset inside the edge line (within the lattice tolerance).</summary>
    static Edge? EdgeOf(Part part, bool planned, Edge[] edges, long edgeOffset)
    {
        if (part.Opening is null)
            return null;
        var (x, y) = planned ? (part.NX, part.NY) : (part.X, part.Y);
        var facing = Rotate(part.Opening[0], part.Opening[1], Turn(part, planned));
        foreach (var edge in edges)
            if (facing[0] == edge.Nx && facing[1] == edge.Ny && Math.Abs(x * edge.Nx + y * edge.Ny - (edge.Line - edgeOffset - part.Front)) <= 2 * LatticeToleranceNm)
                return edge;
        return null;
    }

    /// <summary>Courtyard box used for the region and outline checks: an edge connector's box clipped at its edge.</summary>
    static long[] Fitted(Part part, bool planned, Edge[] edges, long edgeOffset) =>
        part.OnEdge && EdgeOf(part, planned, edges, edgeOffset) is { } edge ? Clip(World(part, planned), edge) : World(part, planned);

    static bool RotationAllowed(Part part, long turn, string rotations) =>
        rotations == "keep" ? turn == part.Rotation
        : part.Side == "bottom" ? turn == part.Rotation || turn == Normalize(part.Rotation + 180_000_000)
        : true;

    /// <summary>Best flush pose of an edge connector: for every edge the region reaches, the rotation that turns the opening
    /// outward, the origin that puts the front edgeOffset inside the edge line, and every grid position along the shared span;
    /// legal = no courtyard overlap (gap), off keepouts, the clipped courtyard inside the region and the outline.</summary>
    static (long, long, long)? BestOnEdge(Part part, List<Part> placed, long[][] keepouts, long[][] region, long[][]? outline, Edge[] edges, long edgeOffset,
        long grid, long[] origin, long gap, string rotations, Dictionary<string, Decap> decoupling, Dictionary<string, int> nets, long[] regionBox)
    {
        var centre = new[] { (regionBox[0] + regionBox[2]) / 2, (regionBox[1] + regionBox[3]) / 2 };
        (double Cost, long X, long Y, long Delta)? best = null;
        foreach (var edge in edges)
        {
            var turn = new long[] { 0, 90_000_000, 180_000_000, 270_000_000 }.FirstOrDefault(value =>
            {
                var r = Rotate(part.Opening![0], part.Opening[1], value);
                return r[0] == edge.Nx && r[1] == edge.Ny;
            }, -1);
            if (turn < 0 || !RotationAllowed(part, turn, rotations))
                continue;
            var delta = Normalize(turn - part.Rotation);
            var rel = RotateBox(part.Rel, turn);
            var perp = edge.Line - edgeOffset - part.Front;
            var vertical = edge.Nx != 0;
            var axis = vertical ? 1 : 0;
            var t0 = origin[axis] + Ceil(edge.Lo - (vertical ? rel[1] : rel[0]) - origin[axis], grid);
            var t1 = origin[axis] + Floor(edge.Hi - (vertical ? rel[3] : rel[2]) - origin[axis], grid);
            for (var t = t0; t <= t1; t += grid)
            {
                (part.NX, part.NY, part.NDelta) = vertical ? (perp * edge.Nx, t, delta) : (t, perp * edge.Ny, delta);
                var box = World(part, true);
                if (placed.Any(other => Overlap(box, World(other, true), gap)) || keepouts.Any(keepout => Overlap(box, keepout, 0))
                    || !Inside(Clip(box, edge), region, outline))
                    continue;
                var cost = Cost(part, placed, decoupling, nets, centre, regionBox);
                if (best is null || cost < best.Value.Cost - 1e-6)
                    best = (cost, part.NX, part.NY, delta);
            }
        }
        return best is null ? null : (best.Value.X, best.Value.Y, best.Value.Delta);
    }

    static JsonArray Connectors(List<Part> parts, bool planned, Edge[] edges, long edgeOffset) =>
        new(parts.Where(part => part.Connector && part.Requested).OrderBy(part => part.Designator, StringComparer.Ordinal).Select(part =>
        {
            var row = new JsonObject
            {
                ["designator"] = part.Designator,
                ["opening"] = part.Opening is null ? null : DirectionName(part.Opening[0], part.Opening[1]),
                ["placement"] = !part.Movable ? "not-moved" : part.OnEdge ? "edge" : part.Opening is null ? "opening-unknown" : "free"
            };
            if (planned && EdgeOf(part, true, edges, edgeOffset) is { } edge)
            {
                row["edge_normal"] = DirectionName(edge.Nx, edge.Ny);
                row["edge_line_nm"] = edge.Line * (edge.Nx + edge.Ny);
            }
            return (JsonNode?)row;
        }).ToArray());

    static long Ceil(long value, long grid) => (long)Math.Ceiling(value / (double)grid) * grid;
    static long Floor(long value, long grid) => (long)Math.Floor(value / (double)grid) * grid;

    /// <summary>Pairwise swap of two movable parts (each keeps its rotation; the courtyard centres trade places, snapped to
    /// the grid: both origins shift by the same grid multiple) while the total ratsnest plus decoupling term drops.</summary>
    static int Swap(List<Part> movable, List<Part> parts, long[][] keepouts, long[][] region, long[][]? outline, long grid, long gap, Dictionary<string, Decap> decoupling)
    {
        var swaps = 0;
        var ordered = movable.OrderBy(part => part.Designator, StringComparer.Ordinal).ToArray();
        for (var pass = 0; pass < 4; pass++)
        {
            var improved = false;
            for (var i = 0; i < ordered.Length; i++)
                for (var j = i + 1; j < ordered.Length; j++)
                {
                    Part a = ordered[i], b = ordered[j];
                    var current = Total(parts, decoupling);
                    var (ax, ay, bx, by) = (a.NX, a.NY, b.NX, b.NY);
                    var boxA = World(a, true); var boxB = World(b, true);
                    // Move each origin so the courtyard centre lands on the other's centre.
                    long dax = (long)Math.Round(((boxB[0] + boxB[2]) / 2 - (boxA[0] + boxA[2]) / 2) / (double)grid) * grid;
                    long day = (long)Math.Round(((boxB[1] + boxB[3]) / 2 - (boxA[1] + boxA[3]) / 2) / (double)grid) * grid;
                    if (dax == 0 && day == 0)
                        continue;
                    (a.NX, a.NY, b.NX, b.NY) = (ax + dax, ay + day, bx - dax, by - day);
                    var legal = new[] { a, b }.All(part =>
                    {
                        var box = World(part, true);
                        return Inside(box, region, outline) && !keepouts.Any(keepout => Overlap(box, keepout, 0))
                            && !parts.Any(other => !ReferenceEquals(other, part) && Overlap(box, World(other, true), gap));
                    });
                    if (legal && Total(parts, decoupling) < current - 1e-6) { swaps++; improved = true; }
                    else (a.NX, a.NY, b.NX, b.NY) = (ax, ay, bx, by);
                }
            if (!improved)
                break;
        }
        return swaps;
    }

    static bool CurrentIsLegal(List<Part> movable, List<Part> parts, long[][] keepouts, long[][] region, long[][]? outline, long grid, long[] origin, long gap,
        Edge[] edges, long edgeOffset) =>
        movable.All(part =>
        {
            // Boxes shrink by the lattice tolerance: Altium's coordinate rounding may move a placed part a few nanometres.
            var box = Shrink(World(part, false));
            bool onGrid;
            if (part.OnEdge)
            {
                // An edge connector is legal only flush on an edge it opens to; on the grid along that edge only.
                var edge = EdgeOf(part, false, edges, edgeOffset);
                if (edge is null)
                    return false;
                onGrid = edge.Nx != 0 ? OnGrid(part.Y - origin[1], grid) : OnGrid(part.X - origin[0], grid);
                if (!onGrid || keepouts.Any(keepout => Overlap(box, keepout, 0)) || !Inside(Shrink(Clip(World(part, false), edge)), region, outline))
                    return false;
                return !parts.Any(other => !ReferenceEquals(other, part) && other.Side == part.Side && Overlap(box, Shrink(World(other, false)), gap));
            }
            return OnGrid(part.X - origin[0], grid) && OnGrid(part.Y - origin[1], grid) && Inside(box, region, outline)
                && !keepouts.Any(keepout => Overlap(box, keepout, 0))
                && !parts.Any(other => !ReferenceEquals(other, part) && other.Side == part.Side && Overlap(box, Shrink(World(other, false)), gap));
        });

    static long[] Shrink(long[] box) =>
        [box[0] + LatticeToleranceNm, box[1] + LatticeToleranceNm, box[2] - LatticeToleranceNm, box[3] - LatticeToleranceNm];

    /// <summary>On the grid within Altium's coordinate lattice rounding (a few nanometres).</summary>
    static bool OnGrid(long value, long grid)
    {
        var rest = ((value % grid) + grid) % grid;
        return rest <= LatticeToleranceNm || grid - rest <= LatticeToleranceNm;
    }

    static double Total(List<Part> parts, Dictionary<string, Decap> decoupling, bool planned = true)
    {
        var total = Ratsnest(parts, planned);
        foreach (var (cap, decap) in decoupling)
        {
            var part = parts.First(value => value.Designator == cap);
            var ic = parts.First(value => value.Designator == decap.Ic);
            var target = Rotate(decap.Rx, decap.Ry, Turn(ic, planned));
            var supply = PinsWorld(part, planned).First(pin => pin.Net == decap.Net);
            var (icx, icy) = planned ? (ic.NX, ic.NY) : (ic.X, ic.Y);
            total += 4 * (Math.Abs(supply.X - (target[0] + icx)) + (double)Math.Abs(supply.Y - (target[1] + icy)));
        }
        return total;
    }

    /// <summary>Sum over nets with 2+ pins of the Manhattan minimum spanning tree length (nm).</summary>
    public static double Ratsnest(IEnumerable<(long X, long Y, string Net)> pins) =>
        pins.Where(pin => pin.Net.Length > 0).GroupBy(pin => pin.Net, StringComparer.Ordinal).Sum(group => Mst(group.ToArray()));

    static double Ratsnest(List<Part> parts, bool planned) => Ratsnest(parts.SelectMany(part => PinsWorld(part, planned)));

    static double Mst((long X, long Y, string Net)[] pins)
    {
        if (pins.Length < 2)
            return 0;
        var inTree = new bool[pins.Length];
        var distance = Enumerable.Repeat(double.MaxValue, pins.Length).ToArray();
        distance[0] = 0;
        double total = 0;
        for (var round = 0; round < pins.Length; round++)
        {
            var next = -1;
            for (var i = 0; i < pins.Length; i++)
                if (!inTree[i] && (next < 0 || distance[i] < distance[next]))
                    next = i;
            inTree[next] = true;
            total += distance[next];
            for (var i = 0; i < pins.Length; i++)
                if (!inTree[i])
                    distance[i] = Math.Min(distance[i], Math.Abs(pins[i].X - pins[next].X) + (double)Math.Abs(pins[i].Y - pins[next].Y));
        }
        return total;
    }

    static double Overlaps(List<Part> parts, long gap, bool planned)
    {
        var count = 0;
        for (var i = 0; i < parts.Count; i++)
            for (var j = i + 1; j < parts.Count; j++)
                if ((parts[i].Movable || parts[j].Movable) && parts[i].Side == parts[j].Side && Overlap(World(parts[i], planned), World(parts[j], planned), gap))
                    count++;
        return count;
    }

    static double Mm(double nm) => Math.Round(nm / 1_000_000d, 3);
}
