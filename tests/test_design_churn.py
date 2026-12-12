"""PcbDoc board-state apply retention check (DesignChurnCore via ProviderDataCli design-churn): a moved component's own
footprint copper is an expected change, any other change outside the operation set is churn with a bounded,
property-level detail."""
from __future__ import annotations

import copy
import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin/src"
COMPONENT = "pcb/component/c-nt1"
ROUTE = "pcb/route/n-gnd"


def component(at: list[int]) -> dict:
    return {"schema": "org.etch.pcb-resource", "address": COMPONENT, "resource_type": "component", "ownership": "managed",
            "spec": {"designator": "NT1", "at_nm": at, "rotation_udeg": 0,
                     "source_link": {"correlation_key": "source-uid:NT1"}}}


def segment(sid: str, start: list[int], end: list[int], owner: str | None = None) -> dict:
    row = {"id": sid, "kind": "track", "layer": "Top Layer", "net_address": "pcb/net/n-gnd",
           "start_nm": start, "end_nm": end, "width_nm": 250000}
    if owner:
        row["altium"] = {"component_key": owner}
    return row


def route(*segments: dict) -> dict:
    return {"schema": "org.etch.pcb-route-geometry", "address": ROUTE, "connection_address": "pcb/connection/n-gnd",
            "ownership": "observe", "segments": list(segments)}


def board(dx: int = 0, joint_owner: str | None = "source-uid:NT1", board_track_end: int = 9_000_000) -> dict:
    return {COMPONENT: component([5_000_000 + dx, 7_000_000]),
            ROUTE: route(segment("s-joint-" + str(dx), [5_000_000 + dx, 6_500_000], [5_000_000 + dx, 7_500_000], joint_owner),
                         segment("s-board", [1_000_000, 1_000_000], [board_track_end, 1_000_000])),
            "pcb/net/n-gnd": {"schema": "org.etch.pcb-resource", "address": "pcb/net/n-gnd", "resource_type": "net",
                              "spec": {"net_name": "GND"}}}


