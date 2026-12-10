"""H182 item 3 auto checkpoints: every clean copper step keeps a checkpoint (board sha + state copy) beside the state
file; rollback-copper restores board copper and state together, hash-verified, and refuses a dirty board unless forced."""
import copy
import hashlib
import json
from pathlib import Path

import pytest

from etch_for_altium import copper_apply, copper_checkpoint
from etch_for_altium.copper_ir import plan
from test_copper_apply import NM, RefusedError, resources, track, via
from test_copper_iterative import PATH, DrcBridge

BOARD = {"A": [track(0, 0, 200 * NM, 0, width=12 * NM)], "C": [track(0, 50 * NM, 50 * NM, 50 * NM, width=12 * NM)]}
WIDE = 12 * NM


def board_with(**nets):
    out = copy.deepcopy(BOARD)
    out.update(nets)
    return out


class KeepBridge(DrcBridge):
    """The native rollback copies the backup (File.Copy) and keeps it; the base fake pops it."""

    def call(self, action, params):
        if action == copper_apply.NATIVE_ACTION and "rollback_backup" in params:
            self.calls.append((action, copy.deepcopy(params)))
            if params["expected_sha256"] != self.sha():
                raise RefusedError(409, "NATIVE_STATE_STALE")
            saved = self.backups[params["rollback_backup"]]
            if hashlib.sha256(json.dumps(saved, sort_keys=True).encode()).hexdigest() != params["restore_sha256"]:
                raise RefusedError(409, "COPPER_ROLLBACK_BACKUP_MISMATCH")
            self.board = copy.deepcopy(saved)
            return {"status": "rolled_back", "restored_sha256": self.sha()}
        return super().call(action, params)


def sha_file(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def step(bridge, desired_board, tmp_path, **kw):
    """pull -> plan-copper -> apply-copper (report mode) against the current fake board and state file."""
    state = tmp_path / "state.json"
    last = json.loads(state.read_text()) if state.exists() else resources(BOARD)
    p = plan(resources(desired_board), resources(bridge.board), last)
    return copper_apply.apply(bridge, PATH, p, p["plan_hash"], resources(desired_board), last_applied=last,
                              state_path=str(state), work_dir=str(tmp_path / "work"), **kw)


def store(tmp_path):
    return json.loads((tmp_path / "state.json.checkpoints" / "index.json").read_text())


def test_clean_apply_writes_a_checkpoint(tmp_path):
    bridge = KeepBridge(BOARD)
    receipt = step(bridge, board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE), via(0, 80 * NM)]), tmp_path)
    assert receipt["status"] == "applied" and receipt["drc"]["blocking_count"] == 0
    ck = receipt["checkpoint"]
    assert ck["status"] == "written" and ck["board_sha256"] == bridge.sha()
    assert ck["state_sha256"] == sha_file(tmp_path / "state.json") and ck["step"] == "apply"
    index = store(tmp_path)
    assert [c["id"] for c in index["checkpoints"]] == [ck["id"]] and index["board_path"] == PATH
    assert index["board_sha256"] == bridge.sha()
    assert sha_file(index["checkpoints"][0]["state_copy"]) == ck["state_sha256"]


def test_blocking_apply_writes_no_checkpoint(tmp_path):
    bridge = KeepBridge(BOARD)
    receipt = step(bridge, board_with(B=[track(0, 0, 0, 80 * NM)]), tmp_path)   # 10 nm < 11 nm: one Width row
    assert receipt["status"] == "applied" and receipt["drc"]["blocking_count"] == 1
    assert receipt["checkpoint"] == {"status": "skipped", "reason": "blocking_drc"}
    index = store(tmp_path)
    assert index["checkpoints"] == [] and index["board_sha256"] == bridge.sha()
    assert index["backups"][0]["sha256"] == receipt["input_sha256"]


