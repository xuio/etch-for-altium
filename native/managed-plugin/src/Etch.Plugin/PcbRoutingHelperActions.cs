using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Geometry answers for a caller that routes itself (no autorouting): <c>pcb.routing.corridors</c> lists, per copper layer, the
/// bands of offsets in which a straight track of a given width between two points keeps every clearance; <c>pcb.routing.vias.suggest</c>
/// lists legal via sites next to pads, ranked by escape length. Both work on <see cref="RoutingGeometry"/> pieces of the board
/// copper with a clearance per pair from Altium's rule engine (unattached probes, never added), and re-check every answer they
/// return with <see cref="GeometryDistanceActions.GatedActualCheck"/>. Read-only (<see cref="ReadOnlyDocumentGuard"/>).
/// </summary>
internal static partial class PcbRoutingPathActions
{
    internal const string CorridorsSchema = "org.etch.pcb-routing-corridors";
    internal const string ViaSitesSchema = "org.etch.pcb-routing-via-sites";
    const string HelperAuthority = "RoutingGeometry over the board copper with per-pair gaps from IPCB_Board.Internal_FindDominantRuleForObjectPair on unattached probes (never added); every returned centreline / via site re-checked with GatedActualCheck (enabled + scope + ActualCheck)";

    sealed record Solid(Copper Copper, RoutingGeometry.Piece[] Pieces, bool AllLayers);

