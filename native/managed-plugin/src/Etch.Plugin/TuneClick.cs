using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// PROBE ONLY (TUNE-RE10, owner go H221, ruling main 13:40): the one click action of the tuning proof. It lives
/// only on the probe branch claude/tune-probe2 and is never merged (H96 stands for the product). Route "click" of
/// dev.tune_probe: selects one length-tuning union through the API, then (click_mode "edit") makes ONE amplitude
/// edit in the Properties panel with real-cursor input (CanvasInput SystemInput: foreground lease, hands-off guard).
/// Input goes only to a window inside the Properties panel (allow-list); any new modal fails closed. Never saves:
/// the document is rolled back byte-exactly after the native serialization is read before and after.
/// </summary>
internal static class TuneClick
{
    internal const string BoardPath = @"C:\AltiumAutomation\lanes\BOARD.md";
    internal const string PanelCaption = "Properties";
    // TUNE-RE16: internal panel name from System/advpcb.ins (PanelInfo Category 'Properties'); the window caption stays "Properties".
    internal const string PanelName = "PCBInteractivePropertiesPanelView";

    internal static object Run(IClient client, JsonElement parameters)
    {
        var mode = JsonFields.String(parameters, "click_mode", "inspect") ?? "inspect";
        if (mode is not ("inspect" or "edit" or "uia"))
            throw new ApiException(400, "TUNE_CLICK_MODE_INVALID", mode);
        // Refuse before anything is opened: an edit needs the BOARD.md foreground lock of the named lane.
        var lockLane = JsonFields.String(parameters, "foreground_lock", "") ?? "";
        if (mode is "edit" or "uia")
            RequireBoardLock(lockLane);
        var amplitudeText = JsonFields.String(parameters, "amplitude_text", "") ?? "";
        if (mode is ("edit" or "uia") && (amplitudeText.Length is 0 or > 16 || amplitudeText.Any(c => !(char.IsAsciiDigit(c) || c == '.' || c is 'm' or 'i' or 'l'))))
            throw new ApiException(400, "TUNE_CLICK_AMPLITUDE_TEXT_INVALID", amplitudeText);
        var context = PcbTopologyActions.Open(client, parameters);
        PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        var fgBefore = Fg();   // TUNE-RE19 (b): read-only foreground report
        // TUNE-INPUT2: no_show_document (default off) skips the foreground lease so a focus-free input proof is possible.
        var noShow = parameters.TryGetProperty("no_show_document", out var ns) && ns.ValueKind == JsonValueKind.True;
        if (!noShow) ForegroundLease.ShowDocument(client, context.Document);   // takes the cross-instance foreground lease
        Pump(300);
        var fgAfter = Fg();
        object? toolReport = null;
        int index;
        if (parameters.TryGetProperty("tool", out var toolSpec) && toolSpec.ValueKind == JsonValueKind.Object)
        {
            RequireBoardLock(lockLane);   // TUNE-RE22: the tool input needs the foreground lock in every click_mode
            (index, toolReport) = ToolPhase(client, context, toolSpec);
        }
        else
            index = JsonFields.Int(parameters, "union_index");
        var cap = parameters.TryGetProperty("dump_chars", out var dc) ? dc.GetInt32() : 0;
        string Cap(string? text) => text is null ? "null" : cap <= 0 ? "" : text.Length <= cap ? text : text[..cap];
        var manager = PcbBoardFinishActions.UnionManager(context.Board) ?? throw new ApiException(422, "UNION_MANAGER_UNAVAILABLE", "no manager");
        var su = manager.GetSmartUnionByIndex(index) ?? throw new ApiException(422, "TUNE_PROBE_UNION_MISSING", index.ToString());
        var acc = su as RT_PCB.IPCB_Accordion ?? throw new ApiException(422, "TUNE_PROBE_NOT_ACCORDION", index.ToString());
        var acc2 = su as PCBInterfaces.IPCB_Accordion2 ?? throw new ApiException(422, "TUNE_PROBE_NOT_ACCORDION2", index.ToString());
        var source = acc2.Serialize();
        var estimateBefore = acc.GetState_EstimateLength();
        object? settingsBefore = SettingsOf(acc);
        object? preApplied = null;
        object? preRule = null;
        object? preTarget = null;
        // TUNE-RE21 (1): optional in-memory MaxMinLength rule on the union's net through the native rule factory (never saved;
        // the document is rolled back): "pre_rule": {"min": coord, "max": coord, "bind": bool}. bind = also SetState_LengthRule + InitilizeTargetRange.
        if (parameters.TryGetProperty("pre_rule", out var preRuleSpec) && preRuleSpec.ValueKind == JsonValueKind.Object)
        {
            var netName = acc.GetState_Settings()?.GetState_Net()?.GetState_Name() ?? throw new ApiException(422, "TUNE_PRE_RULE_NO_NET", "no net");
            if (netName.Any(c => c is '\'' or '|' || char.IsControl(c)))
                throw new ApiException(400, "TUNE_PRE_RULE_NET_INVALID", netName);
            var minC = JsonFields.Int(preRuleSpec, "min");
            var maxC = JsonFields.Int(preRuleSpec, "max");
            var bind = preRuleSpec.TryGetProperty("bind", out var bv) && bv.ValueKind == JsonValueKind.True;
            var errors = new List<string>();
            void T(string what, Action act) { try { act(); } catch (Exception error) { errors.Add(what + ": " + error.GetType().Name + ": " + error.Message); } }
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
            var made = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinLength"))
                ?? throw new ApiException(422, "RULE_CREATE_FAILED", "max-min-length");
            T("PreProcess", () => server.PreProcess());
            T("rule", () =>
            {
                made.SetState_Name("TuneRe21_" + netName);
                made.SetState_Scope1Expression("InNet('" + netName + "')");
                made.SetState_Scope2Expression("All");
                made.SetState_DRCEnabled(true);
                var lr = (PCB.IPCB_MaxMinLengthConstraint)made;
                lr.SetState_MinLimit(minC);
                lr.SetState_MaxLimit(maxC);
            });
            T("AddPCBObject", () => context.Board.AddPCBObject(made));
            T("PostProcess", () => server.PostProcess());
            if (bind)
            {
                T("SetState_LengthRule", () => acc.GetState_Settings().SetState_LengthRule((RT_PCB.IPCB_MaxMinLengthConstraint)(object)made));
                T("InitilizeTargetRange", () => acc.GetState_Settings().InitilizeTargetRange());
            }
            Pump(300);
            preRule = new { net = netName, min = minC, max = maxC, bind, errors, scope = made.GetState_Scope1Expression(), settings_after = SettingsOf(acc), estimate_after = acc.GetState_EstimateLength() };
        }
        // TUNE-RE20 (2): optional pre-edit settings on the open (never saved) union through the native Deserialize:
        // "pre_settings": {"KEY": "value" | "$estimate" | null}; null removes the key, "$estimate" = GetState_EstimateLength(), "$original" = Settings.GetState_OriginalNetLength().
        if (parameters.TryGetProperty("pre_settings", out var pre) && pre.ValueKind == JsonValueKind.Object)
        {
            var parts = source.Split('|').ToList();
            var applied = new List<object>();
            foreach (var item in pre.EnumerateObject())
            {
                if (item.Name.Length is 0 or > 40 || !item.Name.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)))
                    throw new ApiException(400, "TUNE_PRE_SETTINGS_KEY_INVALID", item.Name);
                string? value = item.Value.ValueKind == JsonValueKind.Null ? null : item.Value.GetString();
                if (value == "$estimate") value = estimateBefore.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (value == "$original") value = (acc.GetState_Settings()?.GetState_OriginalNetLength() ?? throw new ApiException(422, "TUNE_PRE_SETTINGS_NO_SETTINGS", "no settings")).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (value is not null && value.Any(c => c is '|' or '=' || char.IsControl(c)))
                    throw new ApiException(400, "TUNE_PRE_SETTINGS_VALUE_INVALID", item.Name);
                var hits = parts.Select((p, i) => (p, i)).Where(x => x.p.StartsWith(item.Name + "=", StringComparison.Ordinal)).Select(x => x.i).ToList();
                var old = hits.Count > 0 ? parts[hits[0]][(item.Name.Length + 1)..] : null;
                if (value is null) foreach (var i in hits.OrderByDescending(i => i)) parts.RemoveAt(i);
                else if (hits.Count > 0) foreach (var i in hits) parts[i] = item.Name + "=" + value;
                else parts.Add(item.Name + "=" + value);
                applied.Add(new { key = item.Name, old, value, hits = hits.Count });
            }
            var wanted = string.Join("|", parts);
            acc2.Deserialize(wanted);
            Pump(300);
            var got = acc2.Serialize();
            preApplied = new { applied, wanted_len = wanted.Length, got_len = got?.Length, equal = got == wanted, settings_after = SettingsOf(acc), estimate_after = acc.GetState_EstimateLength() };
        }
        // TUNE-RE21 (2): optional target through the settings object API (no Deserialize of target fields):
        // "pre_target": {"mode": "eTargetLength_Manual|FromNet|FromRules", "length": coord, "clip": bool, "use_source": bool}.
        if (parameters.TryGetProperty("pre_target", out var pt) && pt.ValueKind == JsonValueKind.Object)
        {
            var modeName = JsonFields.String(pt, "mode", "eTargetLength_Manual") ?? "eTargetLength_Manual";
            if (modeName is not ("eTargetLength_Manual" or "eTargetLength_FromNet" or "eTargetLength_FromRules"))
                throw new ApiException(400, "TUNE_PRE_TARGET_MODE_INVALID", modeName);
            var errors = new List<string>();
            void T(string what, Action act) { try { act(); } catch (Exception error) { errors.Add(what + ": " + error.GetType().Name + ": " + error.Message); } }
            var st = acc.GetState_Settings() ?? throw new ApiException(422, "TUNE_PRE_TARGET_NO_SETTINGS", "no settings");
            T("SetState_TargetLengthMode", () => st.SetState_TargetLengthMode(modeName switch { "eTargetLength_FromNet" => AltiumEnum.Value<RT_PCB.TTargetLengthMode>("eTargetLength_FromNet"), "eTargetLength_FromRules" => AltiumEnum.Value<RT_PCB.TTargetLengthMode>("eTargetLength_FromRules"), _ => AltiumEnum.Value<RT_PCB.TTargetLengthMode>("eTargetLength_Manual") }));
            if (pt.TryGetProperty("length", out var lv)) T("SetState_TargetLength", () => st.SetState_TargetLength(lv.GetInt32()));
            if (pt.TryGetProperty("clip", out var cv)) T("SetState_ClipToTargetLength", () => st.SetState_ClipToTargetLength(cv.ValueKind == JsonValueKind.True));
            if (pt.TryGetProperty("use_source", out var uv)) T("SetState_UseTargetSource", () => st.SetState_UseTargetSource(uv.ValueKind == JsonValueKind.True));
            Pump(300);
            var ser = acc2.Serialize() ?? "";
            var keys = ser.Split('|').Where(p => p.StartsWith("TARGETLENGTH", StringComparison.Ordinal) || p.StartsWith("CLIPTOTARGET", StringComparison.Ordinal) || p.StartsWith("USETARGETSOURCE", StringComparison.Ordinal)).ToArray();
            preTarget = new { mode = modeName, errors, settings_after = SettingsOf(acc), clip_after = ClipOf(st), serialized = keys, estimate_after = acc.GetState_EstimateLength() };
        }
        var original = acc2.Serialize();
        object State() => new { length = acc2.GetState_AccordionLength(), amplitude = acc.GetState_MaxAmplitude(), gap = acc.GetState_Gap() };
        var stateBefore = State();
        var backup = PcbTopologyActions.Backup(context.Path);
        var events = new List<object>();
        object? field = null;
        string? after = null;
        try
        {
            // TUNE-RE18: the Properties panel follows the editor selection; select through the board's selection list (object API, no input).
            var selectMode = JsonFields.String(parameters, "select", "union") ?? "union";
            if (selectMode is not ("union" or "members" or "both"))
                throw new ApiException(400, "TUNE_CLICK_SELECT_INVALID", selectMode);
            var board = context.Board;
            var members = PcbTopologyActions.Objects(board).Where(value => value.GetState_UnionIndex() == index).ToArray();
            var selectErrors = new List<string>();
            void Try(string what, Action act) { try { act(); } catch (Exception error) { selectErrors.Add(what + ": " + error.GetType().Name + ": " + error.Message); } }
            Try("begin", () => board.SelectedObjects_BeginUpdate());
            Try("clear", () => board.SelectedObjects_Clear());
            if (selectMode != "members")
            {
                Try("union-state", () => ((RT_PCB.IPCB_Primitive)(object)acc).SetState_Selected(true));
                Try("union-add", () => board.SelectedObjects_Add((PCB.IPCB_Primitive)(object)acc));
            }
            if (selectMode != "union")
                foreach (var member in members)
                {
                    Try("member-state", () => member.SetState_Selected(true));
                    Try("member-add", () => board.SelectedObjects_Add(member));
                }
            Try("end", () => board.SelectedObjects_EndUpdate());
            Try("full-update", () => board.ViewManager_FullUpdate());
            Pump(1500);
            var selection = new { mode = selectMode, members = members.Length, count = board.GetState_SelectecObjectCount(), errors = selectErrors.Take(6).ToArray() };
            var panel = FindPanel();
            object? panelShow = null;
            if (panel is null)
            {
                // TUNE-RE15: the Properties panel was hidden on par7; show it through the native GUI manager (no input).
                var gui = IClientHelper.GetGUIManager(client);
                bool? valid = null, visible = null; string? showError = null;
                try
                {
                    valid = gui?.IsPanelValidInCurrentForm(PanelName);
                    visible = gui?.IsPanelVisibleInCurrentForm(PanelName);
                    if (valid == true && visible != true) gui!.SetPanelVisibleInCurrentForm(PanelName, true);
                }
                catch (Exception error) { showError = error.GetType().Name + ": " + error.Message; }
                Pump(1500);
                panel = FindPanel();
                panelShow = new { valid, visible_before = visible, error = showError, found_after = panel is not null };
            }
            field = panel is null ? null : FindField(panel.Value, "Max Amplitude");
            // TUNE-RE16: the panel body is WPF (HwndWrapper); Win32 children do not carry its labels, so fall back to UI Automation.
            var uia = panel is null || field is not null ? null : UiaFind(panel.Value, "Max Amplitude");
            if (field is null && uia?.Label is not null) field = new { via = "wpf", label = uia.Label, edit = uia.Edit, uia.EditName, uia.EditType };
            if (mode == "inspect")
                return Done(new { status = "inspected", fg_before = fgBefore, fg_after_show = fgAfter, selection, panel_show = panelShow, panel = panel is null ? null : Describe(panel.Value), field, uia_error = uia?.Error, uia_count = uia?.Count, uia_names = uia?.Names, near = panel is null ? null : Near(panel.Value, 60) });
            if (panel is null) throw new ApiException(422, "TUNE_CLICK_PANEL_NOT_FOUND", "No visible Properties panel window.");
            if (mode == "uia")
            {
                // TUNE-RE19 (c): set the WPF TextBox through its UI Automation ValuePattern (no system input, no foreground),
                // then try commits without key input; each step reads the amplitude back through the object API.
                var box = uia?.Box ?? throw new ApiException(422, "TUNE_CLICK_FIELD_NOT_FOUND", "No WPF TextBox beside 'Max Amplitude'.", new { field, uia_error = uia?.Error });
                var uiaModals = VisibleTopLevels();
                var amp0 = acc.GetState_MaxAmplitude();
                bool Moved() => !Equals(acc.GetState_MaxAmplitude(), amp0);
                var steps = new List<object>();
                void Probe(string name, object? info = null)
                {
                    Pump(500); FailClosedOnModal(uiaModals, name); events.Add(name);
                    steps.Add(new { step = name, info, text = box.Text, focused = box.IsKeyboardFocused, state = State() });
                }
                var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(box);
                var vp = peer?.GetPattern(System.Windows.Automation.Peers.PatternInterface.Value) as System.Windows.Automation.Provider.IValueProvider
                    ?? throw new ApiException(422, "TUNE_UIA_NO_VALUE_PATTERN", "The TextBox exposes no ValuePattern.", new { peer = peer?.GetType().Name });
                if (vp.IsReadOnly) throw new ApiException(422, "TUNE_UIA_READ_ONLY", "The ValuePattern is read-only.");
                vp.SetValue(amplitudeText);
                Probe("uia-set", new { peer = peer!.GetType().Name });
                if (!Moved())
                {
                    var focused = box.Focus();
                    Probe("focus-field", new { focused });
                    var moved = box.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next));
                    bool? sib = null;
                    if (box.IsKeyboardFocusWithin && uia!.Sibling is not null) sib = uia.Sibling.Focus();
                    Probe("focus-next", new { moved, sibling = sib });
                }
                if (!Moved())
                {
                    var be = box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty);
                    var info = new { binding = be is not null, path = be?.ParentBinding?.Path?.Path, trigger = be?.ParentBinding?.UpdateSourceTrigger.ToString(), mode = be?.ParentBinding?.Mode.ToString() };
                    be?.UpdateSource();
                    Probe("binding-update", info);
                }
                after = acc2.Serialize();
                return Done(new { status = Moved() ? "uia_committed_not_saved" : "uia_not_committed", estimate_before = estimateBefore, settings_before = settingsBefore, pre = preApplied, pre_rule = preRule, pre_target = preTarget, settings_after = SettingsOf(acc), source_len = source?.Length, source = Cap(source), fg_before = fgBefore, fg_after_show = fgAfter, selection, field, steps, state_before = stateBefore, state_after = State(), changed = after != original, original_len = original?.Length, after_len = after?.Length, original = Cap(original), after = Cap(after) });
            }
            Rc r;
            var target = FindEditBeside(panel.Value, "Max Amplitude");
            if (target is not null)
            {
                if (!IsInside(target.Value, panel.Value))
                    throw new ApiException(422, "TUNE_CLICK_TARGET_NOT_ALLOWED", "The input target is outside the Properties panel.");
                _ = GetWindowRect(target.Value, out r);
            }
            else
            {
                var e = uia?.Edit ?? throw new ApiException(422, "TUNE_CLICK_FIELD_NOT_FOUND", "No edit control beside 'Amplitude'.", new { field, uia_error = uia?.Error, uia_names = uia?.Names });
                _ = GetWindowRect(panel.Value, out var pr);
                r = new Rc { Left = e[0], Top = e[1], Right = e[0] + e[2], Bottom = e[1] + e[3] };
                if (r.Left < pr.Left || r.Right > pr.Right || r.Top < pr.Top || r.Bottom > pr.Bottom || e[2] <= 0 || e[3] <= 0)
                    throw new ApiException(422, "TUNE_CLICK_TARGET_NOT_ALLOWED", "The input target is outside the Properties panel.", new { edit = e });
            }
            var modalsBefore = VisibleTopLevels();
            var main = AutomationModule.MainWindowHandle;
            using (var input = new CanvasInput(main, CanvasInput.ResolveCanvas(main), CanvasTransport.SystemInput))
            {
                var p = new Pt { X = (r.Left + r.Right) / 2, Y = (r.Top + r.Bottom) / 2 };
                var canvas = CanvasInput.ResolveCanvas(main).Handle;
                _ = ScreenToClient(canvas, ref p);
                void Step(string name, Action act) { act(); Pump(300); FailClosedOnModal(modalsBefore, name); events.Add(name); }
                Step("click-field", () => input.Click(p.X, p.Y));
                Step("end", () => input.Key(0x23));
                Step("shift-home", () => input.Key(0x24, shift: true));
                foreach (var c in amplitudeText)
                    Step("key", () => input.Key(Vk(c)));
                Step("enter", () => input.Key(0x0D));
                Pump(1000);
                FailClosedOnModal(modalsBefore, "settle");
            }
            after = acc2.Serialize();
            return Done(new { status = "edited_not_saved", selection, field, events, state_before = stateBefore, state_after = State(), changed = after != original, original_len = original?.Length, after_len = after?.Length, original = Cap(original), after = Cap(after) });
        }
        catch (ApiException) { Rollback(); throw; }
        catch (Exception error) { Rollback(); throw new ApiException(422, "TUNE_CLICK_FAILED", error.GetType().Name + ": " + error.Message, new { events }); }

        object Done(object result)
        {
            try { ((RT_PCB.IPCB_Primitive)(object)acc).SetState_Selected(false); } catch (Exception) { }
            try { context.Board.SelectedObjects_Clear(); context.Board.ViewManager_FullUpdate(); } catch (Exception) { }
            try { PcbTopologyActions.Rollback(client, context.Path, backup, new Exception("click probe without save"), "TUNE_PROBE_NO_SAVE"); }
            catch (ApiException rolled) when (rolled.Code == "TUNE_PROBE_NO_SAVE") { return new { result, rollback = rolled.Details }; }
            throw new ApiException(500, "TUNE_PROBE_EDIT_NO_ROLLBACK", context.Path);
        }
        void Rollback()
        {
            try { PcbTopologyActions.Rollback(client, context.Path, backup, new Exception("click probe failed"), "TUNE_PROBE_ROLLED_BACK"); }
            catch (ApiException) { }
        }
    }

    /// <summary>TUNE-RE22 (H219 fallback): Altium's own interactive length tuning (PCB:EqualizeNetLengths
    /// Action=DynamicallyTuneNet) on the net's straight seed, driven only by mouse input on the canvas (moves/clicks
    /// along the seed, right-click to leave the tool). Board points map to canvas client points through a two-point
    /// calibration against the board's own cursor (GetState_XCursor/YCursor). Returns the new accordion union index.</summary>
    static (int Index, object Report) ToolPhase(IClient client, PcbTopologyActions.Context context, JsonElement spec)
    {
        var board = context.Board;
        var net = JsonFields.String(spec, "net", "") ?? "";
        if (net.Length == 0 || net.Any(c => c is '\'' or '|' || char.IsControl(c)))
            throw new ApiException(400, "TUNE_TOOL_NET_INVALID", net);
        var transport = JsonFields.String(spec, "transport", "cursor") ?? "cursor";
        // TUNE-INPUT1 (H225): "post" = posted window messages only (no cursor move); "hook" = posted messages plus the
        // in-process cursor/button reads (TuneInputHook); "cursor" = SetCursorPos + posted; "system" = SendInput (foreground).
        // TUNE-INPUT4 (H225): "api" = the board cursor is set through the API (IPCB_Board.SetState_XCursor/YCursor
        // and/or IPCBGraphicalViewInterface.SetState_Cursor, on the main thread) before each posted message;
        // "hook": true adds the TuneInputHook synthetic screen point. Client points come from PCBLocationToClient.
        if (transport is not ("cursor" or "system" or "post" or "hook" or "api"))
            throw new ApiException(400, "TUNE_TOOL_TRANSPORT_INVALID", transport);
        var api = transport == "api";
        var useHook = transport == "hook" || (api && spec.TryGetProperty("hook", out var hkv) && hkv.ValueKind == JsonValueKind.True);
        var cursorApi = JsonFields.String(spec, "cursor_api", "board") ?? "board";
        if (cursorApi is not ("board" or "view" or "both"))
            throw new ApiException(400, "TUNE_TOOL_CURSOR_API_INVALID", cursorApi);
        var calibrateOnly = spec.TryGetProperty("calibrate_only", out var co) && co.ValueKind == JsonValueKind.True;
        var watchdogMs = spec.TryGetProperty("watchdog_ms", out var wdv) ? wdv.GetInt32() : 25000;
        var processArgs = JsonFields.String(spec, "process_args", "Action=DynamicallyTuneNet") ?? "";
        var errors = new List<string>();
        void T(string what, Action act) { try { act(); } catch (Exception error) { errors.Add(what + ": " + error.GetType().Name + ": " + error.Message); } }
        var trackId = (int)AltiumEnum.Value<PCB.TObjectId>("eTrackObject");
        PCB.IPCB_Track[] Tracks() => PcbTopologyActions.Objects(board).Where(v => v.Internal_GetState_ObjectID() == trackId && RoomActions.NetName(v) == net).Cast<PCB.IPCB_Track>().ToArray();
        static double Len(PCB.IPCB_Track t) => Math.Sqrt(Math.Pow((double)t.GetState_X2() - t.GetState_X1(), 2) + Math.Pow((double)t.GetState_Y2() - t.GetState_Y1(), 2));
        object Rows(PCB.IPCB_Track[] ts) => new { count = ts.Length, length = Math.Round(ts.Sum(Len)), unions = ts.Select(t => ((PCB.IPCB_Primitive)t).GetState_UnionIndex()).Distinct().ToArray(), first = ts.Take(12).Select(t => new[] { t.GetState_X1(), t.GetState_Y1(), t.GetState_X2(), t.GetState_Y2(), t.GetState_Width() }).ToArray() };
        var before = Tracks();
        var seed = before.OrderByDescending(Len).FirstOrDefault() ?? throw new ApiException(422, "TUNE_TOOL_NO_SEED", net);
        var backup = PcbTopologyActions.Backup(context.Path);
        var report = new Dictionary<string, object?> { ["net"] = net, ["transport"] = transport, ["process_args"] = processArgs, ["tracks_before"] = Rows(before) };
        try
        {
            if (!calibrateOnly && spec.TryGetProperty("rule", out var rs) && rs.ValueKind == JsonValueKind.Object)
            {
                var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
                var made = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinLength"))
                    ?? throw new ApiException(422, "RULE_CREATE_FAILED", "max-min-length");
                T("rule-PreProcess", () => server.PreProcess());
                T("rule", () =>
                {
                    made.SetState_Name("TuneRe22_" + net);
                    made.SetState_Scope1Expression("InNet('" + net + "')");
                    made.SetState_Scope2Expression("All");
                    made.SetState_DRCEnabled(true);
                    var lr = (PCB.IPCB_MaxMinLengthConstraint)made;
                    lr.SetState_MinLimit(JsonFields.Int(rs, "min"));
                    lr.SetState_MaxLimit(JsonFields.Int(rs, "max"));
                });
                T("rule-Add", () => board.AddPCBObject(made));
                T("rule-PostProcess", () => server.PostProcess());
                report["rule"] = new { scope = made.GetState_Scope1Expression(), min = JsonFields.Int(rs, "min"), max = JsonFields.Int(rs, "max") };
            }
            int x1 = seed.GetState_X1(), y1 = seed.GetState_Y1(), x2 = seed.GetState_X2(), y2 = seed.GetState_Y2();
            var margin = spec.TryGetProperty("margin", out var mv) ? mv.GetInt32() : 393701;
            T("zoom", () => board.GraphicalView_ZoomOnRect(Math.Min(x1, x2) - margin, Math.Min(y1, y2) - margin, Math.Max(x1, x2) + margin, Math.Max(y1, y2) + margin));
            Pump(1000);
            var main = AutomationModule.MainWindowHandle;
            var canvas = CanvasInput.ResolveCanvas(main);
            report["seed"] = new[] { x1, y1, x2, y2, seed.GetState_Width() };
            report["canvas"] = new { cls = canvas.ClassName, w = canvas.Width, h = canvas.Height };
            report["fg_before_input"] = Fg();
            report["real_cursor_before"] = TuneInputHook.RealCursor();
            var modalsBefore = VisibleTopLevels();
            var sendMessages = spec.TryGetProperty("send", out var sv) && sv.ValueKind == JsonValueKind.True;
            using var input = new CanvasInput(main, canvas, transport == "system" ? CanvasTransport.SystemInput : sendMessages ? CanvasTransport.WindowMessagesSent : CanvasTransport.WindowMessages);
            (int X, int Y) Screen(int cx, int cy) { var sp = new Pt { X = cx, Y = cy }; _ = TcClientToScreen(canvas.Handle, ref sp); return (sp.X, sp.Y); }
            using var hook = useHook ? new TuneInputHook(Screen(canvas.Width / 2, canvas.Height / 2).X, Screen(canvas.Width / 2, canvas.Height / 2).Y) : null;
            if (hook is not null)
                TuneInputHook.Window(input.InputTarget(canvas.Width / 2, canvas.Height / 2).Handle);
            if (hook is not null)
                report["hook"] = new { patched = hook.PatchedByModule, errors = hook.Errors.Take(6).ToArray() };
            JobProgress.Phase("tune: calibrating (" + transport + ")");
            void Put(int cx, int cy, int buttons = 0)
            {
                if (useHook) { var sp = Screen(cx, cy); TuneInputHook.Set(sp.X, sp.Y, buttons); return; }
                if (transport != "cursor") return;
                var p = new Pt { X = cx, Y = cy };
                if (!TcClientToScreen(canvas.Handle, ref p) || !TcSetCursorPos(p.X, p.Y))
                    throw new ApiException(422, "TUNE_TOOL_CURSOR_FAILED", cx + "," + cy);
            }
            // Calibration: two canvas points -> the board cursor (snapped to the grid; points far apart keep the error small).
            (long X, long Y) Probe(int cx, int cy) { Put(cx, cy); input.Move(cx, cy); Pump(300); return (board.GetState_XCursor(), board.GetState_YCursor()); }
            GraphicalInterface.IPCBGraphicalViewInterface? gview = null;
            if (api)
                gview = (GraphicalInterface.IPCBGraphicalViewInterface)(object)(PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "TUNE_TOOL_VIEW_UNAVAILABLE", net, report));
            void ApiCursor(int bxv, int byv)
            {
                if (cursorApi != "view") { board.SetState_XCursor(bxv); board.SetState_YCursor(byv); }
                if (cursorApi != "board") gview!.SetState_Cursor(bxv, byv);
            }
            (int X, int Y) ViewClient(double bxv, double byv) { gview!.PCBLocationToClient((int)Math.Round(bxv), (int)Math.Round(byv), out var vx, out var vy); return (vx, vy); }
            if (api)
            {
                // API calibration: set the board cursor at both seed ends, read back (set), post a move to the mapped
                // client point, read back again (kept = the posted move did not pull the cursor elsewhere).
                var rows = new List<object>();
                var setOk = 0;
                var start = (board.GetState_XCursor(), board.GetState_YCursor());
                foreach (var (qx, qy) in new[] { (x1, y1), (x2, y2), (x1 + (x2 - x1) / 2, y1 + (y2 - y1) / 2) })
                {
                    ApiCursor(qx, qy); Pump(50);
                    var r1 = (board.GetState_XCursor(), board.GetState_YCursor());
                    var (vx, vy) = ViewClient(qx, qy);
                    Put(vx, vy); input.Move(vx, vy); Pump(300);
                    var r2 = (board.GetState_XCursor(), board.GetState_YCursor());
                    if (Math.Abs(r1.Item1 - qx) < 200000 && Math.Abs(r1.Item2 - qy) < 200000) setOk++;
                    rows.Add(new { want = new[] { qx, qy }, client = new[] { vx, vy }, set = new[] { r1.Item1, r1.Item2 }, after_move = new[] { r2.Item1, r2.Item2 }, kept = r1 == r2 });
                }
                report["calibration"] = new { mode = "api", cursor_api = cursorApi, hook = useHook, start = new[] { start.Item1, start.Item2 }, rows, set_ok = setOk, view_client = new[] { gview!.GraphicalViewForm_ClientWidth(), gview.GraphicalViewForm_ClientHeight() }, canvas = new[] { canvas.Width, canvas.Height }, events = input.Events.Count, hook_reads = TuneInputHook.Reads() };
                if (setOk == 0)
                    throw new ApiException(422, "TUNE_TOOL_CALIBRATION_FAILED", "the API did not move the board cursor", report);
            }
            int ax = canvas.Width / 4, ay = canvas.Height / 4, bx = canvas.Width * 3 / 4, by = canvas.Height * 3 / 4;
            var c1 = api ? (X: 0L, Y: 0L) : Probe(ax, ay);
            var c2 = api ? (X: 1L, Y: 1L) : Probe(bx, by);
            if (api) { ax = 0; ay = 0; bx = 1; by = 1; }
            var sx = (double)(c2.X - c1.X) / (bx - ax);
            var sy = (double)(c2.Y - c1.Y) / (by - ay);
            if (!api) report["calibration"] = new { p1 = new[] { ax, ay }, b1 = new[] { c1.X, c1.Y }, p2 = new[] { bx, by }, b2 = new[] { c2.X, c2.Y }, coord_per_px_x = sx, coord_per_px_y = sy, send = sendMessages, target = input.InputTarget(ax, ay).ClassName, events = input.Events.Count, hook_reads = TuneInputHook.Reads() };
            if (Math.Abs(sx) < 1 || Math.Abs(sy) < 1)
                throw new ApiException(422, "TUNE_TOOL_CALIBRATION_FAILED", "the board cursor did not follow the canvas cursor", report);
            (int X, int Y) ToClient(double bxv, double byv) => api ? ViewClient(bxv, byv) : ((int)Math.Round(ax + (bxv - c1.X) / sx), (int)Math.Round(ay + (byv - c1.Y) / sy));
            var seedLen = Math.Max(1, Len(seed));
            double nx = -(y2 - y1) / seedLen, ny = (x2 - x1) / seedLen;
            var steps = new List<(string Op, int X, int Y, int Ms, double Bx, double By)>();
            foreach (var s in spec.GetProperty("path").EnumerateArray())
            {
                var op = JsonFields.String(s, "op", "move") ?? "move";
                if (op is not ("move" or "click" or "right"))
                    throw new ApiException(400, "TUNE_TOOL_OP_INVALID", op);
                var t = s.GetProperty("t").GetDouble();
                var off = s.TryGetProperty("off", out var ov) ? ov.GetDouble() : 0;
                var pbx = x1 + t * (x2 - x1) + off * nx;
                var pby = y1 + t * (y2 - y1) + off * ny;
                var (cx, cy) = ToClient(pbx, pby);
                if (cx < 0 || cy < 0 || cx >= canvas.Width || cy >= canvas.Height)
                    throw new ApiException(422, "TUNE_TOOL_POINT_OFF_CANVAS", cx + "," + cy, report);
                steps.Add((op, cx, cy, s.TryGetProperty("ms", out var ms) ? ms.GetInt32() : 150, pbx, pby));
            }
            // Check: the first point read back through the board cursor.
            if (api) ApiCursor((int)Math.Round(steps[0].Bx), (int)Math.Round(steps[0].By));
            var check = Probe(steps[0].X, steps[0].Y);
            report["first_point_check"] = new { want = new[] { Math.Round(steps[0].Bx), Math.Round(steps[0].By) }, got = new[] { check.X, check.Y } };
            report["steps"] = steps.Select(s => new { s.Op, client = new[] { s.X, s.Y }, board = new[] { Math.Round(s.Bx), Math.Round(s.By) }, s.Ms }).ToArray();
            if (calibrateOnly)
            {
                report["fg_after_input"] = Fg();
                report["restoration"] = input.Restoration();
                report["hook_reads"] = TuneInputHook.Reads();
                report["errors"] = errors.Take(8).ToArray();
                throw new ApiException(422, "TUNE_TOOL_CALIBRATE_ONLY", "Calibration only (no dispatch).", report);
            }
            Exception? inputError = null;
            var done = new List<string>();
            // TUNE-INPUT4: API cursor calls run on the main thread (the tool's modal loop pumps the marshal window).
            using var marshal = api ? new System.Windows.Forms.Control() : null;
            if (marshal is not null) _ = marshal.Handle;
            var apiLog = new List<string>();
            void ALog(string m) { lock (apiLog) if (apiLog.Count < 60) apiLog.Add(m); }
            bool OnMain(Action a)
            {
                if (marshal is null) return false;
                var r = marshal.BeginInvoke(new Action(() => { try { a(); } catch (Exception error) { ALog("main error " + error.GetType().Name + ": " + error.Message); } }));
                return r.AsyncWaitHandle.WaitOne(2000);
            }
            var startDelay = spec.TryGetProperty("start_delay_ms", out var sd) ? sd.GetInt32() : 1500;
            var thread = new Thread(() =>
            {
                try
                {
                    Thread.Sleep(startDelay);
                    var n = 0;
                    foreach (var s in steps)
                    {
                        JobProgress.Phase("tune: input " + ++n + "/" + steps.Count + " " + s.Op);
                        var k = n;
                        if (api && !OnMain(() => { ApiCursor((int)Math.Round(s.Bx), (int)Math.Round(s.By)); ALog(k + " " + s.Op + " set " + board.GetState_XCursor() + "," + board.GetState_YCursor()); }))
                            ALog(k + " set timeout");
                        Put(s.X, s.Y, s.Op == "click" ? 1 : s.Op == "right" ? 2 : 0);
                        if (s.Op == "move") input.Move(s.X, s.Y);
                        else { input.Click(s.X, s.Y, s.Op == "right"); Thread.Sleep(60); Put(s.X, s.Y); }
                        if (api) { Thread.Sleep(80); if (!OnMain(() => ALog(k + " after " + board.GetState_XCursor() + "," + board.GetState_YCursor()))) ALog(k + " after timeout"); }
                        lock (done) done.Add(s.Op + "@" + Environment.TickCount64 % 100000);
                        Thread.Sleep(s.Ms);
                    }
                }
                catch (Exception error) { inputError = error; }
            }) { IsBackground = true, Name = "etch-tune-tool" };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // Watchdog (TUNE-INPUT1): a blocked dispatch still reports through the job's progress record, then gets
            // a posted Escape and a right-click (never a real key press); the log goes into the report.
            using var dispatchDone = new ManualResetEventSlim(false);
            var watchLog = new List<string>();
            void Wd(string m) { lock (watchLog) watchLog.Add(watch.ElapsedMilliseconds + ": " + m); JobProgress.Phase("tune watchdog: " + m); }
            var dog = new Thread(() =>
            {
                try
                {
                    if (dispatchDone.Wait(watchdogMs)) return;
                    Wd("dispatch blocked after " + watchdogMs + " ms; input done " + done.Count + "/" + steps.Count + "; posting Escape");
                    int mx = canvas.Width / 2, my = canvas.Height / 2;
                    Put(mx, my, 4); input.Key(0x1B, force: true); Thread.Sleep(100); Put(mx, my);
                    if (dispatchDone.Wait(8000)) { Wd("dispatch returned after Escape"); return; }
                    Wd("still blocked; posting right-click");
                    Put(mx, my, 2); input.Click(mx, my, true); Thread.Sleep(60); Put(mx, my);
                    if (dispatchDone.Wait(8000)) { Wd("dispatch returned after right-click"); return; }
                    Wd("still blocked after Escape and right-click; hook reads " + System.Text.Json.JsonSerializer.Serialize(TuneInputHook.Reads()));
                }
                catch (Exception error) { Wd("watchdog error " + error.GetType().Name + ": " + error.Message); }
            }) { IsBackground = true, Name = "etch-tune-watchdog" };
            thread.Start();
            dog.Start();
            var args = processArgs;
            JobProgress.Phase("tune: dispatch PCB:EqualizeNetLengths (" + transport + ")");
            T("dispatch", () => NativeProcessPolicy.Dispatch(client, "PCB:EqualizeNetLengths", ref args, IClientHelper.GetCurrentView(client)));
            dispatchDone.Set();
            var dispatchMs = watch.ElapsedMilliseconds;
            JobProgress.Phase("tune: dispatch returned after " + dispatchMs + " ms");
            dog.Join(2000);
            lock (watchLog) report["watchdog"] = watchLog.ToArray();
            report["hook_reads"] = TuneInputHook.Reads();
            while (thread.IsAlive && watch.ElapsedMilliseconds < 60000) Pump(100);
            Pump(800);
            var added = VisibleTopLevels().Where(h => !modalsBefore.Contains(h)).ToArray();
            report["input"] = new { dispatch_ms = dispatchMs, total_ms = watch.ElapsedMilliseconds, thread_alive = thread.IsAlive, error = inputError is null ? null : inputError.GetType().Name + ": " + inputError.Message, done, events = input.Events.Count, restoration = input.Restoration() };
            lock (apiLog) report["api_log"] = apiLog.ToArray();
            report["new_windows"] = added.Take(5).Select(h => new { cls = Cls(h), text = Text(h) }).ToArray();
            report["fg_after_input"] = Fg();
            var after = Tracks();
            report["tracks_after"] = Rows(after);
            report["errors"] = errors.Take(8).ToArray();
            if (added.Length > 0)
                throw new ApiException(409, "TUNE_CLICK_UNKNOWN_MODAL", "A new window appeared during the tool input; failing closed (not answered).", report);
            var manager = PcbBoardFinishActions.UnionManager(board);
            var index = after.Select(t => ((PCB.IPCB_Primitive)t).GetState_UnionIndex()).Where(i => i > 0).Distinct()
                .FirstOrDefault(i => manager?.GetSmartUnionByIndex(i) is RT_PCB.IPCB_Accordion, -1);
            report["new_union_index"] = index;
            report["real_cursor_after"] = TuneInputHook.RealCursor();
            if (index < 0)
                throw new ApiException(422, "TUNE_TOOL_NO_UNION", "No accordion union on the net after the tool input.", report);
            return (index, report);
        }
        catch (ApiException error)
        {
            report["real_cursor_after"] = TuneInputHook.RealCursor();
            report["hook_reads_final"] = TuneInputHook.Reads();
            try { PcbTopologyActions.Rollback(client, context.Path, backup, error, "TUNE_TOOL_ROLLED_BACK"); }
            catch (ApiException rolled) { throw new ApiException(error.HttpStatus, error.Code, error.Message, new { report, details = error.Details, rollback = rolled.Details }); }
            throw;
        }
        catch (Exception error)
        {
            var wrapped = new ApiException(422, "TUNE_TOOL_FAILED", error.GetType().Name + ": " + error.Message, report);
            try { PcbTopologyActions.Rollback(client, context.Path, backup, wrapped, "TUNE_TOOL_ROLLED_BACK"); }
            catch (ApiException rolled) { throw new ApiException(422, "TUNE_TOOL_FAILED", wrapped.Message, new { report, rollback = rolled.Details }); }
            throw wrapped;
        }
    }

    [DllImport("user32.dll", EntryPoint = "SetCursorPos")] static extern bool TcSetCursorPos(int x, int y);
    [DllImport("user32.dll", EntryPoint = "ClientToScreen")] static extern bool TcClientToScreen(IntPtr handle, ref Pt point);

    /// <summary>The edit refuses unless BOARD.md's last 30 lines hold an unreleased FOREGROUND LOCK of the lane.</summary>
    internal static void RequireBoardLock(string lane)
    {
        if (lane.Length == 0 || lane.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new ApiException(409, "TUNE_CLICK_LOCK_REQUIRED", "click_mode edit needs foreground_lock = the lane holding the BOARD.md FOREGROUND LOCK.");
        var lines = File.Exists(BoardPath) ? File.ReadLines(BoardPath).TakeLast(30).ToArray() : [];
        var last = Array.FindLastIndex(lines, l => l.Contains("FOREGROUND LOCK ") || l.Contains("FOREGROUND RELEASE "));
        if (last < 0 || !lines[last].Contains("| " + lane + " | FOREGROUND LOCK " + lane))
            throw new ApiException(409, "TUNE_CLICK_LOCK_REQUIRED", "No unreleased BOARD.md FOREGROUND LOCK of " + lane + " is the latest lock line.");
    }

    static void FailClosedOnModal(HashSet<IntPtr> before, string step)
    {
        var added = VisibleTopLevels().Where(h => !before.Contains(h)).ToArray();
        if (added.Length > 0)
            throw new ApiException(409, "TUNE_CLICK_UNKNOWN_MODAL", "A new window appeared during the edit; failing closed (not answered).",
                new { step, windows = added.Take(5).Select(h => new { cls = Cls(h), text = Text(h) }).ToArray() });
    }

    static object Fg()
    {
        var fg = GetForegroundWindow(); _ = GetWindowThreadProcessId(fg, out var pid);
        var main = AutomationModule.MainWindowHandle;
        return new { fg_pid = pid, fg_own = pid == Environment.ProcessId, fg_is_main = fg == main, fg_cls = fg == IntPtr.Zero ? "" : Cls(fg), fg_text = fg == IntPtr.Zero ? "" : Text(fg), main_iconic = IsIconic(main), main_zoomed = IsZoomed(main), main_visible = IsWindowVisible(main) };
    }

    static ushort Vk(char c) => c == '.' ? (ushort)0xBE : char.IsAsciiDigit(c) ? c : (ushort)char.ToUpperInvariant(c);

    static object ClipOf(RT_PCB.IPCB_AccordionMakerSettings st)
    {
        try { return st.GetState_ClipToTargetLength(); }
        catch (Exception error) { return error.GetType().Name + ": " + error.Message; }
    }

    static object? SettingsOf(RT_PCB.IPCB_Accordion acc)
    {
        try
        {
            var st = acc.GetState_Settings();
            if (st is null) return null;
            return new { mode = st.GetState_TargetLengthMode().ToString(), target = st.GetState_TargetLength(), original = st.GetState_OriginalNetLength(), use_source = st.GetState_UseTargetSource(), rule = st.GetState_LengthRule() is not null, range_valid = st.GetState_RangeIsValid(), min = st.GetState_MinLength(), max = st.GetState_MaxLength(), net = st.GetState_Net()?.GetState_Name() };
        }
        catch (Exception error) { return error.GetType().Name + ": " + error.Message; }
    }

    static void Pump(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
    }

    // ------------------------------------------------------------ windows (own process only)

    static List<IntPtr> All()
    {
        var all = new List<IntPtr>();
        _ = EnumWindows((root, ignored) =>
        {
            _ = GetWindowThreadProcessId(root, out var pid);
            if (pid != Environment.ProcessId) return true;
            all.Add(root);
            _ = EnumChildWindows(root, (child, unused) => { all.Add(child); return true; }, IntPtr.Zero);
            return true;
        }, IntPtr.Zero);
        return all;
    }

    static HashSet<IntPtr> VisibleTopLevels()
    {
        var set = new HashSet<IntPtr>();
        _ = EnumWindows((root, ignored) =>
        {
            _ = GetWindowThreadProcessId(root, out var pid);
            if (pid == Environment.ProcessId && IsWindowVisible(root)) set.Add(root);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    /// <summary>The visible own window captioned "Properties" with the largest area (the panel host).</summary>
    static IntPtr? FindPanel()
    {
        var found = All().Where(h => IsWindowVisible(h) && Text(h) == PanelCaption)
            .Select(h => (h, a: Area(h))).Where(x => x.a > 0).OrderByDescending(x => x.a).ToArray();
        return found.Length == 0 ? null : found[0].h;
    }

    static List<IntPtr> Descendants(IntPtr panel)
    {
        var list = new List<IntPtr>();
        _ = EnumChildWindows(panel, (child, unused) => { if (IsWindowVisible(child)) list.Add(child); return true; }, IntPtr.Zero);
        return list;
    }

    sealed class UiaHit { public System.Windows.Controls.TextBox? Box; public System.Windows.Controls.TextBox? Sibling; public int[]? Label; public int[]? Edit; public string? EditName; public string? EditType; public string? Error; public int Count; public string[] Names = []; }

    /// <summary>WPF lookup of a label and the edit right of it on the same row: the panel body is an in-process HwndSource, walked on this (UI) thread.</summary>
    static UiaHit UiaFind(IntPtr panel, string label)
    {
        var hit = new UiaHit();
        try
        {
            var els = new List<(string name, string type, int[] rect, System.Windows.DependencyObject el)>();
            foreach (var h in Descendants(panel).Where(h => Cls(h).StartsWith("HwndWrapper", StringComparison.Ordinal)))
            {
                var root = System.Windows.Interop.HwndSource.FromHwnd(h)?.RootVisual;
                if (root is null) continue;
                var stack = new Stack<System.Windows.DependencyObject>(); stack.Push(root);
                while (stack.Count > 0 && hit.Count < 50000)
                {
                    var d = stack.Pop(); hit.Count++;
                    var n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                    for (var i = n - 1; i >= 0; i--) stack.Push(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
                    if (d is not System.Windows.FrameworkElement fe || !fe.IsVisible || fe.ActualWidth <= 0) continue;
                    string? text = d switch
                    {
                        System.Windows.Controls.TextBlock tb => tb.Text,
                        System.Windows.Controls.TextBox tx => tx.Text,
                        System.Windows.Controls.Label lb => lb.Content as string,
                        _ => null,
                    };
                    if (text is null && d is not System.Windows.Controls.TextBox) continue;
                    var o = fe.PointToScreen(new System.Windows.Point(0, 0));
                    var c = fe.PointToScreen(new System.Windows.Point(fe.ActualWidth, fe.ActualHeight));
                    els.Add(((text ?? "").Trim(), d is System.Windows.Controls.TextBox ? "TextBox" : d.GetType().Name, new[] { (int)o.X, (int)o.Y, (int)(c.X - o.X), (int)(c.Y - o.Y) }, d));
                }
            }
            hit.Names = els.Where(x => x.name.Length > 0).Select(x => (x.type == "TextBox" ? "=" : "") + (x.name.Length > 24 ? x.name[..24] : x.name)).Take(120).ToArray();
            var lab = els.FirstOrDefault(x => x.type != "TextBox" && x.name == label);
            if (lab.name is null) return hit;
            hit.Label = lab.rect;
            var row = lab.rect[1] + lab.rect[3] / 2;
            var ed = els.Where(x => x.type == "TextBox" && x.rect[0] >= lab.rect[0] + lab.rect[2] - 4 && x.rect[1] <= row && x.rect[1] + x.rect[3] >= row).OrderBy(x => x.rect[0]).ToArray();
            if (ed.Length > 0) { hit.Edit = ed[0].rect; hit.EditName = ed[0].name; hit.EditType = ed[0].type; hit.Box = ed[0].el as System.Windows.Controls.TextBox; }
            // A focus target for the commit-by-focus-move: the next TextBox below the field (same panel).
            if (hit.Box is not null)
                hit.Sibling = els.Where(x => x.type == "TextBox" && x.el != hit.Box && x.rect[1] > hit.Edit![1] + 4).OrderBy(x => x.rect[1]).ThenBy(x => x.rect[0]).Select(x => x.el as System.Windows.Controls.TextBox).FirstOrDefault();
        }
        catch (Exception error) { hit.Error = error.GetType().Name + ": " + error.Message; }
        return hit;
    }

    static object? FindField(IntPtr panel, string label)
    {
        var hit = Descendants(panel).FirstOrDefault(h => Text(h).Trim() == label);
        return hit == IntPtr.Zero ? null : Describe(hit);
    }

    /// <summary>The nearest visible editable child right of the label, on the same row, inside the panel.</summary>
    static IntPtr? FindEditBeside(IntPtr panel, string label)
    {
        var kids = Descendants(panel);
        var lab = kids.FirstOrDefault(h => Text(h).Trim() == label);
        if (lab == IntPtr.Zero) return null;
        _ = GetWindowRect(lab, out var lr);
        var row = (lr.Top + lr.Bottom) / 2;
        var best = kids.Where(h => h != lab && Cls(h).Contains("Edit", StringComparison.OrdinalIgnoreCase))
            .Select(h => { _ = GetWindowRect(h, out var r); return (h, r); })
            .Where(x => x.r.Left >= lr.Right - 4 && x.r.Top <= row && x.r.Bottom >= row)
            .OrderBy(x => x.r.Left).ToArray();
        return best.Length == 0 ? null : best[0].h;
    }

    static bool IsInside(IntPtr child, IntPtr panel)
    {
        for (var h = child; h != IntPtr.Zero; h = GetParent(h))
            if (h == panel) return true;
        return false;
    }

    static object[] Near(IntPtr panel, int max) => Descendants(panel).Take(max).Select(Describe).ToArray();

    static object Describe(IntPtr h)
    {
        _ = GetWindowRect(h, out var r);
        string? net = null;
        try { net = System.Windows.Forms.Control.FromHandle(h)?.GetType().FullName; } catch (Exception) { }
        var t = Text(h);
        return new { cls = Cls(h), text = t.Length > 40 ? t[..40] : t, rect = new[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top }, net };
    }

    static long Area(IntPtr h) { _ = GetWindowRect(h, out var r); return (long)(r.Right - r.Left) * (r.Bottom - r.Top); }
    static string Cls(IntPtr h) { var b = new StringBuilder(256); _ = GetClassName(h, b, b.Capacity); return b.ToString(); }
    static string Text(IntPtr h) { var b = new StringBuilder(256); _ = GetWindowText(h, b, b.Capacity); return b.ToString(); }

    [StructLayout(LayoutKind.Sequential)] struct Pt { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] struct Rc { public int Left; public int Top; public int Right; public int Bottom; }
    delegate bool EnumProc(IntPtr handle, IntPtr value);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr value);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr value);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr handle);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr handle, out Rc rect);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr handle, ref Pt point);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr handle, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr handle, StringBuilder text, int max);
}
