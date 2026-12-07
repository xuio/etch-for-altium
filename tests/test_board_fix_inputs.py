"""Input refusals and plan fields found by the test-board runs (source assertions on the host actions)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _body(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end, source.index(start))]


def test_zero_length_route_tracks_are_refused_before_the_backup():
    source = (POC / "PcbTopologyActions.cs").read_text()
    apply = _body(source, "internal static object RoutingApply(", "var backup = Backup(context.Path);")
    assert "RejectZeroLengthTracks(specs);" in apply
    check = _body(source, "internal static void RejectZeroLengthTracks(", "private static bool TryPoint(")
    # Same native coordinate after Altium's own unit conversion, not a raw nanometre compare.
    assert "NativeUnits.NanometersToCoord(start[0]) == NativeUnits.NanometersToCoord(end[0])" in check
    assert '"ZERO_LENGTH_TRACK"' in check and "route_ids" in check


def test_panel_plan_names_the_expected_hash_for_a_new_document():
    source = (POC / "PanelActions.cs").read_text()
    plan = _body(source, "internal static object Plan(", "internal static object Apply(")
    assert 'expected_sha256 = exists ? PcbTopologyActions.Hash(path) : "absent"' in plan
    assert "creates_document = !exists" in plan
    apply = _body(source, "internal static object Apply(", "var ring = layout.Outline.Ring();")
    assert 'pass expected_sha256 \\"absent\\"' in apply


def test_draftsman_drawing_plan_reply_carries_plan_hash_and_keeps_the_saved_file():
    source = (POC / "DraftsmanDrawingActions.cs").read_text()
    plan = _body(source, "internal static object Plan(", "internal static object Apply(")
    assert 'reply["plan_hash"] = plan["content_hash"]?.DeepClone();' in plan
    assert plan.index("DesignMerkle.WriteBomFree(target, plan, true);") < plan.index('reply["plan_hash"]')


def test_layer_role_mismatch_names_the_expected_role_and_plane_net_requirement():
    source = (POC / "DesignPcbStateActions.cs").read_text()
    check = _body(source, "private static void ValidateDesiredLayers(", "private static PCB.IPCB_LayerObject_V7[] NativeLayers(")
    assert "expected_role = expectedRole" in check
    assert "needs role '{expectedRole}'" in check and "plane_net_address" in check
    lossy = _body(source, "private static void RequireObservedLossComplete(", "private static void ValidateRooms(")
    assert "PLANE_NET_UNRESOLVED" in lossy and "plane_net_address" in lossy


def test_differential_pair_connectivity_op_points_to_the_diff_pairs_actions():
    source = (POC / "ConnectivityActions.cs").read_text()
    validate = _body(source, "private static void ValidateOperations(", "private static void ValidateTargets(")
    assert "pcb.diff_pairs.plan / pcb.diff_pairs.apply" in validate
