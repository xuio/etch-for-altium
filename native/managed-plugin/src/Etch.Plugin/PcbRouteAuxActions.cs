using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Routing helpers on the public object API: un-route by scope (<c>pcb.unroute.*</c>), via fence/shield generators
/// (<c>pcb.via_fence.*</c>) and unused pad shapes on vias / through-hole pads (<c>pcb.pads.unused.*</c>). Every write is
/// plan/apply with a hash-bound receipt, backup, save/close/reopen readback and a no-op re-plan.
/// </summary>
internal static partial class PcbRoutingPathActions
{
    /// <summary>Copper closer than this (nm) counts as touching for connectivity.</summary>
    const double TouchNm = 1_000;

    sealed record Item(PCB.IPCB_Primitive Primitive, string Kind, string? Net, string? Layer, long[] Box, RoutingGeometry.Piece[] Pieces, bool AllLayers, string Label);

    static Item ItemOf(Copper c) => new(c.Primitive, c.Kind, c.Net, c.Layer, c.Box, PiecesOf(c),
        c.Kind == "via" || string.Equals(c.Layer, "Multi-Layer", StringComparison.OrdinalIgnoreCase), c.Label);

    static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static bool SharesLayer(Item a, Item b) => a.AllLayers || b.AllLayers || Eq(a.Layer, b.Layer);
    static bool OnLayer(Item a, string layer) => a.AllLayers || Eq(a.Layer, layer);

    /// <summary>Copper-edge gap between two pieces (segment or polygon, each with a radius); 0 when touching or overlapping.</summary>
    internal static double PieceGap(RoutingGeometry.Piece a, RoutingGeometry.Piece b)
    {
        if (b.Polygon is null)
            return Math.Max(0, RoutingGeometry.Distance(a, b.Ax, b.Ay, b.Bx, b.By) - b.Radius);
        if (a.Polygon is null)
            return Math.Max(0, RoutingGeometry.Distance(b, a.Ax, a.Ay, a.Bx, a.By) - a.Radius);
        if (RoutingGeometry.Inside(b.Polygon, a.Polygon[0], a.Polygon[1]))
            return 0;
        var best = double.MaxValue;
        var p = b.Polygon;
        for (int i = 0, n = p.Length / 2; i < n && best > 0; i++)
        {
            var j = (i + 1) % n;
            best = Math.Min(best, RoutingGeometry.Distance(a, p[2 * i], p[2 * i + 1], p[2 * j], p[2 * j + 1]));
        }
        return Math.Max(0, best - b.Radius);
    }

    internal static double PiecesGap(RoutingGeometry.Piece[] a, RoutingGeometry.Piece[] b) => a.Min(x => b.Min(y => PieceGap(x, y)));

    static bool Touch(Item a, Item b) => SharesLayer(a, b) && Overlaps(a.Box, b.Box, (long)TouchNm) && PiecesGap(a.Pieces, b.Pieces) <= TouchNm;

    /// <summary>Copper geometry of one primitive for pcb.geometry.distance: pieces, layer, all-layer reach; null when not copper.</summary>
    internal static (RoutingGeometry.Piece[] Pieces, string? Layer, bool AllLayers, string Kind)? GeometryOf(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive)
    {
        var c = CopperOf(board, [primitive]).FirstOrDefault();
        if (c is null)
            return null;
        var item = ItemOf(c);
        return (item.Pieces, item.Layer, item.AllLayers, item.Kind);
    }

