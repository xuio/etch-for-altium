"""pcb.placement.plan: the SDK-free planner (PlacementPlanCore via ProviderDataCli placement-plan) on synthetic boards:
courtyards never overlap, everything stays inside the room (also an L-shaped one) and off keepouts, origins sit on the
grid, locked and unrequested parts never move, decoupling capacitors land next to their IC pin, the result is
deterministic and the ratsnest gets shorter."""
import json
import subprocess

from providerdata_cli import LAZY_CLI as CLI

MM = 1_000_000


def part(designator, at, pins, size=(2, 1), rotation=0, move=True, locked=False, side="top"):
    """A part with a centred courtyard box size (mm) and pins given as (name, net, dx_mm, dy_mm) at rotation 0."""
    w, h = int(size[0] * MM) // 2, int(size[1] * MM) // 2
    x, y = at[0] * MM, at[1] * MM
    if rotation == 90:   # courtyard and pins turned about the origin
        w, h = h, w
        pins = [(name, net, -dy, dx) for name, net, dx, dy in pins]
    return {"designator": designator, "address": "pcb/component/c-" + designator.lower(), "at_nm": [x, y],
            "rotation_udeg": rotation * 1_000_000, "side": side, "locked": locked, "move": move,
            "courtyard_points_nm": [[x - w, y - h], [x + w, y + h]],
            "pins": [{"pin": name, "net": net, "at_nm": [x + int(dx * MM), y + int(dy * MM)]} for name, net, dx, dy in pins]}


def two_pin(designator, at, a, b, **kw):
    return part(designator, at, [("1", a, -0.5, 0), ("2", b, 0.5, 0)], **kw)


def board(parts, room=(0, 0, 20, 12), **extra):
    x1, y1, x2, y2 = (v * MM for v in room)
    data = {"region": {"kind": "rectangle", "vertices_nm": [[x1, y1], [x2, y1], [x2, y2], [x1, y2]]},
            "board_outline_nm": [[-5 * MM, -5 * MM], [50 * MM, -5 * MM], [50 * MM, 50 * MM], [-5 * MM, 50 * MM]],
            "grid_nm": 500_000, "gap_nm": 0, "components": parts}
    data.update(extra)
    return data


def plan(data, tmp_path):
    path = tmp_path / "input.json"
    path.write_text(json.dumps(data))
    done = subprocess.run(["dotnet", str(CLI), "placement-plan", "--input", str(path)], text=True, capture_output=True)
    assert done.returncode in (0, 2), done.stderr
    return json.loads(done.stdout) if done.returncode == 0 else {"error": done.stderr.strip()}


def scrambled():
    """An LDO with input/output caps, a connector and two resistors, all piled up outside the room."""
    return [
        part("U1", (40, 40), [("1", "VIN", -1, -0.95), ("2", "GND", 0, -0.95), ("3", "VOUT", 1, -0.95), ("4", "GND", 0, 0.95)], size=(4, 3.5)),
        two_pin("C1", (41, 41), "VIN", "GND"),
        two_pin("C2", (42, 42), "VOUT", "GND"),
        part("J1", (43, 43), [("1", "VIN", 0, -1), ("2", "GND", 0, 1)], size=(3, 4)),
        two_pin("R1", (44, 44), "VOUT", "FB"),
        two_pin("R2", (45, 45), "FB", "GND"),
    ]


def boxes(result, data):
    """World courtyard boxes after the plan (moved parts at their new pose, others where they were)."""
    moved = {move["designator"]: move["to"] for move in result["moves"]}
    out = {}
    for p in data["components"]:
        (cx1, cy1), (cx2, cy2) = p["courtyard_points_nm"]
        ox, oy = p["at_nm"]
        rel = [cx1 - ox, cy1 - oy, cx2 - ox, cy2 - oy]
        to = moved.get(p["designator"])
        if to is None:
            out[p["designator"]] = [cx1, cy1, cx2, cy2]
            continue
        nx, ny = to["at_nm"]
        turn = (to["rotation_udeg"] - p["rotation_udeg"]) % 360_000_000 // 90_000_000
        for _ in range(turn):
            rel = [-rel[3], rel[0], -rel[1], rel[2]]
        out[p["designator"]] = [rel[0] + nx, rel[1] + ny, rel[2] + nx, rel[3] + ny]
    return out


def overlap(a, b):
    return a[0] < b[2] and b[0] < a[2] and a[1] < b[3] and b[1] < a[3]


