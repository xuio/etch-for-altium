"""Reuse blocks: capture, designator/net remap, transform, determinism, idempotent book merge."""
from __future__ import annotations

import json
from pathlib import Path

import pytest

from etch_for_altium import etch_reuse as r

BOOK = json.loads((Path(__file__).resolve().parents[1] / "examples" / "demo-usb-ldo" / "EtchDemo.book.json").read_text())

# Source board slice in the demo's shape (nm): U2 anchor, two pull-ups, one decoupler.
COMPONENTS = {
    "U2": {"at_nm": [28_000_000, 15_000_000], "rotation_udeg": 180_000_000, "side": "top", "locked": True},
    "C3": {"at_nm": [25_525_001, 11_200_000], "rotation_udeg": 90_000_000, "side": "top", "locked": True},
    "R4": {"at_nm": [34_000_001, 12_270_001], "rotation_udeg": 270_000_000, "side": "top", "locked": True},
    "R5": {"at_nm": [34_500_000, 15_190_000], "rotation_udeg": 90_000_000, "side": "top", "locked": True},
    "R6": {"at_nm": [35_000_001, 19_000_000], "rotation_udeg": 90_000_000, "side": "top", "locked": True},
    "J3": {"at_nm": [37_500_001, 16_905_000], "rotation_udeg": 180_000_000, "side": "top", "locked": True},
}
PADS = [
    {"designator": "U2", "name": "1", "net": "SDA", "at_nm": [30_475_000, 13_095_000], "size_nm": [1_500_000, 600_000]},
    {"designator": "U2", "name": "2", "net": "SCL", "at_nm": [30_475_000, 14_365_000], "size_nm": [1_500_000, 600_000]},
    {"designator": "U2", "name": "4", "net": "GND", "at_nm": [30_475_000, 16_905_000], "size_nm": [1_500_000, 600_000]},
    {"designator": "U2", "name": "8", "net": "+3V3", "at_nm": [25_525_000, 13_095_000], "size_nm": [1_500_000, 600_000]},
    {"designator": "R4", "name": "1", "net": "SDA", "at_nm": [34_000_000, 13_045_000], "size_nm": [900_000, 950_000]},
    {"designator": "R5", "name": "1", "net": "SCL", "at_nm": [34_500_000, 14_415_000], "size_nm": [900_000, 950_000]},
    {"designator": "R6", "name": "1", "net": "ALERT", "at_nm": [35_000_000, 18_175_000], "size_nm": [900_000, 950_000]},
    {"designator": "C3", "name": "2", "net": "+3V3", "at_nm": [25_525_000, 11_975_000], "size_nm": [900_000, 1_000_000]},
    {"designator": "J3", "name": "2", "net": "SDA", "at_nm": [37_500_000, 13_095_000], "size_nm": [1_700_000, 1_700_000]},
]
ROUTES = [
    # SDA runs U2.1 -> past R4.1 -> J3.2 (outside the block): cut at R4.1.
    {"id": "a", "family": "track", "net": "SDA", "layer": "Top Layer", "start_nm": [30_475_000, 13_095_000], "end_nm": [37_500_000, 13_095_000], "width_nm": 250_000},
    # SCL ends inside the region but beyond R5.1 in nothing: trimmed back to R5.1.
    {"id": "b", "family": "track", "net": "SCL", "layer": "Top Layer", "start_nm": [30_475_000, 14_365_000], "end_nm": [36_229_000, 14_365_000], "width_nm": 250_000},
    # GND stub to a via inside the region: kept with the via.
    {"id": "c", "family": "track", "net": "GND", "layer": "Top Layer", "start_nm": [30_475_000, 16_905_000], "end_nm": [30_475_000, 18_000_000], "width_nm": 500_000},
    {"id": "d", "family": "via", "net": "GND", "at_nm": [30_475_000, 18_000_000], "diameter_nm": 600_000, "hole_diameter_nm": 300_000},
    # A stitching via nothing reaches: dropped.
    {"id": "e", "family": "via", "net": "GND", "at_nm": [27_000_000, 12_000_000], "diameter_nm": 600_000, "hole_diameter_nm": 300_000},
    # +3V3 feed from outside: dropped (nothing inside to cut at).
    {"id": "f", "family": "track", "net": "+3V3", "layer": "Top Layer", "start_nm": [10_000_000, 13_095_000], "end_nm": [25_525_000, 13_095_000], "width_nm": 500_000},
    # A net the block does not have: ignored.
    {"id": "g", "family": "track", "net": "VBUS", "layer": "Top Layer", "start_nm": [26_000_000, 14_000_000], "end_nm": [27_000_000, 14_000_000], "width_nm": 500_000},
]


