"""design.annotation_swap: every swap execution route runs through Altium's object API or a
process call on an API-made selection. No route synthesizes keyboard or mouse input."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/AnnotationSwapActions.cs").read_text()


def test_no_synthesized_input_or_window_messages():
    for forbidden in ("SendInput", "PostMessage", "SetForegroundWindow", "SetFocus(", "keybd_event",
                      "mouse_event", "WM_LBUTTON", "AutomationElement", "EnumWindows"):
        assert forbidden not in SOURCE, forbidden


def test_accepted_routes_are_api_or_process_call_only():
    accepted = re.search(r'if \(executionRoute is not \(([^)]*)\)\)', SOURCE).group(1)
    assert set(re.findall(r'"([a-z-]+)"', accepted)) == {
        "native-normalize", "typed-pad-net", "native-pin-pairs", "selection-command"}
    for removed in ("computed-coordinate", "full-interactive"):
        assert f'"{removed}"' not in SOURCE


def test_typed_pad_net_route_is_pin_mode_unrouted_and_skips_pin_pair_registration():
    # pin and pair-to-pair run on the typed writer; part swaps (across parts) stay on native-normalize.
    assert 'executionRoute == "typed-pad-net" && mode is not ("pin" or "pair")' in SOURCE
    assert '"TYPED_PAD_NET_MODE_UNSUPPORTED"' in SOURCE
    body = SOURCE[SOURCE.index("private static JsonObject ExecuteTypedPadNets("):]
    body = body[:body.index("private static PinSwapCommandScope BeginPinSwapCommandScope(")]
    assert "RoutedNetNames(board)" in body and '"TYPED_PAD_NET_CONNECTED_COPPER_UNSUPPORTED"' in body
    assert body.index("RoutedNetNames(board)") < body.index("server.PreProcess()")
    assert ".SetState_Net(target.RightNet)" in body and ".SetState_Net(target.LeftNet)" in body
    assert '"TYPED_PAD_NET_SWAP_NO_MUTATION"' in body
    assert 'var registerPinPairs = SwapExecutionRoute(operations).Route != "typed-pad-net";' in SOURCE
    # PCB-origin: the transaction runs the reverse design update to the schematic.
    assert 'var pcbOriginRoute = executionRoute.Route is "typed-pad-net"' in SOURCE


def test_pin_swap_option_reads_the_global_option_through_command_state_not_the_preferences_dialog():
    optimizer = (ROOT / "native/managed-plugin/src/Etch.Plugin/SwapOptimizerActions.cs").read_text()
    for forbidden in ("Client:SetupPreferences", "AutomationElement", "SelectionItemPattern", "InvokePattern",
                      "ValuePattern", "PostMessage", "SendMessageTimeout", "DllImport"):
        assert forbidden not in optimizer, forbidden
    assert "AnnotationSwapActions.PinSwapOptionReadout(client, pcbPath)" in optimizer
    readout = SOURCE[SOURCE.index("internal static JsonObject PinSwapOptionReadout("):]
    readout = readout[:readout.index("private static PcbPinSwapState PcbPinSwapCommandState(")]
    assert "PcbPinSwapCommandState(client)" in readout and "ForegroundLease.ShowDocument(client, document)" in readout


def test_part_swap_pins_span_every_gate_of_one_component():
    # Each gate of a multipart component has its own source unique id; plan, PCB pad map and the
    # native writer gather the pins of all gates by physical designator, not by one unique id.
    assert "var target = ComponentParts(parts, uid);" in SOURCE
    assert "ComponentParts(context.Mirror[\"parts\"]!.AsArray().OfType<JsonObject>().ToArray(), uid)" in SOURCE
    assert "var allPins = ComponentNativeParts(parts, uid)" in SOURCE
    helper = SOURCE[SOURCE.index("internal static JsonObject[] ComponentParts("):]
    helper = helper[:helper.index("private static string MemberKey(")]
    assert '"max_part_count"' in helper and '"designator"' in helper and "DM_MaxPartCount() > 1" in helper
    # Gates are named U11A / U11B (U1AA = part 27): the join key strips the suffix of the part id,
    # in the JSON mirror, the native writer and the PCB uid resolution alike.
    assert "ComponentDesignator(p).Equals(designator" in helper
    assert "NativeComponentDesignator(part), designator" in helper
    resolve = SOURCE[SOURCE.index("private static string ResolvePcbUid("):]
    resolve = resolve[:resolve.index("private static void RequireCompleteLinks(")]
    assert "ComponentDesignator(value).Equals(designator" in resolve
    assert "ComponentDesignator(string full, int partId, int maxPartCount) => AnnotationLinkCore.ComponentDesignator(" in SOURCE
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/AnnotationLinkCore.cs").read_text()
    key = core[core.index("public static string ComponentDesignator(string full"):]
    key = key[:key.index("public static bool LinkedThroughSibling(")]
    assert "(n - 1) % 26" in key and "(n - 1) / 26" in key and 'full.EndsWith(suffix' in key
    # LinkState's multipart sibling check compares the PCB designator with the component designator (PINSWAP18).
    assert "AnnotationLinkCore.LinkedThroughSibling(uid, partRows, pcb)" in SOURCE
    # Hierarchical boards (PINSWAP18 apply rolled back: KeyNotFound 'MQJMXSTQ\\TAXQKIUA'): PCB component and pad owner
    # source ids are looked up in the schematic key space (PcbKey), never as the raw sheet-symbol path.
    assert "schematicUidByPcb[PcbKey(context.Mirror, component.GetState_SourceUniqueId())]" in SOURCE
    assert 'pcbUids.Contains(PcbKey(context.Mirror, value["owner_source_unique_id"]' in SOURCE
    assert "schematicUidByPcb[StableUid(" not in SOURCE and "pcbUids.Contains(StableUid(" not in SOURCE


def test_pin_swap_option_receipt_is_compact_not_a_board_pin_pair_dump():
    # A whole-board IPCB_PinPairsManager dump made one option.set receipt 10.8 MB (OUTCAP 32 KB):
    # the receipt keeps counts, a hash of the full manager state and only the touched pairs.
    optimizer = (ROOT / "native/managed-plugin/src/Etch.Plugin/SwapOptimizerActions.cs").read_text()
    assert '{ "pin_pairs_manager", PinPairsManagerState(board, targets, pcbPath) }' in optimizer
    state = optimizer[optimizer.index("private static JsonObject PinPairsManagerState("):]
    state = state[:state.index("private static JsonArray NativeServerCommands(")]
    for key in ('"pin_pair_count"', '"pin_pairs_sha256"', '"touched_pin_pair_count"', '"touched_pin_pairs"'):
        assert key in state, key
    assert '{ "pin_pairs", pairs }' not in state
    assert "IncrementalHash.CreateHash(HashAlgorithmName.SHA256)" in state
    # Live PINSWAP16 (U11, 14 touched of 1282 pairs): the touched rows with every track/via primitive were 66 KB;
    # a touched row keeps the target component's pads plus a hash of its primitive list.
    touched = state[state.index("touched.Add("):state.index("touched.Add(") + 400]
    assert '"primitives_sha256"' in touched and '"pads"' in touched and '"primitives", primitives' not in touched