def test_plan_places_everything_inside_without_overlap_on_grid(tmp_path):
    data = board(scrambled())
    result = plan(data, tmp_path)
    assert result["status"] == "planned" and len(result["moves"]) == 6
    placed = boxes(result, data)
    names = sorted(placed)
    for i, a in enumerate(names):
        assert 0 <= placed[a][0] and placed[a][2] <= 20 * MM and 0 <= placed[a][1] and placed[a][3] <= 12 * MM, a
        for b in names[i + 1:]:
            assert not overlap(placed[a], placed[b]), (a, b)
    for move in result["moves"]:
        assert all(v % 500_000 == 0 for v in move["to"]["at_nm"])
        assert move["to"]["rotation_udeg"] % 90_000_000 == 0
    score = result["score"]
    assert score["overlaps_after"] == 0 and score["outside_region_after"] == 0
    assert score["overlaps_before"] > 0 and score["ratsnest_after_mm"] < score["ratsnest_before_mm"]


def test_decoupling_caps_sit_next_to_their_ic_pin(tmp_path):
    data = board(scrambled())
    result = plan(data, tmp_path)
    assert {(d["capacitor"], d["ic"], d["net"]) for d in result["decoupling"]} == {("C1", "U1", "VIN"), ("C2", "U1", "VOUT")}
    placed = boxes(result, data)
    u1 = placed["U1"]
    for cap in ("C1", "C2"):
        c = placed[cap]
        gap_x = max(0, c[0] - u1[2], u1[0] - c[2])
        gap_y = max(0, c[1] - u1[3], u1[1] - c[3])
        assert gap_x + gap_y <= 1.5 * MM, (cap, gap_x, gap_y)


def test_locked_and_unrequested_parts_never_move_and_stay_obstacles(tmp_path):
    parts = scrambled()
    parts[3] = part("J1", (2, 6), [("1", "VIN", 0, -1), ("2", "GND", 0, 1)], size=(3, 4), locked=True)
    parts.append(part("X1", (10, 6), [("1", "VIN", 0, 0)], size=(4, 4), move=False))
    data = board(parts)
    result = plan(data, tmp_path)
    moved = {move["designator"] for move in result["moves"]}
    assert "J1" not in moved and "X1" not in moved and result["locked_not_moved"] == ["J1"]
    placed = boxes(result, data)
    for name in moved:
        assert not overlap(placed[name], placed["J1"]) and not overlap(placed[name], placed["X1"]), name


def test_l_shaped_room_and_keepout_are_respected(tmp_path):
    room = [[0, 0], [20 * MM, 0], [20 * MM, 6 * MM], [8 * MM, 6 * MM], [8 * MM, 14 * MM], [0, 14 * MM]]
    keepout = [12 * MM, 0, 14 * MM, 6 * MM]
    data = board(scrambled(), keepouts_nm=[keepout])
    data["region"] = {"kind": "room", "vertices_nm": room}
    result = plan(data, tmp_path)
    assert result["status"] == "planned"
    for name, box in boxes(result, data).items():
        in_low = box[0] >= 0 and box[2] <= 20 * MM and box[1] >= 0 and box[3] <= 6 * MM
        in_left = box[0] >= 0 and box[2] <= 8 * MM and box[1] >= 0 and box[3] <= 14 * MM
        assert in_low or in_left, (name, box)
        assert not overlap(box, keepout), name


def test_gap_is_kept_between_courtyards(tmp_path):
    data = board(scrambled(), gap_nm=500_000)
    result = plan(data, tmp_path)
    placed = boxes(result, data)
    names = sorted(placed)
    for i, a in enumerate(names):
        for b in names[i + 1:]:
            grown = [placed[a][0] - 500_000, placed[a][1] - 500_000, placed[a][2] + 500_000, placed[a][3] + 500_000]
            assert not overlap(grown, placed[b]), (a, b)


def test_deterministic_and_independent_of_input_order(tmp_path):
    data = board(scrambled())
    first = plan(data, tmp_path)
    again = plan(data, tmp_path)
    shuffled = board(list(reversed(scrambled())))
    third = plan(shuffled, tmp_path)
    assert first == again
    assert first["moves"] == third["moves"]


def test_replan_of_the_result_is_stable(tmp_path):
    data = board(scrambled())
    result = plan(data, tmp_path)
    placed = boxes(result, data)
    moved = {move["designator"]: move["to"] for move in result["moves"]}
    again = []
    for p in data["components"]:
        to = moved[p["designator"]]
        q = json.loads(json.dumps(p))
        q["at_nm"] = to["at_nm"]
        q["rotation_udeg"] = to["rotation_udeg"]
        box = placed[p["designator"]]
        q["courtyard_points_nm"] = [[box[0], box[1]], [box[2], box[3]]]
        turn = (to["rotation_udeg"] - p["rotation_udeg"]) % 360_000_000 // 90_000_000
        for pin in q["pins"]:
            rx, ry = pin["at_nm"][0] - p["at_nm"][0], pin["at_nm"][1] - p["at_nm"][1]
            for _ in range(turn):
                rx, ry = -ry, rx
            pin["at_nm"] = [to["at_nm"][0] + rx, to["at_nm"][1] + ry]
        again.append(q)
    second = plan(board(again), tmp_path)
    assert second["status"] == "no-change" and second["moves"] == [], (second["moves"], second["score"], result["score"])
    assert second["score"]["overlaps_after"] == 0