def block() -> dict:
    return r.capture(book=BOOK, page_key="SENSOR", components=COMPONENTS, pads=PADS, routes=ROUTES, anchor="U2", block_id="sensor")


def test_capture_clips_trims_and_prunes():
    b = block()
    copper = {(c["net"], c["family"]): c for c in b["pcb"]["copper"]}
    assert set(copper) == {("SDA", "track"), ("SCL", "track"), ("GND", "track"), ("GND", "via")}
    assert copper[("SDA", "track")]["end_nm"] == [34_000_000 - 28_000_000, 0 - 1_905_000]   # cut at R4.1, block frame
    assert copper[("SCL", "track")]["end_nm"][0] == 34_500_000 - 28_000_000                 # trimmed back to R5.1
    assert b["schematic"]["designators"] == ["C3", "R4", "R5", "R6", "U2"]
    assert b["schematic"]["parent_page_key"] == "TOP" and b["pcb"]["components"]["U2"]["at_nm"] == [0, 0]
    assert r.verify_block(b) is b


def test_capture_is_deterministic_and_sealed():
    assert r.canonical(block()) == r.canonical(block())
    tampered = {**block(), "block_id": "other"}
    with pytest.raises(r.ReuseError) as error:
        r.verify_block(tampered)
    assert error.value.code == "REUSE_BLOCK_HASH_MISMATCH"


def test_allocate_skips_taken_and_honours_explicit():
    taken = {"U1", "U2", "C1", "C2", "C3", "R1", "R6"}
    got = r.allocate(["C3", "R4", "R5", "R6", "U2"], taken)
    assert got == {"C3": "C4", "R4": "R7", "R5": "R8", "R6": "R9", "U2": "U3"}
    assert not set(got.values()) & taken
    assert r.allocate(["U2", "C3"], taken, {"U2": "U10"})["U2"] == "U10"
    with pytest.raises(r.ReuseError):
        r.allocate(["U2"], taken, {"U2": "U1"})


def test_rotation_transform_is_exact():
    assert r.rotate([3, 1], 90) == [-1, 3] and r.rotate([3, 1], 180) == [-3, -1] and r.rotate([3, 1], 270) == [1, -3]
    assert r.to_target([1_000, 0], [10_000, 20_000], 180) == [9_000, 20_000]


def test_plan_remaps_designators_nets_and_rotates():
    placements = [{"instance": "B", "sheet_at": {"x": 90_000_000, "y": 42_000_000}, "at_nm": [10_000_000, 38_000_000], "rotation": 180,
                   "nets": {"SDA": "SDA_B"}, "no_erc": ["SCL"]}]
    p = r.plan(block(), BOOK, placements=placements, board_components={})
    inst = p["instances"][0]
    assert inst["designators"]["U2"] == "U3" and inst["nets"]["SDA"] == "SDA_B" and inst["nets"]["GND"] == "GND"
    ops = p["room_plan"]["operations"]
    u = next(o for o in ops if o["properties"].get("designator") == "U3")
    assert u["properties"]["at_nm"] == [10_000_000, 38_000_000] and u["properties"]["rotation_udeg"] == 0  # 180 + 180
    sda = next(o for o in ops if o["family"] == "track" and o["properties"]["net_name"] == "SDA_B")
    assert sda["properties"]["start_nm"] == [10_000_000 - 2_475_000, 38_000_000 + 1_905_000]
    child = next(c for c in p["book"]["children"] if c["id"] == "sensor-b")
    assert {o["name"] for o in child["objects"] if o["kind"] == "port"} == {"SDA_B", "SCL", "ALERT"}
    assert all(o["id"].endswith("_B") for o in child["objects"] if "id" in o)
    members = {row["net"]: row["members"] for row in p["book"]["expected_netlist"]}
    assert "sheet:SENSOR_B::U3.1" in members["SDA_B"] and "sheet:SENSOR_B::C4.1" in members["GND"]
    assert p["applicable"] and p["book_changed"]


def test_second_plan_against_merged_book_is_unchanged_and_keeps_designators():
    placements = [{"instance": "B", "sheet_at": {"x": 90_000_000, "y": 42_000_000}, "at_nm": [10_000_000, 38_000_000]},
                  {"instance": "C", "sheet_at": {"x": 90_000_000, "y": 29_000_000}, "at_nm": [29_000_000, 40_000_000], "rotation": 90}]
    first = r.plan(block(), BOOK, placements=placements, board_components={})
    second = r.plan(block(), first["book"], placements=placements, board_components={})
    assert not second["book_changed"]
    assert [i["designators"] for i in first["instances"]] == [i["designators"] for i in second["instances"]]
    assert first["room_plan"]["plan_hash"] == second["room_plan"]["plan_hash"]
    only_b = r.plan(block(), first["book"], placements=placements[:1], board_components={})
    assert not only_b["book_changed"]