def test_no_state_file_means_no_checkpoint(tmp_path):
    bridge = KeepBridge(BOARD)
    p = plan(resources(board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)])), resources(BOARD), resources(BOARD))
    receipt = copper_apply.apply(bridge, PATH, p, p["plan_hash"], resources(board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)])),
                                 last_applied=resources(BOARD), work_dir=str(tmp_path / "work"))
    assert receipt["checkpoint"] == {"status": "skipped", "reason": "no_state"}


def test_rollback_restores_board_and_state_and_the_next_plan_matches_the_checkpoint(tmp_path):
    bridge = KeepBridge(BOARD)
    good = board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)])
    ck = step(bridge, good, tmp_path)["checkpoint"]
    state_at_ck = json.loads((tmp_path / "state.json").read_text()); board_at_ck = copy.deepcopy(bridge.board)
    bad = board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)], D=[track(0, 0, 9 * NM, 0)])
    assert step(bridge, bad, tmp_path)["checkpoint"]["status"] == "skipped"
    assert bridge.sha() != ck["board_sha256"]
    reply = copper_checkpoint.rollback(bridge, str(tmp_path / "state.json"))
    assert reply["status"] == "rolled_back" and reply["board"] == "restored" and reply["checkpoint"]["id"] == ck["id"]
    assert bridge.sha() == ck["board_sha256"] == reply["board_sha256"]
    assert sha_file(tmp_path / "state.json") == ck["state_sha256"] == reply["state_sha256"]
    again = plan(resources(bad), resources(bridge.board), json.loads((tmp_path / "state.json").read_text()))
    assert again["plan_hash"] == plan(resources(bad), resources(board_at_ck), state_at_ck)["plan_hash"]
    assert store(tmp_path)["board_sha256"] == ck["board_sha256"]
    # A second rollback is a verified no-op (board already at the checkpoint).
    assert copper_checkpoint.rollback(bridge, str(tmp_path / "state.json"))["board"] == "unchanged"


def test_dirty_board_refuses_unless_forced(tmp_path):
    bridge = KeepBridge(BOARD)
    ck = step(bridge, board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)]), tmp_path)["checkpoint"]
    step(bridge, board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)], D=[track(0, 0, 9 * NM, 0)]), tmp_path)
    bridge.board["C"].append(track(0, 90 * NM, 9 * NM, 90 * NM))          # hand edit outside etch
    dirty = bridge.sha(); state_before = sha_file(tmp_path / "state.json")
    with pytest.raises(copper_apply.CopperApplyError) as exc:
        copper_checkpoint.rollback(bridge, str(tmp_path / "state.json"))
    assert exc.value.code == "COPPER_CHECKPOINT_BOARD_DIRTY" and exc.value.details["actual_sha256"] == dirty
    assert bridge.sha() == dirty and sha_file(tmp_path / "state.json") == state_before
    reply = copper_checkpoint.rollback(bridge, str(tmp_path / "state.json"), force=True)
    assert reply["forced"] is True and bridge.sha() == ck["board_sha256"]
    assert reply["discarded_sha256"] == dirty                              # UX-1: names what --force overwrote
    assert sha_file(tmp_path / "state.json") == ck["state_sha256"]


def test_forced_rollback_without_saved_bytes_refuses(tmp_path):
    bridge = KeepBridge(BOARD)
    step(bridge, board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)]), tmp_path)
    bridge.board["C"].append(track(0, 90 * NM, 9 * NM, 90 * NM))
    dirty = bridge.sha()
    with pytest.raises(copper_apply.CopperApplyError) as exc:
        copper_checkpoint.rollback(bridge, str(tmp_path / "state.json"), force=True)
    assert exc.value.code == "COPPER_CHECKPOINT_BYTES_MISSING" and bridge.sha() == dirty


