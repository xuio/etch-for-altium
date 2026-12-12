"""DOCSTATE1B: `etch clean --backups --protect FILE` sends every backup a local receipt or copper checkpoint index
names, so work.backups.run keeps it (kept_referenced)."""
import json

import pytest

from etch_for_altium import etch_ops


class Bridge:
    def __init__(self):
        self.calls = []

    def call(self, action, params):
        self.calls.append((action, params))
        return {"result": {"root": "r", "keep": params["keep"], "delete": params["delete"], "documents": [
            {"document": "A.PcbDoc", "kept": ["A.PcbDoc.3.bak"], "kept_referenced": ["A.PcbDoc.1.bak"], "remove": []}],
            "kept_referenced": ["A.PcbDoc.1.bak"], "candidate_count": 0, "candidate_bytes": 0, "deleted_count": 0}}


def test_protect_reads_receipt_and_checkpoint_index(tmp_path):
    receipt = tmp_path / "apply.receipt.json"
    receipt.write_text(json.dumps({"native": {"backup": "C:\\W\\.etch-backups\\A.PcbDoc.1.bak"}, "path": "C:\\W\\A.PcbDoc"}))
    state = tmp_path / "board.state.json"
    state.write_text("{}")
    (tmp_path / "board.state.json.checkpoints").mkdir()
    (tmp_path / "board.state.json.checkpoints" / "index.json").write_text(json.dumps(
        {"backups": [{"backup": "C:\\W\\.etch-backups\\A.PcbDoc.2.bak", "sha256": "ab"}]}))
    bridge = Bridge()
    summary = etch_ops.clean_backups(bridge, "C:\\W\\A.PcbDoc", keep=1, yes=True, protect=[str(receipt), str(state)])
    assert bridge.calls == [("work.backups.run", {"path": "C:\\W\\A.PcbDoc", "keep": 1, "delete": True, "protect": [
        "C:\\W\\.etch-backups\\A.PcbDoc.1.bak", "C:\\W\\.etch-backups\\A.PcbDoc.2.bak"]})]
    assert any("still named by a receipt" in line for line in etch_ops.format_clean_backups(summary))


def test_no_protect_sends_no_list_and_bad_json_refuses(tmp_path):
    bridge = Bridge()
    etch_ops.clean_backups(bridge, "C:\\W", keep=2)
    assert "protect" not in bridge.calls[0][1]
    bad = tmp_path / "bad.json"
    bad.write_text("{nope")
    with pytest.raises(ValueError, match="--protect"):
        etch_ops.clean_backups(bridge, "C:\\W", protect=[str(bad)])
    assert len(bridge.calls) == 1
