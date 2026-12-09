"""Source assertions for the router census and pcb.routing.process.apply (Altium router commands as process
calls on a native selection; no keyboard or mouse input)."""
from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "PcbInteractiveRouteActions.cs").read_text()
POLICY = (PLUGIN / "NativeProcessPolicy.cs").read_text()


def _body(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end, SOURCE.index(start))]


APPLY = _body("internal static object ProcessApply(", "internal static string ItemId(")


def test_no_input_events_anywhere():
    for banned in ("SendInput", "SendKey", "SendChord", "SendNativePadClick", "PostMessage", "SetCursorPos", "mouse_event"):
        assert banned not in SOURCE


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
    assert "pcb.routing.interactive.apply" not in SOURCE


def test_interactive_router_is_not_reachable():
    # Routing goes through direct track placement; the interactive router is never a governed process.
    routers = POLICY[POLICY.index("GovernedRouterProcesses = new("):POLICY.index("private static readonly HashSet<string> ExcludedActions")]
    assert "AdvancedRoute" not in routers and "Autoroute" not in routers
    assert '"PCB:AdvancedRoute", "PCB:AdvancedDiffPairRoute", "PCB:AdvancedMultiRoute"' in POLICY[POLICY.index("InteractiveProcesses = new("):]


def test_drc_delta_ignores_altium_violation_numbering():
    key = _body("internal static string ViolationKey(", "internal static (List<JsonNode> Added")
    assert '["rule"]?["name"]' in key and '"short_descriptor"' in key and '["name"]?.ToString() ?? "") + "|"' not in key.replace('["rule"]?["name"]?.ToString() ?? "") + "|"', "")