def test_named_rollback_and_pruning_to_keep(tmp_path):
    bridge = KeepBridge(BOARD)
    ids = []
    for n in range(4):
        nets = {f"N{i}": [track(0, i * 20 * NM, 30 * NM, i * 20 * NM, width=WIDE)] for i in range(n + 1)}
        ids.append(step(bridge, board_with(**nets), tmp_path, checkpoint_keep=3)["checkpoint"]["id"])
    index = store(tmp_path)
    assert [c["id"] for c in index["checkpoints"]] == ids[1:]
    folder = tmp_path / "state.json.checkpoints"
    assert len(list(folder.glob("state-*.json"))) == 3
    with pytest.raises(copper_apply.CopperApplyError) as exc:
        copper_checkpoint.rollback(bridge, str(tmp_path / "state.json"), checkpoint=ids[0])
    assert exc.value.code == "COPPER_CHECKPOINT_NOT_FOUND"
    target = index["checkpoints"][0]
    reply = copper_checkpoint.rollback(bridge, str(tmp_path / "state.json"), checkpoint=ids[1])
    assert reply["checkpoint"]["id"] == ids[1] and bridge.sha() == target["board_sha256"]
    assert sha_file(tmp_path / "state.json") == target["state_sha256"]
    listing = copper_checkpoint.listing(str(tmp_path / "state.json"))
    assert [c["id"] for c in listing["checkpoints"]] == ids[1:] and listing["board_sha256"] == target["board_sha256"]


def test_rollback_without_checkpoints_refuses(tmp_path):
    with pytest.raises(copper_apply.CopperApplyError) as exc:
        copper_checkpoint.rollback(KeepBridge(BOARD), str(tmp_path / "state.json"))
    assert exc.value.code == "COPPER_CHECKPOINT_NONE"


def test_restore_copper_keeps_the_store_in_sync(tmp_path):
    bridge = KeepBridge(BOARD)
    ck = step(bridge, board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)]), tmp_path)["checkpoint"]
    bad = step(bridge, board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)], D=[track(0, 0, 9 * NM, 0)]), tmp_path)
    copper_apply.restore(bridge, bad["receipt_path"])
    assert store(tmp_path)["board_sha256"] == ck["board_sha256"] == bridge.sha()
    assert copper_checkpoint.rollback(bridge, str(tmp_path / "state.json"))["board"] == "unchanged"


def test_rollback_copper_cli_and_mcp_twin_share_one_route(tmp_path, monkeypatch, capsys):
    from unittest.mock import Mock
    from etch_for_altium import etch_cli
    from etch_for_altium.mcp_server import McpServer
    from test_mcp_server import call
    bridge = KeepBridge(BOARD)
    ck = step(bridge, board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)]), tmp_path)["checkpoint"]
    step(bridge, board_with(B=[track(0, 0, 0, 80 * NM, width=WIDE)], D=[track(0, 0, 9 * NM, 0)]), tmp_path)
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    state = str(tmp_path / "state.json")
    assert etch_cli.main(["rollback-copper", "--state", state, "--list"]) == 0
    out = capsys.readouterr().out
    assert json.JSONDecoder().raw_decode(out[out.index("{"):])[0]["checkpoints"][0]["id"] == ck["id"]
    assert etch_cli.main(["rollback-copper", "--state", state]) == 0
    out = capsys.readouterr().out
    assert json.JSONDecoder().raw_decode(out[out.index("{"):])[0]["status"] == "rolled_back" and bridge.sha() == ck["board_sha256"]
    bridge.board["C"].append(track(0, 90 * NM, 9 * NM, 90 * NM))
    assert etch_cli.main(["rollback-copper", "--state", state]) == 2
    assert "COPPER_CHECKPOINT_BOARD_DIRTY" in capsys.readouterr().err
    host = Mock(name="bridge"); host.call.side_effect = bridge.call
    again = call(McpServer(host, profile="all"), "etch_rollback_copper", {"state": state})
    assert "COPPER_CHECKPOINT_BOARD_DIRTY" in json.dumps(again)
    listed = call(McpServer(host, profile="all"), "etch_rollback_copper", {"state": state, "list": True})
    assert ck["id"] in json.dumps(listed)