def test_conflicts_block_the_plan():
    on_top = [{"instance": "B", "sheet_at": {"x": 40_000_000, "y": 20_000_000}, "at_nm": [28_000_000, 15_000_000]}]
    p = r.plan(block(), BOOK, placements=on_top, board_components={"X1": {"at_nm": [30_000_000, 16_000_000]}})
    codes = {c["code"] for c in p["conflicts"]}
    assert {"REUSE_SHEET_OVERLAP", "REUSE_BOARD_OVERLAP"} <= codes and not p["applicable"]
    with pytest.raises(r.ReuseError):
        r.verify_plan(p)
    with pytest.raises(r.ReuseError):
        r.plan(block(), BOOK, placements=[{"instance": "B", "sheet_at": {"x": 0, "y": 0}, "at_nm": [0, 0], "nets": {"NOPE": "X"}}])


def test_bind_book_uses_state_hashes():
    bound = r.bind_book(BOOK, {"project": "sha256:p", "pages": {"TOP": "sha256:t", "SENSOR": "sha256:s"}})
    assert bound["bindings"]["prior_project_state"] == "sha256:p"
    assert bound["bindings"]["prior_children"] == {"sensor": "sha256:s"}


TWO = [{"instance": "B", "sheet_at": {"x": 90_000_000, "y": 42_000_000}, "at_nm": [10_000_000, 38_000_000]},
       {"instance": "C", "sheet_at": {"x": 90_000_000, "y": 29_000_000}, "at_nm": [29_000_000, 40_000_000], "rotation": 180}]


def test_silk_placements_follow_the_block_and_stay_readable():
    comps = {k: {**v, "overlay": {"designator": {"at_nm": [0, 0], "rotation_udeg": 0, "text_height_nm": 1_000_001,
                                                   "stroke_width_nm": 150_000, "visible": True}}} for k, v in COMPONENTS.items()}
    centres = {"U2": [28_000_000, 18_700_000], "R6": [33_550_000, 19_000_000]}
    b = r.capture(book=BOOK, page_key="SENSOR", components=comps, pads=PADS, routes=ROUTES, anchor="U2", block_id="sensor",
                  designator_centres=centres)
    assert b["pcb"]["components"]["U2"]["designator_centre_nm"] == [0, 3_700_000]
    p = r.plan(b, BOOK, placements=TWO, board_components={})
    silk = {row["designator"]: row for inst in p["instances"] for row in inst["silk"]}
    assert set(silk) == {"U3", "R9", "U4", "R12"}
    assert silk["U3"]["centre_nm"] == [10_000_000, 41_700_000] and silk["U3"]["rotation_udeg"] == 0
    assert silk["U4"]["centre_nm"] == [29_000_000, 36_300_000] and silk["U4"]["rotation_udeg"] == 0   # 180 -> 0
    assert silk["U4"]["text_height_nm"] == 1_000_001 and silk["U4"]["stroke_width_nm"] == 150_000
    q = r.read_designator_centres({"matches": [{"owner": {"designator": "R4"}, "bounds_mm": [1.0, 2.0, 3.0, 2.5]},
                                               {"owner": None, "bounds_mm": [0, 0, 1, 1]}]})
    assert q == {"R4": [2_000_000, 2_250_000]}


def test_project_file_stale_is_the_only_auto_detected_blocker():
    stale = {"code": "PLAN_STALE", "message": "Native PrjPcb changed after managed apply."}
    assert r.project_file_stale([stale])
    assert not r.project_file_stale([])
    assert not r.project_file_stale([stale, {"code": "PLAN_STALE", "message": "Prior child state binding differs for x."}])


class _Bridge:
    def __init__(self):
        self.calls = []

    def call(self, action, params):
        self.calls.append((action, params))
        return {"result": {"accepted": [], "backup": "b", "status": "applied", "passed": True, "difference_count": 0}}


class _Stager:
    def remote_sha256(self, path):
        return "pcbsha"


def test_changed_project_file_stops_the_apply_and_names_the_accept(tmp_path):
    b = block()
    book_path = tmp_path / "book.json"
    r.write_json(book_path, BOOK)
    p = r.plan(b, BOOK, placements=TWO[:1], board_components={}, target_sha256={"pcb": "pcbsha"})
    stale = [{"code": "PLAN_STALE", "message": "Native PrjPcb changed after managed apply."}]

    def sheets(bridge, stager, path, apply, **_):
        assert not apply
        return {"empty": False, "blockers": stale} if path.endswith(".current.json") else {"state_hashes": {}}

    bridge = _Bridge()
    with pytest.raises(r.ReuseError) as error:
        r.live_apply(bridge, _Stager(), p, pcb="X\\b.PcbDoc", project="X\\p.PrjPcb", target="Power.SchDoc",
                     book_path=str(book_path), library="l", library_hashes="h", template="t", log=lambda _: None,
                     sheets=sheets, eco=lambda *a, **k: {})
    assert error.value.code == "REUSE_PROJECT_ACCEPT_REQUIRED" and "schematic.sheet_book.accept" in str(error.value)
    assert bridge.calls == []