    static string SelectionHash(PCB.IPCB_Board board, IEnumerable<PCB.IPCB_Primitive> values) =>
        "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
            values.Select(value => PcbBoardFinishActions.Fingerprint(board, value)).OrderBy(value => value, StringComparer.Ordinal))))).ToLowerInvariant();

    /// <summary>Union-find islands of copper that touches copper of the same net.</summary>
    static int[] Islands(Item[] items)
    {
        var parent = Enumerable.Range(0, items.Length).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        foreach (var group in Enumerable.Range(0, items.Length).GroupBy(i => items[i].Net ?? "", StringComparer.OrdinalIgnoreCase))
        {
            var members = group.ToArray();
            for (var x = 0; x < members.Length; x++)
                for (var y = x + 1; y < members.Length; y++)
                    if (Find(members[x]) != Find(members[y]) && Touch(items[members[x]], items[members[y]]))
                        parent[Find(members[x])] = Find(members[y]);
        }
        return Enumerable.Range(0, items.Length).Select(Find).ToArray();
    }

    /// <summary>B16-UNROUTED1: copper island of every netted pad (typed per-net connectivity for pcb.inspect
    /// report=netlist_status, which counts islands holding a pad minus one as unrouted). Copper of one net that touches
    /// (TouchNm) shares an island (pour children count as their polygon's net); through-hole pads and vias of an internal
    /// plane's net also join one plane island. Read-only; pads that are not copper of a net are absent.</summary>
    internal static Dictionary<PCB.IPCB_Primitive, int> PadIslands(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects)
    {
        var items = CopperOf(board, objects).Where(c => c.Net is { Length: > 0 }).Select(ItemOf).ToArray();
        var planes = new HashSet<string>(PlaneNets(board), StringComparer.OrdinalIgnoreCase);
        var parent = Enumerable.Range(0, items.Length).ToArray();
        int Find(int i) { while (parent[i] != i) i = parent[i] = parent[parent[i]]; return i; }
        void Join(int x, int y) { x = Find(x); y = Find(y); if (x != y) parent[x] = y; }
        foreach (var group in Enumerable.Range(0, items.Length).GroupBy(i => items[i].Net!, StringComparer.OrdinalIgnoreCase))
        {
            // Sweep by box min-x: a pair whose boxes are apart in x by more than TouchNm cannot touch.
            var members = group.OrderBy(i => items[i].Box[0]).ToArray();
            var plane = planes.Contains(group.Key);
            int? planeIsland = null;
            for (var x = 0; x < members.Length; x++)
            {
                var item = items[members[x]];
                if (plane && item.AllLayers && item.Kind is "pad" or "via")
                {
                    if (planeIsland is { } anchor)
                        Join(members[x], anchor);
                    else
                        planeIsland = members[x];
                }
                for (var y = x + 1; y < members.Length && items[members[y]].Box[0] <= item.Box[2] + (long)TouchNm; y++)
                    if (Find(members[x]) != Find(members[y]) && Touch(item, items[members[y]]))
                        Join(members[x], members[y]);
            }
        }
        var islands = new Dictionary<PCB.IPCB_Primitive, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < items.Length; i++)
            if (items[i].Kind == "pad")
                islands[items[i].Primitive] = Find(i);
        return islands;
    }

    static object? DrcDeltaOf(JsonObject? before, JsonObject? after)
    {
        if (before is null || after is null)
            return null;
        var delta = PcbInteractiveRouteActions.DrcDelta(before, after);
        return new { before = PcbInteractiveRouteActions.Count(before), after = PcbInteractiveRouteActions.Count(after), added_count = delta.Added.Count, removed_count = delta.Removed.Count, added = delta.Added.Take(10).ToArray() };
    }

    static PCB.IPCB_Board Reopened(PcbTopologyActions.Context context) =>
        PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);

    // ------------------------------------------------------------------ un-route

    static readonly string[] UnrouteKinds = ["all", "net", "connection", "component", "room"];

    sealed record UnrouteSelection(Item[] Items, Dictionary<string, int> Skipped, string[] Warnings);

    static UnrouteSelection SelectUnroute(PCB.IPCB_Board board, JsonElement parameters)
    {
        if (!parameters.TryGetProperty("scope", out var scope) || scope.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "UNROUTE_SCOPE_REQUIRED", "params.scope {kind: all|net|connection|component|room, ...} is required.");
        JsonFields.Only(scope, "pcb.unroute scope", "kind", "nets", "component", "room", "from", "to", "include_unions");
        var kind = JsonFields.String(scope, "kind") ?? "";
        if (!UnrouteKinds.Contains(kind))
            throw new ApiException(400, "UNROUTE_SCOPE_KIND_INVALID", kind, new { allowed = UnrouteKinds });
        var includeUnions = JsonFields.Bool(scope, "include_unions", false);
        var objects = PcbTopologyActions.Objects(board);
        var nativeSmart = EtchOwnership.NativeSmartUnionIndexes(board);
        var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
        var warnings = new List<string>();
        void Skip(string why) => skipped[why] = skipped.GetValueOrDefault(why) + 1;
        var copper = CopperOf(board, objects, includePours: false).ToArray();
        var route = new List<Item>();
        foreach (var c in copper.Where(c => c.Kind is "track" or "arc" or "via"))
        {
            var p = c.Primitive;
            if (p.GetState_InDimension())
                continue;
            if (PCB.IPCB_PrimitiveHelper.GetState_Component(p) is not null) { Skip("component_owned"); continue; }
            if (c.Net is null) { Skip("no_net"); continue; }
            if (!includeUnions && p.GetState_UnionIndex() != 0 && nativeSmart.Contains(p.GetState_UnionIndex())) { Skip("native_union_member"); continue; }
            route.Add(ItemOf(c));
        }
        Item[] selected;
        switch (kind)
        {
            case "all":
                selected = route.ToArray();
                break;
            case "net":
            {
                var names = scope.TryGetProperty("nets", out var list) && list.ValueKind == JsonValueKind.Array
                    ? list.EnumerateArray().Select(value => value.GetString() ?? "").ToArray() : [];
                if (names.Length == 0)
                    throw new ApiException(400, "UNROUTE_NETS_REQUIRED", "scope.kind net needs scope.nets [names].");
                var known = PcbTopologyActions.Nets(board);
                if (names.FirstOrDefault(name => !known.ContainsKey(name)) is { } missing)
                    throw new ApiException(404, "UNROUTE_NET_NOT_FOUND", missing);
                selected = route.Where(item => names.Any(name => Eq(name, item.Net))).ToArray();
                break;
            }
            case "component":
            case "connection":
            {
                var pads = copper.Where(c => c.Kind == "pad").Select(ItemOf).ToArray();
                Item[] PadsOf(string designator, string? number)
                {
                    var found = pads.Where(pad => PCB.IPCB_PrimitiveHelper.GetState_Component(pad.Primitive) is { } owner
                        && Eq(PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text(), designator)
                        && (number is null || ((PCB.IPCB_Pad)pad.Primitive).GetState_Name() == number)).ToArray();
                    return found.Length > 0 ? found : throw new ApiException(404, "UNROUTE_PAD_NOT_FOUND", designator + (number is null ? "" : "." + number));
                }
                Item[] Ends(string field)
                {
                    if (!scope.TryGetProperty(field, out var end) || end.ValueKind != JsonValueKind.Object)
                        throw new ApiException(400, "UNROUTE_CONNECTION_ENDS_REQUIRED", "scope.kind connection needs scope.from and scope.to {component, pad}.");
                    JsonFields.Only(end, "pcb.unroute scope." + field, "component", "pad");
                    return PadsOf(PcbTopologyActions.Required(end, "component"), PcbTopologyActions.Required(end, "pad"));
                }
                var islands = Islands(route.ToArray());
                bool[] TouchedBy(Item[] targets) => route.Select(item => targets.Any(pad => (pad.Net is null || Eq(pad.Net, item.Net)) && Touch(item, pad))).ToArray();
                HashSet<int> IslandsOf(bool[] touched) => Enumerable.Range(0, route.Count).Where(i => touched[i]).Select(i => islands[i]).ToHashSet();
                HashSet<int> chosen;
                if (kind == "component")
                {
                    var designator = JsonFields.String(scope, "component") ?? throw new ApiException(400, "UNROUTE_COMPONENT_REQUIRED", "scope.kind component needs scope.component (designator).");
                    chosen = IslandsOf(TouchedBy(PadsOf(designator, null)));
                }
                else
                {
                    var from = Ends("from");
                    var to = Ends("to");
                    if (from.Length != 1 || to.Length != 1)
                        throw new ApiException(409, "UNROUTE_PAD_AMBIGUOUS", "from/to must each name one pad.", new { from = from.Length, to = to.Length });
                    if (!Eq(from[0].Net, to[0].Net) || from[0].Net is null)
                        throw new ApiException(409, "UNROUTE_CONNECTION_NETS_DIFFER", "from and to pads are not on one net.", new { from = from[0].Net, to = to[0].Net });
                    chosen = IslandsOf(TouchedBy(from));
                    chosen.IntersectWith(IslandsOf(TouchedBy(to)));
                    // An island that also reaches other pads carries more than this connection (a T or a bus): flag it.
                    var others = pads.Where(pad => Eq(pad.Net, from[0].Net) && pad.Primitive != from[0].Primitive && pad.Primitive != to[0].Primitive).ToArray();
                    var shared = Enumerable.Range(0, route.Count).Where(i => chosen.Contains(islands[i]))
                        .SelectMany(i => others.Where(pad => Touch(route[i], pad)).Select(pad => pad.Label)).Distinct().Take(5).ToArray();
                    if (shared.Length > 0)
                        warnings.Add("selected copper also reaches " + string.Join(", ", shared));
                }
                selected = Enumerable.Range(0, route.Count).Where(i => chosen.Contains(islands[i])).Select(i => route[i]).ToArray();
                break;
            }
            default:
            {
                var name = JsonFields.String(scope, "room") ?? throw new ApiException(400, "UNROUTE_ROOM_REQUIRED", "scope.kind room needs scope.room (room rule name).");
                var room = PcbRuleActions.Rules(board).Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint")
                    && Eq(value.GetState_Name(), name)).Cast<PCB.IPCB_ConfinementConstraint>().FirstOrDefault()
                    ?? throw new ApiException(404, "UNROUTE_ROOM_NOT_FOUND", name);
                var ring = RoomRing(room);
                selected = route.Where(item => Corners(item.Box).All(corner => RoutingGeometry.Inside(ring, corner.X, corner.Y))).ToArray();
                break;
            }
        }
        return new(selected, skipped, warnings.ToArray());
    }

    static (double X, double Y)[] Corners(long[] b) => [(b[0], b[1]), (b[2], b[1]), (b[2], b[3]), (b[0], b[3])];

    static double[] RoomRing(PCB.IPCB_ConfinementConstraint room)
    {
        var count = room.GetState_PointCount();
        if (count >= 3)
            return Enumerable.Range(0, count).SelectMany(i =>
            {
                var segment = PCB.IPCB_ConfinementConstraintHelper.GetState_Segments(room, i);
                return new double[] { NativeUnits.CoordToNanometers(segment.Vx), NativeUnits.CoordToNanometers(segment.Vy) };
            }).ToArray();
        var b = Box((PCB.IPCB_Primitive)(object)room);
        return [b[0], b[1], b[2], b[1], b[2], b[3], b[0], b[3]];
    }

    static object UnrouteSummary(PCB.IPCB_Board board, UnrouteSelection selection, bool full) => new
    {
        selection_sha256 = SelectionHash(board, selection.Items.Select(item => item.Primitive)),
        counts = new
        {
            tracks = selection.Items.Count(item => item.Kind == "track"),
            arcs = selection.Items.Count(item => item.Kind == "arc"),
            vias = selection.Items.Count(item => item.Kind == "via"),
            total = selection.Items.Length
        },
        net_count = selection.Items.Select(item => item.Net).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
        nets = selection.Items.GroupBy(item => item.Net ?? "", StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Take(full ? int.MaxValue : 12).Select(g => new { net = g.Key, count = g.Count() }).ToArray(),
        skipped = selection.Skipped,
        warnings = selection.Warnings,
        items = full ? selection.Items.Select(item => new { kind = item.Kind, net = item.Net, layer = item.Layer, unique_id = item.Primitive.GetState_UniqueId(), ownership_index = item.Primitive.GetState_UnionIndex(), box_nm = item.Box }).ToArray() : null
    };

    internal static object UnroutePlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.unroute.plan params", "path", "scope", "full");
        var (path, _, guard, _, board) = OpenReadOnly(client, parameters, "pcb.unroute.plan");
        var selection = SelectUnroute(board, parameters);
        return guard.Seal(new
        {
            schema = "org.etch.pcb-unroute-plan",
            version = "1.0.0",
            path,
            sha256 = guard.HashBefore,
            op = selection.Items.Length == 0 ? "noop" : "delete",
            selection = UnrouteSummary(board, selection, JsonFields.Bool(parameters, "full", false)),
            authority = "free track/arc/via copper (no polygon, component or native smart-union members unless include_unions) selected by scope; connectivity = same-net copper touching (1 um)"
        });
    }

    internal static object UnrouteApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.unroute.apply params", "path", "expected_sha256", "expected_selection_sha256", "scope", "drc", "full");
        var context = PcbTopologyActions.Open(client, parameters, true);
        var input = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, input);
        var selection = SelectUnroute(context.Board, parameters);
        var summary = UnrouteSummary(context.Board, selection, JsonFields.Bool(parameters, "full", false));
        var selectionSha = SelectionHash(context.Board, selection.Items.Select(item => item.Primitive));
        if (JsonFields.String(parameters, "expected_selection_sha256") is { } expected && !Eq(expected, selectionSha))
            throw new ApiException(409, "UNROUTE_SELECTION_CHANGED", "The scope selects different copper than the plan.", new { expected, actual = selectionSha });
        if (selection.Items.Length == 0)
            return new { status = "noop", path = context.Path, output_sha256 = PcbTopologyActions.Hash(context.Path), selection = summary };
        var drc = JsonFields.Bool(parameters, "drc", false);
        var drcBefore = drc ? PcbInteractiveRouteActions.Drc(client, context.Path) : null;
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var item in selection.Items)
                    context.Board.RemovePCBObject(item.Primitive);
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var residual = SelectUnroute(Reopened(context), parameters).Items.Length;
            if (residual != 0)
                throw new ApiException(422, "UNROUTE_READBACK_MISMATCH", "The scope still selects copper after save/reopen.", new { residual });
            var drcAfter = drc ? PcbInteractiveRouteActions.Drc(client, context.Path) : null;
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = input,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                removed = summary,
                readback = new { residual },
                drc_delta = DrcDeltaOf(drcBefore, drcAfter),
                authority = "IPCB_Board.RemovePCBObject on the selected primitives; save/close/reopen, re-selection empty"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_UNROUTE_ROLLED_BACK"); throw; }
    }

    // ------------------------------------------------------------------ via fence / shield generators

    sealed record FenceSpec(string Id, string Kind, string Net, long DiameterNm, long HoleNm, long PitchNm, long OffsetNm, string? AlongNet, string? AlongLayer,
        string Sides, (double X, double Y)[]? Region, string StartLayer, string StopLayer, string ParametersSha256);

    sealed record FencePlan(FenceSpec Spec, int Ownership, (long X, long Y)[] Sites, Dictionary<string, int> Skipped, string[] SkippedSample, PCB.IPCB_Primitive[] Owned, string Op, string[] Differences,
        Dictionary<string, int> Moved, string[] MovedSample);

    static FenceSpec[] FenceSpecs(JsonElement parameters, Dictionary<string, PCB.IPCB_Net> nets)
    {
        if (!parameters.TryGetProperty("generators", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "FENCE_GENERATORS_REQUIRED", "params.generators [{id, kind: fence|shield, net, via, pitch_nm, offset_nm, along|region_nm}] is required.");
        var specs = new List<FenceSpec>();
        foreach (var g in list.EnumerateArray())
        {
            JsonFields.Only(g, "pcb.via_fence generator", "id", "kind", "net", "via", "pitch_nm", "offset_nm", "along", "sides", "region_nm", "start_layer", "stop_layer");
            var id = PcbTopologyActions.Required(g, "id");
            var kind = PcbTopologyActions.Required(g, "kind");
            if (kind is not ("fence" or "shield"))
                throw new ApiException(400, "FENCE_KIND_INVALID", kind);
            var net = PcbTopologyActions.Required(g, "net");
            if (!nets.ContainsKey(net))
                throw new ApiException(404, "FENCE_NET_NOT_FOUND", net);
            var via = g.TryGetProperty("via", out var v) && v.ValueKind == JsonValueKind.Object ? v : throw new ApiException(400, "FENCE_VIA_REQUIRED", id + ": via {diameter_nm, hole_nm}");
            JsonFields.Only(via, "pcb.via_fence via", "diameter_nm", "hole_nm");
            long Positive(JsonElement e, string name) => JsonFields.Long(e, name, 0) is var n && n > 0 ? n : throw new ApiException(400, "FENCE_PARAMETER_INVALID", id + "." + name + " must be > 0");
            var diameter = Positive(via, "diameter_nm");
            var hole = Positive(via, "hole_nm");
            if (hole >= diameter)
                throw new ApiException(400, "FENCE_PARAMETER_INVALID", id + ": hole_nm must be smaller than diameter_nm");
            var pitch = Positive(g, "pitch_nm");
            if (pitch < diameter)
                throw new ApiException(400, "FENCE_PARAMETER_INVALID", id + ": pitch_nm must be at least diameter_nm");
            var offset = Positive(g, "offset_nm");
            string? alongNet = null, alongLayer = null;
            (double X, double Y)[]? region = null;
            var sides = JsonFields.String(g, "sides") ?? "both";
            if (kind == "fence")
            {
                if (sides is not ("both" or "left" or "right"))
                    throw new ApiException(400, "FENCE_PARAMETER_INVALID", id + ".sides must be both|left|right");
                var along = g.TryGetProperty("along", out var a) && a.ValueKind == JsonValueKind.Object ? a : throw new ApiException(400, "FENCE_ALONG_REQUIRED", id + ": along {net, layer}");
                JsonFields.Only(along, "pcb.via_fence along", "net", "layer");
                alongNet = PcbTopologyActions.Required(along, "net");
                alongLayer = JsonFields.String(along, "layer");
                if (!nets.ContainsKey(alongNet))
                    throw new ApiException(404, "FENCE_NET_NOT_FOUND", alongNet);
            }
            else
            {
                region = g.TryGetProperty("region_nm", out var r) && r.ValueKind == JsonValueKind.Array
                    ? r.EnumerateArray().Select(point => (point[0].GetDouble(), point[1].GetDouble())).ToArray() : null;
                if (region is null || region.Length < 3)
                    throw new ApiException(400, "FENCE_REGION_REQUIRED", id + ": region_nm [[x,y],...] with at least 3 points");
            }
            var sha = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(g.GetRawText()))).ToLowerInvariant();
            specs.Add(new(id, kind, nets[net].GetState_Name(), diameter, hole, pitch, offset, alongNet, alongLayer, sides, region,
                JsonFields.String(g, "start_layer") ?? "Top Layer", JsonFields.String(g, "stop_layer") ?? "Bottom Layer", sha));
        }
        if (specs.Select(spec => spec.Id).Distinct(StringComparer.Ordinal).Count() != specs.Count)
            throw new ApiException(400, "FENCE_DUPLICATE_ID", "generator ids must be unique");
        return specs.ToArray();
    }

    static (double X, double Y)[] OffsetRing((double X, double Y)[] ring, double d)
    {
        var area = 0.0;
        for (var i = 0; i < ring.Length; i++)
        {
            var j = (i + 1) % ring.Length;
            area += ring[i].X * ring[j].Y - ring[j].X * ring[i].Y;
        }
        if (area < 0)
            ring = ring.Reverse().ToArray();
        (double X, double Y) Normal((double X, double Y) a, (double X, double Y) b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Max(1e-9, Math.Sqrt(dx * dx + dy * dy));
            return (dy / len, -dx / len);   // outward for a counter-clockwise ring
        }
        var n = ring.Length;
        return Enumerable.Range(0, n).Select(i =>
        {
            var n1 = Normal(ring[(i - 1 + n) % n], ring[i]);
            var n2 = Normal(ring[i], ring[(i + 1) % n]);
            var dot = 1 + n1.X * n2.X + n1.Y * n2.Y;
            return dot < 1e-6 ? (ring[i].X + n1.X * d, ring[i].Y + n1.Y * d) : (ring[i].X + (n1.X + n2.X) / dot * d, ring[i].Y + (n1.Y + n2.Y) / dot * d);
        }).ToArray();
    }

    /// <summary>Deterministic candidate sites: fence = both/one side of the along-net copper at offset, pitch-spaced per segment;
    /// shield = evenly spaced on the region outline grown by offset. Sites closer than 0.75 pitch to an earlier site merge.
    /// Each site carries the unit tangent of its path (segment or outline edge) and onPath tells whether a point moved along it
    /// is still a valid site (fence: at full offset from every along segment, as the inside-corner filter).</summary>
    static List<(double X, double Y, double Tx, double Ty)> FenceCandidates(PCB.IPCB_Board board, Copper[] copper, FenceSpec spec, out Func<(double X, double Y), bool> onPath)
    {
        var points = new List<(double X, double Y, double Tx, double Ty)>();
        onPath = _ => true;
        if (spec.Kind == "fence")
        {
            var segments = copper.Where(c => c.Kind is "track" or "arc" && !c.Primitive.GetState_InPolygon() && Eq(c.Net, spec.AlongNet) && (spec.AlongLayer is null || Eq(c.Layer, spec.AlongLayer)))
                .OrderBy(c => PcbBoardFinishActions.Fingerprint(board, c.Primitive), StringComparer.Ordinal).SelectMany(PiecesOf).ToArray();
            if (segments.Length == 0)
                throw new ApiException(404, "FENCE_PATH_NOT_FOUND", spec.Id + ": no track/arc copper of net " + spec.AlongNet + (spec.AlongLayer is null ? "" : " on " + spec.AlongLayer));
            var sides = spec.Sides switch { "left" => new[] { 1 }, "right" => new[] { -1 }, _ => new[] { 1, -1 } };
            foreach (var s in segments)
            {
                double dx = s.Bx - s.Ax, dy = s.By - s.Ay, len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1)
                    continue;
                double nx = -dy / len, ny = dx / len;
                var count = Math.Max(1, (int)Math.Round(len / spec.PitchNm));
                foreach (var side in sides)
                    for (var k = 0; k <= count; k++)
                        points.Add((s.Ax + dx * k / count + side * nx * spec.OffsetNm, s.Ay + dy * k / count + side * ny * spec.OffsetNm, dx / len, dy / len));
            }
            // Inside corners: an offset site of one segment can land on a neighbour segment; keep only sites at full offset.
            onPath = p => segments.All(s => RoutingGeometry.PointSegment(p.X, p.Y, s.Ax, s.Ay, s.Bx, s.By) >= spec.OffsetNm - TouchNm);
            var full = onPath;
            points = points.Where(p => full((p.X, p.Y))).ToList();
        }
        else
        {
            var ring = OffsetRing(spec.Region!, spec.OffsetNm);
            onPath = p => Enumerable.Range(0, ring.Length).Any(i => RoutingGeometry.PointSegment(p.X, p.Y, ring[i].X, ring[i].Y, ring[(i + 1) % ring.Length].X, ring[(i + 1) % ring.Length].Y) <= TouchNm);
            var lengths = Enumerable.Range(0, ring.Length).Select(i => Math.Sqrt(Math.Pow(ring[(i + 1) % ring.Length].X - ring[i].X, 2) + Math.Pow(ring[(i + 1) % ring.Length].Y - ring[i].Y, 2))).ToArray();
            var total = lengths.Sum();
            var count = Math.Max(3, (int)Math.Round(total / spec.PitchNm));
            var step = total / count;
            for (var k = 0; k < count; k++)
            {
                var at = k * step;
                var i = 0;
                while (i < lengths.Length - 1 && at > lengths[i]) { at -= lengths[i]; i++; }
                var t = lengths[i] <= 0 ? 0 : Math.Min(1, at / lengths[i]);
                var a = ring[i];
                var b = ring[(i + 1) % ring.Length];
                var edge = Math.Max(1, lengths[i]);
                points.Add((a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, (b.X - a.X) / edge, (b.Y - a.Y) / edge));
            }
        }
        var kept = new List<(double X, double Y, double Tx, double Ty)>();
        foreach (var p in points)
            if (kept.All(k => Math.Sqrt(Math.Pow(k.X - p.X, 2) + Math.Pow(k.Y - p.Y, 2)) >= 0.75 * spec.PitchNm))
                kept.Add(p);
        return kept;
    }

    static JsonElement FenceViaProps(FenceSpec spec, double x, double y) => JsonSerializer.SerializeToElement(new
    {
        net_name = spec.Net, at_nm = new[] { (long)Math.Round(x), (long)Math.Round(y) }, diameter_nm = spec.DiameterNm, hole_diameter_nm = spec.HoleNm,
        start_layer = spec.StartLayer, stop_layer = spec.StopLayer
    }, JsonOptions.Default);

    /// <summary>STITCH-MOVE: a hole-to-hole or mask-sliver conflict with an accepted site of the same generator (a segment joint).</summary>
    static bool JointConflict(string why, FenceSpec spec) => why == "hole_to_hole site " + spec.Id || why == "mask_sliver site " + spec.Id || why == "copper_gap site " + spec.Id;

    /// <summary>STITCH-MOVE3: two round via copper discs closer than the required gap (edge to edge = centre distance - both
    /// radii). Live par6 (STITCH-MOVE2): two moved sites of one fence at 0.600 mm centre distance with 0.6 mm vias touched, their
    /// mask openings merged (no sliver) and holes passed, and Altium flagged the same-net pair (DRC +2). Touching (gap 0) is
    /// always a violation, even when the required gap is 0.</summary>
    internal static bool CopperGapViolates(double centreDistance, double diameterA, double diameterB, double requiredGap) =>
        centreDistance - (diameterA + diameterB) / 2.0 < Math.Max(requiredGap, 1);

    /// <summary>STITCH-MOVE3 (ruling main 20:39): the copper gap a fence site needs to another via, ANY net (same net included):
    /// the gap of the dominant DRC-enabled clearance rule for the pair; when no rule resolves, the board's minimum clearance.</summary>
    static double PairClearance(PCB.IPCB_Board board, PCB.IPCB_Primitive probe, PCB.IPCB_Primitive other, PCB.TRuleKind clearance, double boardMinimum) =>
        board.Internal_FindDominantRuleForObjectPair(probe, other, (int)clearance) is { } found
        && AltiumCast.Rule<PCB.IPCB_ClearanceConstraint>((PCB.IPCB_Rule)found, clearance) is { } rule && ((PCB.IPCB_Rule)found).GetState_DRCEnabled()
            ? Nm(rule.GetState_Gap()) : boardMinimum;

    /// <summary>The smallest gap of the board's DRC-enabled clearance rules (0 when there is none).</summary>
    static double BoardMinimumClearance(PCB.IPCB_Board board, PCB.TRuleKind clearance) =>
        PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("eRuleObject")).Cast<PCB.IPCB_Rule>()
            .Where(rule => PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == clearance && rule.GetState_DRCEnabled())
            .Select(rule => Nm(((PCB.IPCB_ClearanceConstraint)rule).GetState_Gap())).DefaultIfEmpty(0).Min();

    /// <summary>STITCH-MOVE: shifts (nm along the site's path tangent) tried for a joint site, smallest first, within the pitch
    /// tolerance of 0.25 pitch (sites closer than 0.75 pitch merge, so a site may move up to a quarter pitch); steps of 1/40
    /// pitch; at equal size the direction away from the conflicting site (away = +1 or -1 along the tangent) comes first.</summary>
    internal static IEnumerable<double> JointShifts(double pitchNm, int away)
    {
        const int Steps = 10;
        for (var k = 1; k <= Steps; k++)
        {
            var shift = k * 0.25 * pitchNm / Steps;
            yield return away * shift;
            yield return -away * shift;
        }
    }

    /// <summary>+1 when moving along the tangent leads away from the nearest accepted site of the same generator, else -1.</summary>
    static int AwayFromSameGenerator((double X, double Y) at, (double X, double Y) tangent, FenceSpec spec, List<(double X, double Y, FenceSpec Spec, PCB.IPCB_Primitive Probe)> accepted)
    {
        var near = accepted.Where(other => ReferenceEquals(other.Spec, spec)).OrderBy(other => Math.Pow(other.X - at.X, 2) + Math.Pow(other.Y - at.Y, 2)).Select(other => ((double X, double Y)?)(other.X, other.Y)).FirstOrDefault();
        return near is { } n && (at.X - n.X) * tangent.X + (at.Y - n.Y) * tangent.Y < 0 ? -1 : 1;
    }

    /// <summary>Conflict of a candidate with a site already accepted (earlier generator, or earlier site of the same generator): same-net sites of other generators
    /// closer than 0.75 of the smaller pitch merge (the earlier one serves both), otherwise Altium hole-to-hole, other-net
    /// clearance and solder-mask-sliver rules between the two via probes; hole-to-hole also geometrically (rule gap).</summary>
    static string? SiteConflict(PCB.IPCB_Board board, PCB.IPCB_Primitive probe, FenceSpec spec, (double X, double Y) at,
        List<(double X, double Y, FenceSpec Spec, PCB.IPCB_Primitive Probe)> accepted, PCB.TRuleKind clearance, PCB.TRuleKind holeToHole, PCB.TRuleKind sliver, double boardMinimum)
    {
        foreach (var other in accepted)
        {
            var d = Math.Sqrt(Math.Pow(other.X - at.X, 2) + Math.Pow(other.Y - at.Y, 2));
            if (d > 5 * Mm + spec.DiameterNm + other.Spec.DiameterNm)
                continue;
            // STITCH-D4: sites of the same generator are 0.75 pitch apart or more (FenceCandidates), but at segment joints that
            // can still leave a mask sliver (live: 3 rows of 6.6-8.9 mil); only the merge test is cross-generator.
            var sameGenerator = ReferenceEquals(other.Spec, spec);
            if (!sameGenerator && Eq(other.Spec.Net, spec.Net) && d < 0.75 * Math.Min(spec.PitchNm, other.Spec.PitchNm))
                return "merged " + other.Spec.Id;
            var holeGap = board.Internal_FindDominantRuleForObjectPair(probe, other.Probe, (int)holeToHole) is PCB.IPCB_Rule rule && rule.GetState_DRCEnabled()
                ? Nm(((PCB.IPCB_HoleToHoleClearanceRule)rule).GetState_Gap()) : 0;
            if (d - (spec.HoleNm + other.Spec.HoleNm) / 2.0 < holeGap)
                return "hole_to_hole site " + other.Spec.Id;
            // STITCH-MOVE3: copper edge-to-edge gap to every accepted site, any net and any generator (same net included).
            if (CopperGapViolates(d, spec.DiameterNm, other.Spec.DiameterNm, PairClearance(board, probe, other.Probe, clearance, boardMinimum)))
                return "copper_gap site " + other.Spec.Id;
            if (!Eq(other.Spec.Net, spec.Net) && GeometryDistanceActions.GatedActualCheck(board, probe, other.Probe, clearance, "PCB_VIA_FENCE_MUTATED").Violation is not null)
                return "clearance site " + other.Spec.Id;
            if (GeometryDistanceActions.GatedActualCheck(board, probe, other.Probe, sliver, "PCB_VIA_FENCE_MUTATED").Violation is not null
                || SliverGapViolates(d, ViaMaskOpening(board, probe, spec.DiameterNm, spec.HoleNm), ViaMaskOpening(board, other.Probe, other.Spec.DiameterNm, other.Spec.HoleNm), Sliver(board, probe)))
                return "mask_sliver site " + other.Spec.Id;
        }
        return null;
    }

    /// <summary>STITCH-SLIVER-SITECHECK: Altium's pair ActualCheck for MinimumSolderMaskSliver does not report a detached probe
    /// via against a board via (STITCH-FENCE f1: 3 sliver rows between fence and fresh grid vias, DRC 224->227), so round via
    /// mask openings are also checked by geometry: opening radius = diameter/2 + the dominant SolderMaskExpansion, sliver =
    /// centre distance - both radii; 0 &lt; sliver &lt; the dominant MinimumSolderMaskSliver gap is a violation (merged openings
    /// leave no sliver). Conservative for tented vias.</summary>
    internal static bool SliverGapViolates(double centreDistance, double openingA, double openingB, double minSliver)
    {
        if (openingA < 0 || openingB < 0)   // a via without a mask opening leaves no sliver
            return false;
        var gap = centreDistance - openingA - openingB;
        return minSliver > 0 && gap > 0 && gap < minSliver;
    }

    static bool SliverByGeometry(PCB.IPCB_Board board, PCB.IPCB_Primitive probe, (double X, double Y) at, double diameter, PCB.IPCB_Primitive other)
    {
        if (!PcbBoardFinishActions.IsVia(other))   // object id, not a COM type test (a pad: "Interface not supported")
            return false;
        var via = (PCB.IPCB_Via)other;
        if (via.GetState_IsTenting_Top() && via.GetState_IsTenting_Bottom())   // no mask opening: no sliver
            return false;
        var d = Math.Sqrt(Math.Pow(Nm(via.GetState_XLocation()) - at.X, 2) + Math.Pow(Nm(via.GetState_YLocation()) - at.Y, 2));
        return SliverGapViolates(d, ViaMaskOpening(board, probe, diameter, Nm(((PCB.IPCB_Via)probe).GetState_HoleSize())),
            ViaMaskOpening(board, other, Nm(via.GetState_Size()), Nm(via.GetState_HoleSize())), Sliver(board, probe));
    }

    /// <summary>STITCH-D3: mask opening radius of a round via: the via's own mask mode wins over the rule (manual expansion,
    /// no mask = no opening), measured from the hole edge when the via says so; -1 = no opening.</summary>
    internal static double MaskOpeningRadius(string mode, double manualNm, double ruleNm, bool fromHoleEdge, double diameterNm, double holeNm) =>
        mode == "none" ? -1 : (fromHoleEdge ? holeNm : diameterNm) / 2.0 + (mode == "manual" ? manualNm : ruleNm);

    static double ViaMaskOpening(PCB.IPCB_Board board, PCB.IPCB_Primitive via, double diameterNm, double holeNm)
    {
        var primitive2 = (PCB.IPCB_Primitive2)via;
        var mode = PCB.IPCB_Primitive2Helper.GetState_SolderMaskExpansionMode(primitive2);
        var name = mode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_Manual") ? "manual"
            : mode == AltiumEnum.Value<PCB.TMaskExpansionMode>("eMaskExpansionMode_NoMask") ? "none" : "rule";
        return MaskOpeningRadius(name, Nm(primitive2.GetState_SolderMaskExpansion()), name == "rule" ? MaskExpansion(board, via) : 0,
            ((PCB.IPCB_Via)via).GetState_SolderMaskExpansionFromHoleEdge(), diameterNm, holeNm);
    }

    /// <summary>Net names of the internal plane layers (a through via of that net connects to the plane).</summary>
    static string[] PlaneNets(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var nets = new List<string>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var id = PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
            if (id < AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") || id > AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16") || layer is not PCB.IPCB_LayerObject legacy)
                continue;
            if (board.GetState_InternalPlaneNetName(PCB.IPCB_LayerObjectHelper.V7_LayerID(legacy)) is { Length: > 0 } net)
                nets.Add(net);
        }
        return nets.ToArray();
    }

    static FencePlan[] PlanFences(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, FenceSpec[] specs, string prefix, Dictionary<string, PCB.IPCB_Net> nets, List<StaleGroup> stale)
    {
        var objects = PcbTopologyActions.Objects(board);
        var copper = CopperOf(board, objects).ToArray();
        var owners = PcbTopologyActions.AssignOwnership(prefix, specs.Select(spec => spec.Id), "FENCE_OWNERSHIP_DUPLICATE");
        var (edges, contours) = Outline(board);
        var clearance = AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance");
        var holeToHole = AltiumEnum.Value<PCB.TRuleKind>("eRule_HoleToHoleClearance");
        var sliver = AltiumEnum.Value<PCB.TRuleKind>("eRule_MinimumSolderMaskSliver");
        var planeNets = PlaneNets(board);
        var boardMinimum = BoardMinimumClearance(board, clearance);
        // Every via this prefix owns is regenerated or deleted by this plan: it is no obstacle (re-plan stays a no-op);
        // the sites accepted for earlier generators of the same plan are checked instead.
        var foreign = objects.Where(value => !(PcbBoardFinishActions.IsVia(value) && PcbTopologyActions.IsOwnedBy(value, prefix))).ToArray();
        var accepted = new List<(double X, double Y, FenceSpec Spec, PCB.IPCB_Primitive Probe)>();
        var plans = new List<FencePlan>();
        foreach (var spec in specs)
        {
            var ownership = owners[spec.Id];
            var owned = objects.Where(value => value.GetState_UnionIndex() == ownership).ToArray();
            if (owned.Any(value => !PcbBoardFinishActions.IsVia(value)))
                throw new ApiException(409, "FENCE_OWNERSHIP_COLLISION", spec.Id);
            var candidates = FenceCandidates(board, copper, spec, out var onPath);
            var skipped = new Dictionary<string, int>(StringComparer.Ordinal);
            var sample = new List<string>();
            void Skip(string why, (double X, double Y) at)
            {
                skipped[why] = skipped.GetValueOrDefault(why) + 1;
                if (sample.Count < 8)
                    sample.Add($"{why} at [{Math.Round(at.X)}, {Math.Round(at.Y)}]");
            }
            var moved = new Dictionary<string, int>(StringComparer.Ordinal);
            var movedSample = new List<string>();
            var sites = new List<(long X, long Y)>();
            if (candidates.Count > 0)
            {
                var area = new[] { (long)candidates.Min(p => p.X) - (long)(2 * Mm), (long)candidates.Min(p => p.Y) - (long)(2 * Mm), (long)candidates.Max(p => p.X) + (long)(2 * Mm), (long)candidates.Max(p => p.Y) + (long)(2 * Mm) };
                var all = Solids(board, foreign, true, area).ToArray();
                var solids = all.Where(s => s.Copper.Net is null || !Eq(s.Copper.Net, spec.Net)).ToArray();
                // Drilled / mask-opened neighbours of any net: Altium hole-to-hole and solder-mask-sliver rules.
                var drilled = all.Where(s => s.Copper.Kind is "via" or "pad").ToArray();
                var vias = all.Where(s => s.Copper.Kind == "via").ToArray();
                var through = Eq(RoomActions.StackLayerName(board, spec.StartLayer), RoomActions.StackLayerName(board, "Top Layer")) && Eq(RoomActions.StackLayerName(board, spec.StopLayer), RoomActions.StackLayerName(board, "Bottom Layer"));
                var mates = all.Where(s => s.Copper.Kind != "keepout" && Eq(s.Copper.Net, spec.Net)
                    && (through || s.AllLayers || Eq(s.Copper.Layer, spec.StartLayer) || Eq(s.Copper.Layer, spec.StopLayer))).ToArray();
                var plane = through && planeNets.Any(net => Eq(net, spec.Net));
                var used = new Dictionary<string, double>(StringComparer.Ordinal);
                // Every check of one site; null = the site is clear. probe = the detached probe via at the site.
                string? Check((double X, double Y) at, out PCB.IPCB_Primitive? probe)
                {
                    probe = null;
                    if (contours.Length > 0 && !InsideBoard(contours, at)) return "outside_board";
                    var p = Detached(server, board, "via", "PRBFENCE", FenceViaProps(spec, at.X, at.Y), nets);
                    probe = p;
                    var outlineGap = OutlineGap(board, p, used);
                    if (edges.Any(edge => RoutingGeometry.Distance(edge, at.X, at.Y, at.X, at.Y) < outlineGap + spec.DiameterNm / 2.0)) return "board_outline";
                    var box = Box(p);
                    // Net Antennae: a via must not dead-end on one track/pad. It needs same-net pour copper (polygon pour, region,
                    // fill) or an internal plane, or same-net copper on at least two of its layers (a multi-layer pad counts as all).
                    var piece = new RoutingGeometry.Piece(at.X, at.Y, at.X, at.Y, spec.DiameterNm / 2.0);
                    var touching = mates.Where(m => Overlaps(box, m.Copper.Box, (long)TouchNm) && PiecesGap([piece], m.Pieces) <= TouchNm).ToArray();
                    var touched = touching.Select(m => m.AllLayers ? "*" : m.Copper.Layer ?? "*").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var poured = touching.Any(m => m.Copper.Primitive.GetState_InPolygon() || m.Copper.Kind is "region" or "fill");
                    if (!plane && !poured && !touched.Contains("*") && touched.Length < 2)
                        return touched.Length == 0 ? "no_net_contact" : "dead_end " + string.Join("+", touching.Select(m => m.Copper.Kind).Distinct().Order(StringComparer.Ordinal));
                    var hit = solids.FirstOrDefault(solid => Overlaps(box, solid.Copper.Box, (long)Mm) && Hits(board, p, solid, clearance, "PCB_VIA_FENCE_MUTATED"));
                    if (hit is not null) return "clearance " + hit.Copper.Label;
                    var drill = drilled.FirstOrDefault(solid => Overlaps(box, solid.Copper.Box, (long)(Mm / 2)) && GeometryDistanceActions.GatedActualCheck(board, p, solid.Copper.Primitive, holeToHole, "PCB_VIA_FENCE_MUTATED").Violation is not null);
                    if (drill is not null) return "hole_to_hole " + drill.Copper.Label;
                    var mask = drilled.FirstOrDefault(solid => Overlaps(box, solid.Copper.Box, (long)(Mm / 2)) && (GeometryDistanceActions.GatedActualCheck(board, p, solid.Copper.Primitive, sliver, "PCB_VIA_FENCE_MUTATED").Violation is not null
                        || SliverByGeometry(board, p, at, spec.DiameterNm, solid.Copper.Primitive)));
                    if (mask is not null) return "mask_sliver " + mask.Copper.Label;
                    // STITCH-MOVE3: copper gap to every board via (grid vias included), any net, same net included.
                    var via = vias.FirstOrDefault(solid => Overlaps(box, solid.Copper.Box, (long)Mm) && AltiumCast.Pcb<PCB.IPCB_Via>(solid.Copper.Primitive, "eViaObject") is { } v
                        && CopperGapViolates(Math.Sqrt(Math.Pow(Nm(v.GetState_XLocation()) - at.X, 2) + Math.Pow(Nm(v.GetState_YLocation()) - at.Y, 2)), spec.DiameterNm, Nm(v.GetState_Size()),
                            PairClearance(board, p, solid.Copper.Primitive, clearance, boardMinimum)));
                    if (via is not null) return "copper_gap " + via.Copper.Label;
                    return SiteConflict(board, p, spec, at, accepted, clearance, holeToHole, sliver, boardMinimum);
                }
                foreach (var candidate in candidates)
                {
                    var at = (candidate.X, candidate.Y);
                    var why = Check(at, out var probe);
                    // STITCH-MOVE: a joint site that fails hole-to-hole or the mask sliver against an accepted site of the SAME
                    // generator is moved along its path instead of dropped (the earlier joint site stays): the smallest shift that
                    // passes every check, within the pitch tolerance; dropped only if no shifted position passes.
                    if (why is not null && JointConflict(why, spec))
                        foreach (var shift in JointShifts(spec.PitchNm, AwayFromSameGenerator(at, (candidate.Tx, candidate.Ty), spec, accepted)))
                        {
                            var to = (X: at.X + candidate.Tx * shift, Y: at.Y + candidate.Ty * shift);
                            if (!onPath(to) || Check(to, out var shifted) is not null)
                                continue;
                            var reason = why[..why.IndexOf(' ')];
                            moved[reason] = moved.GetValueOrDefault(reason) + 1;
                            if (movedSample.Count < 8)
                                movedSample.Add($"{reason} [{Math.Round(at.X)}, {Math.Round(at.Y)}] -> [{Math.Round(to.X)}, {Math.Round(to.Y)}] ({Math.Round(shift)} nm)");
                            (at, probe, why) = (to, shifted, null);
                            break;
                        }
                    if (why is not null) { Skip(why, at); continue; }
                    // A via with no same-net copper (pour, track, pad, plane) on its layers is a Net Antennae violation.
                    accepted.Add((at.X, at.Y, spec, probe!));
                    sites.Add(((long)Math.Round(at.X), (long)Math.Round(at.Y)));
                }
            }
            var differences = new List<string>();
            if (owned.Length != sites.Count)
                differences.Add($"via_count {owned.Length} -> {sites.Count}");
            else
            {
                var vias = owned.Cast<PCB.IPCB_Via>().Select(via => (X: Nm(via.GetState_XLocation()), Y: Nm(via.GetState_YLocation()), D: Nm(via.GetState_Size()), H: Nm(via.GetState_HoleSize()), Net: RoomActions.NetName(via))).ToArray();
                if (sites.Any(site => !vias.Any(via => Math.Abs(via.X - site.X) <= 10 && Math.Abs(via.Y - site.Y) <= 10)))
                    differences.Add("positions");
                if (vias.Any(via => Math.Abs(via.D - spec.DiameterNm) > 10 || Math.Abs(via.H - spec.HoleNm) > 10))
                    differences.Add("via_size");
                if (vias.Any(via => !Eq(via.Net, spec.Net)))
                    differences.Add("net");
            }
            var op = differences.Count == 0 ? "noop" : owned.Length == 0 ? "create" : "replace";
            plans.Add(new(spec, ownership, sites.ToArray(), skipped, sample.ToArray(), owned, op, differences.ToArray(), moved, movedSample.ToArray()));
        }
        var desired = plans.Select(plan => plan.Ownership).ToHashSet();
        foreach (var group in objects.Where(value => PcbBoardFinishActions.IsVia(value) && PcbTopologyActions.IsOwnedBy(value, prefix) && !desired.Contains(value.GetState_UnionIndex()))
            .GroupBy(value => value.GetState_UnionIndex()))
            stale.Add(new(group.Key, group.ToArray()));
        return plans.ToArray();
    }

    static object FenceRow(FencePlan plan) => FenceRow(plan, false);

    // full: also the planned via sites (absolute nm), e.g. for a caller that keeps its own vias clear of the fence.
    static object FenceRow(FencePlan plan, bool full) => !full ? FenceRowCompact(plan) : new
    {
        id = plan.Spec.Id, kind = plan.Spec.Kind, op = plan.Op, net = plan.Spec.Net, ownership_index = plan.Ownership, via_count = plan.Sites.Length,
        owned_now = plan.Owned.Length, differences = plan.Differences, skipped = plan.Skipped, skipped_sample = plan.SkippedSample,
        moved = plan.Moved, moved_count = plan.Moved.Values.Sum(), moved_sample = plan.MovedSample,
        generator = new { kind = plan.Spec.Kind, parameters_sha256 = plan.Spec.ParametersSha256 },
        sites_nm = plan.Sites.Select(site => new[] { site.X, site.Y }).ToArray()
    };

    static object FenceRowCompact(FencePlan plan) => new
    {
        id = plan.Spec.Id, kind = plan.Spec.Kind, op = plan.Op, net = plan.Spec.Net, ownership_index = plan.Ownership, via_count = plan.Sites.Length,
        owned_now = plan.Owned.Length, differences = plan.Differences, skipped = plan.Skipped, skipped_sample = plan.SkippedSample,
        moved = plan.Moved, moved_count = plan.Moved.Values.Sum(), moved_sample = plan.MovedSample,
        generator = new { kind = plan.Spec.Kind, parameters_sha256 = plan.Spec.ParametersSha256 }
    };

    /// <summary>Etch-owned vias of a fence generator that is no longer requested (deleted on apply).</summary>
    sealed record StaleGroup(int OwnershipIndex, PCB.IPCB_Primitive[] Primitives);

    static object StaleRow(StaleGroup stale) => new { op = "delete", ownership_index = stale.OwnershipIndex, via_count = stale.Primitives.Length };

    internal static object ViaFencePlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.via_fence.plan params", "path", "managed_prefix", "generators", "full");
        var (path, _, guard, server, board) = OpenReadOnly(client, parameters, "pcb.via_fence.plan");
        var prefix = FencePrefix(parameters);
        var nets = PcbTopologyActions.Nets(board);
        var stale = new List<StaleGroup>();
        var plans = PlanFences(server, board, FenceSpecs(parameters, nets), prefix, nets, stale);
        return guard.Seal(new
        {
            schema = "org.etch.pcb-via-fence-plan",
            version = "1.0.0",
            path,
            sha256 = guard.HashBefore,
            changes = plans.Select(plan => FenceRow(plan, JsonFields.Bool(parameters, "full", false))).Concat(stale.Select(StaleRow)).ToArray(),
            authority = "deterministic generator sites; Altium Clearance, HoleToHoleClearance and MinimumSolderMaskSliver checks per detached via probe, board-outline rule, same-net contact on two layers"
        });
    }

    static string FencePrefix(JsonElement parameters)
    {
        var prefix = PcbTopologyActions.Required(parameters, "managed_prefix");
        return prefix.Length >= 3 ? prefix : throw new ApiException(400, "MANAGED_PREFIX_TOO_SHORT", prefix);
    }

    internal static object ViaFenceApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.via_fence.apply params", "path", "expected_sha256", "managed_prefix", "generators", "strict", "drc", "repour", "drc_allowed_new");
        // Same guard as pcb.routing.topology.apply: repour none (default) | touched (pours the added/removed vias
        // overlap) | all; drc = native DRC before/after, more new rows than drc_allowed_new restores the backup.
        var repourMode = JsonFields.String(parameters, "repour", "none")!;
        if (repourMode is not ("none" or "touched" or "all"))
            throw new ApiException(400, "FENCE_REPOUR_INVALID", repourMode);
        var allowedNew = checked((int)JsonFields.Long(parameters, "drc_allowed_new", 0));
        if (allowedNew < 0)
            throw new ApiException(400, "FENCE_DRC_ALLOWED_INVALID", allowedNew.ToString());
        var context = PcbTopologyActions.Open(client, parameters, true);
        var input = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, input);
        var prefix = FencePrefix(parameters);
        var nets = PcbTopologyActions.Nets(context.Board);
        var specs = FenceSpecs(parameters, nets);
        var stale = new List<StaleGroup>();
        // DRC "before" runs before planning: planning binds detached probe vias to the board (rule queries), which must not
        // reach the baseline DRC (ROUTEAUX4: 21 baseline violations on a board whose plain pcb.drc reads 0).
        var drc = JsonFields.Bool(parameters, "drc", false);
        var drcBefore = drc ? PcbTopologyActions.DrcRows(client, context.Path, "before") : null;
        var plans = PlanFences(context.Server, context.Board, specs, prefix, nets, stale);
        var rows = plans.Select(FenceRow).Concat(stale.Select(StaleRow)).ToArray();
        if (JsonFields.Bool(parameters, "strict", false) && plans.Any(plan => plan.Skipped.Count > 0))
            throw new ApiException(422, "FENCE_SITES_SKIPPED", "strict: some generator sites fail the clearance/outline check.", new { changes = rows });
        if (plans.All(plan => plan.Op == "noop") && stale.Count == 0)
            return new { status = "noop", path = context.Path, output_sha256 = PcbTopologyActions.Hash(context.Path), changes = rows };
        var backup = PcbTopologyActions.Backup(context.Path);
        var written = new List<RouteApplyGuard.Copper>();
        void Touch(PCB.IPCB_Primitive value) => written.Add(new(RoomActions.NetName(value), RoomActions.LayerName(context.Board, value), Box(value)));
        JsonObject? repourReceipt = null;
        JsonObject? drcReceipt = null;
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var row in stale)
                    foreach (var primitive in row.Primitives)
                    {
                        Touch(primitive);
                        context.Board.RemovePCBObject(primitive);
                    }
                foreach (var plan in plans.Where(plan => plan.Op != "noop"))
                {
                    foreach (var primitive in plan.Owned)
                    {
                        Touch(primitive);
                        context.Board.RemovePCBObject(primitive);
                    }
                    foreach (var site in plan.Sites)
                    {
                        var via = RoomActions.CreateGeometry(context.Server, context.Board, "via", Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), FenceViaProps(plan.Spec, site.X, site.Y), nets);
                        via.SetState_UnionIndex(plan.Ownership);
                        context.Board.AddPCBObject(via);
                        Touch(via);
                    }
                }
                if (repourMode != "none")
                    repourReceipt = PcbTopologyActions.RepourForRoutes(context, repourMode, written);
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            if (drcBefore is not null)   // DRC after runs before the readback re-plan binds probes
                drcReceipt = PcbTopologyActions.DrcGate(client, context.Path, drcBefore, allowedNew, repourReceipt, "VIA_FENCE_DRC_REGRESSION", "fenced board");
            var reopened = Reopened(context);
            var afterStale = new List<StaleGroup>();
            var after = PlanFences(context.Server, reopened, specs, prefix, PcbTopologyActions.Nets(reopened), afterStale);
            if (after.Any(plan => plan.Op != "noop") || afterStale.Count > 0)
                throw new ApiException(422, "FENCE_READBACK_MISMATCH", "Re-plan after save/reopen is not a no-op.", new { residual = after.Select(FenceRow).Concat(afterStale.Select(StaleRow)).ToArray() });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = input,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                changes = rows,
                readback = new { replan = "noop", vias = after.Sum(plan => plan.Owned.Length) },
                repour = repourReceipt,
                drc = drcReceipt,
                authority = "IPCB_Board.AddPCBObject of typed vias (one ownership index per generator); save/close/reopen, re-plan no-op"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_VIA_FENCE_ROLLED_BACK"); throw; }
    }

    // ------------------------------------------------------------------ unused pad shapes

    sealed record PadFlip(PCB.IPCB_Primitive Primitive, string Label, string? Net, (PCB.V7_LayerBase Layer, string Name, bool Removed)[] Set);

    static (PadFlip[] Flips, int Scanned, string[] Unknown) PlanUnusedPads(PCB.IPCB_Board board, JsonElement parameters)
    {
        var mode = JsonFields.String(parameters, "mode") ?? "remove";
        if (mode is not ("remove" or "restore"))
            throw new ApiException(400, "UNUSED_PADS_MODE_INVALID", mode);
        var kinds = JsonFields.String(parameters, "objects") ?? "vias";
        if (kinds is not ("vias" or "pads" or "both"))
            throw new ApiException(400, "UNUSED_PADS_OBJECTS_INVALID", kinds);
        var includeOuter = JsonFields.Bool(parameters, "include_outer", false);
        var netFilter = parameters.TryGetProperty("nets", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(value => value.GetString() ?? "").ToArray() : null;
        var stack = PcbCopperActions.Stack(board);
        var signal = stack.Where(layer => layer.Kind == "signal").ToArray();
        var outer = new[] { signal.FirstOrDefault()?.Name, signal.LastOrDefault()?.Name };
        var objects = PcbTopologyActions.Objects(board);
        var copper = CopperOf(board, objects).Select(ItemOf).ToArray();
        var flips = new List<PadFlip>();
        var unknown = new List<string>();
        var scanned = 0;
        foreach (var item in copper)
        {
            var isVia = item.Kind == "via";
            var isThPad = item.Kind == "pad" && item.AllLayers && ((PCB.IPCB_Pad)item.Primitive).GetState_HoleSize() > 0;
            if (!(isVia && kinds != "pads" || isThPad && kinds != "vias"))
                continue;
            if (netFilter is not null && !netFilter.Any(name => Eq(name, item.Net)))
                continue;
            if (item.Primitive is not PCB.IPCB_StackObject stackObject)
            {
                unknown.Add(item.Label + ": no IPCB_StackObject");
                continue;
            }
            scanned++;
            IEnumerable<PcbCopperActions.StackLayer> span = signal;
            if (isVia)
            {
                var via = (PCB.IPCB_Via)item.Primitive;
                var high = PCB.IPCB_ViaHelper.GetState_HighLayer(via) is { } h ? board.LayerName(h) : null;
                var low = PCB.IPCB_ViaHelper.GetState_LowLayer(via) is { } l ? board.LayerName(l) : null;
                int start = Array.FindIndex(signal, layer => Eq(layer.Name, high)), stop = Array.FindIndex(signal, layer => Eq(layer.Name, low));
                if (start < 0 || stop < 0)
                {
                    unknown.Add(item.Label + ": span unknown");
                    continue;
                }
                span = signal[Math.Min(start, stop)..(Math.Max(start, stop) + 1)];
            }
            var set = new List<(PCB.V7_LayerBase, string, bool)>();
            foreach (var layer in span.Where(layer => includeOuter || !outer.Contains(layer.Name)))
            {
                bool removed;
                try { removed = PCB.IPCB_StackObjectHelper.GetState_IsPadRemoved(stackObject, layer.Layer); }
                catch (COMException) { unknown.Add(item.Label + ": " + layer.Name); continue; }
                bool want;
                if (mode == "restore")
                    want = false;
                else
                {
                    var connected = item.Net is not null && copper.Any(other => other.Primitive != item.Primitive && Eq(other.Net, item.Net) && OnLayer(other, layer.Name)
                        && !(other.AllLayers && other.Kind is "via" or "pad")   // a neighbouring via/TH pad is no connection on its own
                        && Overlaps(item.Box, other.Box, (long)TouchNm) && PiecesGap(item.Pieces, other.Pieces) <= TouchNm);
                    want = !connected;
                }
                if (want != removed)
                    set.Add((layer.Layer, layer.Name, want));
            }
            if (set.Count > 0)
                flips.Add(new(item.Primitive, item.Label, item.Net, set.ToArray()));
        }
        return (flips.ToArray(), scanned, unknown.Take(20).ToArray());
    }

    static object UnusedPadsSummary(PCB.IPCB_Board board, (PadFlip[] Flips, int Scanned, string[] Unknown) plan, bool full) => new
    {
        selection_sha256 = SelectionHash(board, plan.Flips.Select(flip => flip.Primitive)),
        scanned = plan.Scanned,
        objects_changed = plan.Flips.Length,
        layer_changes = plan.Flips.Sum(flip => flip.Set.Length),
        by_layer = plan.Flips.SelectMany(flip => flip.Set).GroupBy(set => set.Name + (set.Removed ? " remove" : " restore")).ToDictionary(g => g.Key, g => g.Count()),
        unknown = plan.Unknown,
        items = (full ? plan.Flips : plan.Flips.Take(8)).Select(flip => new { label = flip.Label, net = flip.Net, layers = flip.Set.Select(set => (set.Removed ? "-" : "+") + set.Name).ToArray() }).ToArray()
    };

    internal static object UnusedPadsPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.pads.unused.plan params", "path", "mode", "objects", "nets", "include_outer", "full");
        var (path, _, guard, _, board) = OpenReadOnly(client, parameters, "pcb.pads.unused.plan");
        var plan = PlanUnusedPads(board, parameters);
        return guard.Seal(new
        {
            schema = "org.etch.pcb-unused-pads-plan",
            version = "1.0.0",
            path,
            sha256 = guard.HashBefore,
            op = plan.Flips.Length == 0 ? "noop" : JsonFields.String(parameters, "mode") ?? "remove",
            changes = UnusedPadsSummary(board, plan, JsonFields.Bool(parameters, "full", false)),
            authority = "IPCB_StackObject IsPadRemoved per signal layer; connected = same-net copper (incl. pours) touching on that layer"
        });
    }

    internal static object UnusedPadsApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.pads.unused.apply params", "path", "expected_sha256", "expected_selection_sha256", "mode", "objects", "nets", "include_outer", "drc", "full");
        var context = PcbTopologyActions.Open(client, parameters, true);
        var input = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, input);
        var plan = PlanUnusedPads(context.Board, parameters);
        var summary = UnusedPadsSummary(context.Board, plan, JsonFields.Bool(parameters, "full", false));
        var selectionSha = SelectionHash(context.Board, plan.Flips.Select(flip => flip.Primitive));
        if (JsonFields.String(parameters, "expected_selection_sha256") is { } expected && !Eq(expected, selectionSha))
            throw new ApiException(409, "UNUSED_PADS_SELECTION_CHANGED", "The plan selects different pads now.", new { expected, actual = selectionSha });
        if (plan.Flips.Length == 0)
            return new { status = "noop", path = context.Path, output_sha256 = PcbTopologyActions.Hash(context.Path), changes = summary };
        var drc = JsonFields.Bool(parameters, "drc", false);
        var drcBefore = drc ? PcbInteractiveRouteActions.Drc(client, context.Path) : null;
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var flip in plan.Flips)
                {
                    foreach (var (layer, _, removed) in flip.Set)
                        PCB.IPCB_StackObjectHelper.SetState_IsPadRemoved((PCB.IPCB_StackObject)flip.Primitive, layer, removed);
                }
            }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var residual = PlanUnusedPads(Reopened(context), parameters);
            if (residual.Flips.Length != 0)
                throw new ApiException(422, "UNUSED_PADS_READBACK_MISMATCH", "Pad-removed states differ from the plan after save/reopen.", new { residual = UnusedPadsSummary(Reopened(context), residual, false) });
            var drcAfter = drc ? PcbInteractiveRouteActions.Drc(client, context.Path) : null;
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = input,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                changes = summary,
                readback = new { residual = 0 },
                drc_delta = DrcDeltaOf(drcBefore, drcAfter),
                authority = "IPCB_StackObjectHelper.SetState_IsPadRemoved per layer; save/close/reopen, re-plan no-op"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_UNUSED_PADS_ROLLED_BACK"); throw; }
    }
}
