"""pcb.room.plan: the SDK-free room geometry (RoomPlanCore via ProviderDataCli room-plan) and the bundle edit helper
(room_edits.apply_room_plan) that hands the result to design.pcb.plan/apply."""
from __future__ import annotations

import copy
import json
import subprocess

import pytest

from providerdata_cli import LAZY_CLI as CLI
from etch_for_altium.room_edits import apply_room_plan, bind_rooms, mint

MM = 1_000_000


def core(data, tmp_path):
    path = tmp_path / "input.json"
    path.write_text(json.dumps(data))
    done = subprocess.run(["dotnet", str(CLI), "room-plan", "--input", str(path)], text=True, capture_output=True)
    assert done.returncode in (0, 2), done.stderr
    return json.loads(done.stdout) if done.returncode == 0 else {"error": done.stderr.strip()}


def test_wrap_rectangle_grows_bounding_box_by_margin(tmp_path):
    out = core({"op": "wrap", "shape": "rectangle", "margin_nm": MM // 2,
                "boxes_nm": [[0, 0, 2 * MM, MM], [5 * MM, 3 * MM, 6 * MM, 4 * MM]]}, tmp_path)
    piece = out["piece"]
    assert piece["shape_kind"] == "rectangle"
    assert piece["rectangle_nm"] == [-MM // 2, -MM // 2, 6 * MM + MM // 2, 4 * MM + MM // 2]
    assert piece["boundary_nm"] == [[-MM // 2, -MM // 2], [6_500_000, -MM // 2], [6_500_000, 4_500_000], [-MM // 2, 4_500_000]]


def test_wrap_hull_is_ccw_polygon_without_collinear_points(tmp_path):
    out = core({"op": "wrap", "shape": "hull", "margin_nm": 0,
                "boxes_nm": [[0, 0, MM, MM], [4 * MM, 4 * MM, 5 * MM, 5 * MM]]}, tmp_path)
    piece = out["piece"]
    assert piece["shape_kind"] == "polygon" and piece["rectangle_nm"] is None
    assert piece["boundary_nm"] == [[0, 0], [MM, 0], [5 * MM, 4 * MM], [5 * MM, 5 * MM], [4 * MM, 5 * MM], [0, MM]]
    assert piece["area_mm2"] == pytest.approx(9.0)


def test_wrap_single_box_hull_collapses_to_rectangle(tmp_path):
    piece = core({"op": "wrap", "shape": "hull", "margin_nm": 0, "boxes_nm": [[0, 0, MM, 2 * MM]]}, tmp_path)["piece"]
    assert piece["shape_kind"] == "rectangle" and piece["rectangle_nm"] == [0, 0, MM, 2 * MM]


@pytest.mark.parametrize("data,code", [
    ({"op": "wrap", "boxes_nm": []}, "ROOM_WRAP_MEMBERS_REQUIRED"),
    ({"op": "wrap", "boxes_nm": [[0, 0, 1, 1]], "shape": "blob"}, "ROOM_WRAP_SHAPE_INVALID"),
    ({"op": "wrap", "boxes_nm": [[0, 0, 1, 1]], "margin_nm": -1}, "ROOM_MARGIN_INVALID"),
    ({"op": "spin"}, "ROOM_PLAN_OP_INVALID"),
])
def test_wrap_refusals(tmp_path, data, code):
    assert core(data, tmp_path)["error"].startswith(code)


SQUARE = [[0, 0], [10 * MM, 0], [10 * MM, 10 * MM], [0, 10 * MM]]


def test_slice_rectangle_vertically_gives_two_rectangles(tmp_path):
    out = core({"op": "slice", "boundary_nm": SQUARE, "line_nm": [[4 * MM, -MM], [4 * MM, 11 * MM]]}, tmp_path)
    # Line points up: left = x < 4 mm, right = x > 4 mm.
    assert out["left"]["rectangle_nm"] == [0, 0, 4 * MM, 10 * MM]
    assert out["right"]["rectangle_nm"] == [4 * MM, 0, 10 * MM, 10 * MM]


def test_slice_diagonal_gives_two_triangles_with_full_area(tmp_path):
    out = core({"op": "slice", "boundary_nm": SQUARE, "line_nm": [[0, 0], [10 * MM, 10 * MM]]}, tmp_path)
    assert out["left"]["shape_kind"] == out["right"]["shape_kind"] == "polygon"
    assert len(out["left"]["boundary_nm"]) == len(out["right"]["boundary_nm"]) == 3
    assert out["left"]["area_mm2"] + out["right"]["area_mm2"] == pytest.approx(100.0)


def test_slice_concave_room_crossed_twice_is_allowed(tmp_path):
    ell = [[0, 0], [10 * MM, 0], [10 * MM, 4 * MM], [4 * MM, 4 * MM], [4 * MM, 10 * MM], [0, 10 * MM]]
    out = core({"op": "slice", "boundary_nm": ell, "line_nm": [[2 * MM, -MM], [2 * MM, 11 * MM]]}, tmp_path)
    assert out["left"]["rectangle_nm"] == [0, 0, 2 * MM, 10 * MM]
    assert out["right"]["area_mm2"] == pytest.approx(44.0)  # L of 64 mm2 minus the 20 mm2 strip


@pytest.mark.parametrize("line,code", [
    ([[20 * MM, 0], [20 * MM, MM]], "ROOM_SLICE_LINE_MISSES_ROOM"),
    ([[MM, MM], [MM, MM]], "ROOM_SLICE_LINE_INVALID"),
])
def test_slice_refusals(tmp_path, line, code):
    assert core({"op": "slice", "boundary_nm": SQUARE, "line_nm": line}, tmp_path)["error"].startswith(code)


def test_slice_line_crossing_four_times_is_refused(tmp_path):
    you = [[0, 0], [10 * MM, 0], [10 * MM, 10 * MM], [7 * MM, 10 * MM], [7 * MM, 3 * MM], [3 * MM, 3 * MM], [3 * MM, 10 * MM], [0, 10 * MM]]
    assert core({"op": "slice", "boundary_nm": you, "line_nm": [[-MM, 5 * MM], [11 * MM, 5 * MM]]}, tmp_path)["error"].startswith("ROOM_SLICE_MULTIPLE_PIECES")


def resource(address, kind, spec, **extra):
    row = {"schema": "org.etch.pcb-resource", "version": "2.0.0", "address": address, "resource_type": kind,
           "ownership": "observe", "spec": spec, "altium": {"object_kind": "x", "round_trip_required": True, "properties": {}}}
    row.update(extra)
    return row


def bundle():
    cls = resource("pcb/class/a", "class", {"name": "PWR", "class_kind": "component", "member_addresses": ["pcb/component/u1"], "generated": False})
    cls["altium"]["properties"]["native_member_kind"] = 1
    room = resource("pcb/room/r", "room", {"name": "PWR", "component_class_address": "pcb/class/a", "boundary_nm": [[0, 0], [1, 0], [1, 1], [0, 1]],
                                           "shape_kind": "rectangle", "rectangle_nm": [0, 0, 1, 1], "priority": 1})
    room["altium"]["properties"]["native_rule_kind"] = 7
    return {"classes": [cls], "rooms": [room],
            "components": [resource("pcb/component/u1", "component", {"designator": "U1"}),
                           resource("pcb/component/c1", "component", {"designator": "C1"})]}


def edit(name, action, cls, rect):
    x1, y1, x2, y2 = rect
    return {"name": name, "action": action, "component_class": cls, "boundary_nm": [[x1, y1], [x2, y1], [x2, y2], [x1, y2]],
            "shape_kind": "rectangle", "rectangle_nm": list(rect), "constraint_layer_id": 1, "constraint_layer_name": "eV6_TopLayer",
            "confinement_style": 0, "lock_components": False, "enabled": True}


def test_apply_room_plan_updates_shape_and_creates_room_and_class():
    data = bundle()
    plan = {"schema": "org.etch.pcb-room-plan", "status": "planned",
            "rooms": [edit("PWR", "update", "PWR", (0, 0, 5, 9)), edit("AUX", "create", "AUX", (5, 0, 9, 9))],
            "component_classes": [{"name": "AUX", "action": "create", "members": ["C1"]}]}
    touched = apply_room_plan(data, plan)
    assert touched == {"classes": [mint("pcb/class/", "component:AUX")], "rooms": ["pcb/room/r", mint("pcb/room/", "AUX")]}
    assert data["rooms"][0]["spec"]["rectangle_nm"] == [0, 0, 5, 9] and data["rooms"][0]["ownership"] == "managed"
    new_class = data["classes"][1]
    assert new_class["spec"]["member_addresses"] == ["pcb/component/c1"]
    assert new_class["altium"]["properties"]["native_member_kind"] == 1
    new_room = data["rooms"][1]["spec"]
    assert new_room["membership_rule"] == {"scope1": "InComponentClass('AUX')", "scope2": "All", "component_class_address": new_class["address"]}
    assert new_room["priority"] == 1 and data["rooms"][0]["spec"]["priority"] == 2 and new_room["locked"] is False and new_room["rule_addresses"] == []
    assert data["rooms"][1]["altium"]["properties"]["native_rule_kind"] == 7


def test_create_shifts_untouched_existing_rooms():
    data = bundle()
    plan = {"schema": "org.etch.pcb-room-plan", "status": "planned",
            "rooms": [edit("AUX", "create", "AUX", (5, 0, 9, 9))],
            "component_classes": [{"name": "AUX", "action": "create", "members": ["C1"]}]}
    touched = apply_room_plan(data, plan)
    assert touched["rooms"] == ["pcb/room/r", mint("pcb/room/", "AUX")]
    assert [row["spec"]["priority"] for row in data["rooms"]] == [2, 1]
    assert data["rooms"][0]["ownership"] == "managed" and data["rooms"][0]["spec"]["rectangle_nm"] == [0, 0, 1, 1]


def native_room_priorities(observed_rooms, created_addresses):
    """The native room writer (DesignPcbStateActions.ApplyRooms): room resources in ordinal address order; each create
    lands at priority 1 and moves every other confinement rule down one place (live, 2026-12-09)."""
    priorities = {row["address"]: row["spec"]["priority"] for row in observed_rooms}
    for address in sorted(created_addresses):
        priorities = {key: value + 1 for key, value in priorities.items()}
        priorities[address] = 1
    return priorities


@pytest.mark.parametrize("existing", [0, 1])
def test_multi_room_create_priorities_follow_the_native_create_order(existing):
    # BENCH1R-2C job 51367693: 4 rooms in one apply; the native writer created TOP first (lowest address), so TOP ended
    # at 4 while the edit-order model predicted 1 (ROOM_PRIORITY_UNACHIEVABLE).
    data = bundle()
    if not existing:
        data["rooms"] = []
    observed = copy.deepcopy(data["rooms"])
    names = ["MCU", "POWER", "R_U1", "TOP"]
    data["components"] += [resource(f"pcb/component/{name.lower()}", "component", {"designator": f"X_{name}"}) for name in names]
    declared = {"schema": "org.etch.pcb-room-plan", "status": "planned",
                "rooms": [edit(name, "create", f"C_{name}", (index, 0, index + 1, 1)) for index, name in enumerate(names)],
                "component_classes": [{"name": f"C_{name}", "action": "create", "members": [f"X_{name}"]} for name in names]}
    plan = bind_rooms(data, declared)
    assert [row["action"] for row in plan["rooms"]] == ["create"] * 4
    apply_room_plan(data, plan)
    expected = native_room_priorities(observed, [mint("pcb/room/", name) for name in names])
    assert {row["address"]: row["spec"]["priority"] for row in data["rooms"]} == expected
    assert expected[mint("pcb/room/", "TOP")] == 4 and expected[mint("pcb/room/", "R_U1")] == 1
    if existing:
        assert expected["pcb/room/r"] == 5
    assert bind_rooms(data, declared)["status"] == "no-change"


@pytest.mark.parametrize("existing", [0, 1])
def test_created_rooms_converge_on_the_host_rule_kind(existing):
    # BENCH1R-2E job b6be453d: 4 creates on a 0-room board had no donor room, so the desired native_rule_kind was null;
    # the host read back its own confinement kind and the second plan blocked every new room (DESIGN_CONVERGENCE_FAILED).
    from etch_for_altium.design_plan import _changes
    host_kind = 22  # stand-in readback value; the host derives the kind at runtime
    data = bundle()
    if not existing:
        data["rooms"] = []
    names = ["MCU", "POWER", "R_U1", "TOP"]
    data["components"] += [resource(f"pcb/component/{name.lower()}", "component", {"designator": f"X_{name}"}) for name in names]
    declared = {"schema": "org.etch.pcb-room-plan", "status": "planned",
                "rooms": [edit(name, "create", f"C_{name}", (index, 0, index + 1, 1)) for index, name in enumerate(names)],
                "component_classes": [{"name": f"C_{name}", "action": "create", "members": [f"X_{name}"]} for name in names]}
    apply_room_plan(data, bind_rooms(data, declared))
    created = {mint("pcb/room/", name) for name in names}
    for row in data["rooms"]:
        if row["address"] not in created:
            continue
        observed = copy.deepcopy(row)
        observed["altium"]["properties"].update(native_rule_kind=host_kind, native_unique_id="etch:" + row["address"],
                                                native_storage={"rule": "stand-in"})
        assert _changes(observed, row) == [], row["address"]
    if existing:
        assert data["rooms"][0]["altium"]["properties"]["native_rule_kind"] == 7


@pytest.mark.parametrize("plan,message", [
    ({"schema": "other", "status": "planned"}, "not a pcb.room.plan"),
    ({"schema": "org.etch.pcb-room-plan", "status": "no-change"}, "nothing to apply"),
    ({"schema": "org.etch.pcb-room-plan", "status": "planned", "rooms": [edit("NEW", "update", "PWR", (0, 0, 1, 1))]}, "missing"),
    ({"schema": "org.etch.pcb-room-plan", "status": "planned", "rooms": [edit("PWR", "create", "PWR", (0, 0, 1, 1))]}, "already exists"),
    ({"schema": "org.etch.pcb-room-plan", "status": "planned", "component_classes": [{"name": "X", "members": ["R9"]}]}, "without a component"),
    ({"schema": "org.etch.pcb-room-plan", "status": "planned", "component_classes": [{"name": "pwr", "members": ["U1"]}]}, "already exists"),
])
def test_apply_room_plan_refusals(plan, message):
    with pytest.raises(ValueError, match=message):
        apply_room_plan(bundle(), plan)


# Slice membership (ROOMS4): the members right of the line leave the old component class, an emptied old class is
# removed with its room (default) or kept, and a re-plan of an applied slice is empty.
def classes(tmp_path, old, new, right, **extra):
    data = {"op": "slice-classes", "old_class": "PWR", "old_members": old, "new_class": "AUX", "new_members": new,
            "right_members": right, **extra}
    return core(data, tmp_path)


def test_slice_moves_right_members_out_of_the_old_class(tmp_path):
    out = classes(tmp_path, ["U1", "C1", "C2"], None, ["C2"])
    assert out["component_classes"] == [
        {"name": "AUX", "action": "create", "members": ["C2"]},
        {"name": "PWR", "action": "update", "members": ["C1", "U1"], "add": [], "remove": ["C2"]}]
    assert out["emptied_component_class"] is None


def test_slice_emptied_old_class_is_removed_by_default_and_reported(tmp_path):
    out = classes(tmp_path, ["U1", "C1"], None, ["C1", "U1"])
    assert out["component_classes"][1] == {"name": "PWR", "action": "remove", "members": [], "add": [], "remove": ["C1", "U1"]}
    assert out["emptied_component_class"] == "PWR" and out["empty_class"] == "remove"


def test_slice_emptied_old_class_is_kept_on_request(tmp_path):
    out = classes(tmp_path, ["U1"], None, ["U1"], empty_class="keep")
    assert out["component_classes"][1] == {"name": "PWR", "action": "update", "members": [], "add": [], "remove": ["U1"]}
    assert out["emptied_component_class"] == "PWR" and out["empty_class"] == "keep"


def test_slice_replan_after_apply_has_no_class_edits(tmp_path):
    assert classes(tmp_path, ["U1"], ["C2"], [])["component_classes"] == []


def test_slice_replan_repairs_members_left_in_the_old_class(tmp_path):
    out = classes(tmp_path, ["U1", "C2"], ["C2"], ["C2"])
    assert out["component_classes"] == [{"name": "PWR", "action": "update", "members": ["U1"], "add": [], "remove": ["C2"]}]


def test_slice_existing_new_class_gains_the_moved_members(tmp_path):
    out = classes(tmp_path, ["U1", "C1"], ["C9"], ["C1"])
    assert out["component_classes"][0] == {"name": "AUX", "action": "update", "members": ["C1", "C9"], "add": ["C1"], "remove": []}


@pytest.mark.parametrize("extra,code", [({"empty_class": "drop"}, "ROOM_EMPTY_CLASS_INVALID"),
                                        ({"new_class": "pwr"}, "ROOM_SLICE_SAME_CLASS")])
def test_slice_class_refusals(tmp_path, extra, code):
    assert classes(tmp_path, ["U1"], None, ["U1"], **extra)["error"].startswith(code)


@pytest.mark.parametrize("boundary,expected", [
    ([[0, 0], [4 * MM, 0], [4 * MM, 10 * MM], [0, 10 * MM]], True),   # the left piece of an applied vertical slice at x=4
    (SQUARE, False),                                                   # the line still cuts the room
])
def test_slice_already_applied_detection(tmp_path, boundary, expected):
    # line x=4 upwards: left of the direction is x < 4
    out = core({"op": "slice-check", "boundary_nm": boundary, "line_nm": [[4 * MM, -MM], [4 * MM, 11 * MM]]}, tmp_path)
    assert out["already_sliced"] is expected


# ROOMS4-FIX1 (live defects of ROOMS4-LIVE1): an off-lattice line, a re-plan after empty_class=keep, an unknown room.
@pytest.mark.parametrize("edge,expected", [
    (4 * MM + 1, True),    # Altium snapped the old room edge 1 nm past the line (x=19750000 -> 19750001 live)
    (4 * MM + 2, True),    # still inside one 2.54 nm coordinate step
    (4 * MM + 3, False),   # beyond one step: the line still cuts the room
    (4 * MM - 1, True),
])
def test_slice_already_applied_tolerates_one_lattice_step(tmp_path, edge, expected):
    boundary = [[0, 0], [edge, 0], [edge, 10 * MM], [0, 10 * MM]]
    out = core({"op": "slice-check", "boundary_nm": boundary, "line_nm": [[4 * MM, -MM], [4 * MM, 11 * MM]]}, tmp_path)
    assert out["already_sliced"] is expected


def replan(tmp_path, **state):
    data = {"op": "slice-replan", "new_room_bound": True, "old_room_exists": True, "line_clears_room": True,
            "old_class_members": 3, **state}
    return core(data, tmp_path)


@pytest.mark.parametrize("state,decision,reason", [
    ({}, "plan", "room-left-of-line"),                                    # applied slice: only missing class edits
    ({"old_class_members": 0}, "no-change", "old-class-empty"),           # re-plan after empty_class=keep
    ({"old_room_exists": False}, "no-change", "room-removed"),            # default remove dropped the old room
    ({"old_room_exists": False, "new_room_bound": False}, "room-not-found", None),  # unknown room, nothing sliced
    ({"line_clears_room": False}, "name-taken", None),                    # new room exists, line still cuts
    ({"new_room_bound": False, "line_clears_room": None, "old_class_members": 0}, "plan", None),  # first slice
])
def test_slice_replan_decision(tmp_path, state, decision, reason):
    out = replan(tmp_path, **state)
    assert out["decision"] == decision and out["already_sliced"] == reason


def test_apply_room_plan_moves_members_between_classes():
    data = bundle()
    data["classes"][0]["spec"]["member_addresses"] = ["pcb/component/c1", "pcb/component/u1"]
    plan = {"schema": "org.etch.pcb-room-plan", "status": "planned",
            "rooms": [edit("PWR", "update", "PWR", (0, 0, 5, 9)), edit("AUX", "create", "AUX", (5, 0, 9, 9))],
            "component_classes": [{"name": "AUX", "action": "create", "members": ["C1"]},
                                  {"name": "PWR", "action": "update", "members": ["U1"], "add": [], "remove": ["C1"]}]}
    touched = apply_room_plan(data, plan)
    assert data["classes"][0]["spec"]["member_addresses"] == ["pcb/component/u1"] and data["classes"][0]["ownership"] == "managed"
    assert "pcb/class/a" in touched["classes"]


def test_apply_room_plan_removes_emptied_room_and_class():
    data = bundle()
    plan = {"schema": "org.etch.pcb-room-plan", "status": "planned",
            "rooms": [{"name": "PWR", "action": "remove", "component_class": "PWR"}, edit("AUX", "create", "AUX", (5, 0, 9, 9))],
            "component_classes": [{"name": "AUX", "action": "create", "members": ["U1"]},
                                  {"name": "PWR", "action": "remove", "members": [], "add": [], "remove": ["U1"]}]}
    touched = apply_room_plan(data, plan)
    assert [row["spec"]["name"] for row in data["rooms"]] == ["AUX"] and data["rooms"][0]["spec"]["priority"] == 1
    assert [row["spec"]["name"] for row in data["classes"]] == ["AUX"]
    assert "pcb/room/r" in touched["rooms"] and "pcb/class/a" in touched["classes"]


def test_apply_room_plan_refuses_removing_a_class_a_room_still_uses():
    plan = {"schema": "org.etch.pcb-room-plan", "status": "planned",
            "component_classes": [{"name": "PWR", "action": "remove", "members": [], "add": [], "remove": ["U1"]}]}
    with pytest.raises(ValueError, match="still bound"):
        apply_room_plan(bundle(), plan)


# ---- op=arrange: rooms (with their members, moved rigidly) packed outside the board or inside a region ----
LAT = 2540  # deltas are whole multiples of 1000 Altium coords, so translated vertices stay on the lattice


def arrange(tmp_path, items, **extra):
    data = {"op": "arrange", "items": [{"name": n, "box_nm": list(b)} for n, b in items], "spacing_nm": MM}
    data.update(extra)
    return core(data, tmp_path)


def boxes_after(out, items):
    by = {p["name"]: p for p in out["placements"]}
    return {n: [b[0] + by[n]["delta_nm"][0], b[1] + by[n]["delta_nm"][1], b[2] + by[n]["delta_nm"][0], b[3] + by[n]["delta_nm"][1]]
            for n, b in items}


def disjoint(a, b, gap):
    return a[2] + gap <= b[0] or b[2] + gap <= a[0] or a[3] + gap <= b[1] or b[3] + gap <= a[1]


ITEMS = [("A", (0, 0, 10 * MM, 5 * MM)), ("B", (2 * MM, 1 * MM, 8 * MM, 9 * MM)), ("C", (-5 * MM, -5 * MM, 15 * MM, 1 * MM))]
BOARD = [0, 0, 30 * MM, 20 * MM]


def test_arrange_outside_board_no_overlap_spacing_and_clear_of_board(tmp_path):
    out = arrange(tmp_path, ITEMS, board_nm=BOARD)
    assert out["op"] == "arrange" and len(out["placements"]) == 3
    after = boxes_after(out, ITEMS)
    names = [n for n, _ in ITEMS]
    for i, a in enumerate(names):
        assert after[a][0] >= BOARD[2] + MM, a
        assert all(d % LAT == 0 for d in next(p for p in out["placements"] if p["name"] == a)["delta_nm"])
        for b in names[i + 1:]:
            assert disjoint(after[a], after[b], MM), (a, b)


def test_arrange_inside_region_stays_inside(tmp_path):
    region = [100 * MM, 100 * MM, 140 * MM, 140 * MM]
    out = arrange(tmp_path, ITEMS, region_nm=region)
    for name, box in boxes_after(out, ITEMS).items():
        assert region[0] <= box[0] and box[2] <= region[2] and region[1] <= box[1] and box[3] <= region[3], name


def test_arrange_row_layout_is_one_row(tmp_path):
    out = arrange(tmp_path, ITEMS, board_nm=BOARD, layout="row")
    after = boxes_after(out, ITEMS)
    bottoms = [box[1] for box in after.values()]
    assert max(bottoms) - min(bottoms) < LAT  # one row; each room snaps up by less than one lattice step


def test_arrange_is_idempotent(tmp_path):
    first = arrange(tmp_path, ITEMS, board_nm=BOARD)
    moved = [(n, tuple(b)) for n, b in boxes_after(first, ITEMS).items()]
    second = arrange(tmp_path, moved, board_nm=BOARD)
    assert all(p["delta_nm"] == [0, 0] for p in second["placements"])


@pytest.mark.parametrize("extra,code", [
    ({"region_nm": [0, 0, 5 * MM, 5 * MM]}, "ROOM_ARRANGE_REGION_TOO_SMALL"),
    ({}, "ROOM_ARRANGE_TARGET_REQUIRED"),
    ({"board_nm": BOARD, "layout": "spiral"}, "ROOM_ARRANGE_LAYOUT_INVALID"),
    ({"board_nm": BOARD, "spacing_nm": -1}, "ROOM_ARRANGE_SPACING_INVALID"),
])
def test_arrange_refusals(tmp_path, extra, code):
    data = {"op": "arrange", "items": [{"name": n, "box_nm": list(b)} for n, b in ITEMS], "spacing_nm": MM}
    data.update(extra)
    assert code in core(data, tmp_path)["error"]


def test_arrange_refuses_overlap_with_an_unarranged_obstacle(tmp_path):
    out = arrange(tmp_path, ITEMS, region_nm=[100 * MM, 100 * MM, 140 * MM, 140 * MM], obstacles_nm=[[90 * MM, 90 * MM, 150 * MM, 150 * MM]])
    assert "ROOM_ARRANGE_OVERLAP" in out["error"]


def test_apply_room_plan_arrange_moves_room_and_members():
    data = bundle()
    data["components"][0]["spec"].update({"at_nm": [5, 5], "rotation_udeg": 0})
    plan = {"schema": "org.etch.pcb-room-plan", "status": "planned", "op": "arrange",
            "rooms": [edit("PWR", "update", "PWR", (100, 0, 101, 1))], "component_classes": [],
            "moves": [{"designator": "U1", "from": {"at_nm": [5, 5], "rotation_udeg": 0}, "to": {"at_nm": [105, 5], "rotation_udeg": 0}}]}
    touched = apply_room_plan(data, plan)
    assert touched["components"] == ["pcb/component/u1"]
    assert data["components"][0]["spec"]["at_nm"] == [105, 5] and data["components"][0]["ownership"] == "managed"
    assert data["rooms"][0]["spec"]["rectangle_nm"] == [100, 0, 101, 1]


def test_apply_room_plan_arrange_refuses_a_member_moved_since_the_plan():
    data = bundle()
    data["components"][0]["spec"].update({"at_nm": [7, 7], "rotation_udeg": 0})
    plan = {"schema": "org.etch.pcb-room-plan", "status": "planned", "op": "arrange", "rooms": [], "component_classes": [],
            "moves": [{"designator": "U1", "from": {"at_nm": [5, 5], "rotation_udeg": 0}, "to": {"at_nm": [105, 5], "rotation_udeg": 0}}]}
    with pytest.raises(ValueError, match="moved since the plan"):
        apply_room_plan(data, plan)


def _create_aux(data):
    plan = {"schema": "org.etch.pcb-room-plan", "status": "planned", "rooms": [edit("AUX", "create", "AUX", (5, 0, 9, 9))],
            "component_classes": [{"name": "AUX", "action": "create", "members": ["C1"]}]}
    apply_room_plan(data, plan)
    return next(row for row in data["classes"] if row["spec"]["name"] == "AUX")["altium"]["properties"]["native_member_kind"]


def test_class_create_copies_the_member_kind_the_pull_resolved_by_name():
    data = bundle()
    data["classes"][0]["altium"]["properties"]["native_member_kind"] = 7  # whatever eClassMemberKind_Component reads back
    assert _create_aux(data) == 7


def test_class_create_without_a_donor_falls_back_to_the_sdk_constant_and_logs_it(caplog):
    data = bundle()
    data["classes"][0]["spec"]["class_kind"] = "net"
    with caplog.at_level("WARNING", logger="etch_for_altium.room_edits"):
        assert _create_aux(data) == 1
    assert any("COMPONENT_MEMBER_KIND" in r.getMessage() for r in caplog.records)


def test_class_create_refuses_donors_that_disagree_on_the_member_kind():
    data = bundle()
    other = copy.deepcopy(data["classes"][0])
    other["address"], other["spec"]["name"] = "pcb/class/b", "SIG"
    other["altium"]["properties"]["native_member_kind"] = 2
    data["classes"].append(other)
    with pytest.raises(ValueError, match="native_member_kind"):
        _create_aux(data)
