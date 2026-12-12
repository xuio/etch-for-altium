"""Auto checkpoints of the board copper state (H182 item 3).

Every clean copper step (apply or partial apply that lands with no blocking DRC row and a complete DRC delta) keeps a
checkpoint beside the last-applied state file: ``<state>.checkpoints/index.json`` plus a byte copy of the state file.
A checkpoint records the board sha256, the state sha256, the step, the plan hash and the time; the last ``keep``
(default 10) are kept. Nothing is written into the board.

Board bytes are not copied again: every native copper write already leaves a sidecar backup of its pre-write bytes
(``design.pcb.copper.apply``), and the index records each backup with its sha256. Rolling back to a checkpoint copies
the newest backup that hashes to the checkpoint's board sha over the board through the same hash-checked native
rollback (the board must hash to the expected bytes, the backup to the checkpoint bytes), re-pulls to verify, then
puts the state copy back and verifies its hash. A board that changed since the last recorded etch step (hand edit,
another tool) is refused unless forced.
"""
from __future__ import annotations

import datetime
import hashlib
import json
import ntpath
import os
from pathlib import Path
from typing import Any

from . import copper_apply
from .copper_apply import CopperApplyError

INDEX_SCHEMA = "org.etch.pcb-copper-checkpoints"
DEFAULT_KEEP = 10
BACKUP_LIMIT = 200


def store_dir(state_path: str) -> Path:
    return Path(str(state_path) + ".checkpoints")


def _index_path(state_path: str) -> Path:
    return store_dir(state_path) / "index.json"


def _load(state_path: str) -> dict[str, Any] | None:
    path = _index_path(state_path)
    if not path.exists():
        return None
    try:
        index = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise CopperApplyError("COPPER_CHECKPOINT_STATE_INVALID", f"cannot read checkpoint index {path}: {exc}") from exc
    if not isinstance(index, dict) or index.get("schema") != INDEX_SCHEMA:
        raise CopperApplyError("COPPER_CHECKPOINT_STATE_INVALID", f"{path} is not a copper checkpoint index")
    return index


def _sha(path: str | Path) -> str:
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def clean_reason(receipt: dict[str, Any]) -> str | None:
    """None when the step is clean (checkpoint it), else the reason it is not."""
    if receipt.get("status") not in ("applied", "partial", "ir-only"):
        return "status"
    report = receipt.get("drc")
    if not isinstance(report, dict) and receipt.get("status") != "ir-only":
        return "no_drc"  # R5: a board write without a DRC report is not a verified checkpoint (ir-only writes no board)
    if isinstance(report, dict) and (not report.get("complete", True) or report.get("blocking_count", 0) > 0):
        return "blocking_drc"
    if not receipt.get("output_sha256"):
        return "no_board_sha"
    return None


def record(receipt: dict[str, Any], state_path: str | None, *, keep: int = DEFAULT_KEEP, step: str = "apply") -> dict[str, Any]:
    """Record one finished copper step: its backup (pre-write bytes) and the board sha it left; checkpoint it when clean.
    Called after the state file is written. Returns the receipt's ``checkpoint`` field."""
    if not state_path:
        return {"status": "skipped", "reason": "no_state"}
    index = _load(state_path) or {"schema": INDEX_SCHEMA, "version": 1, "board_path": receipt["path"],
                                  "board_sha256": None, "seq": 0, "backups": [], "checkpoints": []}
    if index["board_path"] != receipt["path"]:
        return {"status": "skipped", "reason": "board_path_mismatch", "board_path": index["board_path"]}
    if receipt.get("backup") and receipt.get("input_sha256"):
        index["backups"] = [*index["backups"], {"backup": receipt["backup"], "sha256": receipt["input_sha256"]}][-BACKUP_LIMIT:]
    if receipt.get("output_sha256"):
        index["board_sha256"] = receipt["output_sha256"]
    reason = clean_reason(receipt) or (None if keep > 0 else "disabled")
    if reason is None:
        index["seq"] += 1
        board = receipt["output_sha256"]
        entry = {"id": f"ck{index['seq']:04d}-{board[:8]}", "step": step, "plan_hash": receipt.get("plan_hash"),
                 "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
                 "board_sha256": board, "state_sha256": _sha(state_path)}
        copy = store_dir(state_path) / f"state-{entry['id']}.json"
        copy.parent.mkdir(parents=True, exist_ok=True)
        copy.write_bytes(Path(state_path).read_bytes())
        entry["state_copy"] = str(copy)
        index["checkpoints"].append(entry)
        while len(index["checkpoints"]) > keep:
            Path(index["checkpoints"].pop(0)["state_copy"]).unlink(missing_ok=True)
    copper_apply._write_json(_index_path(state_path), index)
    return {"status": "written", **index["checkpoints"][-1]} if reason is None else {"status": "skipped", "reason": reason}


def note_restore(state_path: str | None, board_sha256: str | None) -> None:
    """restore-copper put the board back to ``board_sha256``: keep the index's last known board sha in step."""
    index = _load(state_path) if state_path else None
    if index is not None and board_sha256:
        index["board_sha256"] = board_sha256
        copper_apply._write_json(_index_path(state_path), index)


