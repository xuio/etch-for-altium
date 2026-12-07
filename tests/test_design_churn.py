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
    assert "DesignChurnCore.Classify(observedIndex, afterIndex, affectedAddresses, componentKeys, RetentionHash)" in apply
    assert "DesignChurnCore.Describe(unrelated, observedIndex, afterIndex, RetentionHash)" in apply
    assert '["component_footprint_changes"]' in apply
    mirror = (NATIVE / "Etch.Plugin/PcbMirrorActions.cs").read_text(encoding="utf-8")
    assert 'common["altium"] = new JsonObject { ["component_key"] = ComponentKey(owner) }' in mirror


def test_apply_analyses_moved_components_nets_before_the_save():
    # A component moved through its X/Y state saved stale connection lines; the next open's connectivity refresh
    # rebuilt them and set the modified flag, failing every read-only inspection of the saved board.
    apply = (NATIVE / "Etch.Plugin/DesignPcbStateActions.cs").read_text(encoding="utf-8")
    moved = apply.index("movedComponentKeys = ApplyComponents(")
    post = apply.index("finally { server.PostProcess(); }", moved)
    analyse = apply.index("reanalyzedNets = ReanalyzeNetsOf(board, movedComponentKeys);", post)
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
    analyse = body.index("reanalyzedNets = PcbConnectionLines.ReanalyzeNetsOfDesignators(board, placed);", post)
    save = body.index('document.DoSafeFileSave("");', analyse)
    assert placed < post < analyse < save
    assert "reanalyzed_nets = reanalyzedNets," in body[save:]

    update = (NATIVE / "Etch.Plugin/LibraryUpdateActions.cs").read_text(encoding="utf-8")
    body = _section(update, "ReplaceFootprint(board, component, footprint);", "catch (Exception error)")
    restored = body.index("PCB.IPCB_PrimitiveHelper.SetState_Net(pad, native);")
    analyse = body.index("var reanalyzedNets = PcbConnectionLines.ReanalyzeNetsOfDesignators(board, listed);", restored)
    save = body.index('document.DoSafeFileSave("")', analyse)
    assert restored < analyse < save
    assert "reanalyzed_nets = reanalyzedNets," in body[save:]

    shared = (NATIVE / "Etch.Plugin/PcbConnectionLines.cs").read_text(encoding="utf-8")
    assert "internal static string[] ReanalyzeNetsOfDesignators(" in shared
    assert "StringComparer.OrdinalIgnoreCase" in shared and "? []" in shared