def churn(tmp_path: Path, before: dict, after: dict, operations=(COMPONENT,)) -> dict:
    cli = ensure_cli()
    path = tmp_path / "churn.json"
    path.write_text(json.dumps({"before": before, "after": after, "operations": list(operations)}), encoding="utf-8")
    result = subprocess.run(["dotnet", str(cli), "design-churn", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def test_moving_a_component_expects_its_own_footprint_copper(tmp_path):
    out = churn(tmp_path, board(), board(dx=10_000_000))
    assert out["component_keys"] == ["source-uid:NT1"]
    assert out["expected"] == [ROUTE]
    assert out["unrelated"] == []


def test_untagged_copper_on_the_same_net_is_still_churn(tmp_path):
    out = churn(tmp_path, board(joint_owner=None), board(dx=10_000_000, joint_owner=None))
    assert out["unrelated"] == [ROUTE]


def test_board_routing_change_next_to_a_moved_footprint_is_churn_with_pointer_detail(tmp_path):
    out = churn(tmp_path, board(), board(dx=10_000_000, board_track_end=12_000_000))
    assert out["expected"] == [] and out["unrelated"] == [ROUTE]
    row = out["detail"]["changes"][0]
    assert row["address"] == ROUTE and row["resource_type"] == "route" and row["change"] == "modified"
    pointers = {item["pointer"]: item for item in row["pointers"]}
    assert pointers["/segments/id=s-board/end_nm/0"]["before"] == 9_000_000
    assert pointers["/segments/id=s-board/end_nm/0"]["after"] == 12_000_000
    assert row["before_hash"] != row["after_hash"]


def test_footprint_copper_of_a_component_outside_the_operation_set_is_churn(tmp_path):
    out = churn(tmp_path, board(), board(dx=10_000_000), operations=())
    assert set(out["unrelated"]) == {COMPONENT, ROUTE}


def test_added_and_removed_resources_are_named(tmp_path):
    before, after = board(), board()
    after["pcb/class/c-new"] = {"schema": "org.etch.pcb-resource", "address": "pcb/class/c-new", "resource_type": "class",
                                "spec": {"name": "NEW"}}
    del after["pcb/net/n-gnd"]
    rows = {row["address"]: row for row in churn(tmp_path, before, after)["detail"]["changes"]}
    assert rows["pcb/class/c-new"]["change"] == "added" and rows["pcb/class/c-new"]["before_hash"] is None
    assert rows["pcb/net/n-gnd"]["change"] == "removed" and rows["pcb/net/n-gnd"]["resource_type"] == "net"


def test_detail_is_bounded(tmp_path):
    before, after = {}, {}
    for index in range(40):
        address = f"pcb/rule/r-{index:02d}"
        spec = {f"field_{field:02d}": "x" * 400 for field in range(30)}
        before[address] = {"address": address, "resource_type": "rule", "spec": spec}
        changed = copy.deepcopy(before[address])
        changed["spec"] = {key: "y" * 400 for key in spec}
        after[address] = changed
    detail = churn(tmp_path, before, after, operations=())["detail"]
    assert detail["changes_total"] == 40 and detail["changes_truncated"] is True
    assert len(detail["changes"]) == 16 and len(detail["more_addresses"]) == 24
    row = detail["changes"][0]
    assert row["pointers_total"] == 30 and len(row["pointers"]) == 8 and row["pointers_truncated"] is True
    assert all(len(json.dumps(item["before"])) < 160 for item in row["pointers"])
    assert len(json.dumps(detail)) < 48_000


def test_plugin_wires_the_core_and_tags_footprint_segments():
    apply = (NATIVE / "Etch.Plugin/DesignPcbStateActions.cs").read_text(encoding="utf-8")
    assert "DesignChurnCore.Classify(observedIndex, afterIndex, affectedAddresses, componentKeys, movedPads, RetentionHash, failedChecks)" in apply
    assert "DesignChurnCore.Describe(unrelated, observedIndex, afterIndex, RetentionHash, failedChecks)" in apply
    assert '["component_footprint_changes"]' in apply
    mirror = (NATIVE / "Etch.Plugin/PcbMirrorActions.cs").read_text(encoding="utf-8")
    assert 'common["altium"] = new JsonObject { ["component_key"] = ComponentKey(owner) }' in mirror


def test_apply_analyses_moved_components_nets_before_the_save():
    # A component moved through its X/Y state saved stale connection lines; the next open's connectivity refresh
    # rebuilt them and set the modified flag, failing every read-only inspection of the saved board.
    apply = (NATIVE / "Etch.Plugin/DesignPcbStateActions.cs").read_text(encoding="utf-8")
    moved = apply.index("movedComponentKeys = ApplyComponents(")
    post = apply.index("finally { server.PostProcess(); }", moved)
    analyse = apply.index("reanalyzedNets = ReanalyzeNetsOf(board, movedComponentKeys, reanalyzeGeometry);", post)
    save = apply.index("document.DoSafeFileSave(\"\");", analyse)
    assert moved < post < analyse < save
    assert "if (movedComponentKeys.Count != 0)" in apply[post:analyse]
    helper = apply[apply.index("internal static string[] ReanalyzeNetsOf("):]
    helper = helper[: helper.index("\n\n")]
    assert "PcbConnectionLines.ReanalyzeNetsOf(board," in helper and "PcbMirrorActions.ComponentKey(owner)" in helper
    shared = (NATIVE / "Etch.Plugin/PcbConnectionLines.cs").read_text(encoding="utf-8")
    assert "board.AnalyzeNet(net);" in shared and "ePadObject" in shared
    assert "moved.Add(key);" in apply and "return moved;" in apply
    assert '["reanalyzed_nets"]' in apply and "reanalyzed_nets = reanalyzedNets," in apply


KEEPOUT = "pcb/keepout/k-fp"
BOARD_KEEPOUT = "pcb/keepout/k-board"


def keepout(address: str, x: int, owner: str | None) -> dict:
    row = {"schema": "org.etch.pcb-resource", "address": address, "resource_type": "keepout", "ownership": "observe",
           "spec": {"family": "track", "source_mode": "keepout-layer", "keepout_class": "routing",
                    "layer_name": "Keep-Out Layer", "locked": False,
                    "geometry": {"start_nm": [x, 0], "end_nm": [x + 2_000_000, 0], "width_nm": 250_000}},
           "altium": {"object_kind": "IPCB_Primitive keepout", "round_trip_required": True, "properties": {}}}
    if owner:
        row["altium"]["component_key"] = owner
    return row


def keepout_board(dx: int = 0, owner: str | None = "source-uid:NT1", board_x: int = 20_000_000,
                  footprint_address: str = KEEPOUT) -> dict:
    out = board(dx)
    out[footprint_address] = keepout(footprint_address, 5_000_000 + dx, owner)
    out[BOARD_KEEPOUT] = keepout(BOARD_KEEPOUT, board_x, None)
    return out


def test_moving_a_component_expects_its_own_footprint_keepout(tmp_path):
    out = churn(tmp_path, keepout_board(), keepout_board(dx=10_000_000))
    assert out["expected"] == [KEEPOUT, ROUTE] and out["unrelated"] == []


def test_a_footprint_keepout_re_minted_under_a_new_address_is_expected(tmp_path):
    out = churn(tmp_path, keepout_board(), keepout_board(dx=10_000_000, footprint_address="pcb/keepout/k-fp-moved"))
    assert out["expected"] == [KEEPOUT, "pcb/keepout/k-fp-moved", ROUTE] and out["unrelated"] == []


def test_a_board_keepout_change_during_a_move_is_churn_with_detail(tmp_path):
    out = churn(tmp_path, keepout_board(), keepout_board(dx=10_000_000, board_x=21_000_000))
    assert out["expected"] == [KEEPOUT, ROUTE] and out["unrelated"] == [BOARD_KEEPOUT]
    row = out["detail"]["changes"][0]
    assert row["resource_type"] == "keepout" and row["change"] == "modified"
    pointers = {item["pointer"]: item for item in row["pointers"]}
    assert pointers["/spec/geometry/start_nm/0"]["before"] == 20_000_000
    assert pointers["/spec/geometry/start_nm/0"]["after"] == 21_000_000


def test_untagged_or_foreign_footprint_keepouts_are_churn(tmp_path):
    out = churn(tmp_path, keepout_board(owner=None), keepout_board(dx=10_000_000, owner=None))
    assert out["unrelated"] == [KEEPOUT]
    out = churn(tmp_path, keepout_board(owner="source-uid:NT9"), keepout_board(dx=10_000_000, owner="source-uid:NT9"))
    assert out["unrelated"] == [KEEPOUT]
    out = churn(tmp_path, keepout_board(), keepout_board(dx=10_000_000), operations=())
    assert KEEPOUT in out["unrelated"]


def test_mirror_tags_footprint_keepouts_and_keepout_apply_leaves_them_alone():
    from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project

    base = {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "keepouts": [
        {"unique_id": "u-fp", "family": "track", "source_mode": "keepout-layer", "keepout_class": "routing", "layer_id": 56,
         "layer_name": "Keep-Out Layer", "locked": False, "component_key": "source-uid:NT1",
         "geometry": {"start_nm": [0, 0], "end_nm": [1, 0], "width_nm": 1}},
        {"unique_id": "u-board", "family": "track", "source_mode": "keepout-layer", "keepout_class": "routing", "layer_id": 56,
         "layer_name": "Keep-Out Layer", "locked": False, "geometry": {"start_nm": [5, 0], "end_nm": [6, 0], "width_nm": 1}}]}
    rows = [row for rows in project(base)["bundle_input"]["collections"].values() for row in rows
            if row.get("resource_type") == "keepout"]
    tags = sorted(str(row["altium"].get("component_key")) for row in rows)
    assert tags == ["None", "source-uid:NT1"]
    mirror = (NATIVE / "Etch.Plugin/PcbMirrorActions.cs").read_text(encoding="utf-8")
    assert 'keepout["component_key"] = ComponentKey(keepoutOwner)' in mirror
    codec = (NATIVE / "Etch.ProviderData/PcbMirrorCodec.cs").read_text(encoding="utf-8")
    assert 'keepoutResource["altium"]!["component_key"] = componentKey' in codec
    state = (NATIVE / "Etch.Plugin/PcbKeepoutState.cs").read_text(encoding="utf-8")
    assert "IsKeepout(value) && PCB.IPCB_PrimitiveHelper.GetState_Component(value) is null" in state


def _section(text: str, start: str, end: str) -> str:
    begin = text.index(start)
    return text[begin : text.index(end, begin)]


def test_room_and_footprint_movers_analyse_their_components_nets_before_the_save():
    # pcb.room.apply places (moves, turns, flips) components and pcb.footprints_update.apply swaps their pad
    # primitives; both saved the same stale connection lines as the board-state apply did.
    room = (NATIVE / "Etch.Plugin/RoomActions.cs").read_text(encoding="utf-8")
    body = _section(room, "internal static object Apply(", "catch (Exception applyError)")
    placed = body.index('placed.Add(RequiredString(properties, "designator"));')
    post = body.index("catch { if (preprocessed) server.PostProcess(); throw; }", placed)
    analyse = body.index("PcbConnectionLines.ReanalyzeNetsOfDesignators(board, placed, reanalyzeGeometry)", post)
    save = body.index('document.DoSafeFileSave("");', analyse)
    assert placed < post < analyse < save
    assert "reanalyzed_nets = reanalyzedNets," in body[save:]

    update = (NATIVE / "Etch.Plugin/LibraryUpdateActions.cs").read_text(encoding="utf-8")
    body = _section(update, "ReplaceFootprint(board, component, footprint);", "catch (Exception error)")
    restored = body.index("PCB.IPCB_PrimitiveHelper.SetState_Net(pad, native);")
    analyse = body.index("var reanalyzedNets = PcbConnectionLines.ReanalyzeNetsOfDesignators(board, listed, reanalyzeGeometry);", restored)
    save = body.index('document.DoSafeFileSave("")', analyse)
    assert restored < analyse < save
    assert "reanalyzed_nets = reanalyzedNets," in body[save:]

    shared = (NATIVE / "Etch.Plugin/PcbConnectionLines.cs").read_text(encoding="utf-8")
    assert "internal static string[] ReanalyzeNetsOfDesignators(" in shared
    assert "StringComparer.OrdinalIgnoreCase" in shared and "? []" in shared


def _locked(spec_board: dict, locked: bool) -> dict:
    out = copy.deepcopy(spec_board)
    out[COMPONENT]["spec"]["side"] = "top"
    out[COMPONENT]["spec"]["locked"] = locked
    return out


def test_lock_only_operation_is_not_a_placement(tmp_path):
    # PL4-LOCK-CHURN1: unlocking parts through design.pcb re-placed them, Altium re-segmented the board tracks on
    # their pads and the apply refused with UNRELATED_BOARD_CHURN on pcb/route/*. A lock-only operation keeps the
    # placement fields and is told apart from a move.
    before = _locked(board(), True)
    assert churn(tmp_path, before, before)["unrelated"] == []
    path = tmp_path / "lock.json"
    for desired, expected in ((_locked(board(), False), [COMPONENT]), (_locked(board(dx=10_000_000), False), [])):
        path.write_text(json.dumps({"before": before, "after": before, "desired": desired, "operations": [COMPONENT]}),
                        encoding="utf-8")
        result = subprocess.run(["dotnet", str(ensure_cli()), "design-churn", "--input", str(path)], text=True,
                                capture_output=True)
        assert result.returncode == 0, result.stderr
        assert json.loads(result.stdout)["lock_only"] == expected


def test_apply_writes_only_the_lock_for_a_lock_only_component():
    body = _section((NATIVE / "Etch.Plugin/DesignPcbStateActions.cs").read_text(encoding="utf-8"),
                    "private static HashSet<string> ApplyComponents(", "internal static string[] ReanalyzeNetsOf(")
    branch = body.index("DesignChurnCore.PlacementUnchanged(spec, prior[\"spec\"] as JsonObject)")
    skip = body.index("continue;", branch)
    assert branch < skip < body.index("primitive.BeginModify();") < body.index("moved.Add(key);")
    assert "SetState_Rotation" not in body[branch:skip] and "moved.Add" not in body[branch:skip]
    core = (NATIVE / "Etch.ProviderData/DesignChurnCore.cs").read_text(encoding="utf-8")
    assert 'PlacementFields = ["at_nm", "rotation_udeg", "side"]' in core


def test_component_lock_refusals_are_not_retryable():
    from etch_for_altium import etch_errors
    for code in ("SWAP_COMPONENT_LOCKED", "GROUPS_COMPONENT_LOCKED", "TARGET_COMPONENT_LOCKED"):
        retryable, kind, reason = etch_errors.resolve(code)
        assert (retryable, kind) == (False, None) and "unlock" in reason
        annotated = etch_errors.annotate_error({"code": code, "message": "R1"})
        assert annotated["retryable"] is False and "next" not in annotated
    assert etch_errors.resolve("HOST_DOCUMENT_LOCKED")[0] is True


# CHURN-1: Altium drags and re-IDs the board tracks on a moved component's own pad nets. Those changes are expected
# when the segment geometry multiset is unchanged (re-ID) or every added/removed segment touches a moved pad (old or
# new position, pad shape + 0.01 mm); anything else stays UNRELATED_BOARD_CHURN. Expected ones are listed, never silent.
def pad(x: int, y: int, net: str = "GND", owner: str = "source-uid:NT1", layer: str = "Top Layer") -> dict:
    return {"component_key": owner, "net_name": net, "layer": layer, "x_nm": x, "y_nm": y,
            "size_x_nm": 1_000_000, "size_y_nm": 600_000, "rotation_deg": 0}


MOVED_PADS = [pad(5_000_000, 3_000_000), pad(15_000_000, 3_000_000)]


def padnet_churn(tmp_path: Path, before: dict, after: dict, pads=MOVED_PADS, operations=(COMPONENT,)) -> dict:
    cli = ensure_cli()
    path = tmp_path / "churn.json"
    path.write_text(json.dumps({"before": before, "after": after, "operations": list(operations), "pads": pads}), encoding="utf-8")
    result = subprocess.run(["dotnet", str(cli), "design-churn", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def with_segments(state: dict, *extra: dict, address: str = ROUTE) -> dict:
    state = copy.deepcopy(state)
    state[address]["segments"].extend(copy.deepcopy(list(extra)))
    return state


def test_padnet_pure_re_id_is_expected_and_listed(tmp_path):
    before = with_segments(board(), segment("s-a", [1_000_000, 3_000_000], [3_000_000, 3_000_000]))
    after = with_segments(board(dx=10_000_000), segment("s-a2", [1_000_000, 3_000_000], [3_000_000, 3_000_000]))
    for item in after[ROUTE]["segments"]:
        if item["id"] == "s-board":
            item["id"] = "s-board-re"
    out = padnet_churn(tmp_path, before, after)
    assert out["unrelated"] == [] and out["expected"] == [ROUTE]
    assert out["pad_net_changes"] == [{"address": ROUTE, "net_name": "GND", "reidentified": 2, "added": 0, "removed": 0, "collinear": 0}]


def test_padnet_dragged_track_touching_the_moved_pad_is_expected(tmp_path):
    before = with_segments(board(), segment("s-drag", [1_000_000, 3_000_000], [5_000_000, 3_000_000]))
    after = with_segments(board(dx=10_000_000), segment("s-drag", [1_000_000, 3_000_000], [15_000_000, 3_000_000]))
    out = padnet_churn(tmp_path, before, after)
    assert out["unrelated"] == [] and out["expected"] == [ROUTE]
    assert out["pad_net_changes"][0]["added"] == 1 and out["pad_net_changes"][0]["removed"] == 1


def test_padnet_change_away_from_the_pads_is_unrelated(tmp_path):
    before = with_segments(board(), segment("s-drag", [1_000_000, 3_000_000], [5_000_000, 3_000_000]))
    after = with_segments(board(dx=10_000_000, board_track_end=12_000_000), segment("s-drag", [1_000_000, 3_000_000], [15_000_000, 3_000_000]))
    out = padnet_churn(tmp_path, before, after)
    assert out["unrelated"] == [ROUTE] and out["pad_net_changes"] == []
    # 0.01 mm beyond the pad edge (x half 0.5 mm + 10 um) still touches; 20 um beyond does not.
    near = with_segments(board(dx=10_000_000), segment("s-drag", [1_000_000, 3_000_000], [15_000_000 - 510_000, 3_000_000]))
    far = with_segments(board(dx=10_000_000), segment("s-drag", [1_000_000, 3_000_000], [15_000_000 - 520_000, 3_000_000]))
    assert padnet_churn(tmp_path, before, near)["unrelated"] == []
    assert padnet_churn(tmp_path, before, far)["unrelated"] == [ROUTE]


def test_padnet_rule_does_not_cover_other_nets_or_layers(tmp_path):
    vcc = "pcb/route/n-vcc"
    def extra(state: dict, end: int) -> dict:
        state = copy.deepcopy(state)
        state["pcb/net/n-vcc"] = {"schema": "org.etch.pcb-resource", "address": "pcb/net/n-vcc", "resource_type": "net", "spec": {"net_name": "VCC"}}
        state[vcc] = {"schema": "org.etch.pcb-route-geometry", "address": vcc, "ownership": "observe",
                      "segments": [segment("s-v", [1_000_000, 3_000_000], [end, 3_000_000])]}
        return state
    out = padnet_churn(tmp_path, extra(board(), 5_000_000), extra(board(dx=10_000_000), 15_000_000))
    assert out["unrelated"] == [vcc]
    bottom = [pad(5_000_000, 3_000_000, layer="Bottom Layer"), pad(15_000_000, 3_000_000, layer="Bottom Layer")]
    before = with_segments(board(), segment("s-drag", [1_000_000, 3_000_000], [5_000_000, 3_000_000]))
    after = with_segments(board(dx=10_000_000), segment("s-drag", [1_000_000, 3_000_000], [15_000_000, 3_000_000]))
    assert padnet_churn(tmp_path, before, after, pads=bottom)["unrelated"] == [ROUTE]


def test_padnet_of_a_component_that_did_not_move_is_unrelated(tmp_path):
    before = with_segments(board(), segment("s-drag", [1_000_000, 3_000_000], [5_000_000, 3_000_000]))
    after = with_segments(board(dx=10_000_000), segment("s-drag", [1_000_000, 3_000_000], [15_000_000, 3_000_000]))
    other = [pad(5_000_000, 3_000_000, owner="source-uid:R9"), pad(15_000_000, 3_000_000, owner="source-uid:R9")]
    assert padnet_churn(tmp_path, before, after, pads=other)["unrelated"] == [ROUTE]
    assert padnet_churn(tmp_path, before, after, operations=())["unrelated"] == [COMPONENT, ROUTE]


def test_plugin_captures_moved_pads_and_lists_pad_net_changes_in_the_receipt():
    text = (NATIVE / "Etch.Plugin/DesignPcbStateActions.cs").read_text(encoding="utf-8")
    assert "CaptureMovedPads(" in text and "movedPads" in text
    assert '["pad_net_changes"]' in text


# CHURN-2: Altium re-splits board tracks on a moved part's pad net at points on the same line (BUILD5F: three GND
# spokes of the U1 star split near GND vias, far from the moved C14). Same layer, width and covered copper = re-ID;
# a split point off the line beyond 0.01 mm, a width or layer change or a missing piece stays churn.
STAR = [29_499_999, 14_499_999]
SPOKES = [("s-106efc9d", [27_249_999, 16_999_999], STAR, [27_988_397, 16_179_559]),
          ("s-e2ece1d5", STAR, [31_750_000, 11_999_999], [31_011_602, 12_820_442]),
          ("s-7418943e", STAR, [31_999_999, 16_750_000], [31_179_557, 16_011_601])]


def spoke_boards(pieces=None) -> tuple[dict, dict]:
    before = with_segments(board(), *[segment(sid, start, end) for sid, start, end, _ in SPOKES])
    if pieces is None:
        pieces = []
        for index, (sid, start, end, split) in enumerate(SPOKES):
            first, second = segment(sid + "-a", start, split), segment(sid + "-b", split, end)
            if index == 1:  # Altium may also flip a piece
                second = segment(sid + "-b", end, split)
            pieces += [first, second]
    return before, with_segments(board(dx=10_000_000), *pieces)


def test_padnet_collinear_resplit_of_the_build5f_spokes_is_expected(tmp_path):
    before, after = spoke_boards()
    out = padnet_churn(tmp_path, before, after)
    assert out["unrelated"] == [] and out["expected"] == [ROUTE]
    change = out["pad_net_changes"][0]
    assert change["added"] == 6 and change["removed"] == 3 and change["collinear"] == 9


def test_padnet_resplit_that_moves_copper_or_drops_a_piece_is_churn(tmp_path):
    before, after = spoke_boards()
    pieces = [item for item in after[ROUTE]["segments"] if item["id"].startswith("s-") and item["id"][-2:] in ("-a", "-b")]
    def variant(change) -> dict:
        rows = copy.deepcopy(pieces)
        change(rows)
        return spoke_boards(rows)[1]
    def off_line(rows):  # split point 50 um off the spoke line (both pieces follow it)
        rows[0]["end_nm"] = [27_988_397 + 50_000, 16_179_559 + 50_000]
        rows[1]["start_nm"] = [27_988_397 + 50_000, 16_179_559 + 50_000]
    def width(rows):
        rows[2]["width_nm"] = 300_000
    def layer(rows):
        rows[3]["layer"] = "Bottom Layer"
    def dropped(rows):
        del rows[5]
    for change in (off_line, width, layer, dropped):
        out = padnet_churn(tmp_path, before, variant(change))
        assert out["unrelated"] == [ROUTE], change.__name__
    # 5 um off the line is inside the 0.01 mm tolerance.
    def near(rows):
        rows[0]["end_nm"] = [27_988_397 + 3_500, 16_179_559 + 3_500]
        rows[1]["start_nm"] = [27_988_397 + 3_500, 16_179_559 + 3_500]
    assert padnet_churn(tmp_path, before, variant(near))["unrelated"] == []


def test_churn_detail_counts_hidden_pointers_and_addresses(tmp_path):
    before, after = {}, {}
    for index in range(100):
        address = f"pcb/rule/r-{index:03d}"
        before[address] = {"address": address, "resource_type": "rule", "spec": {f"f{field:02d}": 1 for field in range(9)}}
        after[address] = {"address": address, "resource_type": "rule", "spec": {f"f{field:02d}": 2 for field in range(9)}}
    detail = churn(tmp_path, before, after, operations=())["detail"]
    row = detail["changes"][0]
    assert row["pointers_total"] == 9 and len(row["pointers"]) == 8 and row["pointers_more"] == 1
    assert len(detail["more_addresses"]) == 64 and detail["addresses_more"] == 20


def test_unrelated_churn_message_counts_the_rest():
    text = (NATIVE / "Etch.Plugin/DesignPcbStateActions.cs").read_text(encoding="utf-8")
    message = text.split('"UNRELATED_BOARD_CHURN"', 1)[1][:400]
    assert '", ..."' not in message and "more" in message and "unrelated.Length - 3" in message


# CHURN-3 (BENCH1R-6B): moving a 0402 cap re-segments and re-IDs its pad net far from the pads; Altium nudges an arc
# centre by 0.024 mm and the tangent track ends with it. On a moved part's pad net, copper away from the moved pads that
# matches within 0.05 mm (ends, arc centres, radius) with the same total length (0.05 mm) is expected dependent rework,
# listed as dependent_changes (change_kind "dragged", max deviation). A larger move, a length change or the same drift
# on a net that is not a moved pad net stays UNRELATED_BOARD_CHURN.
CAP_PADS = [pad(5_000_000, 3_000_000), pad(15_000_000, 3_000_000)]
DRIFT = 24_141


def arc(sid: str, center: list[int], radius: int = 400_000, start: int = 135_000_000, end: int = 315_000_000) -> dict:
    return {"id": sid, "kind": "arc", "layer": "Top Layer", "net_address": "pcb/net/n-gnd", "center_nm": center,
            "radius_nm": radius, "start_angle_udeg": start, "end_angle_udeg": end, "width_nm": 250000}


def usb_bend(prefix: str, dy: int = 0, tail: int = 0) -> list[dict]:
    """An arc (centre (32.395, 9.938) mm + dy) with a tangent track at each end (ends follow the arc)."""
    import math
    cx, cy, r = 32_395_000, 9_937_930 + dy, 400_000
    def end(angle):
        return [round(cx + r * math.cos(math.radians(angle))), round(cy + r * math.sin(math.radians(angle)))]
    a, b = end(135), end(315)
    return [arc(prefix + "-arc", [cx, cy]),
            segment(prefix + "-t1", [a[0] - 2_000_000 - tail, a[1] - 2_000_000 - tail], a),
            segment(prefix + "-t2", b, [b[0] + 1_000_000 + tail, b[1] - 1_000_000 - tail])]


def dragged_boards(dy: int = DRIFT, tail: int = 0, net_moved: bool = True) -> tuple[dict, dict]:
    drag_old = segment("s-drag", [1_000_000, 3_000_000], [5_000_000, 3_000_000])
    drag_new = segment("s-drag2", [1_000_000, 3_000_000], [15_000_000, 3_000_000])
    before = with_segments(board(), drag_old, *usb_bend("s-old"))
    after = with_segments(board(dx=10_000_000), drag_new, *usb_bend("s-new", dy, tail))
    if not net_moved:
        for state in (before, after):
            state["pcb/net/n-gnd"]["spec"]["net_name"] = "+3V3"
    return before, after


def test_churn3_6b_like_drift_on_the_moved_pad_net_is_expected_dependent_change(tmp_path):
    before, after = dragged_boards()
    out = padnet_churn(tmp_path, before, after, pads=CAP_PADS)
    assert out["unrelated"] == [] and out["expected"] == [ROUTE]
    [row] = out["dependent_changes"]
    assert row["address"] == ROUTE and row["net_name"] == "GND" and row["change_kind"] == "dragged"
    assert DRIFT - 2 <= row["max_deviation_nm"] <= DRIFT + 2 and row["dragged"] == 3


def test_churn3_real_move_or_length_change_away_from_the_pads_is_unrelated(tmp_path):
    before, after = dragged_boards(dy=200_000)
    assert padnet_churn(tmp_path, before, after, pads=CAP_PADS)["unrelated"] == [ROUTE]
    # every end within 0.05 mm, but both tails 40 um longer along x and y: total length +0.08 mm.
    before, after = dragged_boards(dy=0, tail=28_000)
    out = padnet_churn(tmp_path, before, after, pads=CAP_PADS)
    assert out["unrelated"] == [ROUTE] and out["dependent_changes"] == []
    # inside the tolerance on both counts.
    before, after = dragged_boards(dy=49_000)
    assert padnet_churn(tmp_path, before, after, pads=CAP_PADS)["unrelated"] == []


def test_churn3_same_drift_on_a_net_that_is_not_a_moved_pad_net_is_unrelated(tmp_path):
    before, after = dragged_boards(net_moved=False)
    out = padnet_churn(tmp_path, before, after, pads=CAP_PADS)
    assert out["unrelated"] == [ROUTE] and out["dependent_changes"] == []


def test_churn3_exact_pad_net_changes_are_listed_as_dependent_changes(tmp_path):
    before = with_segments(board(), segment("s-drag", [1_000_000, 3_000_000], [5_000_000, 3_000_000]))
    after = with_segments(board(dx=10_000_000), segment("s-drag", [1_000_000, 3_000_000], [15_000_000, 3_000_000]))
    [row] = padnet_churn(tmp_path, before, after)["dependent_changes"]
    assert row["change_kind"] == "pad_drag" and row["max_deviation_nm"] == 0 and row["dragged"] == 0


def test_churn3_plugin_lists_dependent_changes_in_receipt_and_reply():
    text = (NATIVE / "Etch.Plugin/DesignPcbStateActions.cs").read_text(encoding="utf-8")
    assert '["dependent_changes"]' in text and "dependent_changes = " in text


# CHURN-4 (BENCH1R-6E, live): moving C6 0.15 mm made Altium re-cut +3V3 copper 7 mm away. Before (m7a IR, members
# 34/35/92/97): two 12.07 um fillet arcs form an S-jog between two collinear 45 degree tracks; after, the jog is one
# arc 1 nm off and the far track end drifts 1 nm (2.54 nm Altium grid). Removed and added counts differ (n:m), so the
# CHURN-3 one-to-one match refuses it. Union geometry (same layer/width, Hausdorff and free ends within 0.05 mm, total
# length within 0.05 mm) accepts it; a real move of the far copper stays UNRELATED_BOARD_CHURN with failed_check.
def live_arc(sid: str, center: list[int], start: int, end: int, radius: int = 12_070) -> dict:
    return {"id": sid, "kind": "arc", "layer": "Top Layer", "net_address": "pcb/net/n-gnd", "center_nm": center,
            "radius_nm": radius, "start_angle_udeg": start, "end_angle_udeg": end, "width_nm": 250000}


def live_jog(prefix: str, merged: bool, far_end: list[int] | None = None) -> list[dict]:
    tail = segment(prefix + "-97", [32_403_540 if not merged else 32_403_539, 9_953_540 if not merged else 9_953_541],
                   far_end or [33_993_930, 11_543_930])
    head = segment(prefix + "-92", [32_360_000, 9_920_000], [32_386_460, 9_946_460])
    if merged:
        return [head, live_arc(prefix + "-35", [32_395_000, 9_962_071], 270_000_000, 315_000_000), tail]
    return [head, live_arc(prefix + "-34", [32_395_000, 9_937_930], 90_000_000, 135_000_000),
            live_arc(prefix + "-35", [32_395_000, 9_962_070], 270_000_000, 315_000_000), tail]


def live_boards(far_end: list[int] | None = None) -> tuple[dict, dict]:
    drag_old = segment("s-drag", [1_000_000, 3_000_000], [5_000_000, 3_000_000])
    drag_new = segment("s-drag2", [1_000_000, 3_000_000], [15_000_000, 3_000_000])
    before = with_segments(board(), drag_old, *live_jog("s-old", merged=False))
    after = with_segments(board(dx=10_000_000), drag_new, *live_jog("s-new", merged=True, far_end=far_end))
    return before, after


def test_churn4_live_6e_n_to_m_recut_on_the_moved_pad_net_is_expected(tmp_path):
    before, after = live_boards()
    out = padnet_churn(tmp_path, before, after, pads=CAP_PADS)
    assert out["unrelated"] == [] and out["expected"] == [ROUTE]
    [row] = out["dependent_changes"]
    assert row["change_kind"] == "dragged" and row["max_deviation_nm"] <= 50_000


def test_churn4_n_to_m_recut_that_really_moves_copper_is_unrelated_and_names_the_check(tmp_path):
    before, after = live_boards(far_end=[33_993_930, 11_843_930])  # far end 0.3 mm away: real change
    out = padnet_churn(tmp_path, before, after, pads=CAP_PADS)
    assert out["unrelated"] == [ROUTE] and out["dependent_changes"] == []
    [change] = out["detail"]["changes"]
    assert change["pointers_total"] >= 1 and change["failed_check"] in {"union_geometry", "free_ends", "total_length"}


def test_churn4_pad_net_failed_check_is_reported_for_non_pad_nets(tmp_path):
    before, after = dragged_boards(net_moved=False)
    [change] = padnet_churn(tmp_path, before, after, pads=CAP_PADS)["detail"]["changes"]
    assert change["failed_check"] == "pad_net"