def test_too_small_room_is_infeasible_and_moves_nothing(tmp_path):
    result = plan(board(scrambled(), room=(0, 0, 6, 5)), tmp_path)
    assert result["status"] == "infeasible" and result["moves"] == [] and result["unplaced"]


def test_missing_region_and_bad_grid_are_refused(tmp_path):
    data = board(scrambled())
    del data["region"]
    assert plan(data, tmp_path)["error"].startswith("PLACEMENT_REGION_REQUIRED")
    assert plan(board(scrambled(), grid_nm=0), tmp_path)["error"].startswith("PLACEMENT_PARAMETERS_INVALID")


def test_grid_origin_offsets_the_lattice(tmp_path):
    result = plan(board(scrambled(), grid_origin_nm=[250_000, 250_000]), tmp_path)
    for move in result["moves"]:
        assert all((v - 250_000) % 500_000 == 0 for v in move["to"]["at_nm"])


def test_connector_goes_to_the_room_edge(tmp_path):
    data = board(scrambled())
    placed = boxes(plan(data, tmp_path), data)
    j1 = placed["J1"]
    edge = min(j1[0], 20 * MM - j1[2], j1[1], 12 * MM - j1[3])
    assert edge <= 500_000, edge


def test_decoupling_prefers_an_ic_of_the_same_plan(tmp_path):
    parts = scrambled()
    parts.append(part("U9", (30, 30), [(str(i), "VOUT" if i == 1 else "N%d" % i, 0, 0) for i in range(1, 9)], size=(5, 5), move=False))
    result = plan(board(parts), tmp_path)
    assert {d["capacitor"]: d["ic"] for d in result["decoupling"]} == {"C1": "U1", "C2": "U1"}


def test_moves_land_in_a_pulled_bundle_and_stale_poses_are_refused():
    import pytest
    from etch_for_altium.placement_moves import apply_placement_moves
    cols = {"components": [{"address": "pcb/component/c-u1", "ownership": "observe",
                            "spec": {"designator": "U1", "at_nm": [1, 2], "rotation_udeg": 0}}]}
    plan_result = {"schema": "org.etch.pcb-placement-plan", "status": "planned", "moves": [
        {"designator": "U1", "from": {"at_nm": [1, 2], "rotation_udeg": 0}, "to": {"at_nm": [5, 6], "rotation_udeg": 90_000_000}}]}
    assert apply_placement_moves(cols, plan_result) == ["U1"]
    assert cols["components"][0]["spec"]["at_nm"] == [5, 6] and cols["components"][0]["ownership"] == "managed"
    with pytest.raises(ValueError, match="moved since the plan"):
        apply_placement_moves(cols, plan_result)
    with pytest.raises(ValueError, match="nothing to apply"):
        apply_placement_moves(cols, {**plan_result, "status": "infeasible"})


def test_a_turned_start_pose_gives_the_same_plan(tmp_path):
    turned = scrambled()
    turned[0] = part("U1", (40, 40), [("1", "VIN", -1, -0.95), ("2", "GND", 0, -0.95), ("3", "VOUT", 1, -0.95), ("4", "GND", 0, 0.95)],
                     size=(4, 3.5), rotation=90)
    first = {m["designator"]: m["to"] for m in plan(board(scrambled()), tmp_path)["moves"]}
    second = {m["designator"]: m["to"] for m in plan(board(turned), tmp_path)["moves"]}
    assert first == second


def test_lattice_rounded_origins_still_count_as_placed(tmp_path):
    data = board(scrambled())
    result = plan(data, tmp_path)
    placed = boxes(result, data)
    moved = {move["designator"]: move["to"] for move in result["moves"]}
    again = []
    for p in data["components"]:
        to = moved[p["designator"]]
        q = json.loads(json.dumps(p))
        turn = (to["rotation_udeg"] - p["rotation_udeg"]) % 360_000_000 // 90_000_000
        for pin in q["pins"]:
            rx, ry = pin["at_nm"][0] - p["at_nm"][0], pin["at_nm"][1] - p["at_nm"][1]
            for _ in range(turn):
                rx, ry = -ry, rx
            pin["at_nm"] = [to["at_nm"][0] + rx + 1, to["at_nm"][1] + ry - 1]
        box = placed[p["designator"]]
        q["at_nm"] = [to["at_nm"][0] + 1, to["at_nm"][1] - 1]   # Altium's lattice rounding
        q["rotation_udeg"] = to["rotation_udeg"]
        q["courtyard_points_nm"] = [[box[0] + 1, box[1] - 1], [box[2] + 1, box[3] - 1]]
        again.append(q)
    assert plan(board(again), tmp_path)["status"] == "no-change"
