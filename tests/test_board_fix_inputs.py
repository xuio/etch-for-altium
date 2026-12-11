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


def test_ball_matrix_depopulation_needs_the_selective_matrix_type():
    source = (POC / "IpcFootprintActions.cs").read_text()
    read = source[source.index("private static IpcItem[] ReadInputFile("):source.index("internal static void CheckBallMatrix(")]
    assert read.index("CheckBallMatrix(contract.Token, fields, path, lines[lineIndex].line);") < read.index("items.Add(new IpcItem(")
    check = source[source.index("internal static void CheckBallMatrix("):]
    check = check[:check.index("\n    }\n") ]
    assert '"IPC_DEPOPULATE_NEEDS_SD_MATRIX"' in check and 'matrix != "SD"' in check
    assert '"IPC_FULL_MATRIX_PIN_COUNT_MISMATCH"' in check


def test_depopulate_canary_is_a_selective_matrix_one_ball_short():
    import csv
    rows = list(csv.reader((ROOT / "fixtures/ipc/depopulate-canary/BGA-depopulate-A1.csv").read_text().splitlines()))
    assert rows[0][0] == "BGA"
    header, row = rows[1], dict(zip(rows[1], rows[2]))
    assert header == rows[1] and len(rows[2]) == len(header)
    assert row["MatrixType"] == "SD" and row["DepopulateBalls"] == "A1"
    assert int(row["Nmax"]) == int(row["Rows"]) * int(row["Columns"]) == int(row["PinCount"]) + 1


def test_direct_split_planes_are_refused_and_region_nets_are_read_back():
    source = (POC / "PcbTopologyActions.cs").read_text()
    apply = _body(source, "internal static object PlanesApply(", "var desired = new HashSet<int>();")
    assert '"SPLIT_PLANE_NEEDS_SPLIT_LINES"' in apply and "if (requestedSplit.Length > 0)" in apply
    # End at the saving path's authority marker (the no-op reply carries an earlier "...split plane models" marker).
    body = _body(source, "internal static object PlanesApply(",
                 "authority = \"AD26 native internal/split plane models with exact idempotent save/reopen postconditions")
    assert body.count("SplitRegionAt(") == 2          # set before the save, compared after the reopen
    assert 'kind = "split-region-net"' in body and "region.SetState_Net(nativeNet);" in body
    find = _body(source, "private static PCB.IPCB_SplitPlane SplitRegionAt(", "private static bool Contains(")
    assert ".OrderBy(value => Math.Abs(Area(value.Ring)))" in find and '"SPLIT_REGION_NOT_FOUND"' in find
