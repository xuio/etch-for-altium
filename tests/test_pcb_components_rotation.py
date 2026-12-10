"""pcb.components.rotation.plan: the SDK-free RotationCore (ProviderDataCli components-rotation-plan). Altium's Optimize
Selected Rotations turns each selected part to the rotation with the shortest connections; here every named part tries
the rotations current + k * steps (90 or 45 degrees) about its origin and keeps the one with the smallest ratsnest
length (sum over its netted pins of the distance to the nearest pin of the same net on another part). Ties keep the
current rotation, parts are revisited until nothing changes, so a re-plan after apply finds nothing to do. Locked,
unknown and duplicate parts are refused; the plan hash binds the file hash and the moves."""
import json
import math
import subprocess

from providerdata_cli import LAZY_CLI as CLI

MM = 1_000_000
UDEG = 1_000_000
SHA = "sha256:" + "ab" * 32


def run(data, tmp_path):
    path = tmp_path / "rotation.json"
    path.write_text(json.dumps(data))
    done = subprocess.run(["dotnet", str(CLI), "components-rotation-plan", "--input", str(path)], text=True, capture_output=True)
    assert done.returncode in (0, 2), done.stderr
    return json.loads(done.stdout) if done.returncode == 0 else {"error": done.stderr.strip()}


def comp(designator, x, y, pins, rotation=0, side="top", locked=False):
    """pins: (name, net, dx_mm, dy_mm) at rotation 0; placed at the given rotation (counter-clockwise)."""
    a = math.radians(rotation)
    rows = []
    for name, net, dx, dy in pins:
        rx, ry = dx * math.cos(a) - dy * math.sin(a), dx * math.sin(a) + dy * math.cos(a)
        rows.append({"pin": name, "net": net, "at_nm": [round((x + rx) * MM), round((y + ry) * MM)]})
    return {"designator": designator, "at_nm": [x * MM, y * MM], "rotation_udeg": rotation * UDEG, "side": side,
            "locked": locked, "pins": rows}


TWO_PIN = [("1", "A", -1, 0), ("2", "B", 1, 0)]


def board(r1_rotation=0, **extra):
    data = {"native_sha256": SHA, "designators": ["R1"], "steps": 90, "components": [
        comp("R1", 10, 10, TWO_PIN, r1_rotation),
        comp("U1", 10, 30, [("1", "A", 0, 0)]),
        comp("U2", 10, 0, [("1", "B", 0, 0)]),
        comp("J1", 40, 40, [("1", "", 0, 0)], locked=True),
        comp("C9", 60, 60, [("1", "", -1, 0), ("2", "", 1, 0)], 0)]}
    data.update(extra)
    return data


def test_picks_the_rotation_with_the_shortest_ratsnest(tmp_path):
    plan = run(board(), tmp_path)
    assert plan["schema"] == "etch.pcb.components.rotation.plan/v1"
    assert plan["objective"] == "ratsnest_length" and plan["steps"] == 90 and plan["converged"] is True
    [move] = plan["moves"]
    assert move["designator"] == "R1"
    assert move["from"] == {"at_nm": [10 * MM, 10 * MM], "rotation_udeg": 0, "side": "top"}
    assert move["to"] == {"at_nm": [10 * MM, 10 * MM], "rotation_udeg": 270 * UDEG, "side": "top"}
    [part] = plan["parts"]
    assert part["length_before_nm"] > part["length_after_nm"]
    assert abs(part["length_after_nm"] - 28 * MM) <= 2
    assert plan["plan_hash"].startswith("sha256:") and plan["native_sha256"] == SHA


def test_replan_after_apply_is_empty(tmp_path):
    plan = run(board(r1_rotation=270), tmp_path)
    assert plan["moves"] == [] and plan["parts"][0]["changed"] is False


def test_ties_keep_the_current_rotation(tmp_path):
    plan = run(board(designators=["C9"]), tmp_path)
    assert plan["moves"] == [] and plan["parts"][0]["length_before_nm"] == 0


def test_45_degree_steps_are_allowed_and_other_steps_refused(tmp_path):
    plan = run(board(steps=45), tmp_path)
    assert plan["steps"] == 45 and plan["moves"][0]["to"]["rotation_udeg"] % (45 * UDEG) == 0
    assert run(board(steps=30), tmp_path)["error"].startswith("ROT_STEP_INVALID")
    assert run(board(objective="area"), tmp_path)["error"].startswith("ROT_OBJECTIVE_UNSUPPORTED")


def test_refusals(tmp_path):
    assert run(board(designators=["J1"]), tmp_path)["error"].startswith("ROT_COMPONENT_LOCKED")
    assert run(board(designators=["X7"]), tmp_path)["error"].startswith("ROT_COMPONENT_NOT_FOUND")
    assert run(board(designators=["R1", "R1"]), tmp_path)["error"].startswith("ROT_DESIGNATOR_DUPLICATE")
    assert run(board(designators=[]), tmp_path)["error"].startswith("ROT_DESIGNATORS_REQUIRED")


def test_interacting_parts_converge_and_replan_is_empty(tmp_path):
    data = {"native_sha256": SHA, "designators": ["R1", "R2"], "steps": 90, "components": [
        comp("R1", 0, 0, [("1", "A", -1, 0), ("2", "N", 1, 0)]),
        comp("R2", 5, 5, [("1", "N", -1, 0), ("2", "B", 1, 0)]),
        comp("U1", -10, 0, [("1", "A", 0, 0)]),
        comp("U2", 5, 20, [("1", "B", 0, 0)])]}
    plan = run(data, tmp_path)
    assert plan["converged"] is True and plan["moves"]
    turned = {move["designator"]: move["to"]["rotation_udeg"] // UDEG for move in plan["moves"]}
    after = dict(data, components=[comp(c["designator"], c["at_nm"][0] // MM, c["at_nm"][1] // MM,
                                        {"R1": [("1", "A", -1, 0), ("2", "N", 1, 0)], "R2": [("1", "N", -1, 0), ("2", "B", 1, 0)],
                                         "U1": [("1", "A", 0, 0)], "U2": [("1", "B", 0, 0)]}[c["designator"]],
                                        turned.get(c["designator"], 0)) for c in data["components"]])
    assert run(after, tmp_path)["moves"] == []


def test_plan_hash_binds_file_hash_and_is_deterministic(tmp_path):
    a, b = run(board(), tmp_path), run(board(), tmp_path)
    assert a["plan_hash"] == b["plan_hash"]
    assert run(board(native_sha256="sha256:" + "cd" * 32), tmp_path)["plan_hash"] != a["plan_hash"]
