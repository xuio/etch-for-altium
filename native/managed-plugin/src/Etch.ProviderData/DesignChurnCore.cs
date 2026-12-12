using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// The unrelated-resource retention check of a PcbDoc board-state apply, without the Altium SDK: which observed
/// resources changed outside the operation set, which of those changes are only the moved components' own footprint
/// copper, and a bounded, property-level description of the rest for the caller.
/// </summary>
public static class DesignChurnCore
{
    /// <summary>Most changed resources described in full; the rest are counted.</summary>
    public const int MaxChanges = 16;
    /// <summary>Most changed JSON pointers listed per resource; the rest are counted.</summary>
    public const int MaxPointers = 8;
    /// <summary>Longest rendered before/after value (compact JSON), in characters.</summary>
    public const int MaxValueChars = 120;

    /// <summary>The correlation keys of the components the operation set touches (their own footprint primitives are
    /// tagged with this key: route segments and footprint keepouts).</summary>
    public static HashSet<string> OperationComponentKeys(IReadOnlyDictionary<string, JsonObject> observed, IEnumerable<string> operationAddresses)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var address in operationAddresses)
        {
            if (!address.StartsWith("pcb/component/", StringComparison.Ordinal) || !observed.TryGetValue(address, out var resource))
                continue;
            if (resource["spec"]?["source_link"]?["correlation_key"] is JsonValue value && value.TryGetValue<string>(out var key) && key.Length > 0)
                keys.Add(key);
        }
        return keys;
    }

    /// <summary>The placement fields of a component resource: a change to any of them moves the part (and Altium
    /// re-places it, dragging and splitting the board tracks connected to its pads).</summary>
    public static readonly string[] PlacementFields = ["at_nm", "rotation_udeg", "side"];

    /// <summary>True when the desired component spec places the part where the observed spec has it (same
    /// <see cref="PlacementFields"/>): such an operation only changes the lock flag and must not re-place the part or
    /// enter the moved set (a lock-only apply re-placing the part split connected tracks = UNRELATED_BOARD_CHURN).</summary>
    public static bool PlacementUnchanged(JsonObject? desired, JsonObject? observed)
        => desired is not null && observed is not null
           && PlacementFields.All(field => JsonNode.DeepEquals(desired[field], observed[field]));

    /// <summary>The component key of a route segment that is a footprint primitive, or null for board routing.</summary>
    public static string? SegmentComponentKey(JsonNode? segment)
        => segment?["altium"]?["component_key"] is JsonValue value && value.TryGetValue<string>(out var key) && key.Length > 0 ? key : null;

    /// <summary>The component key of a resource that is a footprint primitive (a footprint keepout), or null.</summary>
    public static string? ResourceComponentKey(JsonObject? resource)
        => resource?["altium"]?["component_key"] is JsonValue value && value.TryGetValue<string>(out var key) && key.Length > 0 ? key : null;

    /// <summary>True when every present side of a change is a footprint primitive of a moved component (it moves, or is
    /// re-minted under a new address, with its component).</summary>
    public static bool OwnedByMovedComponent(JsonObject? before, JsonObject? after, IReadOnlySet<string> componentKeys)
    {
        if (componentKeys.Count == 0 || (before is null && after is null))
            return false;
        return (before is null || ResourceComponentKey(before) is { } a && componentKeys.Contains(a))
               && (after is null || ResourceComponentKey(after) is { } b && componentKeys.Contains(b));
    }

    /// <summary>A clone of <paramref name="resource"/> without the route segments owned by <paramref name="componentKeys"/>
    /// (null in, null out; non-route resources come back unchanged).</summary>
    public static JsonObject? WithoutComponentSegments(JsonObject? resource, IReadOnlySet<string> componentKeys)
    {
        if (resource is null)
            return null;
        var copy = resource.DeepClone().AsObject();
        if (componentKeys.Count == 0 || copy["schema"]?.GetValue<string>() != "org.etch.pcb-route-geometry" || copy["segments"] is not JsonArray segments)
            return copy;
        for (var index = segments.Count - 1; index >= 0; index--)
            if (SegmentComponentKey(segments[index]) is { } key && componentKeys.Contains(key))
                segments.RemoveAt(index);
        return copy;
    }

    /// <summary>Split the resources whose retention hash changed outside <paramref name="affected"/> into the moved
    /// components' own footprint copper (expected) and real churn. <paramref name="hash"/> is the caller's retention
    /// hash (it removes <c>ignore_changes</c> paths).</summary>
    public static (string[] Expected, string[] Unrelated) Classify(IReadOnlyDictionary<string, JsonObject> before, IReadOnlyDictionary<string, JsonObject> after,
        IReadOnlySet<string> affected, IReadOnlySet<string> componentKeys, Func<JsonObject, string> hash)
    {
        var (expected, unrelated, _) = Classify(before, after, affected, componentKeys, [], hash);
        return (expected, unrelated);
    }

    /// <summary>A pad of a moved component at one of its positions (before or after the move), board coordinates.</summary>
    public sealed record PadArea(string ComponentKey, string NetName, string Layer, long XNm, long YNm, long SizeXNm, long SizeYNm, double RotationDeg)
    {
        public static PadArea FromJson(JsonObject row) => new(
            row["component_key"]!.GetValue<string>(), row["net_name"]!.GetValue<string>(), row["layer"]?.GetValue<string>() ?? "Multi-Layer",
            row["x_nm"]!.GetValue<long>(), row["y_nm"]!.GetValue<long>(), row["size_x_nm"]!.GetValue<long>(), row["size_y_nm"]!.GetValue<long>(),
            row["rotation_deg"]?.GetValue<double>() ?? 0d);
    }

    /// <summary>An expected route change on a moved component's own pad net (listed in the apply receipt).</summary>
    /// <remarks><see cref="Collinear"/> counts the added/removed segments a collinear re-split explains (CHURN-2).</remarks>
    /// <remarks><see cref="Dragged"/> counts the segments away from the moved pads that only drifted within
    /// <see cref="DragToleranceNm"/> (CHURN-3); <see cref="MaxDeviationNm"/> is their largest deviation (0 when none).</remarks>
    public sealed record PadNetChange(string Address, string NetName, int Reidentified, int Added, int Removed, int Collinear = 0,
        int Dragged = 0, long MaxDeviationNm = 0)
    {
        public JsonObject ToJson() => new()
        {
            ["address"] = Address, ["net_name"] = NetName, ["reidentified"] = Reidentified, ["added"] = Added, ["removed"] = Removed,
            ["collinear"] = Collinear
        };

        /// <summary>The kind of dependent change: <c>dragged</c> (copper away from the moved pads drifted within
        /// tolerance), <c>pad_drag</c> (only segments touching the moved pads or a collinear re-split changed) or
        /// <c>re_id</c> (identical geometry, new ids).</summary>
        public string ChangeKind => Dragged > 0 ? "dragged" : Added + Removed > 0 ? "pad_drag" : "re_id";

        /// <summary>One <c>dependent_changes</c> row (receipt, reply and the ProviderDataCli design-churn output).</summary>
        public JsonObject DependentJson() => new()
        {
            ["address"] = Address, ["net_name"] = NetName, ["change_kind"] = ChangeKind, ["max_deviation_nm"] = MaxDeviationNm,
            ["dragged"] = Dragged, ["added"] = Added, ["removed"] = Removed
        };
    }

    /// <summary>Distance beyond a pad's shape within which a segment endpoint still touches it (0.01 mm).</summary>
    public const long PadToleranceNm = 10_000;

    /// <summary>CHURN-3: on a moved part's pad net, copper away from the moved pads counts as dragged (re-segmented by
    /// Altium, not moved) when every changed segment matches one on the other side within this distance (ends, arc
    /// centre and radius, via centre) and the total length of the changed segments differs by at most this (0.05 mm).</summary>
    public const long DragToleranceNm = 50_000;

    /// <summary><see cref="Classify(IReadOnlyDictionary{string, JsonObject}, IReadOnlyDictionary{string, JsonObject}, IReadOnlySet{string}, IReadOnlySet{string}, Func{JsonObject, string})"/>
    /// plus the board routing Altium drags with a moved part: on a route whose net is a pad net of a moved component
    /// (<paramref name="pads"/> of components in <paramref name="componentKeys"/>), the segment geometry is compared as a
    /// multiset (ids ignored). Pure re-IDs are expected; added/removed segments are expected only when each touches a
    /// moved pad (old or new position, pad shape + <see cref="PadToleranceNm"/>, same layer or a multi-layer pad / via).
    /// Before that test, tracks of the same layer, width and attributes that share an endpoint on one line (within
    /// <see cref="PadToleranceNm"/>) are merged on both sides, so a collinear re-split or merge is a re-ID (CHURN-2).
    /// Changed segments that touch no moved pad are expected only as drag drift (CHURN-3, <see cref="DragDeviation"/>:
    /// one-to-one within <see cref="DragToleranceNm"/>, same total length within <see cref="DragToleranceNm"/>) and are
    /// counted in <see cref="PadNetChange.Dragged"/>. Every other change stays unrelated.</summary>
    public static (string[] Expected, string[] Unrelated, PadNetChange[] PadNet) Classify(IReadOnlyDictionary<string, JsonObject> before,
        IReadOnlyDictionary<string, JsonObject> after, IReadOnlySet<string> affected, IReadOnlySet<string> componentKeys,
        IReadOnlyList<PadArea> pads, Func<JsonObject, string> hash, IDictionary<string, string>? failedChecks = null)
    {
        var expected = new List<string>();
        var unrelated = new List<string>();
        var padNet = new List<PadNetChange>();
        var moved = pads.Where(item => componentKeys.Contains(item.ComponentKey)).ToArray();
        foreach (var address in before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (affected.Contains(address))
                continue;
            var a = before.GetValueOrDefault(address);
            var b = after.GetValueOrDefault(address);
            if (a is not null && b is not null && hash(a) == hash(b))
                continue;
            string? failed = null;
            if (a is not null && b is not null && hash(WithoutComponentSegments(a, componentKeys)!) == hash(WithoutComponentSegments(b, componentKeys)!))
                expected.Add(address);
            else if (OwnedByMovedComponent(a, b, componentKeys))
                expected.Add(address);
            else if (a is not null && b is not null && PadNetChangeOf(address, a, b, before, after, componentKeys, moved, out failed) is { } change)
            {
                expected.Add(address);
                padNet.Add(change);
            }
            else
            {
                unrelated.Add(address);
                if (failedChecks is not null)
                    failedChecks[address] = failed ?? "pad_net";
            }
        }
        return (expected.ToArray(), unrelated.ToArray(), padNet.ToArray());
    }

    private const string RouteSchema = "org.etch.pcb-route-geometry";

    /// <summary>The expected pad-net change of route <paramref name="address"/>, or null when it is not a moved pad net
    /// or one of its added/removed segments does not touch a moved pad.</summary>
    private static PadNetChange? PadNetChangeOf(string address, JsonObject a, JsonObject b, IReadOnlyDictionary<string, JsonObject> before,
        IReadOnlyDictionary<string, JsonObject> after, IReadOnlySet<string> componentKeys, PadArea[] moved, out string? failed)
    {
        failed = "pad_net";
        if (moved.Length == 0 || a["schema"]?.GetValue<string>() != RouteSchema || b["schema"]?.GetValue<string>() != RouteSchema
            || !address.StartsWith("pcb/route/", StringComparison.Ordinal))
            return null;
        var netAddress = "pcb/net/" + address["pcb/route/".Length..];
        var netName = (before.GetValueOrDefault(netAddress) ?? after.GetValueOrDefault(netAddress))?["spec"]?["net_name"]?.GetValue<string>();
        if (netName is null)
            return null;
        var pads = moved.Where(item => item.NetName == netName).ToArray();
        if (pads.Length == 0)
            return null;
        var old = Segments(WithoutComponentSegments(a, componentKeys)!);
        var now = Segments(WithoutComponentSegments(b, componentKeys)!);
        var removed = Subtract(old, now);
        var added = Subtract(now, old);
        var mergedOld = MergeCollinear(old);
        var mergedNow = MergeCollinear(now);
        var mergedRemoved = Subtract(mergedOld, mergedNow);
        var mergedAdded = Subtract(mergedNow, mergedOld);
        // CHURN-3: the changed copper away from the moved pads must be the same copper within DragToleranceNm.
        var awayRemoved = mergedRemoved.Where(segment => !pads.Any(item => Touches(segment, item))).ToList();
        var awayAdded = mergedAdded.Where(segment => !pads.Any(item => Touches(segment, item))).ToList();
        var deviation = 0L;
        if (awayRemoved.Count != 0 || awayAdded.Count != 0)
        {
            // CHURN-4: Altium may re-cut that copper n:m (merge/split segments, drop a fillet); then the union geometry decides.
            if (DragDeviation(awayRemoved, awayAdded) is { } drift)
                deviation = drift;
            else if (UnionDeviation(awayRemoved, awayAdded, out failed) is { } union)
                deviation = union;
            else
                return null;
        }
        failed = null;
        var oldIds = old.Select(item => item.Segment["id"]?.ToJsonString()).ToHashSet(StringComparer.Ordinal);
        var reidentified = now.Count(item => !oldIds.Contains(item.Segment["id"]?.ToJsonString())) - added.Count;
        var collinear = Math.Max(0, removed.Count + added.Count - mergedRemoved.Count - mergedAdded.Count);
        return new PadNetChange(address, netName, Math.Max(0, reidentified), added.Count, removed.Count, collinear, awayRemoved.Count, deviation);
    }

    /// <summary>H256 readback: the largest deviation (nm) between a route update's remove and add members when the
    /// add side is the same copper within <see cref="DragToleranceNm"/> (collinear re-split merged first, then the
    /// one-to-one drag matching, then the n:m union form); 0 when the merged sides are equal; null when they differ
    /// beyond tolerance. Used by DesignPlanCore.ConvergedAfterCreate for a written route's second plan.</summary>
    public static long? RouteDeltaDeviation(JsonArray removeMembers, JsonArray addMembers)
    {
        static List<(string Key, JsonObject Segment)> Rows(JsonArray members) =>
            members.OfType<JsonObject>().Select(segment => (GeometryKey(segment), segment)).ToList();
        var mergedOld = MergeCollinear(Rows(removeMembers));
        var mergedNow = MergeCollinear(Rows(addMembers));
        var removed = Subtract(mergedOld, mergedNow);
        var added = Subtract(mergedNow, mergedOld);
        if (removed.Count == 0 && added.Count == 0)
            return 0;
        return DragDeviation(removed, added) ?? UnionDeviation(removed, added, out _);
    }

    /// <summary>Geometry fields compared with <see cref="DragToleranceNm"/>; every other field must match exactly.</summary>
    private static readonly string[] DragGeometryFields = ["id", "union_id", "start_nm", "end_nm", "at_nm", "center_nm", "radius_nm", "start_angle_udeg", "end_angle_udeg"];

    /// <summary>The largest deviation (nm, rounded up) of a one-to-one matching of <paramref name="removed"/> onto
    /// <paramref name="added"/> (same kind, layer, width and other attributes; each pair within
    /// <see cref="DragToleranceNm"/>, closest candidate first, deterministic order) whose total lengths differ by at most
    /// <see cref="DragToleranceNm"/>; null when no such matching exists.</summary>
    private static long? DragDeviation(List<JsonObject> removed, List<JsonObject> added)
    {
        if (removed.Count != added.Count)
            return null;
        static string Attributes(JsonObject segment)
        {
            var copy = segment.DeepClone().AsObject();
            foreach (var name in DragGeometryFields)
                copy.Remove(name);
            return GeometryKey(copy);
        }
        var pool = added.Select(segment => (Attributes: Attributes(segment), Segment: segment)).ToList();
        var worst = 0d;
        foreach (var segment in removed.OrderBy(GeometryKey, StringComparer.Ordinal))
        {
            var attributes = Attributes(segment);
            var best = -1;
            var bestDeviation = double.MaxValue;
            for (var index = 0; index < pool.Count; index++)
                if (pool[index].Attributes == attributes && Deviation(segment, pool[index].Segment) is { } value && value < bestDeviation)
                    (best, bestDeviation) = (index, value);
            if (best < 0 || bestDeviation > DragToleranceNm + 0.5)
                return null;
            worst = Math.Max(worst, bestDeviation);
            pool.RemoveAt(best);
        }
        if (Math.Abs(removed.Sum(Length) - added.Sum(Length)) > DragToleranceNm + 0.5)
            return null;
        return (long)Math.Ceiling(worst - 1e-6);
    }

    /// <summary>Geometric distance of two segments of one kind: tracks = worse end (either direction); arcs = worst of
    /// centre, radius and end points (either direction); vias = centre; null for other kinds or missing fields.</summary>
    private static double? Deviation(JsonObject a, JsonObject b)
    {
        static double Distance((double X, double Y) p, (double X, double Y) q) => Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y));
        static double Pair((double X, double Y)[] p, (double X, double Y)[] q)
            => Math.Min(Math.Max(Distance(p[0], q[0]), Distance(p[1], q[1])), Math.Max(Distance(p[0], q[1]), Distance(p[1], q[0])));
        var kind = a["kind"]?.GetValue<string>();
        if (kind != b["kind"]?.GetValue<string>())
            return null;
        var endsA = Endpoints(a).ToArray();
        var endsB = Endpoints(b).ToArray();
        if (a["at_nm"] is JsonArray && b["at_nm"] is JsonArray && endsA.Length == 1 && endsB.Length == 1)
            return Distance(endsA[0], endsB[0]);
        if (kind == "track" && endsA.Length == 2 && endsB.Length == 2)
            return Pair(endsA, endsB);
        if (kind == "arc" && Point(a["center_nm"]) is { } ca && Point(b["center_nm"]) is { } cb && endsA.Length == 2 && endsB.Length == 2
            && a["radius_nm"] is JsonValue ra && b["radius_nm"] is JsonValue rb)
            return Math.Max(Math.Max(Distance(ca, cb), Math.Abs(ra.GetValue<long>() - rb.GetValue<long>())), Pair(endsA, endsB));
        return null;
    }

    /// <summary>CHURN-4: the n:m form of <see cref="DragDeviation"/>. Per attribute group (layer, width, net and other
    /// non-geometry fields; tracks and arcs together, vias apart) the removed and added copper must be the same union:
    /// Hausdorff distance (samples every 10 um against the exact segments) within <see cref="DragToleranceNm"/>
    /// (<c>union_geometry</c>), every free end (an end no other end of the group meets within <see cref="PadToleranceNm"/>)
    /// within <see cref="DragToleranceNm"/> of a free end on the other side (<c>free_ends</c>) and total length within
    /// <see cref="DragToleranceNm"/> (<c>total_length</c>); a group on one side only is <c>attributes</c>. Returns the
    /// largest distance (nm, rounded up) or null with <paramref name="failed"/> naming the failed check.</summary>
    private static long? UnionDeviation(List<JsonObject> removed, List<JsonObject> added, out string failed)
    {
        const double tolerance = DragToleranceNm + 0.5;
        static string Group(JsonObject segment)
        {
            var copy = segment.DeepClone().AsObject();
            foreach (var name in DragGeometryFields)
                copy.Remove(name);
            var kind = copy["kind"]?.GetValue<string>();
            copy.Remove("kind");
            return (kind == "via" ? "via|" : "path|") + GeometryKey(copy);
        }
        failed = "attributes";
        var groups = removed.Select(Group).ToHashSet(StringComparer.Ordinal);
        if (!groups.SetEquals(added.Select(Group)))
            return null;
        var worst = 0d;
        foreach (var group in groups.Order(StringComparer.Ordinal))
        {
            var a = removed.Where(segment => Group(segment) == group).ToList();
            var b = added.Where(segment => Group(segment) == group).ToList();
            failed = "union_geometry";
            if (a.Concat(b).Any(segment => Samples(segment) is null))
                return null;
            var hausdorff = Math.Max(Directed(a, b), Directed(b, a));
            if (hausdorff > tolerance)
                return null;
            failed = "free_ends";
            var freeA = FreeEnds(a);
            var freeB = FreeEnds(b);
            var ends = Math.Max(Nearest(freeA, freeB), Nearest(freeB, freeA));
            if (ends > tolerance)
                return null;
            failed = "total_length";
            if (Math.Abs(a.Sum(Length) - b.Sum(Length)) > tolerance)
                return null;
            worst = Math.Max(worst, Math.Max(hausdorff, ends));
        }
        failed = "";
        return (long)Math.Ceiling(worst - 1e-6);
    }

    private static double Directed(List<JsonObject> from, List<JsonObject> to)
        => from.SelectMany(segment => Samples(segment)!).Select(point => to.Min(segment => DistanceTo(point, segment))).DefaultIfEmpty(0d).Max();

    private static double Nearest(List<(double X, double Y)> from, List<(double X, double Y)> to)
        => from.Count == 0 ? 0d : to.Count == 0 ? double.MaxValue
            : from.Max(p => to.Min(q => Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y))));

    private static List<(double X, double Y)> FreeEnds(List<JsonObject> segments)
    {
        var ends = segments.Select((segment, index) => (Index: index, Kind: segment["kind"]?.GetValue<string>()))
            .Where(item => item.Kind is "track" or "arc")
            .SelectMany(item => Endpoints(segments[item.Index]).Select(point => (item.Index, Point: point))).ToList();
        return ends.Where(end => !ends.Any(other => other.Index != end.Index
                && Math.Sqrt((other.Point.X - end.Point.X) * (other.Point.X - end.Point.X) + (other.Point.Y - end.Point.Y) * (other.Point.Y - end.Point.Y)) <= PadToleranceNm + 0.5))
            .Select(end => end.Point).ToList();
    }

    private static (double Start, double Sweep)? ArcSpan(JsonObject segment)
        => segment["start_angle_udeg"] is JsonValue sa && segment["end_angle_udeg"] is JsonValue ea
            ? (sa.GetValue<long>(), ((ea.GetValue<long>() - sa.GetValue<long>()) % 360_000_000 + 360_000_000) % 360_000_000 is var sweep && sweep == 0 ? 360_000_000 : sweep)
            : null;

    /// <summary>Points along a segment at most 10 um apart (ends included); a via is its centre; null for other kinds.</summary>
    private static List<(double X, double Y)>? Samples(JsonObject segment)
    {
        const double step = 10_000;
        var kind = segment["kind"]?.GetValue<string>();
        if (kind == "via" && Point(segment["at_nm"]) is { } at)
            return [(at.X, at.Y)];
        if (kind == "track" && Point(segment["start_nm"]) is { } s && Point(segment["end_nm"]) is { } e)
        {
            var count = Math.Max(1, (int)Math.Ceiling(Length(segment) / step));
            return Enumerable.Range(0, count + 1).Select(i => (s.X + (e.X - s.X) * (double)i / count, s.Y + (e.Y - s.Y) * (double)i / count)).ToList();
        }
        if (kind == "arc" && Point(segment["center_nm"]) is { } c && segment["radius_nm"] is JsonValue r && ArcSpan(segment) is var (start, sweep))
        {
            var radius = r.GetValue<long>();
            var count = Math.Max(1, (int)Math.Ceiling(Length(segment) / step));
            return Enumerable.Range(0, count + 1).Select(i => (start + sweep * i / count) / 1_000_000d * Math.PI / 180d)
                .Select(angle => (c.X + radius * Math.Cos(angle), c.Y + radius * Math.Sin(angle))).ToList();
        }
        return null;
    }

    /// <summary>Exact distance from a point to a track, arc or via (centre).</summary>
    private static double DistanceTo((double X, double Y) p, JsonObject segment)
    {
        var kind = segment["kind"]?.GetValue<string>();
        if (kind == "track" && Point(segment["start_nm"]) is { } s && Point(segment["end_nm"]) is { } e)
        {
            double dx = e.X - s.X, dy = e.Y - s.Y, length2 = dx * dx + dy * dy;
            var t = length2 == 0 ? 0 : Math.Clamp(((p.X - s.X) * dx + (p.Y - s.Y) * dy) / length2, 0, 1);
            return Math.Sqrt(Math.Pow(p.X - s.X - t * dx, 2) + Math.Pow(p.Y - s.Y - t * dy, 2));
        }
        if (kind == "arc" && Point(segment["center_nm"]) is { } c && segment["radius_nm"] is JsonValue r && ArcSpan(segment) is var (start, sweep))
        {
            var angle = Math.Atan2(p.Y - c.Y, p.X - c.X) * 180d / Math.PI * 1_000_000d;
            var offset = ((angle - start) % 360_000_000d + 360_000_000d) % 360_000_000d;
            if (offset <= sweep)
                return Math.Abs(Math.Sqrt((p.X - c.X) * (p.X - c.X) + (p.Y - c.Y) * (p.Y - c.Y)) - r.GetValue<long>());
            return Endpoints(segment).Min(q => Math.Sqrt((p.X - q.X) * (p.X - q.X) + (p.Y - q.Y) * (p.Y - q.Y)));
        }
        if (Point(segment["at_nm"]) is { } at)
            return Math.Sqrt((p.X - at.X) * (p.X - at.X) + (p.Y - at.Y) * (p.Y - at.Y));
        return double.MaxValue;
    }

    /// <summary>Copper length of a segment (track length, arc length; 0 for vias and other kinds).</summary>
    private static double Length(JsonObject segment)
    {
        if (segment["kind"]?.GetValue<string>() == "track" && Point(segment["start_nm"]) is { } s && Point(segment["end_nm"]) is { } e)
            return Math.Sqrt((double)(e.X - s.X) * (e.X - s.X) + (double)(e.Y - s.Y) * (e.Y - s.Y));
        if (segment["kind"]?.GetValue<string>() == "arc" && segment["radius_nm"] is JsonValue r
            && segment["start_angle_udeg"] is JsonValue sa && segment["end_angle_udeg"] is JsonValue ea)
        {
            var sweep = ((ea.GetValue<long>() - sa.GetValue<long>()) % 360_000_000 + 360_000_000) % 360_000_000;
            return r.GetValue<long>() * (sweep == 0 ? 2 * Math.PI : sweep / 1_000_000d * Math.PI / 180d);
        }
        return 0d;
    }

    private static List<(string Key, JsonObject Segment)> Segments(JsonObject route)
        => (route["segments"] as JsonArray ?? []).OfType<JsonObject>().Select(segment => (GeometryKey(segment), segment)).ToList();

    /// <summary>Tracks merged per attribute set (everything but id, union_id and the ends: layer, width, net, ...):
    /// two tracks that share an end point P merge into one from far end to far end when P lies between the far ends
    /// and within <see cref="PadToleranceNm"/> of their line. Track ends are written in a canonical order; arcs, vias
    /// and other segments pass unchanged. Deterministic (groups and tracks in key order).</summary>
    private static List<(string Key, JsonObject Segment)> MergeCollinear(List<(string Key, JsonObject Segment)> segments)
    {
        var result = new List<(string Key, JsonObject Segment)>();
        var groups = new SortedDictionary<string, (JsonObject Template, List<((long X, long Y) A, (long X, long Y) B)> Lines)>(StringComparer.Ordinal);
        foreach (var (key, segment) in segments)
        {
            if (segment["kind"]?.GetValue<string>() != "track" || Point(segment["start_nm"]) is not { } start || Point(segment["end_nm"]) is not { } end
                || start == end)
            {
                result.Add((key, segment));
                continue;
            }
            var template = segment.DeepClone().AsObject();
            foreach (var name in new[] { "id", "union_id", "start_nm", "end_nm" })
                template.Remove(name);
            var attributes = GeometryKey(template);
            if (!groups.TryGetValue(attributes, out var group))
                groups[attributes] = group = (template, new List<((long X, long Y) A, (long X, long Y) B)>());
            group.Lines.Add((start, end));
        }
        foreach (var (template, lines) in groups.Values)
        {
            lines.Sort((left, right) => Ordered(left).CompareTo(Ordered(right)));
            for (var joined = true; joined;)
            {
                joined = false;
                for (var i = 0; i < lines.Count && !joined; i++)
                    for (var j = i + 1; j < lines.Count && !joined; j++)
                        if (Join(lines[i], lines[j]) is { } line)
                        {
                            lines[i] = line;
                            lines.RemoveAt(j);
                            joined = true;
                        }
            }
            foreach (var line in lines)
            {
                var (a, b) = Ordered(line);
                var segment = template.DeepClone().AsObject();
                segment["start_nm"] = new JsonArray(a.X, a.Y);
                segment["end_nm"] = new JsonArray(b.X, b.Y);
                result.Add((GeometryKey(segment), segment));
            }
        }
        return result;
    }

    private static ((long X, long Y) A, (long X, long Y) B) Ordered(((long X, long Y) A, (long X, long Y) B) line)
        => line.A.CompareTo(line.B) <= 0 ? line : (line.B, line.A);

    /// <summary>The joined line of two tracks that share an end on one line (see <see cref="MergeCollinear"/>), else null.</summary>
    private static ((long X, long Y) A, (long X, long Y) B)? Join(((long X, long Y) A, (long X, long Y) B) first, ((long X, long Y) A, (long X, long Y) B) second)
    {
        foreach (var (shared, farFirst) in new[] { (first.A, first.B), (first.B, first.A) })
            foreach (var (other, farSecond) in new[] { (second.A, second.B), (second.B, second.A) })
            {
                if (shared != other || farFirst == farSecond)
                    continue;
                double ux = farFirst.X - shared.X, uy = farFirst.Y - shared.Y, vx = farSecond.X - shared.X, vy = farSecond.Y - shared.Y;
                if (ux * vx + uy * vy >= 0)
                    return null;
                double lx = farSecond.X - farFirst.X, ly = farSecond.Y - farFirst.Y;
                var distance = Math.Abs(lx * (shared.Y - farFirst.Y) - ly * (shared.X - farFirst.X)) / Math.Sqrt(lx * lx + ly * ly);
                return distance <= PadToleranceNm + 0.5 ? (farFirst, farSecond) : null;
            }
        return null;
    }

    private static (long X, long Y)? Point(JsonNode? node) => node is JsonArray { Count: 2 } value ? (value[0]!.GetValue<long>(), value[1]!.GetValue<long>()) : null;

    /// <summary>Multiset difference by geometry key.</summary>
    private static List<JsonObject> Subtract(List<(string Key, JsonObject Segment)> left, List<(string Key, JsonObject Segment)> right)
    {
        var counts = right.GroupBy(item => item.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var result = new List<JsonObject>();
        foreach (var (key, segment) in left)
            if (counts.TryGetValue(key, out var count) && count > 0)
                counts[key] = count - 1;
            else
                result.Add(segment);
        return result;
    }

    /// <summary>The segment without its identity (<c>id</c>, <c>union_id</c>) as canonical JSON (keys sorted).</summary>
    private static string GeometryKey(JsonObject segment)
    {
        static JsonNode? Canonical(JsonNode? node) => node switch
        {
            JsonObject value => new JsonObject(value.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => KeyValuePair.Create(pair.Key, Canonical(pair.Value)))),
            JsonArray value => new JsonArray(value.Select(Canonical).ToArray()),
            _ => node?.DeepClone()
        };
        var copy = segment.DeepClone().AsObject();
        copy.Remove("id");
        copy.Remove("union_id");
        return Canonical(copy)!.ToJsonString();
    }

    /// <summary>True when an endpoint of <paramref name="segment"/> (track/arc ends, via centre) lies in the pad shape
    /// (bounding rectangle, rotated) grown by <see cref="PadToleranceNm"/>, on the pad's layer (multi-layer pads and vias
    /// match every layer).</summary>
    internal static bool Touches(JsonObject segment, PadArea pad)
    {
        var via = segment["at_nm"] is JsonArray;
        var layer = segment["layer"]?.GetValue<string>();
        if (!via && pad.Layer != "Multi-Layer" && layer != "Multi-Layer" && layer != pad.Layer)
            return false;
        var radians = -pad.RotationDeg * Math.PI / 180d;
        var (cos, sin) = (Math.Cos(radians), Math.Sin(radians));
        return Endpoints(segment).Any(point =>
        {
            var (dx, dy) = (point.X - pad.XNm, point.Y - pad.YNm);
            var (lx, ly) = (dx * cos - dy * sin, dx * sin + dy * cos);
            return Math.Abs(lx) <= pad.SizeXNm / 2d + PadToleranceNm + 0.5 && Math.Abs(ly) <= pad.SizeYNm / 2d + PadToleranceNm + 0.5;
        });
    }

    private static IEnumerable<(double X, double Y)> Endpoints(JsonObject segment)
    {
        static (double, double)? Point(JsonNode? node) => node is JsonArray { Count: 2 } value ? (value[0]!.GetValue<long>(), value[1]!.GetValue<long>()) : null;
        foreach (var name in new[] { "start_nm", "end_nm", "at_nm" })
            if (Point(segment[name]) is { } point)
                yield return point;
        if (Point(segment["center_nm"]) is var (cx, cy) && segment["radius_nm"] is JsonValue radiusValue)
        {
            var radius = radiusValue.GetValue<long>();
            foreach (var name in new[] { "start_angle_udeg", "end_angle_udeg" })
                if (segment[name] is JsonValue angleValue)
                {
                    var angle = angleValue.GetValue<long>() / 1_000_000d * Math.PI / 180d;
                    yield return (cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
                }
        }
    }

    /// <summary>The bounded error detail for <c>UNRELATED_BOARD_CHURN</c>: per resource its type, the kind of change
    /// and the changed JSON pointers with compact before/after values.</summary>
    public static JsonObject Describe(IReadOnlyList<string> addresses, IReadOnlyDictionary<string, JsonObject> before, IReadOnlyDictionary<string, JsonObject> after,
        Func<JsonObject, string> hash, IReadOnlyDictionary<string, string>? failedChecks = null)
    {
        var changes = new JsonArray();
        foreach (var address in addresses.Take(MaxChanges))
        {
            var a = before.GetValueOrDefault(address);
            var b = after.GetValueOrDefault(address);
            var pointers = new List<JsonObject>();
            var total = 0;
            Diff(a, b, "", pointers, ref total);
            var row = new JsonObject
            {
                ["address"] = address,
                ["resource_type"] = Type(b ?? a),
                ["change"] = a is null ? "added" : b is null ? "removed" : "modified",
                ["before_hash"] = a is null ? null : hash(a),
                ["after_hash"] = b is null ? null : hash(b),
                ["pointers_total"] = total,
                ["pointers"] = new JsonArray(pointers.Select(item => (JsonNode?)item).ToArray())
            };
            if (failedChecks?.GetValueOrDefault(address) is { Length: > 0 } check)
                row["failed_check"] = check;
            if (total > pointers.Count)
            {
                row["pointers_truncated"] = true;
                row["pointers_more"] = total - pointers.Count;
            }
            changes.Add(row);
        }
        var result = new JsonObject
        {
            ["changes_total"] = addresses.Count,
            ["changes"] = changes
        };
        if (addresses.Count > MaxChanges)
        {
            result["changes_truncated"] = true;
            result["more_addresses"] = new JsonArray(addresses.Skip(MaxChanges).Take(MaxChanges * 4).Select(value => (JsonNode?)value).ToArray());
            if (addresses.Count > MaxChanges * 5)
                result["addresses_more"] = addresses.Count - MaxChanges * 5;
        }
        return result;
    }

    private static string Type(JsonObject? resource)
        => resource?["resource_type"]?.GetValue<string>()
           ?? (resource?["schema"]?.GetValue<string>() == "org.etch.pcb-route-geometry" ? "route" : resource?["schema"]?.GetValue<string>() ?? "unknown");

    /// <summary>Changed leaves as JSON pointers. Arrays of objects that all carry a string <c>id</c> are matched by id
    /// (pointer segment <c>id=…</c>) so one moved segment does not shift every later index.</summary>
    internal static void Diff(JsonNode? a, JsonNode? b, string pointer, List<JsonObject> sink, ref int total)
    {
        if (JsonNode.DeepEquals(a, b))
            return;
        if (a is JsonObject objectA && b is JsonObject objectB)
        {
            foreach (var key in objectA.Select(pair => pair.Key).Union(objectB.Select(pair => pair.Key), StringComparer.Ordinal).Order(StringComparer.Ordinal))
                Diff(objectA[key], objectB[key], pointer + "/" + Escape(key), sink, ref total);
            return;
        }
        if (a is JsonArray arrayA && b is JsonArray arrayB)
        {
            if (Ids(arrayA) is { } idsA && Ids(arrayB) is { } idsB)
            {
                foreach (var id in idsA.Keys.Union(idsB.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
                    Diff(idsA.GetValueOrDefault(id), idsB.GetValueOrDefault(id), pointer + "/id=" + Escape(id), sink, ref total);
                return;
            }
            for (var index = 0; index < Math.Max(arrayA.Count, arrayB.Count); index++)
                Diff(index < arrayA.Count ? arrayA[index] : null, index < arrayB.Count ? arrayB[index] : null, pointer + "/" + index, sink, ref total);
            return;
        }
        total++;
        if (sink.Count < MaxPointers)
            sink.Add(new JsonObject
            {
                ["pointer"] = pointer.Length == 0 ? "/" : pointer,
                ["before"] = Render(a),
                ["after"] = Render(b)
            });
    }

    private static Dictionary<string, JsonNode>? Ids(JsonArray array)
    {
        if (array.Count == 0)
            return null;
        var map = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            if (item is not JsonObject value || value["id"] is not JsonValue id || !id.TryGetValue<string>(out var text) || !map.TryAdd(text, value))
                return null;
        }
        return map;
    }

    private static JsonNode? Render(JsonNode? value)
    {
        if (value is null)
            return null;
        var text = value.ToJsonString();
        return text.Length <= MaxValueChars ? value.DeepClone() : JsonValue.Create(text[..MaxValueChars] + "…");
    }

    private static string Escape(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
