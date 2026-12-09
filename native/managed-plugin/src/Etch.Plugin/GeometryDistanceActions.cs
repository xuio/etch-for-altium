using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// <c>pcb.geometry.distance</c>: native copper-edge distance between two PCB primitives through the
/// public typed <c>IPCB_Board.PrimPrimDistance</c> (C6 §3.4/§5 item 4, F3 + dossier 36). Only the
/// F3-proven domain is measured: track/track and track/round SMD pad on one common copper layer;
/// every other shape or layer context fails closed (never the cross-layer 999990000 value). An
/// optional dominant clearance rule check calls <c>ActualCheck</c> only when the rule is enabled
/// and <c>CheckBinaryScope</c> holds (raw ActualCheck is disproven). Read-only: the source is
/// hashed before and after (ReadOnlyDocumentGuard; a flag set during the call fails it, never reset), nothing is saved.
/// Ported from PairClearanceResearchAdapter (pair-check/pair-policy stages, research only).
/// </summary>
internal static class GeometryDistanceActions
{
    internal const string Schema = "org.etch.pcb-geometry-distance";
    internal const string Version = "1.0.0";
    internal const string Authority = "IPCB_Board.PrimPrimDistance";

    /// <summary>F3 pair-policy Top/Bottom answer: non-physical, never a distance.</summary>
    private const int CrossLayerObservedValue = 999_990_000;

    /// <summary>One coordinate step of slack per bound plus rounding; 1000 units = 2.54 µm.</summary>
    private const long PhysicalSlack = 1_000;

    private sealed record Target(string Field, PCB.IPCB_Primitive Primitive, ObjectRecords.Record Record, string Form);

