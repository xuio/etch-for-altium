using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// PROBE ONLY (TUNE-PROBE2, H208): tries to create Altium's native length-tuning object (a NetLengthTuning smart
/// union) on one track. Not product code: every native step is recorded with its outcome; the action saves,
/// closes and reopens only when asked, and rolls back byte-exactly on any failure.
/// </summary>
internal static class TuneProbe
{
    internal static object Run(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "dev.tune_probe params", "path", "expected_sha256", "stable_id", "route", "amplitude_nm", "gap_nm", "add_nm", "style", "mode", "save", "register", "rebuild", "seed", "refresh", "ensure_settings", "preview", "rule", "target_mode", "range", "pattern", "set_valid", "serialized", "process", "process_args", "dump_chars", "union_kind", "consume_seed", "pair_stable_id", "union_index", "show", "click_mode", "select", "foreground_lock", "no_show_document", "pre_settings", "pre_rule", "pre_target", "tool", "amplitude_text", "miter_ratio", "amplitude_increment_nm", "clip_to_target", "hook", "hook_at", "hook_commit", "hook_calc", "hook_rebuild", "hook_edit", "hook_start", "hook_update", "hook_cursor_after");
        if (JsonFields.String(parameters, "route", "union") == "scan")
            return Scan(client, parameters);
        if (JsonFields.String(parameters, "route", "union") == "click")
            return TuneClick.Run(client, parameters);
        if (JsonFields.String(parameters, "route", "union") == "edit")
            return Edit(client, parameters);
        var serialized = JsonFields.String(parameters, "serialized", "") ?? "";
        var dumpChars = parameters.TryGetProperty("dump_chars", out var dch) ? dch.GetInt32() : 0;
        string Dump(string? text) => text is null ? "null" : dumpChars <= 0 ? "" : text.Length <= dumpChars ? text : text[..dumpChars];
        var process = JsonFields.String(parameters, "process", "PCB:AutoTraceTuning") ?? "PCB:AutoTraceTuning";
        var processArgs = JsonFields.String(parameters, "process_args", "") ?? "";
        if (process != "PCB:AutoTraceTuning" && process != "PCB:ContextLengthTuning" && process != "PCB:EqualizeNetLengths")
            throw new ApiException(400, "TUNE_PROBE_PROCESS_INVALID", process);
        var route = JsonFields.String(parameters, "route", "union") ?? "union";
        var save = !parameters.TryGetProperty("save", out var s) || s.GetBoolean();
        var register = parameters.TryGetProperty("register", out var r) && r.GetBoolean();
        var rebuild = !parameters.TryGetProperty("rebuild", out var rb) || rb.GetBoolean();
        var seed = !parameters.TryGetProperty("seed", out var sd) || sd.GetBoolean();
        var refresh = !parameters.TryGetProperty("refresh", out var rf) || rf.GetBoolean();
        var ensureSettings = parameters.TryGetProperty("ensure_settings", out var es) && es.GetBoolean();
        var preview = parameters.TryGetProperty("preview", out var pv) && pv.GetBoolean();
        var addRule = parameters.TryGetProperty("rule", out var ru) && ru.GetBoolean();
        var range = parameters.TryGetProperty("range", out var rg) && rg.GetBoolean();
        var pattern = !parameters.TryGetProperty("pattern", out var pt) || pt.GetBoolean();
        var setValid = parameters.TryGetProperty("set_valid", out var sv) && sv.GetBoolean();
        var targetMode = (JsonFields.String(parameters, "target_mode", "manual") ?? "manual") switch
        {
            "rules" => AltiumEnum.Value<RT_PCB.TTargetLengthMode>("eTargetLength_FromRules"),
            "net" => AltiumEnum.Value<RT_PCB.TTargetLengthMode>("eTargetLength_FromNet"),
            _ => AltiumEnum.Value<RT_PCB.TTargetLengthMode>("eTargetLength_Manual")
        };
        var manualTarget = targetMode == AltiumEnum.Value<RT_PCB.TTargetLengthMode>("eTargetLength_Manual");
        var context = PcbTopologyActions.Open(client, parameters, true);
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        // TUNE-RE7 (A)/(B): optionally run with the document in a visible PCB editor view (earlier runs had none).
        if (parameters.TryGetProperty("show", out var shw) && shw.GetBoolean()) ForegroundLease.ShowDocument(client, context.Document);
        var id = PcbTopologyActions.Required(parameters, "stable_id");
        var track = PcbTopologyActions.Objects(context.Board).SingleOrDefault(value => RoomActions.StableId(value) == id)
            ?? throw new ApiException(404, "TUNE_PROBE_TRACK_NOT_FOUND", id);
        var net = ((RT_PCB.IPCB_Primitive)(object)track).GetState_Net() ?? throw new ApiException(422, "TUNE_PROBE_TRACK_HAS_NO_NET", id);
        var netName = net.GetState_Name();
        var pairId = JsonFields.String(parameters, "pair_stable_id", "") ?? "";
        var pairTrack = pairId.Length == 0 ? null : PcbTopologyActions.Objects(context.Board).SingleOrDefault(value => RoomActions.StableId(value) == pairId)
            ?? throw new ApiException(404, "TUNE_PROBE_TRACK_NOT_FOUND", pairId);
        var pairNet = pairTrack is null ? null : NetName(pairTrack);
        var consumeSeed = parameters.TryGetProperty("consume_seed", out var cs) && cs.GetBoolean();
        var unionKind = (JsonFields.String(parameters, "union_kind", "accordion") ?? "accordion") == "diffpair" ? "eAccordionDiffPair" : "eAccordion";
        var before = NetState(context.Board, netName);
        var pairBefore = pairNet is null ? null : NetState(context.Board, pairNet);
        var amplitude = NativeUnits.NanometersToCoord(JsonFields.Int(parameters, "amplitude_nm"));
        var gap = NativeUnits.NanometersToCoord(JsonFields.Int(parameters, "gap_nm"));
        var target = NativeUnits.NanometersToCoord(before.LengthNm + JsonFields.Int(parameters, "add_nm"));
        var style = (JsonFields.String(parameters, "style", "mitred") ?? "mitred") switch
        {
            "arcs" => AltiumEnum.Value<RT_PCB.TAccordionStyle>("asMitteredArcs"),
            "rounded" => AltiumEnum.Value<RT_PCB.TAccordionStyle>("asRounded"),
            _ => AltiumEnum.Value<RT_PCB.TAccordionStyle>("asMittered45DegreeLines")
        };
        var mode = (JsonFields.String(parameters, "mode", "accordion") ?? "accordion") switch
        {
            "trombone" => AltiumEnum.Value<RT_PCB.TAccordionMode>("eAccordionMode_Trombone"),
            "sawtooth" => AltiumEnum.Value<RT_PCB.TAccordionMode>("eAccordionMode_Sawtooth"),
            _ => AltiumEnum.Value<RT_PCB.TAccordionMode>("eAccordionMode_Accordion")
        };
        var trace = new List<object>();
        void Step(string name, Func<object?> action)
        {
            try { trace.Add(new { step = name, ok = true, value = action() }); }
            catch (Exception error) { trace.Add(new { step = name, ok = false, error = error.GetType().Name + ": " + error.Message }); }
        }
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            int unionIndex = 0;
            context.Server.PreProcess();
            try
            {
                var raw = (RT_PCB.IPCB_Primitive)(object)track;
                PCB.IPCB_MaxMinLengthConstraint? lengthRule = null;
                if (addRule)
                    Step("LengthRule.Add", () =>
                    {
                        var made = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(context.Server, AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinLength"))
                            ?? throw new ApiException(422, "RULE_CREATE_FAILED", "max-min-length");
                        made.SetState_Name("TuneRe1_" + netName);
                        made.SetState_Scope1Expression("InNet('" + netName + "')");
                        made.SetState_Scope2Expression("All");
                        made.SetState_DRCEnabled(true);
                        lengthRule = (PCB.IPCB_MaxMinLengthConstraint)made;
                        lengthRule.SetState_MinLimit(target);
                        lengthRule.SetState_MaxLimit(target + gap * 4);
                        context.Board.AddPCBObject(made);
                        return new { min = lengthRule.GetState_MinLimit(), max = lengthRule.GetState_MaxLimit(), scope = made.GetState_Scope1Expression() };
                    });
                if (route == "union")
                {
                    var manager = PcbBoardFinishActions.UnionManager(context.Board) ?? throw new ApiException(422, "UNION_MANAGER_UNAVAILABLE", "no manager");
                    object? su = null;
                    Step("CreateSmartUnion(" + unionKind + ")", () => { su = manager.CreateSmartUnion(unionKind == "eAccordionDiffPair" ? AltiumEnum.Value<RT_PCB.TSmartUnionObjectType>("eAccordionDiffPair") : AltiumEnum.Value<RT_PCB.TSmartUnionObjectType>("eAccordion")); return su is null ? "null" : "object"; });
                    if (su is null)
                        throw new ApiException(422, "TUNE_PROBE_CREATE_NULL", "CreateSmartUnion(eAccordion) returned null", new { trace });
                    var acc = su as RT_PCB.IPCB_Accordion;
                    var acc2 = su as PCBInterfaces.IPCB_Accordion2;
                    var sl = su as PCBInterfaces.IPCB_Accordion_SaveLoadParameters;
                    var smart = su as RT_PCB.IPCB_SmartUnionObject;
                    trace.Add(new { step = "interfaces", accordion = acc is not null, accordion2 = acc2 is not null, save_load = sl is not null, smart_union = smart is not null });
                    if (acc is null)
                        throw new ApiException(422, "TUNE_PROBE_NOT_ACCORDION", "The smart union is not an IPCB_Accordion", new { trace });
                    var rtNet = net;
                    object SettingsState()
                    {
                        var st = acc.GetState_Settings();
                        if (st is null) return "null";
                        return new { mode = st.GetState_TargetLengthMode().ToString(), target = st.GetState_TargetLength(), rule = st.GetState_LengthRule() is not null, rule_exist = st.GetState_RuleExist(), range_valid = st.GetState_RangeIsValid(), min_valid = st.GetState_MinValidLength(), max_valid = st.GetState_MaxValidLength(), min = st.GetState_MinLength(), max = st.GetState_MaxLength(), original = st.GetState_OriginalNetLength(), use_source = st.GetState_UseTargetSource(), net = st.GetState_Net()?.GetState_Name(), last_net = st.GetState_LastSourceNet()?.GetState_Name(), amplitude = st.GetState_Amplitude(), gap = st.GetState_Gap() };
                    }
                    object SeedState()
                    {
                        var inIterator = PcbTopologyActions.Objects(context.Board).Any(value => RoomActions.StableId(value) == id);
                        var sameRef = PcbTopologyActions.Objects(context.Board).Any(value => ReferenceEquals(value, track));
                        return new { in_iterator = inIterator, same_ref = sameRef, net = raw.GetState_Net()?.GetState_Name(), union = raw.GetState_UnionIndex(), in_board = raw.GetState_InBoard(), enabled = raw.GetState_Enabled(), free = raw.IsFreePrimitive() };
                    }
                    Step("SeedTrack.before", SeedState);
                    if (ensureSettings && sl is not null)
                        Step("EnsureSettingsControllerCreated(false)", () => { sl.EnsureSettingsControllerCreated(false); return null; });
                    Step("Settings", () =>
                    {
                        var settings = acc.GetState_Settings();
                        if (settings is null) return "null";
                        settings.SetState_TunedObject(raw);
                        settings.SetState_LastSourceNet(rtNet);
                        if (lengthRule is not null)
                        {
                            settings.SetState_LengthRule((RT_PCB.IPCB_MaxMinLengthConstraint)(object)lengthRule);
                            settings.SetState_RuleExist(true);
                            settings.SetState_UseTargetSource(true);
                        }
                        settings.SetState_TargetLengthMode(targetMode);
                        if (manualTarget)
                            settings.SetState_TargetLength(target);
                        if (pattern)
                        {
                            settings.SetState_Amplitude(amplitude);
                            settings.SetState_Gap(gap);
                            settings.SetState_Style(style);
                            settings.SetState_AccordionMode(mode);
                        }
                        settings.UpdatePrimitive(raw);
                        return SettingsState();
                    });
                    if (range)
                        Step("TargetRange", () =>
                        {
                            var st = acc.GetState_Settings() ?? throw new InvalidOperationException("no settings");
                            st.InitilizeTargetRange();
                            st.RecalculateTargetRange();
                            return SettingsState();
                        });
                    Step("Accordion setters", () =>
                    {
                        acc.SetState_Net(rtNet);
                        if (pattern)
                        {
                            acc.SetState_MaxAmplitude(amplitude);
                            acc.SetState_Gap(gap);
                            acc.SetState_Style(style);
                        }
                        return null;
                    });
                    // TUNE-RE11 D2/D3 (owner H222 docs prerequisites): Miter (MitterRadiusRatio), amplitude step, Clip to Target.
                    if (parameters.TryGetProperty("miter_ratio", out _) || parameters.TryGetProperty("amplitude_increment_nm", out _) || parameters.TryGetProperty("clip_to_target", out _))
                        Step("D2D3 extras", () =>
                        {
                            var st = acc.GetState_Settings() ?? throw new InvalidOperationException("no settings");
                            if (parameters.TryGetProperty("miter_ratio", out var m))
                            {
                                st.SetState_MitterRadiusRatio(m.GetDouble());
                            }
                            if (parameters.TryGetProperty("amplitude_increment_nm", out var ai))
                            {
                                st.SetState_AmplitudeIncrement(NativeUnits.NanometersToCoord(ai.GetInt32()));
                                acc.SetState_AmplitudeIncrement(NativeUnits.NanometersToCoord(ai.GetInt32()));
                            }
                            if (parameters.TryGetProperty("clip_to_target", out var ct))
                                st.SetState_ClipToTargetLength(ct.GetBoolean());
                            return new
                            {
                                settings_miter = st.GetState_MitterRadiusRatio(),
                                settings_amp_step = st.GetState_AmplitudeIncrement(), acc_amp_step = acc.GetState_AmplitudeIncrement(),
                                clip = st.GetState_ClipToTargetLength()
                            };
                        });
                    if (acc2 is not null)
                        Step("Accordion2.SetState_AccordionLength", () => { acc2.SetState_AccordionLength(target); return null; });
                    if (seed && acc2 is not null)
                        Step("Seed", () =>
                        {
                            var t = (RT_PCB.IPCB_Track)(object)track;
                            acc2.SetState_SeedPrimitive(raw);
                            var p1 = default(RT_PCB.TCoordPoint);
                            p1.x = t.GetState_X1();
                            p1.y = t.GetState_Y1();
                            var p2 = default(RT_PCB.TCoordPoint);
                            p2.x = t.GetState_X2();
                            p2.y = t.GetState_Y2();
                            acc2.SetState_StartPoint(p1);
                            acc2.SetState_EndPoint(p2);
                            acc2.SetState_Enabled(true);
                            var q1 = acc2.GetState_StartPoint();
                            var q2 = acc2.GetState_EndPoint();
                            return new { sx = q1.x, ex = q2.x, enabled = acc2.GetState_Enabled() };
                        });
                    if (seed && acc2 is not null)
                        Step("SeedTrack.afterSeed", SeedState);
                    if (preview && acc2 is not null)
                        Step("SetState_Preview(true)", () => { acc2.SetState_Preview(true, 0u, 1f, 0, 0, 1f, 1f, 1f); return null; });
                    if (sl is not null)
                    {
                        Step("SetState_UnionBoard", () => { sl.SetState_UnionBoard((RT_PCB.IPCB_Board)(object)context.Board); return null; });
                        Step("AddToSegmentsToTune", () => { sl.AddToSegmentsToTune(raw); return sl.SegmentsToTuneCount(); });
                    }
                    Step("UpdateNetByPrimitive", () => { acc.UpdateNetByPrimitive(raw); return null; });
                    if (register && smart is not null)
                        Step("UnionManager_RegisterUnion", () => ((PCBInterfaces.IPCB_Board2)(object)context.Board).UnionManager_RegisterUnion(smart));
                    if (acc2 is not null)
                        Step("Valid.beforeRebuild", () => acc2.GetState_Valid());
                    if (setValid && acc2 is not null)
                        Step("SetState_Valid(true)", () => { acc2.SetState_Valid(true); return acc2.GetState_Valid(); });
                    if (acc2 is not null)
                        Step("Serialize.beforeRebuild", () => Dump(acc2.Serialize()));
                    if (serialized.Length > 0 && acc2 is not null)
                        Step("Deserialize", () => { acc2.Deserialize(serialized); return new { valid = acc2.GetState_Valid(), length = acc2.GetState_AccordionLength(), prims = acc2.PrimListCount() }; });
                    if (rebuild)
                        Step("Rebuild", () => acc.Rebuild());
                    if (acc2 is not null)
                        Step("Valid.afterRebuild", () => acc2.GetState_Valid());
                    Step("Settings.afterRebuild", SettingsState);
                    Step("SeedTrack.afterRebuild", SeedState);
                    if (seed && acc2 is not null)
                    {
                        Step("UpdateAfterStateChanged", () => { acc2.UpdateAfterStateChanged(); return null; });
                        if (refresh && smart is not null)
                            Step("SmartUnion.Refresh", () => { smart.Refresh(); return null; });
                        Step("PrimListCount", () => new { prims = acc2.PrimListCount(), central = (acc2.GetState_CentralLineData() ?? "").Length });
                        Step("PrimList", () => Enumerable.Range(0, Math.Min(acc2.PrimListCount(), 8)).Select(i =>
                        {
                            var p = acc2.PrimListAt(i);
                            return p is null ? (object)"null" : new { kind = p.GetState_ObjectIDString(), is_seed = ReferenceEquals(p, raw), net = p.GetState_Net()?.GetState_Name(), union = p.GetState_UnionIndex(), in_board = p.GetState_InBoard() };
                        }).ToArray());
                        Step("AccordionState", () => new { valid = acc2.GetState_Valid(), is_internal = acc2.GetState_IsInternal(), length = acc2.GetState_AccordionLength(), seed_is_track = ReferenceEquals(acc2.GetState_SeedPrimitive(), raw), serialized = (acc2.Serialize() ?? "").Length, text = Dump(acc2.Serialize()) });
                        Step("SeedTrack.afterRefresh", SeedState);
                        if (consumeSeed)
                        {
                            // TUNE-RE3: the meander replaces the seed (native unions hold no seed track), so the seed leaves the board.
                            // Run s2a: removing the seed while the union still points at it made save and close fault in ADVPCB
                            // (null read), so every union reference moves to the first meander child before the seed leaves.
                            Step("RetargetSeed", () =>
                            {
                                var child = Enumerable.Range(0, acc2.PrimListCount()).Select(i => acc2.PrimListAt(i)).FirstOrDefault(p => p is not null && !ReferenceEquals(p, raw))
                                    ?? throw new InvalidOperationException("no meander child to carry the seed");
                                acc2.SetState_SeedPrimitive(child);
                                var st = acc.GetState_Settings();
                                st?.SetState_TunedObject(child);
                                if (sl is not null) { sl.SegmentsToTuneClear(); sl.AddToSegmentsToTune(child); }
                                acc.UpdateNetByPrimitive(child);
                                return new { child = child.GetState_ObjectIDString(), seed_is_child = ReferenceEquals(acc2.GetState_SeedPrimitive(), child), tuned_is_child = st is null ? (bool?)null : ReferenceEquals(st.GetState_TunedObject(), child), segments = sl?.SegmentsToTuneCount() };
                            });
                            Step("ConsumeSeed", () =>
                            {
                                context.Board.RemovePCBObject(track);
                                if (pairTrack is not null) context.Board.RemovePCBObject(pairTrack);
                                smart?.Refresh();
                                return new { prims = acc2.PrimListCount(), valid = acc2.GetState_Valid(), length = acc2.GetState_AccordionLength() };
                            });
                            Step("SeedTrack.afterConsume", SeedState);
                        }
                    }
                    // TUNE-HOOK2 (ruling main 18:09, H100 + H229): the routine behind the tuning click, through TuneHook's checked pointer route.
                    if (parameters.TryGetProperty("hook", out var hk) && hk.GetBoolean())
                    {
                        var hookAt = parameters.TryGetProperty("hook_at", out var ha) ? ha.GetDouble() : 0.75;
                        var hookCommit = !parameters.TryGetProperty("hook_commit", out var hc) || hc.GetBoolean();
                        TuneHook.Route? hr = null;
                        var hookHops = new List<object>();
                        Step("Hook.Walk", () => (hr = TuneHook.Walk(acc, hookHops)).Evidence);
                        Step("Hook.WalkTrace", () => hookHops);
                        if (hr is { } hookRoute)
                        {
                            var t = (RT_PCB.IPCB_Track)(object)track;
                            var hx = (int)(t.GetState_X1() + (t.GetState_X2() - (double)t.GetState_X1()) * hookAt);
                            var hy = (int)(t.GetState_Y1() + (t.GetState_Y2() - (double)t.GetState_Y1()) * hookAt);
                            var stop = false;
                            void Hook(string name, int slot, int? value = null)
                            {
                                if (stop) { trace.Add(new { step = "Hook." + name, ok = false, error = "skipped after a failed step" }); return; }
                                stop = true;
                                Step("Hook." + name, () =>
                                {
                                    var result = TuneHook.Call(hookRoute, slot, value);
                                    stop = result < 0;
                                    var (px, py) = TuneHook.Point(hookRoute);
                                    return new { hresult = "0x" + result.ToString("x8"), x = px, y = py, length = acc2?.GetState_AccordionLength(), prims = acc2?.PrimListCount(), valid = acc2?.GetState_Valid() };
                                });
                            }
                            Step("Hook.Fields.before", () => TuneHook.Fields(hookRoute));
                            // True is the native argument: Rebuild (0x28f91c0) calls [vmt+0x8d0] with dl = 1 (TUNE-HOOK7).
                            Hook("PrepareTracks", TuneHook.SlotPrepareTracks, 1);
                            Hook("OnStart", TuneHook.SlotOnStart);
                            // TUNE-HOOK9: hook_start sets the start point (the click point of the interactive tool) on the seed track.
                            if (parameters.TryGetProperty("hook_start", out var hst) && hst.GetBoolean())
                            {
                                Hook("SetStartX", TuneHook.SlotSetStartX, hx);
                                Hook("SetStartY", TuneHook.SlotSetStartY, hy);
                            }
                            Hook("SetX", TuneHook.SlotSetX, hx);
                            Hook("SetY", TuneHook.SlotSetY, hy);
                            // TUNE-HOOK10: UpdateObject (impl vmt 0x930 -> 0x4879110 -> 0x28f7de0) is the drag step: it re-lays the path
                            // segments from start to cursor and writes cursor := projection (0xe3b5e0 via &impl+0x1b0/+0x1b4), which
                            // left cursor X at 0. hook_update false skips it; hook_cursor_after sets the cursor again after it.
                            if (!parameters.TryGetProperty("hook_update", out var hup) || hup.GetBoolean())
                                Hook("UpdateObject", TuneHook.SlotUpdateObject);
                            if (parameters.TryGetProperty("hook_cursor_after", out var hca) && hca.GetBoolean())
                            {
                                Hook("SetX.afterUpdate", TuneHook.SlotSetX, hx);
                                Hook("SetY.afterUpdate", TuneHook.SlotSetY, hy);
                            }
                            Step("Hook.Fields.afterUpdate", () => TuneHook.Fields(hookRoute));
                            // Native Rebuild runs CalculateAccordion between PrepareTracks and CommitTracksChange; it calls impl+0x1a0 without a nil check.
                            void Native(string name, int slot)
                            {
                                if (!TuneHook.HasSink(hookRoute)) { stop = true; trace.Add(new { step = "Hook." + name, ok = false, error = "impl+0x1a0 is nil; not called" }); return; }
                                Hook(name, slot);
                            }
                            // TUNE-HOOK14: maker-build gate inputs (settings target/clip/old length, +0x180 start/end scan, current maker fields).
                            Step("Hook.Gate.beforeRebuild", () => TuneHook.Gate(hookRoute, acc?.GetState_Settings()));
                            if (parameters.TryGetProperty("hook_rebuild", out var hrb) && hrb.GetBoolean())
                                Native("Rebuild", TuneHook.SlotRebuild);
                            else if (!parameters.TryGetProperty("hook_calc", out var hcl) || hcl.GetBoolean())
                                Native("CalculateAccordion", TuneHook.SlotCalculateAccordion);
                            Step("Hook.Fields.afterCalculate", () => TuneHook.Fields(hookRoute));
                            Step("Hook.Gate.afterCalculate", () => TuneHook.Gate(hookRoute, acc?.GetState_Settings()));
                            // TUNE-HOOK11: the primitives CalculateAccordion exported from the path (+0x180 -> +0x148): type, endpoints, on board.
                            if (acc2 is not null) Step("Hook.PrimList.afterCalculate", () => PrimRows(acc2));
                            Step("Hook.NetState.afterUpdate", () => NetState(context.Board, netName));
                            if (hookCommit)
                            {
                                Hook("CommitChanges", TuneHook.SlotCommitChanges);
                                Hook("CommitTracksChange", TuneHook.SlotCommitTracksChange);
                            }
                            Step("Hook.NetState.afterCommit", () => NetState(context.Board, netName));
                            if (acc2 is not null) Step("Hook.PrimList.afterCommit", () => PrimRows(acc2));
                            if (acc2 is not null)
                                Step("Hook.Properties", () => new { valid = acc2.GetState_Valid(), length = acc2.GetState_AccordionLength(), prims = acc2.PrimListCount(), amplitude = acc.GetState_MaxAmplitude(), gap = acc.GetState_Gap(), estimate = acc.GetState_EstimateLength(), acclist = sl?.AccordionListCount() });
                            if (!stop && acc2 is not null && parameters.TryGetProperty("hook_edit", out var he) && he.GetBoolean())
                                Step("Hook.H219Edit(MaxAmplitude*1.5)", () =>
                                {
                                    var before219 = acc2.GetState_AccordionLength();
                                    acc.SetState_MaxAmplitude(amplitude * 3 / 2);
                                    acc2.UpdateAfterStateChanged();
                                    return new { amplitude = acc.GetState_MaxAmplitude(), length_before = before219, length_after = acc2.GetState_AccordionLength(), prims = acc2.PrimListCount(), net = NetState(context.Board, netName) };
                                });
                        }
                    }
                    Step("EstimateLength", () => new { estimate = acc.GetState_EstimateLength(), connection = acc.GetState_ConnecitonLength() });
                    if (sl is not null)
                        Step("AccordionListCount", () => sl.AccordionListCount());
                    if (smart is not null)
                        Step("UnionIndex", () => unionIndex = smart.GetState_UnionIndex());
                }
                else if (route == "autotune")
                {
                    Step("AutoTraceTuningOptions", () =>
                    {
                        var options = ((RT_PCB.IPCB_BoardEx)(object)context.Board).GetState_AutoTraceTuningOptions();
                        if (options is null) return "null";
                        options.SetState_TargetLengthMode(AltiumEnum.Value<RT_PCB.TTargetLengthMode>("eTargetLength_Manual"));
                        options.SetState_TargetLength(target);
                        options.SetState_Amplitude(amplitude);
                        options.SetState_Gap(gap);
                        options.SetState_Style(style);
                        return new { target = options.GetState_TargetLength() };
                    });
                    Step("Select", () => { track.SetState_Selected(true); return null; });
                }
                else throw new ApiException(400, "TUNE_PROBE_ROUTE_INVALID", route);
            }
            finally { context.Server.PostProcess(); }
            if (route == "autotune")
            {
                Step(process, () =>
                {
                    var args = processArgs;
                    NativeProcessPolicy.Dispatch(client, process, ref args, IClientHelper.GetCurrentView(client));
                    System.Windows.Forms.Application.DoEvents();
                    return null;
                });
                Step("Deselect", () => { track.SetState_Selected(false); return null; });
            }
            var after = NetState(context.Board, netName);
            var pairAfter = pairNet is null ? null : NetState(context.Board, pairNet);
            if (!save)
            {
                // Rollback always throws; the restored no-save state is the probe's result, not a failure.
                try { PcbTopologyActions.Rollback(client, context.Path, backup, new Exception("probe without save"), "TUNE_PROBE_NO_SAVE"); }
                catch (ApiException rolled) when (rolled.Code == "TUNE_PROBE_NO_SAVE")
                { return new { status = "probed_not_saved", before, after, pair_before = pairBefore, pair_after = pairAfter, trace, target_nm = NativeUnits.CoordToNanometers(target), rollback = rolled.Details }; }
            }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                union_index = unionIndex,
                target_nm = NativeUnits.CoordToNanometers(target),
                before,
                after,
                reopened = NetState(reopened, netName),
                pair_before = pairBefore,
                pair_after = pairAfter,
                pair_reopened = pairNet is null ? null : NetState(reopened, pairNet),
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                trace
            };
        }
        catch (ApiException error) { PcbTopologyActions.Rollback(client, context.Path, backup, new Exception(error.Code + ": " + error.Message + " trace=" + JsonSerializer.Serialize(trace)), "TUNE_PROBE_ROLLED_BACK"); throw; }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "TUNE_PROBE_ROLLED_BACK"); throw new ApiException(422, "TUNE_PROBE_FAILED", error.GetType().Name + ": " + error.Message, new { trace }); }
    }

    /// <summary>Probe only, never saves: applies each API edit an accordion union offers, serializes before/after, restores by Deserialize, then rolls the document back (TUNE-RE4).</summary>
    static object Edit(IClient client, JsonElement parameters)
    {
        var context = PcbTopologyActions.Open(client, parameters);
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, expected);
        if (parameters.TryGetProperty("show", out var shw) && shw.GetBoolean()) ForegroundLease.ShowDocument(client, context.Document);
        var index = JsonFields.Int(parameters, "union_index");
        var cap = parameters.TryGetProperty("dump_chars", out var dc) ? dc.GetInt32() : 0;
        string Cap(string? text) => text is null ? "null" : cap <= 0 ? "" : text.Length <= cap ? text : text[..cap];
        var manager = PcbBoardFinishActions.UnionManager(context.Board) ?? throw new ApiException(422, "UNION_MANAGER_UNAVAILABLE", "no manager");
        var su = manager.GetSmartUnionByIndex(index) ?? throw new ApiException(422, "TUNE_PROBE_UNION_MISSING", index.ToString());
        var acc = su as RT_PCB.IPCB_Accordion ?? throw new ApiException(422, "TUNE_PROBE_NOT_ACCORDION", index.ToString());
        var acc2 = su as PCBInterfaces.IPCB_Accordion2 ?? throw new ApiException(422, "TUNE_PROBE_NOT_ACCORDION2", index.ToString());
        var shift = NativeUnits.NanometersToCoord(100000);
        var edits = new (string Name, Action Apply)[]
        {
            ("Rebuild", () => acc.Rebuild()),
            ("UpdateAfterStateChanged", () => acc2.UpdateAfterStateChanged()),
            ("MaxAmplitude*5/4+Rebuild", () => { acc.SetState_MaxAmplitude(acc.GetState_MaxAmplitude() * 5 / 4); acc.Rebuild(); }),
            ("Gap*3/2+Rebuild", () => { acc.SetState_Gap(acc.GetState_Gap() * 3 / 2); acc.Rebuild(); }),
            ("AmplitudeIncrement*2+Rebuild", () => { acc.SetState_AmplitudeIncrement(acc.GetState_AmplitudeIncrement() * 2); acc.Rebuild(); }),
            ("GapIncrement*2+Rebuild", () => { acc.SetState_GapIncrement(acc.GetState_GapIncrement() * 2); acc.Rebuild(); }),
            ("Style=arcs+Rebuild", () => { acc.SetState_Style(AltiumEnum.Value<RT_PCB.TAccordionStyle>("asMitteredArcs")); acc.Rebuild(); }),
            ("Settings.TargetLength+0.1mm+Rebuild", () => { var st = acc.GetState_Settings(); st.SetState_TargetLength(st.GetState_TargetLength() + shift); acc.Rebuild(); }),
            ("Settings.Amplitude*5/4+Rebuild", () => { var st = acc.GetState_Settings(); st.SetState_Amplitude(st.GetState_Amplitude() * 5 / 4); acc.Rebuild(); }),
            ("Settings.ToggleAmplitudeDirection+Rebuild", () => { acc.GetState_Settings().ToggleAmplitudeDirection(); acc.Rebuild(); }),
            ("Settings.ClipToTargetLength!+Rebuild", () => { var st = acc.GetState_Settings(); st.SetState_ClipToTargetLength(!st.GetState_ClipToTargetLength()); acc.Rebuild(); }),
            ("Settings.NextStyle+Rebuild", () => { acc.GetState_Settings().NextStyle(); acc.Rebuild(); }),
            ("MoveByXY(0.1mm,0)", () => acc.MoveByXY(shift, 0)),
        };
        var results = new List<object>();
        var original = acc2.Serialize();
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try
            {
                foreach (var (name, apply) in edits)
                {
                    string? error = null, after = null;
                    try { apply(); after = acc2.Serialize(); }
                    catch (Exception x) { error = x.GetType().Name + ": " + x.Message; }
                    string? restoreError = null; bool? restored = null;
                    try { acc2.Deserialize(original); restored = acc2.Serialize() == original; }
                    catch (Exception x) { restoreError = x.GetType().Name + ": " + x.Message; }
                    results.Add(new { edit = name, ok = error is null, error, changed = after is null ? (bool?)null : after != original, after_len = after?.Length, length = acc2.GetState_AccordionLength(), valid = acc2.GetState_Valid(), restored, restore_error = restoreError, after = Cap(after) });
                }
            }
            finally { context.Server.PostProcess(); }
            try { PcbTopologyActions.Rollback(client, context.Path, backup, new Exception("edit probe without save"), "TUNE_PROBE_NO_SAVE"); }
            catch (ApiException rolled) when (rolled.Code == "TUNE_PROBE_NO_SAVE")
            { return new { status = "edited_not_saved", path = context.Path, union_index = index, original_len = original?.Length, original = Cap(original), edits = results, rollback = rolled.Details }; }
            throw new ApiException(500, "TUNE_PROBE_EDIT_NO_ROLLBACK", context.Path);
        }
        catch (ApiException) { throw; }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "TUNE_PROBE_ROLLED_BACK"); throw new ApiException(422, "TUNE_PROBE_FAILED", error.GetType().Name + ": " + error.Message, new { results }); }
    }

    /// <summary>Read-only: lists every length-tuning smart union with its native serialization (TUNE-RE2 (b)).</summary>
    static object Scan(IClient client, JsonElement parameters)
    {
        var context = PcbTopologyActions.Open(client, parameters);
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, expected);
        var cap = parameters.TryGetProperty("dump_chars", out var dc) ? dc.GetInt32() : 0;
        string Cap(string? text) => text is null ? "null" : cap <= 0 ? "" : text.Length <= cap ? text : text[..cap];
        var manager = PcbBoardFinishActions.UnionManager(context.Board) ?? throw new ApiException(422, "UNION_MANAGER_UNAVAILABLE", "no manager");
        var objects = PcbTopologyActions.Objects(context.Board);
        var types = new SortedDictionary<string, int>();
        var tuned = new List<object>();
        var tuneTypes = new[] { "eUnionTypeID_NetLengthTuning", "eUnionTypeID_DiffPairLengthTuning" };
        for (var i = 0; i < manager.GetState_UnionCount(); i++)
        {
            var union = manager.GetState_Unions(i);
            if (union is null) continue;
            var type = union.GetState_Type().ToString();
            types[type] = types.TryGetValue(type, out var n) ? n + 1 : 1;
            if (!tuneTypes.Contains(type) || tuned.Count >= 6) continue;
            var index = union.GetState_UnionIndex();
            var members = objects.Where(value => value.GetState_UnionIndex() == index).ToArray();
            var trackId = (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject");
            var arcId = (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject");
            object? detail = null;
            try
            {
                var su = manager.GetSmartUnionByIndex(index);
                var acc = su as RT_PCB.IPCB_Accordion;
                var acc2 = su as PCBInterfaces.IPCB_Accordion2;
                var st = acc?.GetState_Settings();
                var ser = acc2?.Serialize();
                var central = acc2?.GetState_CentralLineData();
                detail = new
                {
                    accordion = acc is not null, accordion2 = acc2 is not null,
                    valid = acc2?.GetState_Valid(), length = acc2?.GetState_AccordionLength(), prims = acc2?.PrimListCount(),
                    estimate = acc?.GetState_EstimateLength(), amplitude = acc?.GetState_MaxAmplitude(), gap = acc?.GetState_Gap(), style = acc?.GetState_Style().ToString(),
                    settings = st is null ? null : new { mode = st.GetState_TargetLengthMode().ToString(), target = st.GetState_TargetLength(), amplitude = st.GetState_Amplitude(), gap = st.GetState_Gap(), accordion_mode = st.GetState_AccordionMode().ToString(), style = st.GetState_Style().ToString() },
                    serialized_len = ser?.Length, serialized = Cap(ser), central_len = central?.Length, central = Cap(central)
                };
            }
            catch (Exception error) { detail = new { error = error.GetType().Name + ": " + error.Message }; }
            tuned.Add(new
            {
                index, type,
                net = members.Select(value => NetName(value)).FirstOrDefault(value => value is not null),
                tracks = members.Count(value => value.Internal_GetState_ObjectID() == trackId),
                arcs = members.Count(value => value.Internal_GetState_ObjectID() == arcId),
                members = members.Length,
                sample_ids = members.Take(3).Select(value => RoomActions.StableId(value)).ToArray(),
                detail
            });
        }
        var after = PcbTopologyActions.Hash(context.Path);
        if (!string.Equals(after, expected, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(500, "TUNE_PROBE_SCAN_MUTATED_FILE", context.Path);
        return new { status = "scanned", path = context.Path, sha256 = after, union_count = manager.GetState_UnionCount(), types, tuned };
    }

    static string? NetName(PCB.IPCB_Primitive value) => ((RT_PCB.IPCB_Primitive)(object)value).GetState_Net()?.GetState_Name();

    static object PrimRows(PCBInterfaces.IPCB_Accordion2 acc2) => new
    {
        count = acc2.PrimListCount(),
        rows = Enumerable.Range(0, Math.Min(acc2.PrimListCount(), 12)).Select(i =>
        {
            var p = acc2.PrimListAt(i);
            if (p is null) return (object)"null";
            var row = new Dictionary<string, object?> { ["kind"] = p.GetState_ObjectIDString(), ["in_board"] = p.GetState_InBoard(), ["union"] = p.GetState_UnionIndex() };
            if ((object)p is PCB.IPCB_Track t) { row["x1"] = t.GetState_X1(); row["y1"] = t.GetState_Y1(); row["x2"] = t.GetState_X2(); row["y2"] = t.GetState_Y2(); row["len_nm"] = NativeUnits.CoordToNanometers((int)Math.Round(Math.Sqrt(Math.Pow(t.GetState_X2() - t.GetState_X1(), 2.0) + Math.Pow(t.GetState_Y2() - t.GetState_Y1(), 2.0)))); row["width_nm"] = NativeUnits.CoordToNanometers(t.GetState_Width()); }
            else if ((object)p is PCB.IPCB_Arc a) { row["r"] = a.GetState_Radius(); row["a0"] = a.GetState_StartAngle(); row["a1"] = a.GetState_EndAngle(); }
            return row;
        }).ToArray(),
    };

    internal sealed record State(int Tracks, int Arcs, long LengthNm, int[] UnionIndexes, long? AltiumRoutedNm);

    static State NetState(PCB.IPCB_Board board, string netName)
    {
        int tracks = 0, arcs = 0; double coords = 0; var unions = new SortedSet<int>(); long? routed = null;
        foreach (var value in PcbTopologyActions.Objects(board))
        {
            var kind = value.Internal_GetState_ObjectID();
            if (kind == (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject"))
            {
                var t = (PCB.IPCB_Track)value;
                if (NetName(value) != netName) continue;
                tracks++; coords += Math.Sqrt(Math.Pow(t.GetState_X2() - t.GetState_X1(), 2) + Math.Pow(t.GetState_Y2() - t.GetState_Y1(), 2));
            }
            else if (kind == (int)AltiumEnum.Value<PCB.TObjectId>("eArcObject"))
            {
                var a = (PCB.IPCB_Arc)value;
                if (NetName(value) != netName) continue;
                var sweep = (a.GetState_EndAngle() - a.GetState_StartAngle() + 360.0) % 360.0;
                arcs++; coords += a.GetState_Radius() * sweep * Math.PI / 180.0;
            }
            else continue;
            if (routed is null && ((RT_PCB.IPCB_Primitive)(object)value).GetState_Net() is { } rn) routed = NativeUnits.CoordToNanometers(rn.GetState_RoutedLength());
            if (value.GetState_UnionIndex() != 0) unions.Add(value.GetState_UnionIndex());
        }
        return new State(tracks, arcs, NativeUnits.CoordToNanometers((int)Math.Round(coords)), unions.ToArray(), routed);
    }
}
