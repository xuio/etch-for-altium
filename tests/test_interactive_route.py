"""Source assertions for the router census, pcb.routing.process.apply (router commands as process calls on a native
selection) and pcb.routing.interactive.plan/apply (the interactive router fed through the hands-off input session)."""
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "PcbInteractiveRouteActions.cs").read_text()
INPUT = (PLUGIN / "CanvasInput.cs").read_text()
POLICY = (PLUGIN / "NativeProcessPolicy.cs").read_text()


def _body(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end, SOURCE.index(start))]


APPLY = _body("internal static object ProcessApply(", "internal static string ItemId(")


def test_input_events_only_through_the_hands_off_session():
    # The actions file has no input interop of its own: every pick goes through CanvasInput.
    for banned in ("DllImport", "user32", "SetCursorPos", "mouse_event", "keybd_event"):
        assert banned not in SOURCE
    assert "ProcessApply" in SOURCE and "new CanvasInput(" not in _body("internal static object ProcessApply(", "internal static string ItemId(")


def test_only_selection_scoped_router_commands_never_whole_board():
    operations = _body("internal static readonly Dictionary<string, (string Process, string Parameters)> Operations", "};")
    assert '("PCB:Fanout", "Action=Selected")' in operations
    assert '("ActiveRouteOptions:ActiveRouteCmd", "Action=SelectedPrims|UpdateCaption=False")' in operations
    assert '("PCB:Gloss", "Track=True")' in operations and '("PCB:Retrace", "Track=True")' in operations
    for banned in ("Action=All", "PCB:Autoroute\"", "Situs", "PowerPlaneNets", "SignalNets", "PickNets"):
        assert banned not in SOURCE
    assert "spec.GetArrayLength() is < 1 or > 8" in APPLY


def test_candidate_root_hash_and_governed_dispatch():
    assert "ServerConfig.Load().IsGovernedCandidatePath(normalized)" in APPLY
    assert APPLY.index("IsGovernedCandidatePath") < APPLY.index("Backup(")
    assert 'PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"))' in APPLY
    assert "NativeProcessPolicy.DispatchGovernedCandidate(client, command.Process" in APPLY


def test_new_copper_is_adopted_checked_and_rolled_back_on_failure():
    for code in ("ROUTER_CREATED_NO_COPPER", "ROUTER_CHANGED_OTHER_COPPER", "ROUTE_OWNERSHIP_COLLISION",
                 "ROUTING_READBACK_MISMATCH", "ROUTER_DRC_DELTA", "ROUTER_ROUTE_ID_EXISTS"):
        assert code in APPLY
    assert "PcbTopologyActions.OwnershipIndex(prefix, itemId)" in APPLY
    assert "PcbTopologyActions.SaveReopen(client, context)" in APPLY
    rollback = APPLY[APPLY.rindex("catch (Exception error)"):]
    assert rollback.index("SetModified(false)") < rollback.index('Rollback(client, context.Path, backup, error, "PCB_ROUTING_PROCESS_ROLLED_BACK")')
    # gloss/retrace report whether the rewritten copper kept etch ownership
    assert "owned_items_still_present" in APPLY


def test_inspect_is_read_only():
    inspect = _body("internal static object Inspect(", "private static Dictionary<string, string> Filter(")
    assert "SetState_" not in inspect and "Import_FromParameters" not in inspect
    plan = _body("internal static object Plan(", "internal static object Apply(")
    assert "SetState_" not in plan and "new CanvasInput(" not in plan and "Dispatch" not in plan


INTERACTIVE = _body("internal static object Apply(", "private static JsonObject SetPrefs(")
DRIVE = _body("private static JsonObject Drive(", "// ---------------------------------------------------------------- native router process calls")


