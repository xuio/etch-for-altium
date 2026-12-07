"""Source assertions for pcb.routing.interactive.* (Altium's own interactive router driven by exact clicks)."""
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "PcbInteractiveRouteActions.cs").read_text()


def _body(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end, SOURCE.index(start))]


def test_apply_runs_only_on_governed_candidate_roots_and_is_hash_bound():
    apply = _body("internal static object Apply(", "internal static string ItemId(")
    assert "ServerConfig.Load().IsGovernedCandidatePath(normalized)" in apply
    assert apply.index("IsGovernedCandidatePath") < apply.index("Backup(")
    assert 'PcbTopologyActions.GuardHash(context.Path, PcbTopologyActions.Required(parameters, "expected_sha256"))' in apply
    assert "NativeProcessPolicy.DispatchGovernedCandidate(" in SOURCE


def test_only_the_interactive_router_processes_are_used_never_board_autorouting():
    processes = _body("internal static readonly Dictionary<string, string> Processes", "};")
    assert '"PCB:AdvancedRoute"' in processes and '"PCB:AdvancedDiffPairRoute"' in processes and '"PCB:AdvancedMultiRoute"' in processes
    for banned in ("PCB:Autoroute", "AutorouteEx", "Situs", "PCB:Fanout"):
        assert banned not in SOURCE


def test_preferences_are_restored_on_every_path_and_read_back():
    apply = _body("internal static object Apply(", "internal static string ItemId(")
    assert "finally { prefsRestored = RestorePrefs(server, original); }" in apply
    restore = _body("private static object RestorePrefs(", "private static List<string> Differences(")
    assert "ROUTER_PREFERENCE_RESTORE_FAILED" in restore
    set_prefs = _body("private static JsonObject SetPrefs(", "private static object RestorePrefs(")
    # The mode is written only into a public option export that carries it; never by keyboard cycling.
    assert "ROUTER_CONFLICT_MODE_STORE_UNAVAILABLE" in set_prefs and "ROUTER_PREFERENCE_READBACK_MISMATCH" in set_prefs
    assert "SendKey" not in set_prefs and "SendChord" not in SOURCE


def test_input_stops_when_any_other_window_owns_the_foreground():
    drive = _body("private static JsonObject Drive(", "\n}\n") if "\n}\n" in SOURCE[SOURCE.index("private static JsonObject Drive("):] else SOURCE[SOURCE.index("private static JsonObject Drive("):]
    assert drive.count("AnnotationSwapActions.MainWindowOwnsForeground(main)") >= 4
    # Escape is sent only while the Altium main window owns the foreground (never into a dialog).
    escape = drive[drive.index("End the command"):drive.index("finished.Set();")]
    assert escape.index("MainWindowOwnsForeground") < escape.index("SendKey(0x1b")
    assert "ROUTER_FOREGROUND_LOST" in drive and "ROUTER_GESTURE_TIMEOUT" in drive


def test_new_copper_is_adopted_checked_and_rolled_back_on_failure():
    apply = _body("internal static object Apply(", "internal static string ItemId(")
    for code in ("ROUTER_CREATED_NO_COPPER", "ROUTER_CHANGED_OTHER_COPPER", "ROUTE_OWNERSHIP_COLLISION",
                 "ROUTING_READBACK_MISMATCH", "ROUTER_DRC_DELTA", "ROUTER_ROUTE_ID_EXISTS"):
        assert code in apply
    assert "PcbTopologyActions.OwnershipIndex(prefix, itemId)" in apply
    assert "PcbTopologyActions.SaveReopen(client, context)" in apply
    assert 'PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_INTERACTIVE_ROUTE_ROLLED_BACK")' in apply
    # The unsaved router edit is discarded without a save prompt before the backup is restored.
    rollback = apply[apply.index("catch (Exception error)"):]
    assert rollback.index("SetModified(false)") < rollback.index("Rollback(")


def test_multi_route_needs_caller_selected_pads():
    request = _body("private static Request ReadRequest(", "private static Dictionary<string, PCB.IPCB_Pad> PadIndex(")
    assert "ROUTER_MULTI_SELECTION_REQUIRED" in request and "ROUTER_START_PAD_REQUIRED" in request
    assert "spec.GetArrayLength() > 64" in request