def listing(state_path: str) -> dict[str, Any]:
    """The checkpoints of one state file (no board call)."""
    index = _load(state_path) or {"board_path": None, "board_sha256": None, "checkpoints": []}
    return {"status": "listed", "state_path": state_path, "board_path": index["board_path"],
            "board_sha256": index["board_sha256"], "checkpoints": index["checkpoints"]}


def _board_sha(bridge: copper_apply.Bridge, path: str, probe: list[str]) -> str:
    bundle = ntpath.join(ntpath.dirname(path), ".etch-copper-apply", "pull-checkpoint")
    value = bridge.call("design.pcb.pull", {"path": path, "output_directory": bundle, "select": probe})
    sha = str((value or {}).get("native_sha256", "")).removeprefix("sha256:")
    if not sha:
        raise CopperApplyError("PULL_HASH_MISSING", "the board pull returned no native_sha256")
    return sha


def rollback(bridge: copper_apply.Bridge, state_path: str, *, checkpoint: str | None = None,
             force: bool = False) -> dict[str, Any]:
    """Roll the board copper and the state file back to the last checkpoint (or ``checkpoint`` id), hash-verified."""
    index = _load(state_path)
    if not index or not index["checkpoints"]:
        raise CopperApplyError("COPPER_CHECKPOINT_NONE", f"no copper checkpoint for {state_path}; checkpoints are kept "
                               "after clean apply-copper steps run with --state")
    target = index["checkpoints"][-1] if checkpoint is None else \
        next((c for c in reversed(index["checkpoints"]) if c["id"] == checkpoint), None)
    if target is None:
        raise CopperApplyError("COPPER_CHECKPOINT_NOT_FOUND", f"no checkpoint {checkpoint}",
                               {"checkpoints": [c["id"] for c in index["checkpoints"]]})
    copy = Path(target["state_copy"])
    if not copy.exists() or _sha(copy) != target["state_sha256"]:
        raise CopperApplyError("COPPER_CHECKPOINT_STATE_INVALID", f"the state copy of {target['id']} is missing or changed",
                               {"state_copy": str(copy)})
    resources = json.loads(copy.read_text(encoding="utf-8")).get("resources") or []
    probe = [resources[0]["address"]] if resources and isinstance(resources[0], dict) and "address" in resources[0] else []
    path, want = index["board_path"], target["board_sha256"]
    current = _board_sha(bridge, path, probe)
    dirty = current != index["board_sha256"]
    if dirty and not force:
        raise CopperApplyError("COPPER_CHECKPOINT_BOARD_DIRTY", "the board changed since the last etch copper step "
                               "(hand edit or another tool); pull + plan-copper, or rollback with force to discard it",
                               {"expected_sha256": index["board_sha256"], "actual_sha256": current, "checkpoint": target["id"]})
    backup = None
    if current != want:
        backup = next((b["backup"] for b in reversed(index["backups"]) if b["sha256"] == want), None)
        if backup is None:
            raise CopperApplyError("COPPER_CHECKPOINT_BYTES_MISSING", f"no native backup holds the board bytes of {target['id']}",
                                   {"board_sha256": want, "actual_sha256": current})
        try:
            bridge.call(copper_apply.NATIVE_ACTION, {"path": path, "rollback_backup": backup,
                                                     "expected_sha256": current, "restore_sha256": want})
        except Exception as exc:
            if copper_apply._error_code(exc) != "NATIVE_STATE_STALE":
                raise
            raise CopperApplyError("COPPER_CHECKPOINT_BOARD_DIRTY", "the board changed during the rollback; nothing was copied",
                                   {"expected_sha256": current, "checkpoint": target["id"]}) from exc
        after = _board_sha(bridge, path, probe)
        if after != want:
            raise CopperApplyError("COPPER_CHECKPOINT_VERIFY_FAILED", "the re-pulled board does not hash to the checkpoint",
                                   {"board_sha256": want, "actual_sha256": after, "backup": backup})
    temp = Path(state_path).with_name(Path(state_path).name + ".tmp")
    temp.write_bytes(copy.read_bytes())
    os.replace(temp, state_path)
    if _sha(state_path) != target["state_sha256"]:
        raise CopperApplyError("COPPER_CHECKPOINT_VERIFY_FAILED", "the restored state file does not hash to the checkpoint",
                               {"state_sha256": target["state_sha256"]})
    index["board_sha256"] = want
    copper_apply._write_json(_index_path(state_path), index)
    reply = {"status": "rolled_back", "path": path, "checkpoint": target, "board": "restored" if backup else "unchanged",
             "board_sha256": want, "state_sha256": target["state_sha256"], "backup": backup, "forced": bool(force and dirty)}
    if force and dirty:
        # Name what --force overwrote, as the COPPER_CHECKPOINT_BOARD_DIRTY refusal names it (actual_sha256).
        reply["discarded_sha256"] = current
    return reply
