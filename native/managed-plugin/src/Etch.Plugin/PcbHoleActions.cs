using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Layer-stack hole extras. Via types: the Layer Stack Manager's via types are the native drill layer pairs
/// (IPCB_DrillLayerPair); pcb.via_types.plan/apply creates types, creates the missing types for the spans the
/// board's vias use, and assigns vias to a type (native low/high layer). pcb.holes.inspect reads per-hole back-drill
/// (IPCB_BackDrilling) and counterhole state; pcb.counterholes.plan/apply sets pad counterholes
/// (IPCB_Pad3 counterhole list). Every apply is hash-bound, saves, reopens, re-plans to empty and restores the file
/// otherwise. Via counterholes have no public setter and stay read-only.
/// </summary>
internal static partial class PcbHoleActions
{
    const int ListLimit = 50;

    sealed record Change(string Op, string Target, object Detail);
    sealed record Plan(Change[] Changes, string[] Blockers);

    // ---------------------------------------------------------------- via types

    internal static object ViaTypesInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.via_types.inspect params", "path", "artifact_path");
        var context = PcbTopologyActions.Open(client, parameters);
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.pcb-via-types",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            via_types = ViaTypeReport(context.Board),
            authority = "AD26 typed IPCB_DrillLayerPair (Layer Stack Manager via types) plus IPCB_Via low/high layer and pad/via template link readback"
        });
    }

    internal static object ViaTypesPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.via_types.plan params", "path", "create", "from_used", "from_used_kind", "assign");
        var context = PcbTopologyActions.Open(client, parameters);
        var plan = ComputeViaTypes(context.Board, parameters);
        return PlanResult("org.etch.pcb-via-types-plan", context.Path, plan, ViaTypeReport(context.Board));
    }

    internal static object ViaTypesApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.via_types.apply params", "path", "create", "from_used", "from_used_kind", "assign", "expected_sha256", "fault_after");
        // Test-only rollback canary: "save" raises VIA_TYPES_FORCED_FAULT after the native save/reopen, before readback.
        var fault = JsonFields.String(parameters, "fault_after");
        if (fault is not (null or "save"))
            throw new ApiException(400, "INVALID_FIELD_VALUE", "fault_after must be save.", new { field = "fault_after", value = fault });
        return ApplyCore(client, parameters, "VIA_TYPES", ComputeViaTypes, WriteViaTypes, ViaTypeReport,
            "AD26 IPCB_Board2.CreateDrillLayerPair + IPCB_DrillLayerPairManager.Add (type, substacks), IPCB_ViaHelper.SetState_LowLayer/HighLayer; safe-save/close/reopen, re-plan to empty",
            faultAfter: fault);
    }

    static object ViaTypeReport(PCB.IPCB_Board board)
    {
        var vias = Vias(board);
        var spans = vias.GroupBy(via => SpanKey(ViaStart(board, via), ViaStop(board, via)), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var types = PcbDrillActions.Read(board).Select(pair => new
        {
            index = pair.Index,
            start_layer = pair.StartLayer,
            stop_layer = pair.StopLayer,
            kind = pair.Kind,
            via_count = pair.Kind is "regular" or "microvia" && spans.TryGetValue(SpanKey(pair.StartLayer, pair.StopLayer), out var count) ? count : 0
        }).ToArray();
        var library = PCB.IPCB_BoardHelper.GetState_PadViaLibrary(board);
        var linked = vias.Select(via => PCB.IPCB_ViaHelper.GetState_TemplateLink(via)?.GetState_TemplateID() ?? "")
            .Where(id => id.Length > 0).GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
        var templates = library is null ? [] : Enumerable.Range(0, library.GetState_Count())
            .Select(index => PCB.IPCB_PadViaLibraryHelper.GetState_Template(library, index))
            .Where(value => AltiumCast.ViaTemplate(value) is not null)
            .Select(value => new { name = value.GetState_TemplateName() ?? "", template_id = value.GetState_TemplateID() ?? "", via_count = linked.TryGetValue(value.GetState_TemplateID() ?? "", out var n) ? n : 0 })
            .ToArray();
        return new
        {
            count = types.Length,
            types,
            via_count = vias.Length,
            used_spans = spans.Select(pair => new { span = pair.Key, via_count = pair.Value }).OrderBy(value => value.span, StringComparer.OrdinalIgnoreCase).ToArray(),
            spans_without_type = UncoveredSpans(board, vias),
            via_templates = templates
        };
    }

    static Plan ComputeViaTypes(PCB.IPCB_Board board, JsonElement parameters)
    {
        var changes = new List<Change>();
        var blockers = new List<string>();
        var existing = PcbDrillActions.Read(board);
        // Requested names (e.g. TopLayer) are matched by the board's own names (Top Layer), as the drill pairs report them.
        string BoardName(string name) => RoomActions.StackLayerName(board, name);
        var requested = new List<(string Start, string Stop, string Kind)>();
        foreach (var spec in Items(parameters, "create"))
        {
            JsonFields.Only(spec, "via type", "start_layer", "stop_layer", "kind");
            var start = PcbTopologyActions.Required(spec, "start_layer");
            var stop = PcbTopologyActions.Required(spec, "stop_layer");
            var kind = (JsonFields.String(spec, "kind") ?? "regular").ToLowerInvariant();
            if (kind is not ("regular" or "microvia" or "backdrill"))
                throw new ApiException(400, "VIA_TYPE_KIND_INVALID", kind);
            CheckLayer(board, start, blockers);
            CheckLayer(board, stop, blockers);
            requested.Add((start, stop, kind));
        }
        var planned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var create in Etch.ProviderData.ViaTypePlanCore.Creates(existing.Select(pair => (pair.StartLayer, pair.StopLayer, pair.Kind)), requested, BoardName))
        {
            planned.Add(create.Key + "|" + create.Kind);
            changes.Add(new("create_type", create.Key, new { start_layer = create.StartLayer, stop_layer = create.StopLayer, kind = create.Kind }));
        }
        if (JsonFields.Bool(parameters, "from_used", false))
        {
            var kind = (JsonFields.String(parameters, "from_used_kind") ?? "regular").ToLowerInvariant();
            if (kind is not ("regular" or "microvia"))
                throw new ApiException(400, "VIA_TYPE_KIND_INVALID", kind);
            foreach (var span in UncoveredSpans(board, Vias(board)))
            {
                var key = TypeKey(span.start_layer, span.stop_layer, kind);
                if (planned.Any(value => value.StartsWith(SpanKey(span.start_layer, span.stop_layer) + "|", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (planned.Add(key))
                    changes.Add(new("create_type", SpanKey(span.start_layer, span.stop_layer), new { span.start_layer, span.stop_layer, kind, from_used = true, span.via_count }));
            }
        }
        var available = existing.Where(pair => pair.Kind is "regular" or "microvia").Select(pair => SpanKey(pair.StartLayer, pair.StopLayer))
            .Concat(planned.Where(key => !key.EndsWith("|backdrill", StringComparison.OrdinalIgnoreCase)).Select(key => key[..key.LastIndexOf('|')]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in Items(parameters, "assign"))
        {
            JsonFields.Only(spec, "via assignment", "net", "at_mm", "start_layer", "stop_layer");
            var start = PcbTopologyActions.Required(spec, "start_layer");
            var stop = PcbTopologyActions.Required(spec, "stop_layer");
            CheckLayer(board, start, blockers);
            CheckLayer(board, stop, blockers);
            (start, stop) = (BoardName(start), BoardName(stop));
            if (!available.Contains(SpanKey(start, stop)))
                blockers.Add($"VIA_TYPE_MISSING {SpanKey(start, stop)}: create the via type first (create or from_used).");
            var selected = SelectVias(board, spec);
            if (selected.Length == 0)
                blockers.Add("VIA_SELECTOR_EMPTY " + spec.GetRawText());
            foreach (var via in selected)
            {
                var (currentStart, currentStop) = (ViaStart(board, via), ViaStop(board, via));
                if (SpanKey(currentStart, currentStop).Equals(SpanKey(start, stop), StringComparison.OrdinalIgnoreCase))
                    continue;
                changes.Add(new("assign_via", ViaAddress(board, via), new { from = SpanKey(currentStart, currentStop), to = SpanKey(start, stop), start_layer = start, stop_layer = stop }));
            }
        }
        return new([.. changes], [.. blockers.Distinct()]);
    }

    static void WriteViaTypes(PcbTopologyActions.Context context, Plan plan)
    {
        var board = context.Board;
        var template = PcbDrillActions.Pairs(board).Select(pair => (RT_PCB.IPCB_DrillLayerPair)(object)pair).FirstOrDefault()
            ?? throw new ApiException(422, "DRILL_PAIR_TEMPLATE_UNAVAILABLE", "The board has no drill pair to copy substacks from.");
        var substacks = Enumerable.Range(0, template.Stacks_Count()).Select(template.Stacks_Item).ToArray();
        foreach (var change in plan.Changes.Where(value => value.Op == "create_type"))
        {
            var detail = JsonSerializer.SerializeToElement(change.Detail, JsonOptions.Default);
            var spec = JsonSerializer.SerializeToElement(new
            {
                start_layer = PcbTopologyActions.Required(detail, "start_layer"),
                stop_layer = PcbTopologyActions.Required(detail, "stop_layer"),
                kind = PcbTopologyActions.Required(detail, "kind"),
                inverted = false,
                substack_ids = substacks
            }, JsonOptions.Default);
            var created = PcbDrillActions.Create(board, spec);
            PcbDrillActions.Configure(created, spec);
            PcbDrillActions.Manager(board).Add(created);
        }
        var vias = Vias(board).ToDictionary(via => ViaAddress(board, via));
        foreach (var change in plan.Changes.Where(value => value.Op == "assign_via"))
        {
            var detail = JsonSerializer.SerializeToElement(change.Detail, JsonOptions.Default);
            var via = vias[change.Target];
            var start = PcbDrillActions.Layer(board, PcbTopologyActions.Required(detail, "start_layer"));
            var stop = PcbDrillActions.Layer(board, PcbTopologyActions.Required(detail, "stop_layer"));
            via.BeginModify();
            PCB.IPCB_ViaHelper.SetState_LowLayer(via, start);
            PCB.IPCB_ViaHelper.SetState_HighLayer(via, stop);
            via.EndModify();
        }
    }

    // ---------------------------------------------------------------- hole readback (back drill + counterholes)

    internal static object HolesInspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.holes.inspect params", "path", "artifact_path");
        var context = PcbTopologyActions.Open(client, parameters);
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.pcb-holes",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            holes = HoleReport(context.Board),
            authority = "AD26 typed IPCB_Via/IPCB_Pad3 + IPCB_BackDrilling (stop layers, unused stubs, oversize) + IPCB_CounterHoleParams readback; back-drill rules via eRule_BackDrilling"
        });
    }

    static object HoleReport(PCB.IPCB_Board board)
    {
        var names = LayerNames(board);
        var backdrills = new List<object>();
        var counterholes = new List<object>();
        int viaCount = 0, padHoleCount = 0, backdrillCount = 0, counterholeCount = 0;
        var probeErrors = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var drills = new CounterholeDrills(board);
        foreach (var primitive in PcbTopologyActions.Objects(board))
        {
            var kind = AltiumEnum.NameOf((PCB.TObjectId)primitive.Internal_GetState_ObjectID());
            if (kind == "eViaObject")
            {
                var via = (PCB.IPCB_Via)primitive;
                if (drills.Is(via))
                    continue;
                viaCount++;
                var raw = Probe(probeErrors, "via.IPCB_Via", () => (RT_PCB.IPCB_Via)(object)via, null);
                if (Probe(probeErrors, "via.GetState_IsBackdrill", () => raw?.GetState_IsBackdrill() == true, false)
                    || Probe(probeErrors, "via.IPCB_BackDrilling", () => ((RT_PCB.IPCB_BackDrilling)(object)via).GetState_IsBackdrill(), false))
                {
                    backdrillCount++;
                    if (backdrills.Count < ListLimit)
                        backdrills.Add(BackdrillRow("via", ViaAddress(board, via), NetName(primitive), via, names));
                }
                if (raw is not null && Probe(probeErrors, "via.IsCounterHole", () => raw.IsCounterHole(), false))
                {
                    counterholeCount++;
                    if (counterholes.Count < ListLimit)
                        counterholes.Add(new { kind = "via", target = ViaAddress(board, via), counterholes = Probe(probeErrors, "via.GetCounterHole_Params", () => Params(raw.GetCounterHole_Params()), null) is { } one ? new[] { one } : [], writable = false });
                }
            }
            else if (kind == "ePadObject")
            {
                var pad = (PCB.IPCB_Pad)primitive;
                if (pad.GetState_HoleSize() <= 0)
                    continue;
                padHoleCount++;
                if (Probe(probeErrors, "pad.IPCB_BackDrilling", () => ((RT_PCB.IPCB_BackDrilling)(object)pad).GetState_IsBackdrill(), false))
                {
                    backdrillCount++;
                    if (backdrills.Count < ListLimit)
                        backdrills.Add(BackdrillRow("pad", PadAddress(board, pad), NetName(primitive), pad, names));
                }
                var rows = Probe(probeErrors, "pad.GetProperty_CounterHoles", () => PadCounterholes(pad), []);
                if (rows.Length > 0)
                {
                    counterholeCount++;
                    if (counterholes.Count < ListLimit)
                        counterholes.Add(new { kind = "pad", target = PadAddress(board, pad), counterholes = rows, counterhole_drill = drills.At(pad), writable = true });
                }
            }
        }
        var rules = Probe(probeErrors, "rules.eRule_BackDrilling", () => PcbRuleActions.Rules(board)
            .Where(rule => AltiumEnum.NameOf(PCB.IPCB_RuleHelper.GetState_RuleKind(rule)) == "eRule_BackDrilling")
            .Select(rule => (object)new { name = rule.GetState_Name(), scope1 = rule.GetState_Scope1Expression(), properties = PcbRuleActions.Properties(rule, board) }).ToArray(), []);
        return new
        {
            via_count = viaCount,
            pad_hole_count = padHoleCount,
            backdrilled = backdrillCount,
            backdrills,
            counterholed = counterholeCount,
            counterholes,
            backdrill_rules = rules,
            truncated = backdrillCount > ListLimit || counterholeCount > ListLimit,
            probe_errors = probeErrors.Count == 0 ? null : probeErrors
        };
    }

    /// <summary>One native readback that may be unsupported on this Altium build or object: the first error per probe
    /// is reported (probe_errors) instead of failing the whole inspection.</summary>
    static T Probe<T>(IDictionary<string, string> errors, string name, Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception error) when (error is not ApiException)
        {
            if (!errors.ContainsKey(name))
                errors[name] = error.GetType().Name + ": " + error.Message;
            return fallback;
        }
    }

    static object BackdrillRow(string kind, string target, string net, object primitive, IReadOnlyDictionary<uint, string> names)
    {
        // primitive is a via or pad picked by object id, so IPCB_BackDrilling is the same object (a type test would always say yes).
        var bd = (RT_PCB.IPCB_BackDrilling)primitive;
        return new
        {
            kind,
            target,
            net,
            is_backdrill = bd.GetState_IsBackdrill(),
            top_stop_layer = LayerName(names, bd.GetState_TopBackDrillStopLayer()),
            bottom_stop_layer = LayerName(names, bd.GetState_BottomBackDrillStopLayer()),
            top_unused_stub_nm = NativeUnits.CoordToNanometers(bd.GetState_TopUnusedStub()),
            bottom_unused_stub_nm = NativeUnits.CoordToNanometers(bd.GetState_BottomUnusedStub()),
            hole_oversize_nm = NativeUnits.CoordToNanometers(bd.GetState_HoleOversize())
        };
    }

    // ---------------------------------------------------------------- pad counterholes

    internal static object CounterholesPlan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.counterholes.plan params", "path", "targets");
        var context = PcbTopologyActions.Open(client, parameters);
        var plan = ComputeCounterholes(context.Board, parameters);
        return PlanResult("org.etch.pcb-counterholes-plan", context.Path, plan, null);
    }

    internal static object CounterholesApply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.counterholes.apply params", "path", "targets", "expected_sha256");
        var sources = new List<string>();
        return ApplyCore(client, parameters, "COUNTERHOLES", ComputeCounterholes, (context, plan) => WriteCounterholes(context, plan, sources), board => TargetReport(board, parameters),
            "AD26 IPCB_Pad3.GetProperty_CounterHoles().Replicate (or IPCB_CounterHoleFactory.CreateCounterHoleParamsList)/Clear/AddNew + IPCB_CounterHoleParams setters + SetProperty_CounterHoles/UpdateCounterHoles; repour, safe-save/close/reopen, re-plan to empty, DRC delta",
            drcGuard: true, repourPours: true, extras: () => new { counterhole_list_from = sources.Distinct(StringComparer.Ordinal).ToArray() });
    }

    /// <summary>AD26 stores counterhole sizes with a small unit-conversion loss (live 2026-12-09: 4.5 mm reads back as
    /// 4499991 nm, about 2e-6 relative), so sizes match within 1 um and angles within 0.01 degree.</summary>
    static bool SameHoles(HoleSpec[] current, HoleSpec[] desired) => current.Length == desired.Length && current.Zip(desired).All(pair =>
        pair.First.Type == pair.Second.Type && pair.First.Side == pair.Second.Side
        && Math.Abs(pair.First.DiameterNm - pair.Second.DiameterNm) <= 1000 && Math.Abs(pair.First.DepthNm - pair.Second.DepthNm) <= 1000
        && Math.Abs(pair.First.AngleDegrees - pair.Second.AngleDegrees) <= 0.01);

    sealed record HoleSpec([property: JsonPropertyName("type")] string Type, [property: JsonPropertyName("side")] string Side, [property: JsonPropertyName("diameter_nm")] long DiameterNm, [property: JsonPropertyName("depth_nm")] long DepthNm, [property: JsonPropertyName("angle_degrees")] double AngleDegrees);

    static Plan ComputeCounterholes(PCB.IPCB_Board board, JsonElement parameters)
    {
        var changes = new List<Change>();
        var blockers = new List<string>();
        var targets = Items(parameters, "targets");
        if (targets.Length == 0)
            throw new ApiException(400, "COUNTERHOLE_TARGETS_REQUIRED", "Give targets: [{pad|at, counterholes: [...]}].");
        foreach (var target in targets)
        {
            JsonFields.Only(target, "counterhole target", "pad", "at_mm", "counterholes");
            var desired = Items(target, "counterholes").Select(HoleSpecOf).ToArray();
            var pads = SelectPads(board, target);
            if (pads.Length != 1)
            {
                blockers.Add($"COUNTERHOLE_TARGET_{(pads.Length == 0 ? "NOT_FOUND" : "AMBIGUOUS")} {target.GetRawText()}");
                continue;
            }
            var pad = pads[0];
            if (pad.GetState_HoleSize() <= 0)
            {
                blockers.Add("COUNTERHOLE_PAD_HAS_NO_HOLE " + PadAddress(board, pad));
                continue;
            }
            var current = PadCounterholeSpecs(pad);
            if (!SameHoles(current, desired))
                changes.Add(new("set_counterholes", PadAddress(board, pad), new { from = current, to = desired }));
        }
        return new([.. changes], [.. blockers]);
    }

    static void WriteCounterholes(PcbTopologyActions.Context context, Plan plan, List<string> sources)
    {
        var pads = Pads(context.Board).ToDictionary(pad => PadAddress(context.Board, pad));
        foreach (var change in plan.Changes)
        {
            var pad = pads[change.Target];
            var pad3 = (RT_PCB.IPCB_Pad3)(object)pad;
            var desired = JsonSerializer.SerializeToElement(change.Detail, JsonOptions.Default).GetProperty("to").EnumerateArray()
                .Select(value => JsonSerializer.Deserialize<HoleSpec>(value.GetRawText(), JsonOptions.Default)!).ToArray();
            var existing = pad3.GetProperty_CounterHoles();
            if (existing is not null)
                sources.Add("pad-list-replicate");
            var list = existing?.Replicate() ?? NewCounterholeList(context, pad, change.Target, sources);
            list.Clear();
            foreach (var spec in desired)
            {
                var item = list.AddNew() ?? throw new ApiException(422, "COUNTERHOLE_CREATE_FAILED", change.Target);
                var counterbore = spec.Type == "counterbore";
                if (!counterbore)
                    item.SetAngle(spec.AngleDegrees);
                item.SetDiameter(NativeUnits.NanometersToCoord(spec.DiameterNm));
                if (counterbore)
                    item.SetDepth(NativeUnits.NanometersToCoord(spec.DepthNm));
                item.SetDirection(spec.Side == "top" ? AltiumEnum.Value<RT_PCB.TCounterHoleDirection>("eFromTopToBottom") : AltiumEnum.Value<RT_PCB.TCounterHoleDirection>("eFromBottomToTop"));
                if (AltiumEnum.NameOf(item.GetCounterHoleType()) != (counterbore ? "eCounterBore" : "eCounterSink"))
                    throw new ApiException(422, "COUNTERHOLE_TYPE_NOT_SET", $"{change.Target}: native type {AltiumEnum.NameOf(item.GetCounterHoleType())} for {spec.Type}");
            }
            pad.BeginModify();
            pad3.SetProperty_CounterHoles(list);
            pad3.UpdateCounterHoles();
            pad.EndModify();
        }
    }

    /// <summary>A pad without counterholes returns no list to replicate; AD26 creates one through IPCB_CounterHoleFactory
    /// (no typed accessor in the SDK, so each likely host is asked by QueryInterface). Fails with every attempt listed.</summary>
    static RT_PCB.IPCB_CounterHoleParamsList NewCounterholeList(PcbTopologyActions.Context context, PCB.IPCB_Pad pad, string target, List<string> sources)
    {
        var tried = new List<string>();
        foreach (var (name, host) in new (string, object?)[] { ("pcb-server", context.Server), ("document", context.Document), ("board", context.Board), ("pad", pad) })
        {
            if (host is null)
            {
                tried.Add(name + ":none");
                continue;
            }
            try
            {
                // Altium answers yes to every type test, so the cast is tried and a failing call moves on to the next host.
                if (((RT_PCB.IPCB_CounterHoleFactory)host).CreateCounterHoleParamsList() is { } list)
                {
                    sources.Add("factory:" + name);
                    return list;
                }
                tried.Add(name + ":null");
            }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidCastException or NotImplementedException)
            {
                tried.Add(name + ":" + error.GetType().Name);
            }
        }
        throw new ApiException(422, "COUNTERHOLE_FACTORY_UNAVAILABLE", $"{target}: the pad has no counterhole list and no IPCB_CounterHoleFactory host answered ({string.Join(", ", tried)}).");
    }

    static object TargetReport(PCB.IPCB_Board board, JsonElement parameters) => Items(parameters, "targets")
        .SelectMany(target => SelectPads(board, target)).Select(pad => new { target = PadAddress(board, pad), counterholes = PadCounterholes(pad) }).ToArray();

    static HoleSpec HoleSpecOf(JsonElement spec)
    {
        JsonFields.Only(spec, "counterhole", "type", "side", "diameter_nm", "depth_nm", "angle_degrees");
        var type = PcbTopologyActions.Required(spec, "type").ToLowerInvariant();
        var side = (JsonFields.String(spec, "side") ?? "top").ToLowerInvariant();
        if (type is not ("counterbore" or "countersink"))
            throw new ApiException(400, "COUNTERHOLE_TYPE_INVALID", type);
        if (side is not ("top" or "bottom"))
            throw new ApiException(400, "COUNTERHOLE_SIDE_INVALID", side);
        var diameter = spec.TryGetProperty("diameter_nm", out var d) && d.TryGetInt64(out var dv) && dv > 0 ? dv : throw new ApiException(400, "COUNTERHOLE_DIAMETER_REQUIRED", "diameter_nm > 0");
        long depth = 0;
        double angle = 0;
        if (type == "counterbore")
            depth = spec.TryGetProperty("depth_nm", out var p) && p.TryGetInt64(out var pv) && pv > 0 ? pv : throw new ApiException(400, "COUNTERHOLE_DEPTH_REQUIRED", "counterbore needs depth_nm > 0");
        else
            angle = spec.TryGetProperty("angle_degrees", out var a) && a.TryGetDouble(out var av) && av > 0 && av < 180 ? av : throw new ApiException(400, "COUNTERHOLE_ANGLE_REQUIRED", "countersink needs 0 < angle_degrees < 180");
        return new(type, side, diameter, depth, angle);
    }

    static HoleSpec[] PadCounterholeSpecs(PCB.IPCB_Pad pad)
    {
        if (((RT_PCB.IPCB_Pad3)(object)pad).GetProperty_CounterHoles() is not { } list)
            return [];
        return Enumerable.Range(0, list.GetCount()).Select(list.GetParams).Where(value => value is not null).Select(value =>
        {
            var counterbore = AltiumEnum.NameOf(value.GetCounterHoleType()) == "eCounterBore";
            return new HoleSpec(counterbore ? "counterbore" : "countersink",
                AltiumEnum.NameOf(value.GetDirection()) == "eFromBottomToTop" ? "bottom" : "top",
                NativeUnits.CoordToNanometers(value.GetDiameter()),
                counterbore ? NativeUnits.CoordToNanometers(value.GetDepth()) : 0,
                counterbore ? 0 : Math.Round(value.GetAngle(), 6));
        }).ToArray();
    }

    static object[] PadCounterholes(PCB.IPCB_Pad pad) => PadCounterholeSpecs(pad).Select(value => (object)new
    {
        type = value.Type,
        side = value.Side,
        diameter_nm = value.DiameterNm,
        depth_nm = value.Type == "counterbore" ? value.DepthNm : (long?)null,
        angle_degrees = value.Type == "countersink" ? value.AngleDegrees : (double?)null
    }).ToArray();

    static object? Params(RT_PCB.IPCB_CounterHoleParams? value) => value is null ? null : new
    {
        type = AltiumEnum.NameOf(value.GetCounterHoleType()) == "eCounterBore" ? "counterbore" : "countersink",
        side = AltiumEnum.NameOf(value.GetDirection()) == "eFromBottomToTop" ? "bottom" : "top",
        diameter_nm = NativeUnits.CoordToNanometers(value.GetDiameter()),
        depth_nm = NativeUnits.CoordToNanometers(value.GetDepth()),
        angle_degrees = value.GetAngle()
    };

    // ---------------------------------------------------------------- shared plan/apply

    static object PlanResult(string schema, string path, Plan plan, object? report) => new
    {
        schema,
        version = "1.0.0",
        path,
        sha256 = PcbTopologyActions.Hash(path),
        status = plan.Blockers.Length > 0 ? "blocked" : plan.Changes.Length == 0 ? "noop" : "planned",
        change_count = plan.Changes.Length,
        changes = plan.Changes.Select(Json).ToArray(),
        blockers = plan.Blockers,
        current = report
    };

    static object ApplyCore(IClient client, JsonElement parameters, string code, Func<PCB.IPCB_Board, JsonElement, Plan> compute,
        Action<PcbTopologyActions.Context, Plan> write, Func<PCB.IPCB_Board, object> report, string authority,
        bool drcGuard = false, bool repourPours = false, Func<object>? extras = null, bool reportOnMismatch = false, string? faultAfter = null)
    {
        var context = PcbTopologyActions.Open(client, parameters, true);
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, expected);
        var plan = compute(context.Board, parameters);
        if (plan.Blockers.Length > 0)
            throw new ApiException(409, code + "_PLAN_BLOCKED", "The plan has blockers; nothing was changed.", new { blockers = plan.Blockers });
        if (plan.Changes.Length == 0)
            return new { status = "noop", path = context.Path, output_sha256 = PcbTopologyActions.Hash(context.Path), change_count = 0 };
        // A write must not add DRC errors (as pcb.routing.tuning): DRC before, DRC after save/reopen, any new violation rolls back.
        var drcBefore = drcGuard ? PcbTuningActions.DrcCounts(client, context.Path, "before", code.ToLowerInvariant()) : null;
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            // A through-hole pad touches every copper layer, so every pour may need to clear the new geometry.
            var repoured = repourPours && PcbTopologyActions.Objects(context.Board).Any(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject"));
            // Repoured baseline: a repour alone can add violations when the board's pour settings flood pads, so the guard
            // compares against the same board repoured (all pours, as the apply does) before the edit. The repour is in memory;
            // the file on disk stays the backup until the save below, and any failure rolls back to it.
            PcbTuningActions.DrcSummary? drcRepoured = null;
            if (repoured && drcBefore is not null)
            {
                ((RT_PCB.IPCB_BoardEx2)(object)context.Board).RepourAllPolygons();
                drcRepoured = PcbTuningActions.DrcCounts(client, context.Path, "repoured-baseline", code.ToLowerInvariant());
            }
            context.Server.PreProcess();
            try { write(context, plan); }
            finally { context.Server.PostProcess(); }
            if (repoured)
                ((RT_PCB.IPCB_BoardEx2)(object)context.Board).RepourAllPolygons();
            // Opt-in: the in-memory state before the save, so a readback mismatch shows whether the write or the save lost it.
            var inMemory = reportOnMismatch ? report(context.Board) : null;
            PcbTopologyActions.SaveReopen(client, context);
            if (faultAfter == "save")
                throw new ApiException(422, code + "_FORCED_FAULT", "Forced rollback canary after the native save.");
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = compute(reopened, parameters);
            if (after.Changes.Length != 0 || after.Blockers.Length != 0)
                throw new ApiException(422, code + "_READBACK_MISMATCH", "The board did not match the desired state after save/reopen.", new { residual = after.Changes.Select(Json).ToArray(), after.Blockers, in_memory = inMemory, reopened = reportOnMismatch ? report(reopened) : null });
            object? drc = null;
            if (drcBefore is not null)
            {
                var drcAfter = PcbTuningActions.DrcCounts(client, context.Path, "after", code.ToLowerInvariant());
                var (added, regressed) = PcbTuningActions.DrcDelta(drcRepoured ?? drcBefore, drcAfter);
                drc = new
                {
                    violations_before = drcBefore.Total,
                    violations_repoured_baseline = drcRepoured?.Total,
                    violations_after = drcAfter.Total,
                    compared_against = drcRepoured is null ? "before" : "repoured-baseline",
                    repour_only_by_violation = drcRepoured is null ? null : PcbTuningActions.DrcDelta(drcBefore, drcRepoured).Added,
                    new_by_violation = added
                };
                if (regressed)
                    throw new ApiException(422, code.TrimEnd('S') + "_DRC_REGRESSION", "The changed board has DRC violations the original did not have; the board was rolled back.", new { drc, repoured });
            }
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = expected,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                change_count = plan.Changes.Length,
                changes = plan.Changes.Select(Json).ToArray(),
                replan_change_count = after.Changes.Length,
                readback = report(reopened),
                repoured = repourPours ? repoured : (bool?)null,
                drc,
                native = extras?.Invoke(),
                authority
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_" + code + "_ROLLED_BACK", expected); throw; }
    }

    static object Json(Change change) => new { op = change.Op, target = change.Target, detail = change.Detail };

    // ---------------------------------------------------------------- selection + naming

    /// <summary>Real vias only: the hidden counterhole drill objects (see CounterholeDrills) are left out.</summary>
    internal static PCB.IPCB_Via[] Vias(PCB.IPCB_Board board)
    {
        var drills = new CounterholeDrills(board);
        return AllVias(board).Where(via => !drills.Is(via)).ToArray();
    }

    static IEnumerable<PCB.IPCB_Via> AllVias(PCB.IPCB_Board board) => PcbTopologyActions.Objects(board)
        .Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) == "eViaObject").Cast<PCB.IPCB_Via>();

    /// <summary>One rule for the hidden drill objects AD26 adds for pad counterholes (live 2026-12-09: one eViaObject per pad
    /// counterhole, no net, back-drill flag set, at the centre of a pad that has counterholes). They are reported under the pad
    /// (counterhole_drill) and left out of via lists, via counts and via_types from_used.</summary>
    internal sealed class CounterholeDrills
    {
        readonly Dictionary<(int X, int Y), int> atPad = [];

        internal CounterholeDrills(PCB.IPCB_Board board)
        {
            var candidates = AllVias(board).Where(via => NetName(via).Length == 0 && IsBackdrill(via))
                .Select(via => (via.GetState_XLocation(), via.GetState_YLocation())).ToList();
            if (candidates.Count == 0)
                return;
            var centres = PcbTopologyActions.Objects(board)
                .Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) == "ePadObject").Cast<PCB.IPCB_Pad>()
                .Where(pad => pad.GetState_HoleSize() > 0 && HasCounterholes(pad))
                .Select(pad => (pad.GetState_XLocation(), pad.GetState_YLocation())).ToHashSet();
            foreach (var point in candidates.Where(centres.Contains))
                atPad[point] = atPad.GetValueOrDefault(point) + 1;
        }

        internal bool Is(PCB.IPCB_Via via) => atPad.Count > 0 && atPad.ContainsKey((via.GetState_XLocation(), via.GetState_YLocation()))
            && NetName(via).Length == 0 && IsBackdrill(via);

        internal int At(PCB.IPCB_Pad pad) => atPad.GetValueOrDefault((pad.GetState_XLocation(), pad.GetState_YLocation()));

        static bool IsBackdrill(PCB.IPCB_Via via)
        {
            try { return ((RT_PCB.IPCB_Via)(object)via).GetState_IsBackdrill(); }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidCastException) { return false; }
        }

        static bool HasCounterholes(PCB.IPCB_Pad pad)
        {
            try { return PadCounterholeSpecs(pad).Length > 0; }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidCastException) { return false; }
        }
    }

    internal static PCB.IPCB_Pad[] Pads(PCB.IPCB_Board board) => PcbTopologyActions.Objects(board)
        .Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) == "ePadObject").Cast<PCB.IPCB_Pad>().ToArray();

    static PCB.IPCB_Via[] SelectVias(PCB.IPCB_Board board, JsonElement spec)
    {
        var net = JsonFields.String(spec, "net");
        var at = AtMm(board, spec);
        if (net is null && at is null)
            throw new ApiException(400, "VIA_SELECTOR_REQUIRED", "Give net or at_mm [x, y] (board millimetres from the board origin, as pcb.copper.inspect reports).");
        return Vias(board).Where(via => (net is null || NetName(via).Equals(net, StringComparison.OrdinalIgnoreCase)) && (at is null || Near(via.GetState_XLocation(), via.GetState_YLocation(), at))).ToArray();
    }

    static PCB.IPCB_Pad[] SelectPads(PCB.IPCB_Board board, JsonElement spec)
    {
        var name = JsonFields.String(spec, "pad");
        var at = AtMm(board, spec);
        if (name is null && at is null)
            throw new ApiException(400, "PAD_SELECTOR_REQUIRED", "Give pad (designator-pad, e.g. J1-1) or at_mm [x, y] (board millimetres from the board origin, as pcb.copper.inspect reports).");
        return Pads(board).Where(pad => (name is null || PadName(pad).Equals(name, StringComparison.OrdinalIgnoreCase)) && (at is null || Near(pad.GetState_XLocation(), pad.GetState_YLocation(), at))).ToArray();
    }

    /// <summary>at_mm [x, y] in board millimetres from the board origin (the pcb.copper.inspect / pcb.routing frame), as absolute nm; null when absent.</summary>
    static long[]? AtMm(PCB.IPCB_Board board, JsonElement spec)
    {
        var point = JsonFields.Numbers(spec, "at_mm", 2, 2, "POINT_INVALID");
        if (point is null)
            return null;
        var origin = RoomActions.BoardOriginNm(board);
        return [(long)Math.Round(point[0] * 1_000_000) + origin[0], (long)Math.Round(point[1] * 1_000_000) + origin[1]];
    }

    static bool Near(int x, int y, long[] at) =>
        Math.Abs(NativeUnits.CoordToNanometers(x) - at[0]) <= 1000 && Math.Abs(NativeUnits.CoordToNanometers(y) - at[1]) <= 1000;

    /// <summary>Board-origin millimetres (nm exact), the same frame as at_mm and pcb.copper.inspect.</summary>
    static string BoardMm(PCB.IPCB_Board board, int x, int y)
    {
        var origin = RoomActions.BoardOriginNm(board);
        static string F(long nm) => (nm / 1_000_000m).ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        return F(NativeUnits.CoordToNanometers(x) - origin[0]) + "," + F(NativeUnits.CoordToNanometers(y) - origin[1]);
    }

    internal static string ViaAddress(PCB.IPCB_Board board, PCB.IPCB_Via via) => "via@" + BoardMm(board, via.GetState_XLocation(), via.GetState_YLocation());

    internal static string PadAddress(PCB.IPCB_Board board, PCB.IPCB_Pad pad) => PadName(pad) is { Length: > 0 } name && !name.StartsWith("-", StringComparison.Ordinal)
        ? $"pad:{name}@{BoardMm(board, pad.GetState_XLocation(), pad.GetState_YLocation())}"
        : "pad@" + BoardMm(board, pad.GetState_XLocation(), pad.GetState_YLocation());

    static string PadName(PCB.IPCB_Pad pad)
    {
        var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(pad);
        var designator = owner is null ? "" : PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text() ?? "";
        return $"{designator}-{pad.GetState_Name()}";
    }

    static string NetName(PCB.IPCB_Primitive primitive) => PCB.IPCB_PrimitiveHelper.GetState_Net(primitive)?.GetState_Name() ?? "";

    static string ViaStart(PCB.IPCB_Board board, PCB.IPCB_Via via) => PCB.IPCB_ViaHelper.GetState_StartLayer(via)?.GetState_LayerName() ?? "";
    static string ViaStop(PCB.IPCB_Board board, PCB.IPCB_Via via) => PCB.IPCB_ViaHelper.GetState_StopLayer(via)?.GetState_LayerName() ?? "";

    static string SpanKey(string start, string stop) => string.Compare(start, stop, StringComparison.OrdinalIgnoreCase) <= 0 ? $"{start}~{stop}" : $"{stop}~{start}";
    static string TypeKey(string start, string stop, string kind) => SpanKey(start, stop) + "|" + kind.ToLowerInvariant();

    /// <summary>Real vias per used span (SpanKey -> count); pcb.drill_pairs.apply replace refuses to drop a pair whose span is used.</summary>
    internal static Dictionary<string, int> UsedSpanCounts(PCB.IPCB_Board board) => Vias(board)
        .Select(via => (start: ViaStart(board, via), stop: ViaStop(board, via)))
        .Where(span => span.start.Length > 0 && span.stop.Length > 0)
        .GroupBy(span => SpanKey(span.start, span.stop), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);

    static (string start_layer, string stop_layer, int via_count)[] UncoveredSpans(PCB.IPCB_Board board, PCB.IPCB_Via[] vias)
    {
        var covered = PcbDrillActions.Read(board).Where(pair => pair.Kind is "regular" or "microvia")
            .Select(pair => SpanKey(pair.StartLayer, pair.StopLayer)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return vias.GroupBy(via => (start: ViaStart(board, via), stop: ViaStop(board, via)))
            .Where(group => group.Key.start.Length > 0 && group.Key.stop.Length > 0 && !covered.Contains(SpanKey(group.Key.start, group.Key.stop)))
            .Select(group => (group.Key.start, group.Key.stop, group.Count()))
            .GroupBy(value => SpanKey(value.start, value.stop), StringComparer.OrdinalIgnoreCase)
            .Select(group => (group.First().start, group.First().stop, group.Sum(value => value.Item3)))
            .ToArray();
    }

    static void CheckLayer(PCB.IPCB_Board board, string name, List<string> blockers)
    {
        try { _ = PcbDrillActions.Layer(board, name); }
        catch (ApiException) { blockers.Add("PCB_LAYER_NOT_FOUND " + name); }
    }

    static Dictionary<uint, string> LayerNames(PCB.IPCB_Board board)
    {
        var names = new Dictionary<uint, string>();
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board);
        if (stack is null)
            return names;
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            if (layer is PCB.IPCB_LayerObject value)
                names[unchecked((uint)(int)PCB.IPCB_LayerObjectHelper.V7_LayerID(value).GetID())] = value.GetState_LayerName() ?? "";
        return names;
    }

    static string? LayerName(IReadOnlyDictionary<uint, string> names, Basic.TV7_Layer layer) =>
        layer.ID == 0 ? null : names.TryGetValue(layer.ID, out var name) ? name : "layer-" + layer.ID.ToString(System.Globalization.CultureInfo.InvariantCulture);

    static JsonElement[] Items(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray()] : [];
}
