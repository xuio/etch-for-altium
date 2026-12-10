using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Length tuning through explicit geometry: one straight track of a routed net becomes a mitred accordion
/// (MeanderCore) of plain native tracks, owned by one etch tuning ownership index per net, so a later plan can find,
/// re-measure and replace it. Lengths are Altium's own IPCB_Net routed length; apply saves, reopens, re-reads the
/// length, re-plans and compares a batch DRC with the one before the change, and restores the file on any mismatch.</summary>
internal static class PcbTuningActions
{
    internal const string OwnershipPrefix = "etch-tuning";
    const long DefaultToleranceNm = 50_000;

    sealed record Target(string Net, long TargetNm, string Source, long ToleranceNm, long? GapNm, long? MaxAmplitudeNm, string Side, string? Layer, string? Pair);
    sealed record Planned(Target Target, string Op, JsonObject Row, PCB.IPCB_Primitive[] RemoveGroup, PCB.IPCB_Track? Replace, string? Layer, long WidthNm, long[][] Points);

    internal static int TuneIndex(string net) => PcbTopologyActions.OwnershipIndex(OwnershipPrefix, net.ToUpperInvariant());

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.tuning.plan params", "path", "targets", "clearance_nm");
        var context = PcbTopologyActions.Open(client, parameters);
        var planned = PlanAll(context.Board, parameters);
        return new
        {
            schema = "org.etch.pcb-tuning-plan",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            change_count = planned.Count(item => item.Op is "tune" or "retune" or "remove"),
            blocked_count = planned.Count(item => item.Op == "blocked"),
            items = planned.Select(item => item.Row).ToArray(),
            authority = "AD26 IPCB_Net routed length, typed IPCB_Track/Arc/Via/Pad/Region geometry and clearance rules; read-only"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.tuning.apply params", "path", "expected_sha256", "targets", "clearance_nm", "repour", "drc");
        var repour = JsonFields.String(parameters, "repour", "auto");
        if (repour is not ("auto" or "never"))
            throw new ApiException(400, "TUNING_REPOUR_INVALID", repour ?? "");
        var checkDrc = JsonFields.Bool(parameters, "drc", true);
        var context = PcbTopologyActions.Open(client, parameters, true);
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var planned = PlanAll(context.Board, parameters);
        if (planned.Any(item => item.Op == "blocked"))
            throw new ApiException(422, "TUNING_BLOCKED", "At least one target cannot be tuned; nothing was changed.", new { items = planned.Select(item => item.Row).ToArray() });
        if (planned.All(item => item.Op == "noop"))
            return new { status = "noop", path = context.Path, output_sha256 = PcbTopologyActions.Hash(context.Path), items = planned.Select(item => item.Row).ToArray() };
        var before = checkDrc ? DrcCounts(client, context.Path, "before") : null;
        var backup = PcbTopologyActions.Backup(context.Path);
        var steps = new List<object>();
        // Touched layers are known at plan time, so the DRC baseline is the same board repoured as the write will repour it.
        var touched = planned.Where(item => item.Op != "noop" && item.Layer is not null).Select(item => item.Layer!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var repourPlanned = repour == "auto" && PcbTopologyActions.Objects(context.Board).Any(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject") && touched.Contains(RoomActions.LayerName(context.Board, value) ?? ""));
        DrcSummary? baseline = null;
        try
        {
            if (repourPlanned && before is not null)
            {
                ((RT_PCB.IPCB_BoardEx2)(object)context.Board).RepourAllPolygons();
                baseline = DrcCounts(client, context.Path, "repoured-baseline");
            }
            var nets = PcbTopologyActions.Nets(context.Board);
            var layers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            context.Server.PreProcess();
            try
            {
                foreach (var item in planned.Where(item => item.Op != "noop"))
                {
                    foreach (var old in item.RemoveGroup)
                        context.Board.RemovePCBObject(old);
                    if (item.Replace is not null)
                        context.Board.RemovePCBObject(item.Replace);
                    var created = 0;
                    for (var i = 1; i < item.Points.Length; i++)
                    {
                        var props = JsonSerializer.SerializeToElement(new { layer = item.Layer, net_name = item.Target.Net, start_nm = item.Points[i - 1], end_nm = item.Points[i], width_nm = item.WidthNm }, JsonOptions.Default);
                        var track = RoomActions.CreateGeometry(context.Server, context.Board, "track", Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), props, nets);
                        if (item.Op != "remove")
                            track.SetState_UnionIndex(TuneIndex(item.Target.Net));
                        context.Board.AddPCBObject(track);
                        created++;
                    }
                    layers.Add(item.Layer!);
                    steps.Add(new { op = item.Op, net = item.Target.Net, removed = item.RemoveGroup.Length + (item.Replace is null ? 0 : 1), created, ownership_index = TuneIndex(item.Target.Net) });
                }
            }
            finally { context.Server.PostProcess(); }
            var repoured = false;
            if (repourPlanned || (repour == "auto" && PcbTopologyActions.Objects(context.Board).Any(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject") && layers.Contains(RoomActions.LayerName(context.Board, value) ?? ""))))
            {
                ((RT_PCB.IPCB_BoardEx2)(object)context.Board).RepourAllPolygons();
                repoured = true;
            }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var reopenedNets = PcbTopologyActions.Nets(reopened);
            var readback = planned.Select(item =>
            {
                var length = reopenedNets.TryGetValue(item.Target.Net, out var net) ? NativeUnits.CoordToNanometers(net.GetState_RoutedLength()) : -1;
                var owned = PcbTopologyActions.Objects(reopened).Count(value => value.GetState_UnionIndex() == TuneIndex(item.Target.Net));
                return new { net = item.Target.Net, target_nm = item.Target.TargetNm, tolerance_nm = item.Target.ToleranceNm, routed_length_nm = length, delta_nm = length - item.Target.TargetNm, tuning_track_count = owned, within_tolerance = Math.Abs(length - item.Target.TargetNm) <= item.Target.ToleranceNm };
            }).ToArray();
            if (readback.Any(row => !row.within_tolerance))
                throw new ApiException(422, "TUNING_LENGTH_READBACK_MISMATCH", "A tuned net is outside its tolerance after save/reopen.", new { readback });
            var replan = PlanAll(reopened, parameters);
            if (replan.Any(item => item.Op != "noop"))
                throw new ApiException(422, "TUNING_REPLAN_NOT_EMPTY", "The plan after save/reopen still has changes.", new { items = replan.Select(item => item.Row).ToArray() });
            JsonObject? drc = null;
            if (before is not null)
            {
                var after = DrcCounts(client, context.Path, "after");
                var (added, regressed) = DrcDelta(baseline ?? before, after);
                drc = new JsonObject { ["violations_before"] = before.Total, ["violations_repoured_baseline"] = baseline?.Total, ["violations_after"] = after.Total, ["compared_against"] = baseline is null ? "before" : "repoured-baseline", ["new_by_rule"] = JsonSerializer.SerializeToNode(added) };
                if (regressed)
                    throw new ApiException(422, "TUNING_DRC_REGRESSION", "The tuned board has DRC violations the original did not have.", new { drc });
            }
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = PcbTopologyActions.Required(parameters, "expected_sha256"),
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                items = planned.Select(item => item.Row).ToArray(),
                steps,
                repoured,
                readback,
                drc,
                authority = "AD26 typed IPCB_Track factory with an etch tuning ownership index, IPCB_BoardEx2.RepourAllPolygons, safe-save/close/reopen, IPCB_Net routed length readback, re-plan and before/after IPCB_Board batch DRC"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_TUNING_ROLLED_BACK"); throw; }
    }

    internal sealed record DrcSummary(int Total, Dictionary<string, int> Rules);

    internal static DrcSummary DrcCounts(IClient client, string path, string tag, string kind = "tuning")
    {
        var report = Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "-" + kind + "-drc-" + tag + ".html");
        var result = JsonSerializer.SerializeToElement(PcbActions.RunDrc(client, JsonSerializer.SerializeToElement(new { path, report_path = report, collision_check = false }, JsonOptions.Default)), JsonOptions.Default);
        var rules = new Dictionary<string, int>(StringComparer.Ordinal);
        var total = 0;
        if (result.TryGetProperty("violations", out var violations) && violations.ValueKind == JsonValueKind.Array)
            foreach (var violation in violations.EnumerateArray())
            {
                // Violation names carry a per-run counter ("0001: Track / Pad"); the key drops it.
                var name = violation.TryGetProperty("name", out var value) && value.ValueKind == JsonValueKind.String ? System.Text.RegularExpressions.Regex.Replace(value.GetString()!, @"^\d+:\s*", "") : "?";
                rules[name] = rules.GetValueOrDefault(name) + 1;
                total++;
            }
        return new(total, rules);
    }

    /// <summary>Shared DRC delta of the guarded writes (tuning, teardrops, hole actions): violation kinds whose count grew
    /// against the baseline, and whether the write regressed (a grown kind or a higher total).</summary>
    internal static (Dictionary<string, int> Added, bool Regressed) DrcDelta(DrcSummary baseline, DrcSummary after)
    {
        var added = after.Rules.Where(pair => pair.Value > baseline.Rules.GetValueOrDefault(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value - baseline.Rules.GetValueOrDefault(pair.Key));
        return (added, added.Count > 0 || after.Total > baseline.Total);
    }

    static Target[] Targets(PCB.IPCB_Board board, JsonElement parameters, Dictionary<string, PCB.IPCB_Net> nets)
    {
        var result = new List<Target>();
        foreach (var spec in PcbTopologyActions.Array(parameters, "targets"))
        {
            JsonFields.Only(spec, "tuning target", "net", "target_length_nm", "match_net", "differential_pair", "tolerance_nm", "gap_nm", "max_amplitude_nm", "side", "layer");
            var tolerance = JsonFields.Long(spec, "tolerance_nm", DefaultToleranceNm);
            if (tolerance <= 0)
                throw new ApiException(400, "TUNING_TOLERANCE_INVALID", tolerance.ToString());
            var side = JsonFields.String(spec, "side", "auto")!;
            long? gap = spec.TryGetProperty("gap_nm", out _) ? JsonFields.Long(spec, "gap_nm") : null;
            long? amplitude = spec.TryGetProperty("max_amplitude_nm", out _) ? JsonFields.Long(spec, "max_amplitude_nm") : null;
            var layer = JsonFields.String(spec, "layer");
            var pairName = JsonFields.String(spec, "differential_pair");
            var netName = JsonFields.String(spec, "net");
            var match = JsonFields.String(spec, "match_net");
            var explicitTarget = spec.TryGetProperty("target_length_nm", out _);
            if ((pairName is null) == (netName is null))
                throw new ApiException(400, "TUNING_TARGET_SUBJECT_REQUIRED", "Specify exactly one of net or differential_pair.");
            if (pairName is not null)
            {
                if (explicitTarget || match is not null)
                    throw new ApiException(400, "TUNING_TARGET_AMBIGUOUS", "A differential_pair target matches its own legs; omit target_length_nm and match_net.");
                var (positive, negative) = Pair(board, pairName);
                var positiveLength = Routed(nets, positive);
                var negativeLength = Routed(nets, negative);
                var (shorter, longer, length) = positiveLength <= negativeLength ? (positive, negative, negativeLength) : (negative, positive, positiveLength);
                result.Add(new(shorter, length, "differential_pair:" + pairName + " (" + longer + ")", tolerance, gap, amplitude, side, layer, pairName));
                continue;
            }
            if (explicitTarget == (match is not null))
                throw new ApiException(400, "TUNING_TARGET_LENGTH_REQUIRED", "Specify exactly one of target_length_nm or match_net.");
            if (!nets.ContainsKey(netName!))
                throw new ApiException(404, "NET_NOT_FOUND", netName!);
            var target = explicitTarget ? JsonFields.Long(spec, "target_length_nm") : Routed(nets, match!);
            if (target <= 0)
                throw new ApiException(400, "TUNING_TARGET_INVALID", netName!);
            result.Add(new(nets[netName!].GetState_Name(), target, explicitTarget ? "target_length_nm" : "match_net:" + match, tolerance, gap, amplitude, side, layer, null));
        }
        var duplicate = result.GroupBy(target => target.Net, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw new ApiException(400, "TUNING_DUPLICATE_NET", duplicate.Key);
        var tuned = result.Select(target => target.Net).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (result.FirstOrDefault(target => target.Source.StartsWith("match_net:", StringComparison.Ordinal) && tuned.Contains(target.Source["match_net:".Length..])) is { } chained)
            throw new ApiException(400, "TUNING_MATCH_NET_ALSO_TUNED", chained.Net, new { match_net = chained.Source["match_net:".Length..] });
        return result.ToArray();
    }

    static long Routed(Dictionary<string, PCB.IPCB_Net> nets, string name)
        => nets.TryGetValue(name, out var net) ? NativeUnits.CoordToNanometers(net.GetState_RoutedLength()) : throw new ApiException(404, "NET_NOT_FOUND", name);

    static (string Positive, string Negative) Pair(PCB.IPCB_Board board, string name)
    {
        foreach (var value in PcbTopologyActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject")))
        {
            var pair = (PCB.IPCB_DifferentialPair)value;
            if (!string.Equals(pair.GetState_Name(), name, StringComparison.OrdinalIgnoreCase))
                continue;
            var raw = (RT_PCB.IPCB_DifferentialPair)(object)pair;
            var positive = raw.GetState_PositiveNet()?.GetState_Name();
            var negative = raw.GetState_NegativeNet()?.GetState_Name();
            if (positive is null || negative is null)
                throw new ApiException(422, "DIFFERENTIAL_PAIR_INCOMPLETE", name);
            return (positive, negative);
        }
        throw new ApiException(404, "DIFFERENTIAL_PAIR_NOT_FOUND", name);
    }

    static bool IsTrack(PCB.IPCB_Primitive value) => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject");
    static bool IsRule(PCB.IPCB_Primitive value) => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject");
    static long[] Start(PCB.IPCB_Track track) => [NativeUnits.CoordToNanometers(track.GetState_X1()), NativeUnits.CoordToNanometers(track.GetState_Y1())];
    static long[] End(PCB.IPCB_Track track) => [NativeUnits.CoordToNanometers(track.GetState_X2()), NativeUnits.CoordToNanometers(track.GetState_Y2())];
    static double Length(PCB.IPCB_Track track) => MeanderCore.Length([Start(track), End(track)]);
    /// <summary>Direction-free endpoints: the lexicographically smaller point first, so "left"/"right" and the geometry
    /// do not depend on how a track or a restored tuning chain happens to be stored.</summary>
    static (long[] A, long[] B) Ordered(long[] p, long[] q) => p[0] < q[0] || (p[0] == q[0] && p[1] <= q[1]) ? (p, q) : (q, p);

    static long DefaultClearance(PCB.IPCB_Board board)
    {
        var gaps = PcbTopologyActions.Objects(board).Where(value => IsRule(value)).Cast<PCB.IPCB_Rule>()
            .Where(rule => rule.GetState_DRCEnabled() && AltiumEnum.NameOf(PCB.IPCB_RuleHelper.GetState_RuleKind(rule)) == "eRule_Clearance" && rule is PCB.IPCB_ClearanceConstraint)
            .Select(rule => NativeUnits.CoordToNanometers(((PCB.IPCB_ClearanceConstraint)rule).GetState_Gap())).ToArray();
        return gaps.Length == 0 ? 254_000 : gaps.Max();
    }

    static List<Planned> PlanAll(PCB.IPCB_Board board, JsonElement parameters)
    {
        var nets = PcbTopologyActions.Nets(board);
        var targets = Targets(board, parameters, nets);
        var clearance = parameters.TryGetProperty("clearance_nm", out _) ? JsonFields.Long(parameters, "clearance_nm") : DefaultClearance(board);
        var objects = PcbTopologyActions.Objects(board);
        var outline = PcbMirrorActions.Outline(board).Select(row => row!["vertex_nm"]!.AsArray().Select(v => v!.GetValue<long>()).ToArray()).ToArray();
        return targets.Select(target => PlanOne(board, objects, target, clearance, outline, nets)).ToList();
    }

    static Planned PlanOne(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, Target target, long clearance, long[][] outline, Dictionary<string, PCB.IPCB_Net> nets)
    {
        var routed = Routed(nets, target.Net);
        var index = TuneIndex(target.Net);
        var group = objects.Where(value => value.GetState_UnionIndex() == index && IsTrack(value)).ToArray();
        var netTracks = objects.Where(value => IsTrack(value) && !value.GetState_InPolygon() && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null
            && string.Equals(RoomActions.NetName(value), target.Net, StringComparison.OrdinalIgnoreCase) && RoomActions.LayerKind(value) == "copper" && !PcbKeepoutState.IsKeepout(value))
            .Cast<PCB.IPCB_Track>().ToArray();
        var row = new JsonObject
        {
            ["net"] = target.Net, ["target_source"] = target.Source, ["target_nm"] = target.TargetNm, ["tolerance_nm"] = target.ToleranceNm,
            ["routed_length_nm"] = routed, ["delta_nm"] = routed - target.TargetNm, ["clearance_nm"] = clearance, ["ownership_index"] = index,
            ["existing_tuning_track_count"] = group.Length
        };
        if (target.Pair is not null)
            row["differential_pair"] = target.Pair;
        Planned Result(string op, string? reason = null, PCB.IPCB_Primitive[]? remove = null, PCB.IPCB_Track? replace = null, string? layer = null, long width = 0, long[][]? points = null)
        {
            row["op"] = op;
            if (reason is not null)
                row["reason"] = reason;
            return new(target, op, row, remove ?? [], replace, layer, width, points ?? []);
        }
        if (routed <= 0 && netTracks.Length > 0)
            return Result("blocked", "routed-length-unavailable");
        if (Math.Abs(routed - target.TargetNm) <= target.ToleranceNm)
            return Result("noop");
        // Candidates: with an etch tuning group, only its straight replacement (re-tune in place); otherwise the net's
        // free straight tracks, longest first (ties by unique id), optionally on one layer.
        var candidates = new List<(PCB.IPCB_Track? Track, long[] A, long[] B, string Layer, long Width, long Base)>();
        if (group.Length > 0)
        {
            var tracks = group.Cast<PCB.IPCB_Track>().ToArray();
            var ends = tracks.SelectMany(track => new[] { Start(track), End(track) }).GroupBy(p => (p[0], p[1])).Where(g => g.Count() == 1).Select(g => g.First()).ToArray();
            if (ends.Length != 2)
                return Result("blocked", "tuning-group-not-a-chain", group);
            var groupLength = (long)Math.Round(tracks.Sum(Length));
            var straight = (long)Math.Round(MeanderCore.Length([ends[0], ends[1]]));
            var untuned = routed - groupLength + straight;
            row["untuned_length_nm"] = untuned;
            var layer = RoomActions.LayerName(board, tracks[0]) ?? "";
            var width = NativeUnits.CoordToNanometers(tracks[0].GetState_Width());
            if (Math.Abs(untuned - target.TargetNm) <= target.ToleranceNm)
            {
                var (from, to) = Ordered(ends[0], ends[1]);
                return Result("remove", null, group, null, layer, width, [from, to]);
            }
            if (untuned > target.TargetNm)
                return Result("blocked", "target-below-untuned-length", group);
            var (a, b) = Ordered(ends[0], ends[1]);
            candidates.Add((null, a, b, layer, width, untuned));
        }
        else
        {
            if (routed > target.TargetNm)
                return Result("blocked", "target-below-routed-length");
            foreach (var track in netTracks.Where(track => target.Layer is null || string.Equals(RoomActions.LayerName(board, track), target.Layer, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(Length).ThenBy(track => track.GetState_UniqueId(), StringComparer.Ordinal))
            {
                var (a, b) = Ordered(Start(track), End(track));
                candidates.Add((track, a, b, RoomActions.LayerName(board, track) ?? "", NativeUnits.CoordToNanometers(track.GetState_Width()), routed));
            }
        }
        if (candidates.Count == 0)
            return Result("blocked", "no-straight-track");
        var tried = new JsonArray();
        foreach (var candidate in candidates)
        {
            var obstacles = Obstacles(board, objects, candidate.Layer, candidate.Track, index);
            var gap = target.GapNm ?? Math.Max(2 * candidate.Width, clearance);
            var amplitude = target.MaxAmplitudeNm ?? Math.Max(8 * candidate.Width, 1_000_000);
            var request = new MeanderCore.Request(candidate.A, candidate.B, candidate.Width, target.TargetNm - candidate.Base, gap, amplitude, clearance, target.Side, 0, obstacles, outline, clearance);
            var result = MeanderCore.Plan(request);
            tried.Add(new JsonObject { ["track_unique_id"] = candidate.Track?.GetState_UniqueId(), ["layer"] = candidate.Layer, ["ok"] = result.Ok, ["reason"] = result.Reason, ["blocked_by"] = result.BlockedBy });
            if (!result.Ok)
                continue;
            row["track"] = new JsonObject
            {
                ["unique_id"] = candidate.Track?.GetState_UniqueId(), ["ownership_index"] = candidate.Track?.GetState_UnionIndex(), ["layer"] = candidate.Layer, ["width_nm"] = candidate.Width,
                ["start_nm"] = new JsonArray(candidate.A[0], candidate.A[1]), ["end_nm"] = new JsonArray(candidate.B[0], candidate.B[1])
            };
            if (candidate.Track is not null && candidate.Track.GetState_UnionIndex() != 0)
                row["replaces_owned_track"] = true;   // e.g. a pcb.routing.topology route: its desired state still lists the straight track
            row["meander"] = MeanderCore.ToJson(result);
            row["gap_nm"] = gap;
            row["max_amplitude_nm"] = amplitude;
            row["predicted_length_nm"] = candidate.Base + (long)Math.Round(result.AddedNm);
            return Result(group.Length > 0 ? "retune" : "tune", null, group, candidate.Track, candidate.Layer, candidate.Width, result.PointsNm);
        }
        row["candidates"] = tried;
        return Result("blocked", "no-free-space");
    }

    /// <summary>Copper on the layer (any net, except the replaced track and this net's tuning tracks) (tracks as capsules, vias as discs, pads/arcs/fills/regions/text as
    /// bounding boxes) plus keepouts on that layer or the keep-out layer. Polygon copper is not an obstacle: the pour is
    /// rebuilt around the new tracks.</summary>
    static MeanderCore.Obstacle[] Obstacles(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, string layer, PCB.IPCB_Primitive? exclude, int tuneIndex)
    {
        var result = new List<MeanderCore.Obstacle>();
        foreach (var value in objects)
        {
            var family = AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID());
            if (family is not ("eTrackObject" or "eArcObject" or "eViaObject" or "ePadObject" or "eFillObject" or "eRegionObject" or "eTextObject"))
                continue;
            if (value.GetState_InPolygon() || value.GetState_UnionIndex() == tuneIndex)
                continue;
            var keepout = PcbKeepoutState.IsKeepout(value);
            var name = RoomActions.LayerName(board, value) ?? "";
            var onLayer = string.Equals(name, layer, StringComparison.OrdinalIgnoreCase) || family == "eViaObject"
                || (family == "ePadObject" && string.Equals(name, "Multi-Layer", StringComparison.OrdinalIgnoreCase))
                || (keepout && string.Equals(name, "Keep-Out Layer", StringComparison.OrdinalIgnoreCase));
            if (!onLayer)
                continue;
            if (!keepout && (family is "eTextObject" || RoomActions.LayerKind(value) != "copper") && family != "ePadObject" && family != "eViaObject")
                continue;
            // Same-net copper stays an obstacle too (a pull-up pad on the track, a branch): the accordion keeps clear of it.
            // Only the bump segments are checked, and they keep the end margin from the replaced track's own end copper.
            if (exclude is not null && ReferenceEquals(value, exclude))
                continue;
            var label = (keepout ? "keepout:" : family[1..^6].ToLowerInvariant() + ":") + (value.GetState_UniqueId() ?? "");
            if (family == "eTrackObject")
            {
                var track = (PCB.IPCB_Track)value;
                var a = Start(track); var b = End(track);
                result.Add(new("segment", a[0], a[1], b[0], b[1], NativeUnits.CoordToNanometers(track.GetState_Width()) / 2, label));
            }
            else if (family == "eViaObject")
            {
                var via = (PCB.IPCB_Via)value;
                var x = NativeUnits.CoordToNanometers(via.GetState_XLocation()); var y = NativeUnits.CoordToNanometers(via.GetState_YLocation());
                result.Add(new("segment", x, y, x, y, NativeUnits.CoordToNanometers(via.GetState_Size()) / 2, label));
            }
            else
            {
                var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
                result.Add(new("rect", NativeUnits.CoordToNanometers(box.X1), NativeUnits.CoordToNanometers(box.Y1), NativeUnits.CoordToNanometers(box.X2), NativeUnits.CoordToNanometers(box.Y2), 0, label));
            }
        }
        return result.ToArray();
    }
}