def test_the_host_eco_compiles_with_every_sheet_loaded_and_closes_only_what_it_loaded():
    from pathlib import Path
    cs = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbEcoActions.cs").read_text()
    guard = cs[cs.index("internal sealed class SchematicSourcesLoaded"):cs.index("internal static void Close(IClient client")]
    assert "DM_LoadDocument()" in guard and "LeaseDocumentPaths" in guard
    assert "if (source.DM_DocumentIsLoaded())" in guard and "if (!openBefore)" in guard   # never the person's sheets
    assert "GetModified()" in guard                                                       # a modified sheet is not closed
    dispose = guard[guard.index("public void Dispose()"):]
    assert dispose.index("ClearLoadTransient();") < dispose.index("foreach (var path in _loaded)")   # load-only flag cleared first
    plan = cs[cs.index("internal static object Plan("):cs.index("internal static object Preview(")]
    assert plan.index("SchematicSourcesLoaded.OpenAtJobStart(client,") < plan.index("ResolveProject(")   # job-start state first
    assert plan.index("new SchematicSourcesLoaded(client, project, openAtJobStart)") < plan.index("project.DM_Compile()")
    preview = cs[cs.index("private static object PreviewCore"):cs.index("internal static object Apply(")]
    assert preview.index("new SchematicSourcesLoaded(client, project)") < preview.index("project.DM_Compile()")
    apply = cs[cs.index("internal static object Apply("):cs.index("internal static object[] Describe(")]
    assert apply.index("new SchematicSourcesLoaded(client,") < apply.index("Plan(client,") < apply.index("project.DM_Compile()")
    state = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbEcoStateActions.cs").read_text()
    plan = state[state.index("internal static object Plan("):state.index("internal static object Apply(")]
    assert plan.index("using var sheets = LoadSheets(") < plan.index("Compare(client,")   # pcb.eco.plan
    apply = state[state.index("internal static object Apply("):state.index("private static NativeComparison Compare(")]
    assert apply.index("using var sheets = LoadSheets(") < apply.index("Compare(client,") < apply.index("DM_Compile()")


def test_live_apply_runs_the_plain_eco():
    import etch_for_altium.etch_reuse as module
    assert not hasattr(module, "eco_with_loaded_sheets")


def test_the_room_apply_uses_the_eco_sheet_class_and_moves_its_room():
    """No etch class beside the ECO's sheet class (a later ECO would list it as an extra class); the sheet's ECO room is
    moved onto the placed parts; only an instance without a sheet class gets a BLK_ class."""
    cs = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/RoomActions.cs").read_text()
    apply = cs[cs.index("internal static object Apply("):cs.index("internal static object ApplyCutouts(")]
    assert "BindInstanceClass(server, board, primitives, pair.Key, pair.Value)" in apply
    assert "UpsertComponentClass(" not in apply
    bind = cs[cs.index("private static object BindInstanceClass("):cs.index("private static string Designator(")]
    assert bind.index("SheetClass(classes, instance, designators)") < bind.index("UpsertComponentClass(")
    assert '"room-class:" + instance' in bind and "board.RemovePCBObject(value)" in bind   # only etch's own class goes
    assert "SheetRooms(board, sheet.GetState_Name()" in bind and "SetState_Segments(room" in bind
    sheet = cs[cs.index("internal static PCB.IPCB_ObjectClass? SheetClass("):cs.index("internal static PCB.IPCB_ConfinementConstraint[] SheetRooms(")]
    assert 'StartsWith("BLK_"' in sheet and "SetEquals(designators)" in sheet
    outline = cs[cs.index("internal static (int X, int Y)[] RoomOutline("):cs.index("internal const long RoomMarginNm")]
    assert "McadActions.FootprintBounds(part)" in outline                                 # no designator/comment text
    verify = cs[cs.index("private static Verification VerifyCore("):cs.index("private static PCB.IPCB_Component ApplyComponent(")]
    assert '"component-class-duplicate"' in verify and '"room-does-not-enclose-instance"' in verify
    assert verify.index("SheetClass(componentClasses") < verify.index('var expectedName = "BLK_" + pair.Key')