    internal static object Corridors(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.corridors params", "path", "from_mm", "to_mm", "net", "layers", "width_mm", "search_mm", "max_bands", "include_pours", "verify");
        var (path, _, guard, server, board) = OpenReadOnly(client, parameters, "pcb.routing.corridors");
        var origin = RoomActions.BoardOriginNm(board);
        var nets = PcbTopologyActions.Nets(board);
        double[] from = Point(parameters, "from_mm"), to = Point(parameters, "to_mm");
        RoutingGeometry.Frame frame;
        try { frame = RoutingGeometry.Frame.Of(from[0] * Mm + origin[0], from[1] * Mm + origin[1], to[0] * Mm + origin[0], to[1] * Mm + origin[1]); }
        catch (ArgumentException) { throw new ApiException(400, "CORRIDOR_POINTS_EQUAL", "from_mm and to_mm are the same point."); }
        var net = JsonFields.String(parameters, "net");
        if (net is not null)
            net = nets.TryGetValue(net, out var found) ? found.GetState_Name() : throw new ApiException(404, "NET_NOT_FOUND", net);
        var search = JsonFields.Double(parameters, "search_mm", 2.0);
        if (search <= 0 || search > 25)
            throw new ApiException(400, "SEARCH_RANGE_INVALID", "search_mm is 0 < search_mm <= 25 (each side of the from-to line).");
        var maxBands = Math.Clamp(JsonFields.Int(parameters, "max_bands", 3), 1, 50);
        var verify = JsonFields.Bool(parameters, "verify", true);
        var givenWidth = parameters.TryGetProperty("width_mm", out _) ? JsonFields.Double(parameters, "width_mm", 0) * Mm : (double?)null;
        if (givenWidth is not null && givenWidth <= 0)
            throw new ApiException(400, "WIDTH_INVALID", "width_mm > 0");
        if (givenWidth is null && net is null)
            throw new ApiException(400, "WIDTH_REQUIRED", "Give net (its width rule is used) or width_mm.");
        var signal = CopperLayers(board).Where(l => !l.Plane).ToArray();
        var layers = parameters.TryGetProperty("layers", out _)
            ? JsonFields.Strings(parameters, "layers").Select(n => signal.FirstOrDefault(l => string.Equals(l.Name, n, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(404, "LAYER_NOT_FOUND", n + " (signal layers: " + string.Join(", ", signal.Select(l => l.Name)) + ")")).ToArray()
            : signal;

        var objects = PcbTopologyActions.Objects(board);
        var includePours = JsonFields.Bool(parameters, "include_pours", false);
        var margin = MaxClearanceNm(board) + (givenWidth ?? 2 * Mm) + 1 * Mm;
        var window = search * Mm;
        // The corridor's bounding box (the whole band of offsets) plus the largest clearance: copper outside cannot matter.
        var corners = new[] { frame.ToXY(0, -window), frame.ToXY(0, window), frame.ToXY(frame.Length, -window), frame.ToXY(frame.Length, window) };
        var area = new[] { (long)(corners.Min(c => c.X) - margin), (long)(corners.Min(c => c.Y) - margin), (long)(corners.Max(c => c.X) + margin), (long)(corners.Max(c => c.Y) + margin) };
        var solids = Solids(board, objects, includePours, area).Where(s => net is null || s.Copper.Net is null || !string.Equals(s.Copper.Net, net, StringComparison.OrdinalIgnoreCase)).ToList();
        var (outline, contours) = Outline(board);
        var clearance = AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance");
        var rulesUsed = new SortedDictionary<string, double>(StringComparer.Ordinal);
        var layerRows = new JsonArray();
        var checkedPairs = 0;
        foreach (var layer in layers)
        {
            var width = givenWidth ?? PreferredWidth(server, board, nets, net!, layer);
            var probe = Detached(server, board, "track", "PRBCOR", TrackProps(net, layer.Name, frame.ToXY(0, 0), frame.ToXY(frame.Length, 0), width), nets);
            // Pitch: the clearance to a no-net track on this layer (the bus nets' pairwise rules are not looked up).
            var probeOther = Detached(server, board, "track", "PRBOTHER", JsonSerializer.SerializeToElement(new { layer = layer.Name, start_nm = new long[] { 0, 0 }, end_nm = new long[] { 1_000_000, 0 }, width_nm = 100_000 }, JsonOptions.Default), nets);
            var selfGap = Gap(board, probe, probeOther, clearance, rulesUsed);
            var onLayer = solids.Where(s => s.AllLayers || string.Equals(s.Copper.Layer, layer.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var blocked = new List<(double Lo, double Hi, int Owner)>();
            for (var i = 0; i < onLayer.Length; i++)
            {
                var reach = width / 2 + Gap(board, probe, onLayer[i].Copper.Primitive, clearance, rulesUsed);
                foreach (var piece in onLayer[i].Pieces)
                    foreach (var (lo, hi) in RoutingGeometry.Blocked(frame, piece, reach))
                        blocked.Add((lo, hi, i));
            }
            var outlineGap = OutlineGap(board, probe, rulesUsed);
            foreach (var edge in outline)
                foreach (var (lo, hi) in RoutingGeometry.Blocked(frame, edge, width / 2 + outlineGap))
                    blocked.Add((lo, hi, onLayer.Length));
            string Limit(int owner) => owner < 0 ? "window" : owner == onLayer.Length ? "board outline" : onLayer[owner].Copper.Label;
            // Bands beyond the board edge are free of copper but off the board: keep bands whose suggested centreline midpoint is inside.
            var free = RoutingGeometry.FreeBands(blocked, window);
            var bands = free.Where(b => contours.Length == 0 || InsideBoard(contours, frame.ToXY(frame.Length / 2, Math.Clamp(0, b.Lo, b.Hi)))).OrderBy(b => Math.Abs(Math.Clamp(0, b.Lo, b.Hi))).ToList();
            var rows = new List<object?[]>();
            foreach (var band in bands.Take(maxBands))
            {
                var (offset, fits) = RoutingGeometry.Suggest(band, width + selfGap);
                var (x1, y1) = frame.ToXY(0, offset);
                var (x2, y2) = frame.ToXY(frame.Length, offset);
                string? against = null;
                if (verify)
                {
                    var line = Detached(server, board, "track", "PRBLINE", TrackProps(net, layer.Name, (x1, y1), (x2, y2), width), nets);
                    var lineBox = Box(line);
                    foreach (var solid in onLayer)
                    {
                        if (!Overlaps(lineBox, solid.Copper.Box, (long)margin))
                            continue;
                        checkedPairs++;
                        if (Hits(board, line, solid, clearance, "ROUTING_CORRIDOR_MUTATED"))
                        {
                            against = solid.Copper.Label;
                            break;
                        }
                    }
                }
                rows.Add([R(band.Lo), R(band.Hi), fits, R(x1 - origin[0]), R(y1 - origin[1]), R(x2 - origin[0]), R(y2 - origin[1]), Limit(band.LoBy), Limit(band.HiBy),
                    verify ? (against is null ? "ok" : "violates " + against) : "not run"]);
            }
            var table = Table(["offset_min", "offset_max", "fits", "x1", "y1", "x2", "y2", "limit_right", "limit_left", "verified"], rows, bands.Count);
            layerRows.Add(new JsonObject
            {
                ["layer"] = layer.Name,
                ["width"] = R(width),
                ["pitch"] = R(width + selfGap),
                ["obstacles"] = onLayer.Length,
                ["bands"] = table,
            });
            var offBoard = free.Count - bands.Count;
            if (bands.Count == 0)
                // Nothing free: the obstacles that block the widest offset ranges inside the window.
                layerRows[^1]!["blocked_by"] = new JsonArray(blocked.Where(b => b.Hi > -window && b.Lo < window).GroupBy(b => b.Owner)
                    .Select(g => (Owner: g.Key, Lo: g.Min(b => b.Lo), Hi: g.Max(b => b.Hi))).OrderByDescending(b => Math.Min(b.Hi, window) - Math.Max(b.Lo, -window)).Take(3)
                    .Select(b => (JsonNode)string.Create(CultureInfo.InvariantCulture, $"{Limit(b.Owner)} {R(Math.Max(b.Lo, -window)):+0.0###;-0.0###}..{R(Math.Min(b.Hi, window)):+0.0###;-0.0###}"))
                    .Prepend(offBoard > 0 ? string.Create(CultureInfo.InvariantCulture, $"off board: {offBoard} free band(s) lie outside the board outline") : null).OfType<JsonNode>().ToArray());
            if (bands.Count > maxBands)
                layerRows[^1]!["omitted"] = $"{bands.Count - maxBands} band(s) further from the line: raise max_bands";
        }
        return guard.Seal(new JsonObject
        {
            ["schema"] = CorridorsSchema,
            ["version"] = "1.0.0",
            ["path"] = path,
            ["sha256"] = guard.HashBefore,
            ["frame"] = "board",
            ["units"] = "mm",
            ["from_mm"] = new JsonArray(from[0], from[1]),
            ["to_mm"] = new JsonArray(to[0], to[1]),
            ["net"] = net,
            ["search_mm"] = search,
            ["include_pours"] = includePours,
            ["layers"] = layerRows,
            ["rules"] = new JsonArray(rulesUsed.Select(r => (JsonNode)new JsonObject { ["rule"] = r.Key, ["gap"] = R(r.Value) }).ToArray()),
            ["checked_pairs"] = checkedPairs,
            ["definitions"] = "offset: signed distance of a straight centreline from the from-to line, positive = left of travel; a band is every offset "
                + "[offset_min, offset_max] at which the track (width, round ends, from x1,y1 to x2,y2) keeps the clearance rule to all other-net copper, "
                + "keepouts and the board outline (rounded inward to 0.1 um); x1..y2 is the centreline at the offset closest to the line; fits = parallel "
                + "tracks at pitch (width + the net's clearance) inside the band; limit_* = the copper bounding the band (window = search_mm reached: "
                + "widen search_mm for more); bands sorted by distance from the line, max_bands per layer (bands.total when more). Keepouts: Keep-Out-layer "
                + "and Multi-Layer keepouts block every layer, a keepout on a copper layer that layer. blocked_by (no band): the widest blockers, or "
                + "'off board' when the free bands lie outside the outline.",
            ["not_checked"] = new JsonArray("internal-plane copper (negative)", "poured copper unless include_pours (a repour clears it)", "board cutouts inside the outline", "blind/buried via spans (every via blocks every layer)", "clearance-matrix gaps per object kind (the rule's minimum gap is used; verified re-checks with ActualCheck)", "fits pitch: clearance to a no-net track on the layer, not the pairwise rule between the bus nets"),
            ["authority"] = HelperAuthority
        });
    }

    internal static object ViaSites(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.vias.suggest params", "path", "pads", "count", "max_escape_mm", "step_mm", "via", "width_mm", "layer", "directions", "tented", "include_pours", "verify");
        var (path, _, guard, server, board) = OpenReadOnly(client, parameters, "pcb.routing.vias.suggest");
        var origin = RoomActions.BoardOriginNm(board);
        var nets = PcbTopologyActions.Nets(board);
        var objects = PcbTopologyActions.Objects(board);
        var warnings = new List<string>();
        var pads = Pads(board, objects, origin, warnings);
        var refs = JsonFields.Strings(parameters, "pads").ToArray();
        if (refs.Length is 0 or > 64)
            throw new ApiException(400, "PADS_REQUIRED", "pads: 1..64 pad refs (designator.pad, as pcb.routing.context lists them).");
        var targets = refs.Select(r => pads.FirstOrDefault(p => string.Equals(p.Ref, r, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(404, pads.Any(p => p.Ref.StartsWith(r + "#", StringComparison.OrdinalIgnoreCase)) ? "PAD_REF_AMBIGUOUS" : "PAD_NOT_FOUND",
                r + (pads.Any(p => p.Ref.StartsWith(r + "#", StringComparison.OrdinalIgnoreCase)) ? " is used by several pads: " + string.Join(", ", pads.Where(p => p.Ref.StartsWith(r + "#", StringComparison.OrdinalIgnoreCase)).Select(p => p.Ref)) : ""))).ToArray();
        if (targets.FirstOrDefault(t => t.Net is null) is { } loose)
            throw new ApiException(422, "PAD_HAS_NO_NET", loose.Ref);
        var count = Math.Clamp(JsonFields.Int(parameters, "count", 3), 1, 8);
        var maxEscape = JsonFields.Double(parameters, "max_escape_mm", 2.0) * Mm;
        var step = JsonFields.Double(parameters, "step_mm", 0.05) * Mm;
        if (maxEscape <= 0 || maxEscape > 10 * Mm || step < 0.005 * Mm || step > 1 * Mm)
            throw new ApiException(400, "VIA_SEARCH_INVALID", "0 < max_escape_mm <= 10 and 0.005 <= step_mm <= 1");
        var directions = JsonFields.Numbers(parameters, "directions", 1, 36, "DIRECTIONS_INVALID") ?? [0, 45, 90, 135, 180, 225, 270, 315];
        var verify = JsonFields.Bool(parameters, "verify", true);
        var includePours = JsonFields.Bool(parameters, "include_pours", false);
        var copperLayers = CopperLayers(board);   // a through via meets keepouts on every copper layer, internal planes included
        var signal = copperLayers.Where(l => !l.Plane).ToArray();
        double? givenD = null, givenH = null;
        if (parameters.TryGetProperty("via", out var via))
        {
            JsonFields.Only(via, "via", "diameter_mm", "hole_mm");
            givenD = JsonFields.Double(via, "diameter_mm", 0) * Mm;
            givenH = JsonFields.Double(via, "hole_mm", 0) * Mm;
            if (givenD <= 0 || givenH <= 0 || givenH >= givenD)
                throw new ApiException(400, "VIA_SIZE_INVALID", "via is {diameter_mm, hole_mm} with 0 < hole_mm < diameter_mm");
        }
        var givenWidth = parameters.TryGetProperty("width_mm", out _) ? JsonFields.Double(parameters, "width_mm", 0) * Mm : (double?)null;
        if (givenWidth is not null && givenWidth <= 0)
            throw new ApiException(400, "WIDTH_INVALID", "width_mm > 0");

        // Mask: via openings unless tented (parameter, else the board's vias: tented when most are tented on both sides).
        var vias = objects.Where(PcbBoardFinishActions.IsVia).Cast<PCB.IPCB_Via>().ToArray();
        var tentedVias = vias.Count(v => v.GetState_IsTenting_Top() && v.GetState_IsTenting_Bottom());
        bool tented;
        string tentSource;
        if (parameters.TryGetProperty("tented", out _))
            (tented, tentSource) = (JsonFields.Bool(parameters, "tented", false), "parameter");
        else
            (tented, tentSource) = (vias.Length > 0 && tentedVias * 2 > vias.Length, $"board vias: {tentedVias} of {vias.Length} tented on both sides");
        var clearance = AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance");
        var rulesUsed = new SortedDictionary<string, double>(StringComparer.Ordinal);
        var margin = MaxClearanceNm(board) + maxEscape + 3 * Mm;
        var rows = new List<object?[]>();
        var blockedPads = new JsonArray();
        var chosen = new List<(string Net, double X, double Y, double Radius, PCB.IPCB_Primitive Probe)>();
        var sizes = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        double sliver = 0, viaMaskUsed = double.PositiveInfinity;
        var maskByNet = new JsonObject();
        var checkedPairs = 0;
        var omitted = new List<string>();
        foreach (var target in targets)
        {
            var net = target.Net!;
            var (d, h) = givenD is not null ? (givenD.Value, givenH!.Value) : ViaStyle(server, board, nets, net);
            sizes[net] = string.Create(CultureInfo.InvariantCulture, $"{R(d)}/{R(h)}");
            var layerName = JsonFields.String(parameters, "layer") ?? (target.Layer is { } pl && signal.Any(l => string.Equals(l.Name, pl, StringComparison.OrdinalIgnoreCase)) ? pl : signal[0].Name);
            var layer = signal.FirstOrDefault(l => string.Equals(l.Name, layerName, StringComparison.OrdinalIgnoreCase)) ?? throw new ApiException(404, "LAYER_NOT_FOUND", layerName);
            var width = givenWidth ?? PreferredWidth(server, board, nets, net, layer);
            double cx = target.XNm + origin[0], cy = target.YNm + origin[1];
            var probeVia = Detached(server, board, "via", "PRBVIA", ViaProps(net, cx, cy, d, h), nets);
            var probeTrack = Detached(server, board, "track", "PRBESC", TrackProps(net, layer.Name, (cx, cy), (cx + Mm, cy), width), nets);
            var viaMask = tented ? -1 : MaskExpansion(board, probeVia);
            var netSliver = Sliver(board, probeVia);
            viaMaskUsed = Math.Min(viaMaskUsed, viaMask);
            sliver = Math.Max(sliver, netSliver);
            maskByNet[net] = new JsonObject { ["via_expansion"] = viaMask < 0 ? null : R(viaMask), ["sliver"] = R(netSliver) };
            var area = new[] { (long)(cx - margin), (long)(cy - margin), (long)(cx + margin), (long)(cy + margin) };
            var obstacles = new List<RoutingGeometry.Obstacle>();
            var labels = new List<string>();
            var solids = Solids(board, objects, includePours, area).ToArray();
            foreach (var solid in solids)
            {
                var own = solid.Copper.Net is not null && string.Equals(solid.Copper.Net, net, StringComparison.OrdinalIgnoreCase);
                var mask = solid.Copper.Kind == "pad" && solid.Copper.Layer is { } padLayer && !IsInner(padLayer) ? MaskExpansion(board, solid.Copper.Primitive)
                    : solid.Copper.Kind == "via" && !tented ? MaskExpansion(board, solid.Copper.Primitive) : -1;
                if (own && mask < 0)
                    continue;
                var onPadLayer = solid.AllLayers || string.Equals(solid.Copper.Layer, layer.Name, StringComparison.OrdinalIgnoreCase);
                var viaGap = own ? double.NegativeInfinity : Gap(board, probeVia, solid.Copper.Primitive, clearance, rulesUsed);
                var trackGap = own || !onPadLayer ? -1 : Gap(board, probeTrack, solid.Copper.Primitive, clearance, rulesUsed);
                foreach (var piece in solid.Pieces)
                {
                    obstacles.Add(new(piece, viaGap, trackGap, mask, solid.Copper.Kind != "keepout" || solid.AllLayers || IsCopperLayer(copperLayers, solid.Copper.Layer)));
                    labels.Add(solid.Copper.Label);
                }
            }
            var outlineGap = OutlineGap(board, probeVia, rulesUsed);
            var (edges, contours) = Outline(board);
            if (contours.Length > 0 && !InsideBoard(contours, (cx, cy)))
                throw new ApiException(422, "PAD_OUTSIDE_BOARD", target.Ref);
            foreach (var edge in edges)
            {
                // The escape track may not cross the edge either, so no site lies beyond the outline.
                obstacles.Add(new(edge, outlineGap, outlineGap, -1));
                labels.Add("board outline");
            }
            foreach (var c in chosen)
            {
                var other = !string.Equals(c.Net, net, StringComparison.OrdinalIgnoreCase);
                obstacles.Add(new(new(c.X, c.Y, c.X, c.Y, c.Radius), other ? Gap(board, probeVia, c.Probe, clearance, rulesUsed) : double.NegativeInfinity,
                    other ? Gap(board, probeTrack, c.Probe, clearance, rulesUsed) : -1, tented ? -1 : viaMask));
                labels.Add("suggested via " + c.Net);
            }
            var failures = new int[obstacles.Count];
            var sites = RoutingGeometry.ViaSites(cx, cy, dir => RoutingGeometry.PadReach(target.SizeXNm, target.SizeYNm, target.Rotation, target.Round, dir), directions,
                d / 2, width / 2, viaMask, sliver, step, maxEscape, obstacles, failures);
            if (sites.Count == 0)
            {
                // Name what refused the candidates most often (each candidate counts its first failing obstacle).
                var worst = failures.Select((n, i) => (n, i)).Where(f => f.n > 0).GroupBy(f => labels[f.i]).Select(g => (Label: g.Key, N: g.Sum(f => f.n)))
                    .OrderByDescending(f => f.N).Take(3).Select(f => $"{f.Label} x{f.N}");
                blockedPads.Add((JsonNode)$"{target.Ref}: {string.Join(", ", worst)}");
                continue;
            }
            if (sites.Count > count)
                omitted.Add($"{target.Ref}: {sites.Count - count} more direction(s)");
            var rank = 0;
            foreach (var site in sites.Take(count))
            {
                rank++;
                string? against = null;
                PCB.IPCB_Primitive? siteProbe = null;
                if (verify)
                {
                    siteProbe = Detached(server, board, "via", "PRBSITE", ViaProps(net, site.X, site.Y, d, h), nets);
                    var escape = Detached(server, board, "track", "PRBSITEESC", TrackProps(net, layer.Name, (cx, cy), (site.X, site.Y), width), nets);
                    var probes = new[] { siteProbe, escape }.Concat(chosen.Where(c => !string.Equals(c.Net, net, StringComparison.OrdinalIgnoreCase)).Select(c => c.Probe)).ToArray();
                    foreach (var solid in solids.Where(s => s.Copper.Net is null || !string.Equals(s.Copper.Net, net, StringComparison.OrdinalIgnoreCase)))
                        foreach (var probe in probes.Take(2))
                        {
                            if (!Overlaps(Box(probe), solid.Copper.Box, (long)margin))
                                continue;
                            checkedPairs++;
                            if (Hits(board, probe, solid, clearance, "ROUTING_VIA_SITE_MUTATED"))
                                against ??= solid.Copper.Label;
                        }
                    foreach (var other in probes.Skip(2))
                    {
                        checkedPairs++;
                        if (GeometryDistanceActions.GatedActualCheck(board, siteProbe, other, clearance, "ROUTING_VIA_SITE_MUTATED").Violation is not null)
                            against ??= "suggested via " + RoomActions.NetName(other);
                    }
                }
                if (rank == 1)
                    chosen.Add((net, site.X, site.Y, d / 2, siteProbe ?? Detached(server, board, "via", "PRBSITE", ViaProps(net, site.X, site.Y, d, h), nets)));
                rows.Add([target.Ref, net, rank, R(site.X - origin[0]), R(site.Y - origin[1]), R(site.Escape), site.Direction,
                    site.Limit < 0 ? null : labels[site.Limit] + " +" + R(site.Margin).ToString(CultureInfo.InvariantCulture), site.MaskMerged ? "merged" : "clear",
                    verify ? (against is null ? "ok" : "violates " + against) : "not run"]);
            }
        }
        var result = new JsonObject
        {
            ["schema"] = ViaSitesSchema,
            ["version"] = "1.0.0",
            ["path"] = path,
            ["sha256"] = guard.HashBefore,
            ["frame"] = "board",
            ["units"] = "mm",
            ["sites"] = Table(["pad", "net", "rank", "x", "y", "escape", "dir", "limit", "mask", "verified"], rows),
            ["blocked"] = blockedPads,
            ["omitted"] = omitted.Count == 0 ? null : string.Join("; ", omitted) + " (raise count, max 8)",
            ["via"] = new JsonObject(sizes.Select(s => KeyValuePair.Create(s.Key, (JsonNode?)s.Value))),
            ["mask"] = new JsonObject { ["via_expansion"] = viaMaskUsed < 0 || double.IsInfinity(viaMaskUsed) ? null : R(viaMaskUsed), ["sliver"] = R(sliver), ["by_net"] = maskByNet, ["tented"] = tented, ["tented_source"] = tentSource },
            ["rules"] = new JsonArray(rulesUsed.Select(r => (JsonNode)new JsonObject { ["rule"] = r.Key, ["gap"] = R(r.Value) }).ToArray()),
            ["checked_pairs"] = checkedPairs,
            ["definitions"] = "Per pad, the first legal through-via centre along each direction (degrees, board frame) from the pad edge outwards in steps of "
                + "step_mm up to max_escape_mm, ranked by escape (pad edge to via centre); legal = via clearance to all other-net copper, keepouts and the "
                + "board outline, the straight escape track (pad centre to via, net width on the pad layer) keeps its clearance, and no solder mask sliver "
                + "(openings either merged or at least the sliver rule apart; mask=merged says the opening joins another, e.g. its own pad). Rank 1 of "
                + "each pad is an obstacle for the next pads (a pad row gets sites that fit together); limit = the tightest obstacle and its margin (mm). mask: via_expansion = the smallest, sliver = the largest "
                + "of the nets' rules (by_net per net).",
            ["not_checked"] = new JsonArray("internal-plane copper (negative)", "poured copper unless include_pours (a repour clears it)", "manual per-object mask expansions (the rule's expansion is used)", "board cutouts inside the outline", "blind/buried spans (sites are through vias)"),
            ["authority"] = HelperAuthority
        };
        if (warnings.Count > 0)
            result["warnings"] = new JsonArray(warnings.Where(w => targets.Any(t => t.Ref.StartsWith(w.Split(' ')[1] + "#", StringComparison.OrdinalIgnoreCase))).Select(w => (JsonNode)w).ToArray());
        return guard.Seal(result);
    }

    // ---------------------------------------------------------------- helper geometry from board objects

    static double[] Point(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out _))
            throw new ApiException(400, "POINT_REQUIRED", name + " is [x, y] in board millimetres.");
        return JsonFields.Numbers(parameters, name, 2, 2, "POINT_INVALID")!;
    }

    static JsonElement TrackProps(string? net, string layer, (double X, double Y) a, (double X, double Y) b, double width) => net is null
        ? JsonSerializer.SerializeToElement(new { layer, start_nm = new[] { (long)Math.Round(a.X), (long)Math.Round(a.Y) }, end_nm = new[] { (long)Math.Round(b.X), (long)Math.Round(b.Y) }, width_nm = (long)Math.Round(width) }, JsonOptions.Default)
        : JsonSerializer.SerializeToElement(new { net_name = net, layer, start_nm = new[] { (long)Math.Round(a.X), (long)Math.Round(a.Y) }, end_nm = new[] { (long)Math.Round(b.X), (long)Math.Round(b.Y) }, width_nm = (long)Math.Round(width) }, JsonOptions.Default);

    static JsonElement ViaProps(string net, double x, double y, double d, double h) =>
        JsonSerializer.SerializeToElement(new { net_name = net, at_nm = new[] { (long)Math.Round(x), (long)Math.Round(y) }, diameter_nm = (long)Math.Round(d), hole_diameter_nm = (long)Math.Round(h) }, JsonOptions.Default);

    /// <summary>Altium's clearance check for a probe against copper; a keepout (not reported by that check for detached probes)
    /// is hit on its own layer, or on every layer for Keep-Out-layer / Multi-Layer keepouts, when the probe comes closer than
    /// the dominant clearance gap (touching when no rule applies).</summary>
    static bool Hits(PCB.IPCB_Board board, PCB.IPCB_Primitive probe, Solid solid, PCB.TRuleKind clearance, string code)
    {
        if (GeometryDistanceActions.GatedActualCheck(board, probe, solid.Copper.Primitive, clearance, code).Violation is not null)
            return true;
        return solid.Copper.Kind == "keepout" && KeepoutHit(board, probe, solid.Copper, solid.AllLayers, clearance) is not null;
    }

    static double Gap(PCB.IPCB_Board board, PCB.IPCB_Primitive probe, PCB.IPCB_Primitive other, PCB.TRuleKind kind, IDictionary<string, double> used)
    {
        if (board.Internal_FindDominantRuleForObjectPair(probe, other, (int)kind) is not { } found || !((PCB.IPCB_Rule)found).GetState_DRCEnabled())
            return 0;
        var gap = Nm(((PCB.IPCB_ClearanceConstraint)found).GetState_Gap());
        used[((PCB.IPCB_Rule)found).GetState_Name()] = gap;
        return gap;
    }

    static double OutlineGap(PCB.IPCB_Board board, PCB.IPCB_Primitive probe, IDictionary<string, double> used)
    {
        if (board.Internal_FindDominantRuleForObject(probe, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_BoardOutlineClearance")) is not { } found || !((PCB.IPCB_Rule)found).GetState_DRCEnabled())
            return 0;
        var gap = Nm(((PCB.IPCB_BoardOutlineClearanceConstraint)found).GetState_Gap());
        used[((PCB.IPCB_Rule)found).GetState_Name()] = gap;
        return gap;
    }

    /// <summary>The dominant SolderMaskExpansion rule's expansion. Its DRC flag is not consulted: Altium applies a mask rule
    /// whether or not it is DRC-enabled (mask rules usually are not; STITCH-D2 missed 3 fence slivers that way).</summary>
    static double MaskExpansion(PCB.IPCB_Board board, PCB.IPCB_Primitive primitive) =>
        board.Internal_FindDominantRuleForObject(primitive, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_SolderMaskExpansion")) is { } found
            ? Nm(((RT_PCB.IPCB_SolderMaskExpansionRule)found).GetState_Expansion()) : 0;

    static double Sliver(PCB.IPCB_Board board, PCB.IPCB_Primitive probe) =>
        board.Internal_FindDominantRuleForObjectPair(probe, probe, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_MinimumSolderMaskSliver")) is { } found && ((PCB.IPCB_Rule)found).GetState_DRCEnabled()
            ? Nm(((PCB.IPCB_MinimumSolderMaskSliverRule)found).GetState_MinSolderMaskSliver()) : 0;

    static double PreferredWidth(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, Dictionary<string, PCB.IPCB_Net> nets, string net, LayerRow layer)
    {
        var probe = Detached(server, board, "track", "PRBW", TrackProps(net, layer.Name, (0, 0), (Mm, 0), 100_000), nets);
        return board.Internal_FindDominantRuleForObject(probe, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinWidth")) is { } found
            ? Nm(((PCB.IPCB_MaxMinWidthConstraint)found).GetState_FavoredWidth(layer.Id))
            : throw new ApiException(422, "WIDTH_RULE_MISSING", $"no width rule applies to {net} on {layer.Name}: give width_mm");
    }

    static (double D, double H) ViaStyle(PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, Dictionary<string, PCB.IPCB_Net> nets, string net)
    {
        var probe = Detached(server, board, "via", "PRBVS", ViaProps(net, 0, 0, 400_000, 200_000), nets);
        return board.Internal_FindDominantRuleForObject(probe, (int)AltiumEnum.Value<PCB.TRuleKind>("eRule_RoutingViaStyle")) is { } found && (PCB.IPCB_RoutingViaStyleRule)found is var style
            ? (Nm(style.GetState_PreferedWidth()), Nm(style.GetState_PreferedHoleWidth()))
            : throw new ApiException(422, "VIA_RULE_MISSING", $"no routing via style rule applies to {net}: give via {{diameter_mm, hole_mm}}");
    }

    static bool IsInner(string layer) => !layer.StartsWith("Top", StringComparison.OrdinalIgnoreCase) && !layer.StartsWith("Bottom", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(layer, "Multi-Layer", StringComparison.OrdinalIgnoreCase);

    static bool IsCopperLayer(LayerRow[] signal, string? layer) => layer is not null && signal.Any(l => string.Equals(l.Name, layer, StringComparison.OrdinalIgnoreCase));

    /// <summary>Copper (other than internal planes; pours only with includePours) and keepouts whose box meets the area, as
    /// geometry pieces. Vias, multi-layer pads and keep-out-layer objects block every signal layer.</summary>
    static IEnumerable<Solid> Solids(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, bool includePours, long[] area)
    {
        foreach (var c in CopperOf(board, objects, includePours))
            if (Overlaps(c.Box, area, 0))
                yield return new(c, PiecesOf(c), c.Kind == "via" || string.Equals(c.Layer, "Multi-Layer", StringComparison.OrdinalIgnoreCase));
        foreach (var (keepout, all) in KeepoutsOf(board, objects))
            if (Overlaps(keepout.Box, area, 0))
                yield return new(keepout with { Kind = "keepout" }, PiecesOf(keepout), all);
    }

    static RoutingGeometry.Piece[] PiecesOf(Copper c)
    {
        var p = c.Primitive;
        switch (c.Kind)
        {
            case "track":
                var t = (PCB.IPCB_Track)p;
                return [new(Nm(t.GetState_X1()), Nm(t.GetState_Y1()), Nm(t.GetState_X2()), Nm(t.GetState_Y2()), Nm(t.GetState_Width()) / 2.0)];
            case "arc":
            {
                var a = (PCB.IPCB_Arc)p;
                double cx = Nm(a.GetState_CenterX()), cy = Nm(a.GetState_CenterY()), r = Nm(a.GetState_Radius()), w = Nm(a.GetState_LineWidth());
                double start = a.GetState_StartAngle(), sweep = ((a.GetState_EndAngle() - start) % 360 + 360) % 360;
                if (sweep < 1e-9)
                    sweep = 360;
                var n = Math.Max(1, (int)Math.Ceiling(sweep / 10));
                var each = sweep / n;
                var sag = r * (1 - Math.Cos(each * Math.PI / 360));   // chords inside the arc: grow by the sagitta (conservative)
                return Enumerable.Range(0, n).Select(i =>
                {
                    double a1 = (start + i * each) * Math.PI / 180, a2 = (start + (i + 1) * each) * Math.PI / 180;
                    return new RoutingGeometry.Piece(cx + r * Math.Cos(a1), cy + r * Math.Sin(a1), cx + r * Math.Cos(a2), cy + r * Math.Sin(a2), w / 2 + sag);
                }).ToArray();
            }
            case "via":
                var v = (PCB.IPCB_Via)p;
                return [new(Nm(v.GetState_XLocation()), Nm(v.GetState_YLocation()), Nm(v.GetState_XLocation()), Nm(v.GetState_YLocation()), Nm(v.GetState_Size()) / 2.0)];
            case "pad":
                var pad = (PCB.IPCB_Pad)p;
                var shape = ((PCB.TShape)pad.Internal_GetState_TopShape()).ToString();
                var round = shape.Contains("Round", StringComparison.OrdinalIgnoreCase) && !shape.Contains("Rect", StringComparison.OrdinalIgnoreCase);
                return [RoutingGeometry.Pad(Nm(pad.GetState_XLocation()), Nm(pad.GetState_YLocation()), Nm(pad.GetState_TopXSize()), Nm(pad.GetState_TopYSize()), pad.GetState_Rotation(), round)];
            case "region":
                try
                {
                    if (PCB.IPCB_RegionHelper.GetMainContour((PCB.IPCB_Region)p) is { } contour && contour.GetState_Count() >= 3)
                        return [new(0, 0, 0, 0, 0, Enumerable.Range(0, contour.GetState_Count()).SelectMany(i => new double[] { Nm(contour.GetState_PointX(i)), Nm(contour.GetState_PointY(i)) }).ToArray())];
                }
                catch (COMException) { }
                break;
        }
        var b = c.Box;   // fills and anything else: the bounding box (conservative)
        return [new(0, 0, 0, 0, 0, [b[0], b[1], b[2], b[1], b[2], b[3], b[0], b[3]])];
    }

    static bool InsideBoard(double[][] contours, (double X, double Y) at) => contours.Count(c => RoutingGeometry.Inside(c, at.X, at.Y)) % 2 == 1;

    /// <summary>Board outline edges as zero-width pieces (the outline clearance rule is added per query) and its contours.</summary>
    static (RoutingGeometry.Piece[] Edges, double[][] Contours) Outline(PCB.IPCB_Board board)
    {
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        var polygon = outline is null ? null : PCB.IPCB_BoardOutlineHelper.BoardOutline_GeometricPolygon(outline);
        var edges = new List<RoutingGeometry.Piece>();
        var contours = new List<double[]>();
        if (polygon is null)
            return ([], []);
        for (var k = 0; k < polygon.GetState_Count(); k++)
        {
            var contour = PCB.IPCB_GeometricPolygonHelper.GetState_Contour(polygon, k);
            if (contour is null)
                continue;
            var n = contour.GetState_Count();
            if (n >= 3)
                contours.Add(Enumerable.Range(0, n).SelectMany(i => new double[] { Nm(contour.GetState_PointX(i)), Nm(contour.GetState_PointY(i)) }).ToArray());
            for (var i = 0; i < n; i++)
            {
                var j = (i + 1) % n;
                edges.Add(new(Nm(contour.GetState_PointX(i)), Nm(contour.GetState_PointY(i)), Nm(contour.GetState_PointX(j)), Nm(contour.GetState_PointY(j)), 0));
            }
        }
        return ([.. edges], [.. contours]);
    }
}