def test_interactive_apply_is_candidate_hash_bound_and_rolls_back():
    assert INTERACTIVE.index("IsGovernedCandidatePath") < INTERACTIVE.index("Backup(")
    assert 'PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"))' in INTERACTIVE
    for code in ("ROUTER_CREATED_NO_COPPER", "ROUTER_CHANGED_OTHER_COPPER", "ROUTING_READBACK_MISMATCH", "ROUTER_DRC_DELTA",
                 "ROUTER_PREFERENCE_RESTORE_FAILED", "ROUTER_ROUTE_ID_EXISTS"):
        assert code in INTERACTIVE
    # preferences are restored on every path (finally), then checked
    assert "finally { restored = RestorePrefs(server, original); prefsRestored = restored; }" in INTERACTIVE
    rollback = INTERACTIVE[INTERACTIVE.rindex("catch (Exception error)"):]
    assert rollback.index("SetModified(false)") < rollback.index('"PCB_INTERACTIVE_ROUTE_ROLLED_BACK"')


def test_interactive_router_only_inside_a_hands_off_session_and_never_autorouting():
    assert DRIVE.index("using (var input = new CanvasInput(") < DRIVE.index("NativeProcessPolicy.DispatchGovernedCandidate(")
    # abort -> the drive throws (and Apply rolls back); termination never uses SendInput after an abort
    assert '"HANDS_OFF_INPUT_ABORTED"' in DRIVE
    assert "input.Aborted || input.Transport == CanvasTransport.WindowMessages || !input.MainOwnsForeground()" in DRIVE
    request = _body("private static Request ReadRequest(", "internal static object Plan(")
    assert "autoroute modes" in request and "LegacyModes.ContainsKey(mode) && !SessionModes.Contains(mode)" in request
    assert "nets.Count > 16" in request and "ROUTER_MULTI_SELECTION_REQUIRED" in request
    # session-only modes are verified, never blind: unreadable -> abort
    assert 'input.Abort("conflict-mode-unreadable")' in DRIVE and 'input.Abort("conflict-mode-not-reached")' in DRIVE
    routers = POLICY[POLICY.index("GovernedInputRouterProcesses = new("):POLICY.index("private static readonly HashSet<string> ExcludedActions")]
    assert '"PCB:AdvancedRoute", "PCB:AdvancedDiffPairRoute", "PCB:AdvancedMultiRoute"' in routers
    assert "Autoroute" not in routers and "Situs" not in routers
    assert "if (!CanvasInput.SessionActive)" in POLICY and '"GOVERNED_INPUT_SESSION_REQUIRED"' in POLICY


def test_hands_off_notice_and_real_input_guard():
    assert "etch is controlling the Altium editor. Do not use the mouse or keyboard until this notice closes." in INPUT
    assert "0x08000000 | 0x00000008 | 0x00000080" in INPUT and "ShowWithoutActivation => true" in INPUT   # no-activate, topmost, tool window
    assert 'Abort("stop-button")' in INPUT
    # low-level hooks: events without the injected flag are real user input -> abort
    assert "SetWindowsHookEx(14, _mouseProc" in INPUT and "SetWindowsHookEx(13, _keyboardProc" in INPUT
    assert "(data.Flags & 0x3) == 0" in INPUT and 'Abort("real-mouse-input")' in INPUT
    assert "(data.Flags & 0x12) == 0" in INPUT and 'Abort("real-keyboard-input")' in INPUT
    # one desktop, one cursor: SystemInput holds the cross-instance foreground lease; cursor and foreground restored
    assert "if (transport == CanvasTransport.SystemInput)\n            ForegroundLease.Acquire();" in INPUT
    assert "_ = SetCursorPos(_cursorBefore.X, _cursorBefore.Y);" in INPUT and "SetForegroundWindow(_foregroundBefore)" in INPUT
    # window messages go to the process-owned canvas child, never a screen point of another process
    assert "ChildWindowFromPointEx(handle, point" in INPUT and "WindowFromPoint(" not in INPUT


def test_drc_delta_ignores_altium_violation_numbering():
    key = _body("internal static string ViolationKey(", "private static (List<JsonNode> Added")
    assert '["rule"]?["name"]' in key and '"short_descriptor"' in key and '["name"]?.ToString() ?? "") + "|"' not in key.replace('["rule"]?["name"]?.ToString() ?? "") + "|"', "")
