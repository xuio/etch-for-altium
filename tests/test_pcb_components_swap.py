"""pcb.components.swap.plan: the SDK-free SwapCore (ProviderDataCli components-swap-plan). Altium's Swap Components
exchanges the placement of selected parts; here the declared designators form a cycle (each takes the pose of the next,
the last takes the first's: a pair is a plain swap) and every pose carries location, rotation and side. Locked parts,
unknown, duplicate or too few designators are refused; the plan hash binds the file hash and the moves."""
import json
import subprocess

from providerdata_cli import LAZY_CLI as CLI

MM = 1_000_000
SHA = "sha256:" + "ab" * 32


def run(data, tmp_path):
    path = tmp_path / "swap.json"
    path.write_text(json.dumps(data))
    done = subprocess.run(["dotnet", str(CLI), "components-swap-plan", "--input", str(path)], text=True, capture_output=True)
    assert done.returncode in (0, 2), done.stderr
    return json.loads(done.stdout) if done.returncode == 0 else {"error": done.stderr.strip()}


def comp(designator, x, y, rotation=0, side="top", locked=False):
    return {"designator": designator, "at_nm": [x * MM, y * MM], "rotation_udeg": rotation * 1_000_000, "side": side, "locked": locked}


def board(**extra):
    data = {"native_sha256": SHA, "components": [comp("R1", 10, 10), comp("R2", 20, 10, 90), comp("C1", 30, 5, 180, "bottom"),
                                                  comp("U1", 50, 50, locked=True), comp("R3", 20, 10, 90)]}
    data.update(extra)
    return data


def pose(move, key):
    return (tuple(move[key]["at_nm"]), move[key]["rotation_udeg"], move[key]["side"])


def test_pair_exchanges_location_rotation_and_side(tmp_path):
    plan = run(board(designators=["R1", "C1"]), tmp_path)
    assert plan["schema"] == "org.etch.pcb-components-swap-plan" and plan["native_sha256"] == SHA
    moves = {move["designator"]: move for move in plan["moves"]}
    assert pose(moves["R1"], "to") == ((30 * MM, 5 * MM), 180_000_000, "bottom")
    assert pose(moves["C1"], "to") == ((10 * MM, 10 * MM), 0, "top")
    assert pose(moves["R1"], "from") == pose(moves["C1"], "to")
    assert plan["plan_hash"].startswith("sha256:") and len(plan["plan_hash"]) == 71


def test_three_designators_rotate_as_a_cycle(tmp_path):
    plan = run(board(designators=["R1", "R2", "C1"]), tmp_path)
    moves = {move["designator"]: move for move in plan["moves"]}
    assert pose(moves["R1"], "to") == ((20 * MM, 10 * MM), 90_000_000, "top")
    assert pose(moves["R2"], "to") == ((30 * MM, 5 * MM), 180_000_000, "bottom")
    assert pose(moves["C1"], "to") == ((10 * MM, 10 * MM), 0, "top")
    assert [move["designator"] for move in plan["moves"]] == ["R1", "R2", "C1"]


def test_identical_poses_are_unchanged_not_moved(tmp_path):
    plan = run(board(designators=["R2", "R3"]), tmp_path)
    assert plan["moves"] == [] and plan["unchanged"] == ["R2", "R3"]


def test_refusals(tmp_path):
    assert run(board(designators=["R1", "U1"]), tmp_path)["error"].startswith("SWAP_COMPONENT_LOCKED")
    assert run(board(designators=["R1"]), tmp_path)["error"].startswith("SWAP_TOO_FEW_DESIGNATORS")
    assert run(board(designators=["R1", "R1"]), tmp_path)["error"].startswith("SWAP_DESIGNATOR_DUPLICATE")
    assert run(board(designators=["R1", "Q9"]), tmp_path)["error"].startswith("SWAP_COMPONENT_NOT_FOUND")
    assert run(board(designators=["R1", "R2"], native_sha256=""), tmp_path)["error"].startswith("SWAP_INPUT_INVALID")


def test_plan_hash_binds_file_and_moves_and_is_deterministic(tmp_path):
    first = run(board(designators=["R1", "C1"]), tmp_path)
    assert run(board(designators=["R1", "C1"]), tmp_path)["plan_hash"] == first["plan_hash"]
    other_file = run(board(designators=["R1", "C1"], native_sha256="sha256:" + "cd" * 32), tmp_path)
    reversed_cycle = run(board(designators=["C1", "R1"]), tmp_path)
    assert other_file["plan_hash"] != first["plan_hash"]
    assert {m["designator"]: pose(m, "to") for m in reversed_cycle["moves"]} == {m["designator"]: pose(m, "to") for m in first["moves"]}