    internal static object Distance(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.geometry.distance params", "path", "first", "second", "rule_check", "method", "full");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", "pcb.geometry.distance requires params.path."));
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "DISTANCE_DOCUMENT_KIND_UNSUPPORTED", "pcb.geometry.distance requires a .PcbDoc path.", new { path });
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var first = TargetField(parameters, "first");
        var second = TargetField(parameters, "second");
        var ruleCheck = JsonFields.Bool(parameters, "rule_check", false);
        var method = JsonFields.String(parameters, "method") ?? "auto";
        if (method is not ("auto" or "native" or "geometry"))
            throw new ApiException(400, "DISTANCE_METHOD_INVALID", "params.method must be auto, native or geometry.", new { method });
        var full = JsonFields.Bool(parameters, "full", false);
        var pointA = PointOf(first, "first");
        var pointB = PointOf(second, "second");
        if ((pointA is not null || pointB is not null) && (method == "native" || ruleCheck))
            throw new ApiException(400, "DISTANCE_METHOD_INVALID", "A point_nm target is measured by the geometry method only (method auto or geometry, no rule_check).");
        var total = System.Diagnostics.Stopwatch.StartNew();

        AutomationModule.LeaseDocumentPaths([path]);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        // Read-only guard (ReadOnlyDocumentGuard): a detected change (bytes or modified flag) fails the call; the flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.geometry.distance", static (message, details) => new ApiException(500, "DISTANCE_MUTATED_FILE", message, details));
        var sha = guard.HashBefore; // one full-file hash per call: the guard's pre-read hash is the source hash
        {
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable."), path)
                ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            List<PCB.IPCB_Primitive>? objects = null;
            List<PCB.IPCB_Primitive> Objects() => objects ??= ObjectRecords.PcbObjects(board);
            var a = pointA is null ? Resolve(client, board, path, sha, "first", first, Objects) : null;
            var b = pointB is null ? Resolve(client, board, path, sha, "second", second, Objects) : null;
            if (a is null || b is null || method == "geometry")
                return Geometric(board, guard, path, sha, a, pointA, b, pointB, ruleCheck, full, null, total);
            if (method == "auto")
            {
                try { return Native(board, guard, path, sha, a, b, ruleCheck, full, total); }
                catch (ApiException e) when (e.Code is "DISTANCE_SHAPE_UNSUPPORTED" or "DISTANCE_LAYERS_DISJOINT" or "DISTANCE_LAYER_CONTEXT_UNPROVEN"
                    or "DISTANCE_ASYMMETRIC" or "DISTANCE_NONPHYSICAL")
                {
                    return Geometric(board, guard, path, sha, a, null, b, null, ruleCheck, full, e.Code, total);
                }
            }
            return Native(board, guard, path, sha, a, b, ruleCheck, full, total);
        }
    }

    private static object Native(PCB.IPCB_Board board, ReadOnlyDocumentGuard guard, string path, string sha, Target a, Target b, bool ruleCheck, bool full,
        System.Diagnostics.Stopwatch total)
    {
        {
            if (SameObject(a.Primitive, b.Primitive) || a.Record.locator.guid is { } guid && string.Equals(guid, b.Record.locator.guid, StringComparison.OrdinalIgnoreCase))
                throw new ApiException(400, "DISTANCE_SAME_OBJECT", "first and second resolve to the same primitive.", new { first = a.Record, second = b.Record });

            // Shape gate (spec step 2), then layer gate (step 3): F3 proved only these pairs.
            var shapeA = Shape(a);
            var shapeB = Shape(b);
            if (shapeA == "round-pad" && shapeB == "round-pad")
                throw new ApiException(409, "DISTANCE_SHAPE_UNSUPPORTED", "Pad/pad distance is unproven; F3 measured only track/track and track/round-pad.",
                    new { pair = new[] { shapeA, shapeB }, proven = Proven });
            var layerA = a.Primitive.Internal_GetState_Layer();
            var layerB = b.Primitive.Internal_GetState_Layer();
            if (layerA != layerB)
                throw new ApiException(409, "DISTANCE_LAYERS_DISJOINT", "The primitives are on different copper layers; PrimPrimDistance has no proven cross-layer answer.",
                    new { first_layer = a.Record.layer, second_layer = b.Record.layer });

            var timer = System.Diagnostics.Stopwatch.StartNew();
            var forward = board.PrimPrimDistance(a.Primitive, b.Primitive);
            var reverse = board.PrimPrimDistance(b.Primitive, a.Primitive);
            var distanceMs = timer.Elapsed.TotalMilliseconds;
            if (forward != reverse)
                throw new ApiException(422, "DISTANCE_ASYMMETRIC", "PrimPrimDistance disagrees between argument orders.",
                    new { forward_internal = forward, reverse_internal = reverse, first = a.Record, second = b.Record });
            var boundsA = Bounds(a.Primitive);
            var boundsB = Bounds(b.Primitive);
            var union = new long[] { Math.Min(boundsA[0], boundsB[0]), Math.Min(boundsA[1], boundsB[1]), Math.Max(boundsA[2], boundsB[2]), Math.Max(boundsA[3], boundsB[3]) };
            var diagonal = Math.Sqrt(Square(union[2] - union[0]) + Square(union[3] - union[1]));
            // Two objects inside one rectangle cannot be farther apart than its diagonal: any larger
            // answer (the F3 cross-layer value among them) is non-physical, never a distance.
            if (forward < 0 || forward == CrossLayerObservedValue || forward > diagonal + PhysicalSlack)
                throw new ApiException(422, "DISTANCE_NONPHYSICAL", "PrimPrimDistance returned a value outside the pair's geometric bounds.",
                    new { distance_internal = forward, union_diagonal_internal = Math.Round(diagonal), first = a.Record, second = b.Record });

            var rule = ruleCheck ? RuleCheck(board, a, b) : null;
            if (!full)
                return guard.Seal(new
                {
                    schema = Schema, version = Version, path, source_sha256 = sha, method = "native",
                    pair = new[] { shapeA, shapeB }, layer = a.Record.layer,
                    distance_internal = forward,
                    distance_nm = NativeUnits.CoordToNanometers(forward),
                    distance_mm = NativeUnits.CoordToMillimeters(forward),
                    touching_or_overlapping = forward == 0,
                    first = Brief(a, null), second = Brief(b, null),
                    rule, elapsed_ms = Math.Round(total.Elapsed.TotalMilliseconds, 1), read_only = true
                });
            return guard.Seal(new
            {
                schema = Schema,
                method = "native",
                elapsed_ms = Math.Round(total.Elapsed.TotalMilliseconds, 1),
                version = Version,
                record_schema = new { schema = ObjectRecords.Schema, version = ObjectRecords.Version },
                path,
                source_sha256 = sha,
                first = a.Record,
                second = b.Record,
                pair = new[] { shapeA, shapeB },
                layer = a.Record.layer,
                authority = Authority,
                resolved_by = new { first = a.Form, second = b.Form },
                distance_internal = forward,
                distance_nm = NativeUnits.CoordToNanometers(forward),
                distance_mm = NativeUnits.CoordToMillimeters(forward),
                touching_or_overlapping = forward == 0,
                center_distance_mm = NativeUnits.CoordToMillimeters((long)Math.Round(CenterDistance(a.Primitive, b.Primitive))),
                bbox_gap_lower_bound_mm = NativeUnits.CoordToMillimeters((long)Math.Floor(BoundsGap(boundsA, boundsB))),
                authorities = new
                {
                    distance = Authority + ": copper-edge distance, both argument orders equal, clamped to 0 (touching and overlap both read 0; no signed penetration, no closest points)",
                    center_distance_mm = "typed centres: track segment midpoint (X1,Y1)-(X2,Y2), pad XLocation/YLocation; not a clearance",
                    bbox_gap_lower_bound_mm = "Euclidean gap between IPCB_PrimitiveHelper.BoundingRectangle rectangles (record bounds_mm); a lower bound only while the rectangles contain the copper"
                },
                rule,
                distance_ms = distanceMs,
                units = NativeUnits.Contract(),
                read_only = true
            });
        }
    }

    /// <summary>Copper-edge gap from the primitives' own copper geometry (tracks, arcs, pads, vias, fills, regions;
    /// a pad or via on every layer it has copper on), or from a point; planar, so a cross-layer pair reads its 2-D gap.</summary>
    private static object Geometric(PCB.IPCB_Board board, ReadOnlyDocumentGuard guard, string path, string sha, Target? a, (double X, double Y)? pointA,
        Target? b, (double X, double Y)? pointB, bool ruleCheck, bool full, string? nativeRejected, System.Diagnostics.Stopwatch total)
    {
        if (a is not null && b is not null && SameObject(a.Primitive, b.Primitive))
            throw new ApiException(400, "DISTANCE_SAME_OBJECT", "first and second resolve to the same primitive.", new { first = a.Record, second = b.Record });
        (RoutingGeometry.Piece[] Pieces, string? Layer, bool AllLayers, string Kind)? CopperShape(Target? target, (double X, double Y)? point)
        {
            if (target is null)
                return ([new RoutingGeometry.Piece(point!.Value.X, point.Value.Y, point.Value.X, point.Value.Y, 0)], null, true, "point");
            return PcbRoutingPathActions.GeometryOf(board, target.Primitive) ?? throw new ApiException(409, "DISTANCE_SHAPE_UNSUPPORTED",
                $"{target.Field} is a {target.Record.kind} without copper geometry (tracks, arcs, pads, vias, fills and regions are measured).",
                new { field = target.Field, kind = target.Record.kind });
        }
        var ga = CopperShape(a, pointA)!.Value;
        var gb = CopperShape(b, pointB)!.Value;
        var gap = Math.Round(PcbRoutingPathActions.PiecesGap(ga.Pieces, gb.Pieces));
        var sameLayer = ga.AllLayers || gb.AllLayers || string.Equals(ga.Layer, gb.Layer, StringComparison.OrdinalIgnoreCase);
        var rule = ruleCheck && a is not null && b is not null ? RuleCheck(board, a, b) : null;
        var value = new Dictionary<string, object?>
        {
            ["schema"] = Schema, ["version"] = Version, ["path"] = path, ["source_sha256"] = sha, ["method"] = "geometry",
            ["distance_nm"] = (long)gap, ["distance_mm"] = Math.Round(gap / 1_000_000.0, 6), ["touching_or_overlapping"] = gap <= 0,
            ["same_layer"] = sameLayer, ["first"] = Brief(a, pointA), ["second"] = Brief(b, pointB),
        };
        if (nativeRejected is not null)
            value["native_rejected"] = nativeRejected;
        if (rule is not null)
            value["rule"] = rule;
        if (full)
        {
            value["first_record"] = a?.Record;
            value["second_record"] = b?.Record;
            value["authority"] = "copper geometry of each primitive (segments and polygons with a radius, absolute nm): the smallest copper-edge gap, "
                + "clamped to 0 when touching or overlapping; planar (layers are not compared: see same_layer)";
        }
        value["elapsed_ms"] = Math.Round(total.Elapsed.TotalMilliseconds, 1);
        value["read_only"] = true;
        return guard.Seal(value);
    }

    private static Dictionary<string, object?> Brief(Target? target, (double X, double Y)? point)
    {
        if (target is null)
            return new() { ["kind"] = "point", ["point_nm"] = new[] { (long)point!.Value.X, (long)point.Value.Y } };
        var r = target.Record;
        var value = new Dictionary<string, object?> { ["kind"] = r.kind };
        if (r.designator is not null) value["designator"] = r.designator;
        if (r.pad is not null) value["pad"] = r.pad;
        if (r.net is not null) value["net"] = r.net;
        if (r.layer is not null) value["layer"] = r.layer;
        return value;
    }

    private static (double X, double Y)? PointOf(JsonElement target, string field)
    {
        if (!target.TryGetProperty("point_nm", out var point))
            return null;
        if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2 || point.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Number))
            throw new ApiException(400, "DISTANCE_TARGET_INVALID", $"{field}.point_nm must be [x, y] (absolute board coordinates in nm).");
        return (point[0].GetDouble(), point[1].GetDouble());
    }

    private static readonly string[] Proven = ["track/track", "track/round-pad (single-layer SMD, eRounded, X size = Y size, no hole)"];

    // ---------------------------------------------------------------- targets

    private static JsonElement TargetField(JsonElement parameters, string field)
    {
        if (!parameters.TryGetProperty(field, out var target) || target.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "DISTANCE_TARGET_REQUIRED", $"params.{field} must be {{unique_id}}, {{component, pad}}, {{locator}} or {{point_nm}}.");
        JsonFields.Only(target, "pcb.geometry.distance " + field, "unique_id", "component", "pad", "locator", "point_nm");
        var forms = new[] { target.TryGetProperty("point_nm", out _), target.TryGetProperty("locator", out _), target.TryGetProperty("unique_id", out _), target.TryGetProperty("component", out _) || target.TryGetProperty("pad", out _) };
        if (forms.Count(value => value) != 1)
            throw new ApiException(400, "DISTANCE_TARGET_INVALID", $"params.{field} takes exactly one form: {{unique_id}}, {{component, pad}}, {{locator}} or {{point_nm}}.");
        return target;
    }

    private static Target Resolve(IClient client, PCB.IPCB_Board board, string path, string sha, string field, JsonElement target, Func<List<PCB.IPCB_Primitive>> objects)
    {
        if (target.TryGetProperty("locator", out var locator))
            return ResolveLocator(client, board, path, sha, field, locator, objects);
        List<PCB.IPCB_Primitive> matches;
        object query;
        if (JsonFields.String(target, "unique_id") is { } uid)
        {
            if (uid.Length == 0)
                throw new ApiException(400, "DISTANCE_TARGET_INVALID", $"{field}.unique_id is empty.");
            matches = objects().Where(value => value.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eViolationObject") && string.Equals(Empty(value.GetState_UniqueId()), uid, StringComparison.OrdinalIgnoreCase)).ToList();
            query = new { unique_id = uid };
        }
        else
        {
            var designator = JsonFields.String(target, "component");
            var pad = JsonFields.String(target, "pad");
            if (string.IsNullOrEmpty(designator) || string.IsNullOrEmpty(pad))
                throw new ApiException(400, "DISTANCE_TARGET_INVALID", $"{field} needs both component (designator) and pad (pad number).");
            // Fast path: walk the board's top-level objects for the component, then only its own pad group
            // (the full object walk also visits every child of every component).
            var owners = TopLevelComponents(board).Where(value => string.Equals(Designator(value), designator, StringComparison.OrdinalIgnoreCase)).ToList();
            if (owners.Count == 0)
                throw new ApiException(404, "DISTANCE_TARGET_NOT_FOUND", $"{field}: no component {designator}.", new { field, component = designator, pad });
            matches = owners.SelectMany(ComponentPads).Where(value => value.GetState_Name() == pad).Cast<PCB.IPCB_Primitive>().ToList();
            query = new { component = designator, pad };
        }
        if (matches.Count == 0)
            throw new ApiException(404, "DISTANCE_TARGET_NOT_FOUND", $"{field} resolves to no primitive. Track UniqueIds clear on native save; use a pcb.query/selection locator.", new { field, query });
        if (matches.Count > 1)
            // Split exposed pads share one number: a distance needs exactly one primitive.
            throw new ApiException(409, "DISTANCE_TARGET_AMBIGUOUS", $"{field} resolves to {matches.Count} primitives; pass one of their locators.",
                new { field, query, candidates = matches.Take(16).Select(value => ObjectRecords.Pcb(board, value, path, sha)).ToArray() });
        return new Target(field, matches[0], ObjectRecords.Pcb(board, matches[0], path, sha), target.TryGetProperty("unique_id", out _) ? "unique_id" : "component_pad");
    }

    /// <summary>An object-record locator (or a whole record) from pcb.query / altium.selection.get:
    /// resolved by its identity and re-validated by fingerprint through the shared selection resolver.</summary>
    private static Target ResolveLocator(IClient client, PCB.IPCB_Board board, string path, string sha, string field, JsonElement locator, Func<List<PCB.IPCB_Primitive>> objects)
    {
        if (locator.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "LOCATOR_INVALID", $"{field}.locator must be an object-record locator or record.");
        SelectionActions.Target[] parsed;
        try { parsed = SelectionActions.ParseTargets(JsonSerializer.SerializeToElement(new[] { locator }, JsonOptions.Default)); }
        catch (ApiException error) when (error.Code == "LOCATOR_INVALID")
        { throw new ApiException(400, "LOCATOR_INVALID", $"{field}.locator is not a complete org.etch.object-record locator."); }
        var parsedPath = ServerConfig.Load().RequireAllowedPath(parsed[0].locator.document_path);
        if (!string.Equals(Path.GetFullPath(parsedPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "DISTANCE_LOCATOR_DOCUMENT_MISMATCH", $"{field}.locator belongs to another document.", new { field, path, locator_document_path = parsed[0].locator.document_path });
        var resolved = SelectionActions.Resolve(client, parsed)[0];
        var verdict = resolved.verdict;
        switch (verdict.status)
        {
            case "unchanged" when resolved.native is PCB.IPCB_Primitive primitive && verdict.current is not null:
                return new Target(field, primitive, verdict.current, "locator");
            case "missing" or "unverifiable":
                // Track/text GUIDs regenerate on every open of an unchanged file, so a guid (or fingerprint_only) locator from an
                // earlier open never resolves by identity. Fall back to the reopen-stable geometry key.
                return ByGeometryKey(board, path, sha, field, parsed[0], verdict, objects);
            case "ambiguous":
                throw new ApiException(409, "DISTANCE_TARGET_AMBIGUOUS", $"{field}.locator identity matches several objects.", new { field, verdict });
            case "changed":
                throw new ApiException(409, "DISTANCE_TARGET_CHANGED", $"{field} changed since its locator was read ({string.Join(", ", verdict.changed_fields)}).", new { field, verdict });
            default:
                throw new ApiException(422, "DISTANCE_TARGET_UNRESOLVED", $"{field}.locator resolved with status {verdict.status}.", new { field, verdict });
        }
    }

    /// <summary>Reopen-stable locator fallback: the locator fingerprint hashes kind, object type, designator, pad, net, layer,
    /// bounds, owner, geometry and lock state, and no GUID, so it names the same primitive across opens of an unchanged file.
    /// Exactly one primitive of the same kind with that key resolves; several fail as ambiguous, none as not found
    /// (a moved or edited primitive no longer matches, so a stale locator never resolves to a changed object).</summary>
    private static Target ByGeometryKey(PCB.IPCB_Board board, string path, string sha, string field, SelectionActions.Target target, SelectionActions.Verdict verdict, Func<List<PCB.IPCB_Primitive>> objects)
    {
        var key = target.locator.fingerprint_sha256;
        var violation = (int)AltiumEnum.Value<PCB.TObjectId>("eViolationObject");
        var candidates = objects().Where(value => value.Internal_GetState_ObjectID() != violation)
            .Select(value => (primitive: value, record: ObjectRecords.Pcb(board, value, path, sha))).ToArray();
        var matches = Etch.ProviderData.BoardSweepCore.KeyMatches(candidates.Select(item => (item.record.kind, item.record.locator.fingerprint_sha256)).ToArray(), target.kind, key)
            .Take(17).Select(index => candidates[index]).ToArray();
        var outcome = Etch.ProviderData.BoardSweepCore.KeyMatchOutcome(matches.Length);
        if (outcome == "not_found")
            throw new ApiException(404, "DISTANCE_TARGET_NOT_FOUND", $"{field}.locator no longer resolves, by identity or by geometry key (the primitive was moved, edited or deleted).",
                new { field, verdict, geometry_key = key });
        if (outcome == "ambiguous")
            throw new ApiException(409, "DISTANCE_TARGET_AMBIGUOUS", $"{field}.locator geometry key matches {matches.Length}{(matches.Length > 16 ? "+" : "")} primitives; pass a fresh locator from pcb.query.",
                new { field, verdict, geometry_key = key, candidates = matches.Take(16).Select(item => item.record).ToArray() });
        return new Target(field, matches[0].primitive, matches[0].record, "locator_geometry_key");
    }

    // ---------------------------------------------------------------- gates

    /// <summary><c>track</c> or <c>round-pad</c>; anything else is unproven (409).</summary>
    private static string Shape(Target target)
    {
        var primitive = target.Primitive;
        var id = primitive.Internal_GetState_ObjectID();
        var layer = primitive.Internal_GetState_Layer();
        ApiException Unsupported(string reason, object? detail = null) => new(409, "DISTANCE_SHAPE_UNSUPPORTED",
            $"{target.Field} is a {target.Record.kind} ({reason}); PrimPrimDistance is proven only for track/track and track/round-pad.",
            new { field = target.Field, kind = target.Record.kind, reason, detail, proven = Proven });
        if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject"))
        {
            if (primitive.GetState_InDimension()) throw Unsupported("dimension_child");
            if (primitive.GetState_IsKeepout()) throw Unsupported("keepout");
            if (primitive.GetState_InPolygon()) throw Unsupported("polygon_child");
            RequireSignalLayer(target, layer);
            return "track";
        }
        if (id != (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
            throw Unsupported(AltiumEnum.NameOf((PCB.TObjectId)id) is "eViaObject" or "eArcObject" ? target.Record.kind + "_unproven" : "kind_unproven");
        var pad = (PCB.IPCB_Pad)primitive;
        // Spec step 3: a multilayer (through-hole) pad has no single proven layer context.
        if (layer == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"))
            throw new ApiException(409, "DISTANCE_LAYER_CONTEXT_UNPROVEN", $"{target.Field} is a multilayer pad; the layer PrimPrimDistance measures on is unproven.",
                new { field = target.Field, layer = target.Record.layer, reason = "multilayer_pad" });
        RequireSignalLayer(target, layer);
        // F3 fixture: TopShape eRounded, TopXSize == TopYSize, HoleSize 0, TopLayer. The bottom
        // layer reads the Bot* accessors by symmetry; inner-layer SMD pads are not accepted.
        var (shape, x, y) = AltiumEnum.NameOf((PCB.TV6_Layer)layer) switch
        {
            "eV6_TopLayer" => (pad.Internal_GetState_TopShape(), pad.GetState_TopXSize(), pad.GetState_TopYSize()),
            "eV6_BottomLayer" => (pad.Internal_GetState_BotShape(), pad.GetState_BotXSize(), pad.GetState_BotYSize()),
            _ => throw new ApiException(409, "DISTANCE_LAYER_CONTEXT_UNPROVEN", $"{target.Field} is an inner-layer SMD pad; unproven.",
                new { field = target.Field, layer = target.Record.layer, reason = "inner_layer_pad" })
        };
        var detail = new { shape = ((PCB.TShape)shape).ToString(), x_size_internal = x, y_size_internal = y, hole_size_internal = pad.GetState_HoleSize(),
            offset_internal = new[] { pad.GetState_XPadOffsetOnLayer(layer), pad.GetState_YPadOffsetOnLayer(layer) } };
        if (shape != (int)AltiumEnum.Value<PCB.TShape>("eRounded") || x != y || x <= 0)
            throw Unsupported("pad_not_round", detail);
        if (pad.GetState_HoleSize() != 0)
            throw Unsupported("pad_has_hole", detail);
        if (pad.GetState_XPadOffsetOnLayer(layer) != 0 || pad.GetState_YPadOffsetOnLayer(layer) != 0)
            throw Unsupported("pad_offset", detail);
        return "round-pad";
    }

    private static void RequireSignalLayer(Target target, int layer)
    {
        if ((layer < (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") || layer > (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer")))
            throw new ApiException(409, "DISTANCE_LAYER_CONTEXT_UNPROVEN", $"{target.Field} is not on a copper signal layer ({target.Record.layer}).",
                new { field = target.Field, layer = target.Record.layer, layer_v6 = layer, reason = "not_copper" });
    }

    // ---------------------------------------------------------------- rule check

    /// <summary>Outcome of the shared dominant-rule gate. <c>Violation</c> is set only when the rule
    /// exists, is enabled, holds in binary scope and native <c>ActualCheck</c> reported one.</summary>
    internal sealed record PairRuleGate(PCB.IPCB_Rule? Rule, bool Enabled, bool InScope, RT_PCB.IPCB_Violation? Violation)
    {
        internal bool Applicable => Rule is not null && Enabled && InScope;
        internal string? Reason => Rule is null ? "no_dominant_rule" : !Enabled ? "rule_disabled" : !InScope ? "scope_excluded" : null;
    }

    /// <summary>The one dominant-rule policy for pair checks (pcb.geometry.distance clearance and
    /// pcb.collision.check component clearance): <c>Internal_FindDominantRuleForObjectPair</c>, then
    /// <c>CheckBinaryScope</c>; <c>ActualCheck</c> only when the rule is enabled and in binary scope
    /// (F3: raw ActualCheck reports disabled/excluded rules too). The board's violation objects must
    /// be unchanged by the check, else <paramref name="mutatedCode"/> (500).</summary>
    internal static PairRuleGate GatedActualCheck(PCB.IPCB_Board board, PCB.IPCB_Primitive a, PCB.IPCB_Primitive b, PCB.TRuleKind kind, string mutatedCode)
    {
        if (board.Internal_FindDominantRuleForObjectPair(a, b, (int)kind) is not PCB.IPCB_Rule rule)
            return new(null, false, false, null);
        var raw = (RT_PCB.IPCB_Rule)(object)rule;
        var rawA = (RT_PCB.IPCB_Primitive)(object)a;
        var rawB = (RT_PCB.IPCB_Primitive)(object)b;
        var enabled = rule.GetState_DRCEnabled();
        var inScope = raw.CheckBinaryScope(rawA, rawB);
        var applicable = enabled && inScope;
        RT_PCB.IPCB_Violation? found = null;
        if (applicable)
        {
            var before = ViolationCount(board);
            found = raw.ActualCheck(rawA, rawB);
            if (ViolationCount(board) != before)
                throw new ApiException(500, mutatedCode, "ActualCheck changed the board's violation objects.", new { rule = rule.GetState_Name() });
        }
        return new(rule, enabled, inScope, found);
    }

    /// <summary>Dominant clearance rule for the pair through <see cref="GatedActualCheck"/>.</summary>
    private static object RuleCheck(PCB.IPCB_Board board, Target a, Target b)
    {
        var sameNet = a.Record.net is not null && string.Equals(a.Record.net, b.Record.net, StringComparison.Ordinal);
        var gate = GatedActualCheck(board, a.Primitive, b.Primitive, AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance"), "DISTANCE_RULE_CHECK_MUTATED");
        if (gate.Rule is not { } rule)
            return new { name = (string?)null, unique_id = (string?)null, enabled = (bool?)null, in_scope = (bool?)null, applicable = false, reason = "no_dominant_rule", same_net = sameNet, threshold_mm = (double?)null, violation = (object?)null };
        var applicable = gate.Applicable;
        int? gap = rule is PCB.IPCB_ClearanceConstraint clearance ? clearance.GetState_Gap() : null;
        object? violation = gate.Violation is not { } found ? null : new
        {
            description = found.GetState_Description(),
            descriptor = found.GetState_DescriptorString(),
            primitive1_unique_id = Empty(found.GetState_Primitive1()?.GetState_UniqueId()),
            primitive2_unique_id = Empty(found.GetState_Primitive2()?.GetState_UniqueId())
        };
        return new
        {
            name = rule.GetState_Name(),
            unique_id = Empty(rule.GetState_UniqueId()),
            enabled = gate.Enabled,
            in_scope = gate.InScope,
            applicable,
            reason = gate.Reason,
            same_net = sameNet,
            // GetState_Gap is the rule threshold (generic gap), never the measured distance.
            threshold_mm = gap is { } value ? NativeUnits.CoordToMillimeters(value) : (double?)null,
            violation,
            verdict = !applicable ? "not_applicable" : violation is null ? sameNet ? "no_violation_same_net" : "no_violation" : "violation",
            authority = "Internal_FindDominantRuleForObjectPair(eRule_Clearance) + CheckBinaryScope; ActualCheck only when enabled and in scope"
        };
    }

    private static int ViolationCount(PCB.IPCB_Board board)
    {
        var count = 0;
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "board");
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eViolationObject"))
                    count++;
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return count;
    }

    // ---------------------------------------------------------------- geometry helpers

    private static long[] Bounds(PCB.IPCB_Primitive value)
    {
        var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
        return [Math.Min(rectangle.X1, rectangle.X2), Math.Min(rectangle.Y1, rectangle.Y2), Math.Max(rectangle.X1, rectangle.X2), Math.Max(rectangle.Y1, rectangle.Y2)];
    }

    private static double BoundsGap(long[] a, long[] b)
    {
        var dx = Math.Max(0, Math.Max(a[0] - b[2], b[0] - a[2]));
        var dy = Math.Max(0, Math.Max(a[1] - b[3], b[1] - a[3]));
        return Math.Sqrt(Square(dx) + Square(dy));
    }

    private static double CenterDistance(PCB.IPCB_Primitive a, PCB.IPCB_Primitive b)
    {
        var (ax, ay) = Center(a);
        var (bx, by) = Center(b);
        return Math.Sqrt(Square(ax - bx) + Square(ay - by));
    }

    private static (double X, double Y) Center(PCB.IPCB_Primitive value)
    {
        if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject"))
        {
            var track = (PCB.IPCB_Track)value;
            return (((long)track.GetState_X1() + track.GetState_X2()) / 2.0, ((long)track.GetState_Y1() + track.GetState_Y2()) / 2.0);
        }
        var pad = (PCB.IPCB_Pad)value;
        return (pad.GetState_XLocation(), pad.GetState_YLocation());
    }

    private static double Square(double value) => value * value;

    private static List<PCB.IPCB_Component> TopLevelComponents(PCB.IPCB_Board board)
    {
        var result = new List<PCB.IPCB_Component>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "board");
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                    result.Add((PCB.IPCB_Component)value);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return result;
    }

    private static List<PCB.IPCB_Pad> ComponentPads(PCB.IPCB_Component component)
    {
        var result = new List<PCB.IPCB_Pad>();
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create((PCB.IPCB_Group)component) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "component pads");
        try
        {
            iterator.SetState_FilterAll();
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject"))
                    result.Add((PCB.IPCB_Pad)value);
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy((PCB.IPCB_Group)component, ref owned); }
        return result;
    }

    private static PCB.IPCB_Component? Owner(PCB.IPCB_Primitive value)
    {
        try { return PCB.IPCB_PrimitiveHelper.GetState_Component(value); }
        catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
    }

    private static bool SameObject(PCB.IPCB_Primitive first, PCB.IPCB_Primitive second) =>
        ReferenceEquals(first, second) || Empty(first.GetState_UniqueId()) is { } uid && uid == Empty(second.GetState_UniqueId());

    private static string? Designator(PCB.IPCB_Component component) => Empty(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()) ?? Empty(component.GetState_SourceDesignator());

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

}
